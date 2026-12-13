using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Devices.WiFiDirect;
using Windows.Security.Credentials;

namespace _1210M14R10;

/// <summary>WiFiDirectService.StartListeningAsync の結果。</summary>
internal enum WfdListenResult
{
    /// <summary>Publisher / Listener が動作中 (Started を確認済み、または同じ手順で動作中)。</summary>
    Started,
    /// <summary>この PC の要求側の接続処理が実行中のため起動しなかった (BUSY を返す)。</summary>
    Busy,
    /// <summary>非対応 / 起動失敗 (REJECTED を返す)。</summary>
    Failed,
}

/// <summary>
/// Wi-Fi Direct の対応確認、ローカル FW 検査、無線フォーカス管理（BLE 競合回避）、
/// および WinRT Publisher / Listener のライフサイクル管理を担うサービス。
/// </summary>
internal sealed class WiFiDirectService : IDisposable
{
    internal const string WfdUnsupportedMessage = "[ WARN ] Wi-Fi Direct not supported, falling back to Bluetooth RFCOMM";
    private static readonly TimeSpan FirewallWarningInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WfdPublisherStartTimeout = TimeSpan.FromSeconds(3);
    private const int MaxSsidBytes = 32;
    private const int LegacySsidSuffixLength = 4;
    private const int LegacyPassphraseLength = 20;
    // 紛らわしい文字 (0 / O / 1 / l / I) と、WFD_READY の区切り (: |) を含まないパスフレーズ用文字。
    private const string LegacyPassphraseChars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    // FromIdAsync の一時的な失敗を表す HRESULT。
    private const int HResultGenFailure = unchecked((int)0x8007001F);
    private const int HResultTimeout = unchecked((int)0x800705B4);
    private const int HResultWfdGroupFormation = unchecked((int)0x80070288);
    private const int HResultFail = unchecked((int)0x80004005);

    private readonly string _ssidPrefix;
    private readonly Action<string> _reportDiagnostic;
    private readonly Action<string, bool> _onFirewallBlocking;
    private readonly Func<bool> _isWiFiDirectEnabled;
    private readonly Action _pauseBleForWfd;
    private readonly Action _resumeBleAfterWfd;
    private readonly Func<bool> _isLinkInUse;
    private readonly Func<CancellationToken, Task> _waitForReleaseSettleAsync;
    private readonly Action<WiFiDirectConnectionListener, WiFiDirectConnectionRequestedEventArgs> _onConnectionRequested;

    private readonly object _wfdGate = new();
    // 承認側の WFD_LISTEN_REQ / WFD_REQ の処理を 1 件ずつにする。
    private readonly SemaphoreSlim _wfdRequestGate = new(1, 1);

    // この PC のファイアウォールの警告を最後に出した時刻 (Stopwatch のタイムスタンプ。0 = 未通知)。Interlocked で読み書きする。
    private long _firewallWarnedAt;
    // 最後に Wi-Fi Direct のリンクを解放した時刻 (Stopwatch のタイムスタンプ。0 = 未解放)。Interlocked で読み書きする。
    private long _wfdReleasedAt;

    private WiFiDirectAdvertisementPublisher? _wfdPublisher;
    private WiFiDirectConnectionListener? _wfdListener;
    // 自律 GroupOwner の Legacy SSID / パスフレーズ (Publisher の起動中だけ保持。Listen モードでは null)。_wfdGate で保護する。
    private string? _wfdLegacySsid;
    private string? _wfdLegacyPassphrase;
    // この PC のアダプタが自律 GroupOwner / Legacy AP を拒否した。_wfdGate で保護する。
    private bool _wfdAutonomousUnavailable;
    // Error = Success で止まった Publisher を起動し直したか (1 要求につき 1 回まで)。_wfdGate で保護する。
    private bool _wfdPublisherNormalAbortRestarted;
    // 現在の Publisher の StatusChanged が Started / Aborted になった時に完了する。_wfdGate で保護する。
    private TaskCompletionSource<WiFiDirectAdvertisementPublisherStatus>? _wfdPublisherStatus;
    // 要求側の探索 / ペアリング / 接続の実行中。_wfdGate の内側で確認する。
    private bool _wfdJoinActive;
    // 承認側の受け入れ処理の取り消しと完了の待ち合わせ。_wfdGate で保護する。
    private CancellationTokenSource? _wfdAcceptCts;
    private TaskCompletionSource? _wfdAcceptDone;

    // Wi-Fi Direct の対応状況: 0 = 未確認, 1 = 対応, -1 = 非対応 / 無効。
    private int _wfdSupport;
    private int _wfdUnsupportedLogged;
    // Wi-Fi Direct の探索 / 接続中の入れ子の数。
    private int _wfdRadioFocus;
    // 最後に Wi-Fi Direct の集中を終えた時刻 (Stopwatch のタイムスタンプ、0 = まだ無い)。
    private long _wfdRadioFocusEndedTicks;
    private int _disposed;

    public WiFiDirectService(
        string ssidPrefix,
        Action<string> reportDiagnostic,
        Action<string, bool> onFirewallBlocking,
        Func<bool> isWiFiDirectEnabled,
        Action pauseBleForWfd,
        Action resumeBleAfterWfd,
        Func<bool> isLinkInUse,
        Func<CancellationToken, Task> waitForReleaseSettleAsync,
        Action<WiFiDirectConnectionListener, WiFiDirectConnectionRequestedEventArgs> onConnectionRequested)
    {
        _ssidPrefix = ssidPrefix;
        _reportDiagnostic = reportDiagnostic;
        _onFirewallBlocking = onFirewallBlocking;
        _isWiFiDirectEnabled = isWiFiDirectEnabled;
        _pauseBleForWfd = pauseBleForWfd;
        _resumeBleAfterWfd = resumeBleAfterWfd;
        _isLinkInUse = isLinkInUse;
        _waitForReleaseSettleAsync = waitForReleaseSettleAsync;
        _onConnectionRequested = onConnectionRequested;
    }

    /// <summary>この PC で Wi-Fi Direct 経路を使えるか。</summary>
    public bool IsWiFiDirectAvailable => Volatile.Read(ref _wfdSupport) > 0;

    /// <summary>Wi-Fi Direct の探索 / 接続中か。</summary>
    public bool IsRadioFocused => Volatile.Read(ref _wfdRadioFocus) > 0;

    /// <summary>現在稼働中の Publisher が Listen モード (Legacy SSID なし) か。</summary>
    internal bool IsListenMode
    {
        get
        {
            lock (_wfdGate)
            {
                return _wfdLegacySsid == null;
            }
        }
    }

    /// <summary>現在稼働中の自律 GroupOwner の Legacy SSID / パスフレーズをスナップショット取得する。</summary>
    internal (string Ssid, string Passphrase) GetLegacyCredentials()
    {
        lock (_wfdGate)
        {
            return (_wfdLegacySsid ?? "", _wfdLegacyPassphrase ?? "");
        }
    }

    /// <summary>承認側の WFD 要求ゲートを取得する。</summary>
    internal Task EnterRequestGateAsync(CancellationToken token) => _wfdRequestGate.WaitAsync(token);

    /// <summary>承認側の WFD 要求ゲートを解放する。</summary>
    internal void ReleaseRequestGate() => _wfdRequestGate.Release();

    /// <summary>
    /// 承認側の受け入れ処理を開始する。
    /// 単一の _wfdGate ロック内で破棄状態・重複受け入れ・Listen モード判定と登録を原子的に行い、TOCTOU 競合を防ぐ。
    /// </summary>
    internal bool TryBeginAccept(
        CancellationToken sessionToken,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CancellationTokenSource? cts,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TaskCompletionSource? done,
        out bool listenMode)
    {
        lock (_wfdGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _wfdAcceptCts != null)
            {
                cts = null;
                done = null;
                listenMode = false;
                return false;
            }

            listenMode = _wfdLegacySsid == null;
            cts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _wfdAcceptCts = cts;
            _wfdAcceptDone = done;
            return true;
        }
    }

    /// <summary>承認側の受け入れ処理を終了する。破棄・完了通知は _wfdGate ロック外で実行する。</summary>
    internal void EndAccept(CancellationTokenSource cts, TaskCompletionSource done)
    {
        lock (_wfdGate)
        {
            if (ReferenceEquals(_wfdAcceptCts, cts))
            {
                _wfdAcceptCts = null;
                _wfdAcceptDone = null;
            }
        }

        cts.Dispose();
        done.TrySetResult();
    }

    /// <summary>実行中の受け入れ処理を取り消し、完了を待つ。取り消し・待機・診断通知はすべて _wfdGate ロック外で実行する。</summary>
    internal async Task CancelAcceptAndWaitAsync(TimeSpan timeout)
    {
        CancellationTokenSource? cts;
        TaskCompletionSource? done;
        lock (_wfdGate)
        {
            cts = _wfdAcceptCts;
            done = _wfdAcceptDone;
        }

        if (cts == null || done == null)
        {
            return;
        }

        _reportDiagnostic("[ INFO ] WIFI-DIRECT cancelling the previous accept before restarting the listener");
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 受け入れ処理が終わった直後: 既に後片付けが済んでいる。
        }

        try
        {
            await done.Task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _reportDiagnostic($"[ WARN ] WIFI-DIRECT previous accept did not finish within {timeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s");
        }
    }

    internal long ReleasedAt => Interlocked.Read(ref _wfdReleasedAt);

    internal void SetSupportState(bool enabled)
    {
        Volatile.Write(ref _wfdSupport, enabled ? 1 : -1);
    }

    internal void MarkReleased()
    {
        Interlocked.Exchange(ref _wfdReleasedAt, Stopwatch.GetTimestamp());
    }

    /// <summary>FromIdAsync の一時的な失敗か判定する。</summary>
    internal static bool IsTransientFailure(Exception ex)
    {
        if (ex is TimeoutException)
        {
            return true;
        }

        return ex is COMException && ex.HResult is HResultGenFailure or HResultTimeout or HResultWfdGroupFormation or HResultFail;
    }

    /// <summary>起動時の Wi-Fi Direct 対応確認とローカル FW 検査を実行する。</summary>
    internal async Task DetectSupportAsync(int controlPort, int dataPort)
    {
        if (!_isWiFiDirectEnabled())
        {
            Volatile.Write(ref _wfdSupport, -1);
            _reportDiagnostic("[ INFO ] WIFI-DIRECT disabled by settings (wifi_direct_enabled = false)");
            return;
        }

        Volatile.Write(ref _wfdSupport, 1);
        try
        {
            string selector = WiFiDirectDevice.GetDeviceSelector(WiFiDirectDeviceSelectorType.DeviceInterface);
            DeviceInformationCollection interfaces = await DeviceInformation.FindAllAsync(selector).AsTask().ConfigureAwait(false);
            _reportDiagnostic(interfaces.Count > 0
                ? $"[ OK ] WIFI-DIRECT enabled ({interfaces.Count} interface(s); used after a Bluetooth link)"
                : "[ INFO ] WIFI-DIRECT enabled (adapter is started on demand; tried after a Bluetooth link)");
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            _reportDiagnostic($"[ INFO ] WIFI-DIRECT interface query failed ({ex.Message}); tried after a Bluetooth link");
        }

        CheckLocalFirewall(controlPort, dataPort, null, force: true);
    }

    /// <summary>この PC がパブリック ネットワークで指定 TCP ポートを受信できるかを判定する（ログ・警告なし）。</summary>
    internal static FirewallCheckResult QueryLocalFirewall(int controlPort, int dataPort)
    {
        Span<int> ports = stackalloc int[2];
        ports[0] = controlPort;
        ports[1] = dataPort;
        return FirewallInspector.CheckInboundTcp(Environment.ProcessPath, ports);
    }

    /// <summary>
    /// この PC の Windows ファイアウォールが受信 (TCP 50055 / 50056) をパブリック ネットワークでブロックしていないかを判定する。
    /// コールバックはすべてロック外で呼び出す。
    /// </summary>
    internal FirewallCheckResult CheckLocalFirewall(int controlPort, int dataPort, string? requester, bool force = false)
    {
        Span<int> ports = stackalloc int[2];
        ports[0] = controlPort;
        ports[1] = dataPort;
        FirewallCheckResult result = FirewallInspector.CheckInboundTcp(Environment.ProcessPath, ports);
        switch (result.Verdict)
        {
            case FirewallVerdict.Blocked:
                long now = Stopwatch.GetTimestamp();
                long last = Interlocked.Read(ref _firewallWarnedAt);
                if (!force && last != 0 && Stopwatch.GetElapsedTime(last, now) < FirewallWarningInterval)
                {
                    break;
                }

                Interlocked.Exchange(ref _firewallWarnedAt, now);
                _reportDiagnostic($"[ WARN ] FIREWALL inbound TCP {controlPort} / {dataPort} blocked for Xedro on public networks ({result.Reason})" +
                                  (requester != null ? $": Wi-Fi Direct from {requester} cannot reach this PC" : ": Wi-Fi Direct transfers cannot reach this PC"));
                string guidance = "[ WARN ] ファイアウォールでパブリック通信がブロックされています。この PC の Windows ファイアウォールが Xedro の受信をブロックしているため、Wi-Fi Direct で受け取れません。" +
                                  P2PNetworkEngine.FirewallFixSteps +
                                  " (" + Path.Combine(AppContext.BaseDirectory, P2PNetworkEngine.FirewallScriptName) + ")";
                _reportDiagnostic(guidance);
                _onFirewallBlocking(guidance, requester != null);
                break;
            case FirewallVerdict.Unknown:
                _reportDiagnostic($"[ INFO ] FIREWALL could not check inbound TCP {controlPort} / {dataPort} ({result.Reason})");
                break;
            default:
                if (force)
                {
                    _reportDiagnostic($"[ OK ] FIREWALL inbound TCP {controlPort} / {dataPort} allowed on public networks ({result.Reason})");
                }

                break;
        }

        return result;
    }

    /// <summary>Wi-Fi Direct の探索 / 接続の開始（初回 0→1 遷移時のみロック外で BLE 一時停止を通知）。</summary>
    internal void BeginRadioFocus()
    {
        if (Interlocked.Increment(ref _wfdRadioFocus) != 1)
        {
            return;
        }

        _pauseBleForWfd();
    }

    /// <summary>Wi-Fi Direct の探索 / 接続の終了（最終 1→0 遷移時のみロック外で BLE 再開を通知）。</summary>
    internal void EndRadioFocus()
    {
        if (Interlocked.Decrement(ref _wfdRadioFocus) != 0)
        {
            return;
        }

        Volatile.Write(ref _wfdRadioFocusEndedTicks, Stopwatch.GetTimestamp());
        _resumeBleAfterWfd();
    }

    /// <summary>BLE の途絶を圏外とみなさない期間か判定する。</summary>
    internal bool IsBlePresenceSuspended(TimeSpan peerTimeout)
    {
        if (IsRadioFocused)
        {
            return true;
        }

        long ended = Volatile.Read(ref _wfdRadioFocusEndedTicks);
        return ended != 0 && Stopwatch.GetElapsedTime(ended) < peerTimeout;
    }

    /// <summary>非対応 / 失敗の警告を初回のみ詳細出力する。</summary>
    internal void LogUnsupported(string reason)
    {
        if (Interlocked.Exchange(ref _wfdUnsupportedLogged, 1) == 0)
        {
            _reportDiagnostic(WfdUnsupportedMessage + " (" + reason + ")");
        }
    }

    /// <summary>Publisher が動作中か。</summary>
    internal bool IsPublisherActive()
    {
        lock (_wfdGate)
        {
            return _wfdPublisher != null;
        }
    }

    /// <summary>要求側の探索 / 接続を開始する（Publisher 稼働中・既に開始中なら false）。</summary>
    internal bool TryBeginJoin()
    {
        lock (_wfdGate)
        {
            if (_wfdPublisher != null || _wfdJoinActive)
            {
                return false;
            }

            _wfdJoinActive = true;
            return true;
        }
    }

    /// <summary>要求側の探索 / 接続を終了する。</summary>
    internal void EndJoin()
    {
        lock (_wfdGate)
        {
            _wfdJoinActive = false;
        }
    }

    /// <summary>
    /// Publisher / Listener を停止し、全 WinRT イベント購読を解除する。
    /// すべての外部呼び出し・診断コールバックは _wfdGate ロックの外で実行する。
    /// </summary>
    internal void StopListening()
    {
        WiFiDirectAdvertisementPublisher? publisher;
        WiFiDirectConnectionListener? listener;
        TaskCompletionSource<WiFiDirectAdvertisementPublisherStatus>? status;
        lock (_wfdGate)
        {
            publisher = _wfdPublisher;
            _wfdPublisher = null;
            listener = _wfdListener;
            _wfdListener = null;
            status = _wfdPublisherStatus;
            _wfdPublisherStatus = null;
            _wfdLegacySsid = null;
            _wfdLegacyPassphrase = null;
        }

        status?.TrySetResult(WiFiDirectAdvertisementPublisherStatus.Stopped);
        try
        {
            DetachListener(listener);
        }
        finally
        {
            if (publisher != null)
            {
                try
                {
                    DetachPublisher(publisher);
                    if (publisher.Status is WiFiDirectAdvertisementPublisherStatus.Started)
                    {
                        publisher.Stop();
                    }
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
                {
                    _reportDiagnostic($"[ INFO ] WIFI-DIRECT publisher stop skipped ({ex.GetType().Name}: {ex.Message})");
                }
                finally
                {
                    MarkReleased();
                }
            }
        }
    }

    /// <summary>
    /// Publisher と ConnectionListener を起動する。
    /// すべての診断コールバックは _wfdGate ロックの外で呼び出す。
    /// </summary>
    internal async Task<WfdListenResult> StartListeningAsync(bool listenOnly, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return WfdListenResult.Failed;
        }

        bool restart = false;
        lock (_wfdGate)
        {
            if (_wfdPublisher != null)
            {
                bool runningListen = _wfdLegacySsid == null;
                if (runningListen == listenOnly || (!listenOnly && _wfdAutonomousUnavailable))
                {
                    return WfdListenResult.Started;
                }

                restart = true;
            }
        }

        if (restart)
        {
            _reportDiagnostic($"[ INFO ] WIFI-DIRECT switching the publisher to {(listenOnly ? "listen mode" : "autonomous group owner")}");
            StopListening();
        }

        await _waitForReleaseSettleAsync(token).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return WfdListenResult.Failed;
        }

        string? diag1 = null;
        string? diag2 = null;
        WfdListenResult? immediateResult = null;
        lock (_wfdGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                immediateResult = WfdListenResult.Failed;
            }
            else if (_wfdJoinActive)
            {
                diag1 = "[ INFO ] WIFI-DIRECT publisher not started: this PC is joining a peer's Wi-Fi Direct group";
                immediateResult = WfdListenResult.Busy;
            }
            else if (_wfdPublisher == null && !StartPublisherForRequestLocked(listenOnly, out diag1, out diag2))
            {
                immediateResult = WfdListenResult.Failed;
            }
        }

        if (diag1 != null)
        {
            _reportDiagnostic(diag1);
        }

        if (diag2 != null)
        {
            _reportDiagnostic(diag2);
        }

        if (immediateResult.HasValue)
        {
            return immediateResult.Value;
        }

        return await WaitForPublisherStartedAsync(token).ConfigureAwait(false) ? WfdListenResult.Started : WfdListenResult.Failed;
    }

    /// <summary>新しい要求のための Publisher を起動する。_wfdGate 保持中に呼び、診断文字列はロック外で出力させる。</summary>
    private bool StartPublisherForRequestLocked(bool listenOnly, out string? diag1, out string? diag2)
    {
        diag1 = null;
        diag2 = null;
        _wfdPublisherNormalAbortRestarted = false;
        if (listenOnly)
        {
            if (TryStartPublisherLocked(autonomous: false, null, null, out string error))
            {
                _wfdLegacySsid = null;
                _wfdLegacyPassphrase = null;
                diag1 = "[ OK ] WIFI-DIRECT listening (GO negotiation, intent 15)";
                return true;
            }

            diag1 = WfdUnsupportedMessage + " (publisher: " + error + ")";
            return false;
        }

        string ssid = CreateLegacySsid();
        string passphrase = RandomNumberGenerator.GetString(LegacyPassphraseChars, LegacyPassphraseLength);
        if (TryStartPublisherLocked(autonomous: true, ssid, passphrase, out string autonomousError))
        {
            _wfdLegacySsid = ssid;
            _wfdLegacyPassphrase = passphrase;
            diag1 = $"[ OK ] WIFI-DIRECT group owner started (SSID {ssid}, autonomous + legacy AP)";
            return true;
        }

        diag1 = $"[ INFO ] WIFI-DIRECT autonomous group owner unavailable ({autonomousError}), using listen mode";
        _wfdAutonomousUnavailable = true;
        if (TryStartPublisherLocked(autonomous: false, null, null, out string listenError))
        {
            _wfdLegacySsid = null;
            _wfdLegacyPassphrase = null;
            return true;
        }

        diag2 = WfdUnsupportedMessage + " (publisher: " + listenError + ")";
        return false;
    }

    /// <summary>現在の Publisher の StatusChanged が Started になるのを待つ (上限 WfdPublisherStartTimeout)。</summary>
    private async Task<bool> WaitForPublisherStartedAsync(CancellationToken token)
    {
        const int MaxPublisherGenerations = 3;
        for (int attempt = 0; attempt < MaxPublisherGenerations; attempt++)
        {
            WiFiDirectAdvertisementPublisher? publisher;
            TaskCompletionSource<WiFiDirectAdvertisementPublisherStatus>? status;
            lock (_wfdGate)
            {
                publisher = _wfdPublisher;
                status = _wfdPublisherStatus;
            }

            if (publisher == null || status == null)
            {
                return false;
            }

            WiFiDirectAdvertisementPublisherStatus result;
            try
            {
                result = await status.Task.WaitAsync(WfdPublisherStartTimeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _reportDiagnostic($"[ INFO ] WIFI-DIRECT publisher did not report Started within {WfdPublisherStartTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s, continuing");
                return IsPublisherActive();
            }

            if (result == WiFiDirectAdvertisementPublisherStatus.Started)
            {
                return true;
            }

            bool replaced;
            lock (_wfdGate)
            {
                replaced = _wfdPublisher != null && !ReferenceEquals(_wfdPublisher, publisher);
            }

            if (!replaced)
            {
                return false;
            }
        }

        return IsPublisherActive();
    }

    /// <summary>Publisher を 1 つの構成で起動する。失敗時はイベント購読を必ずロールバック解除する。_wfdGate 保持中に呼ぶこと。</summary>
    private bool TryStartPublisherLocked(bool autonomous, string? ssid, string? passphrase, out string error)
    {
        WiFiDirectConnectionListener? listener = null;
        WiFiDirectAdvertisementPublisher? publisher = null;
        try
        {
            listener = new WiFiDirectConnectionListener();
            listener.ConnectionRequested += OnConnectionRequested;
            publisher = new WiFiDirectAdvertisementPublisher();
            WiFiDirectAdvertisement advertisement = publisher.Advertisement;
            advertisement.ListenStateDiscoverability = WiFiDirectAdvertisementListenStateDiscoverability.Intensive;
            if (autonomous && ssid != null && passphrase != null)
            {
                advertisement.IsAutonomousGroupOwnerEnabled = true;
                WiFiDirectLegacySettings legacy = advertisement.LegacySettings;
                legacy.IsEnabled = true;
                legacy.Ssid = ssid;
                legacy.Passphrase = new PasswordCredential { Password = passphrase };
            }
            else
            {
                advertisement.IsAutonomousGroupOwnerEnabled = false;
            }

            publisher.StatusChanged += OnPublisherStatusChanged;
            _wfdListener = listener;
            _wfdPublisher = publisher;
            _wfdPublisherStatus?.TrySetResult(WiFiDirectAdvertisementPublisherStatus.Stopped);
            _wfdPublisherStatus = new TaskCompletionSource<WiFiDirectAdvertisementPublisherStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            publisher.Start();
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (listener != null)
            {
                try
                {
                    listener.ConnectionRequested -= OnConnectionRequested;
                }
                catch (Exception)
                {
                    // ロールバック時の解除失敗は無視する。
                }
            }

            if (publisher != null)
            {
                try
                {
                    publisher.StatusChanged -= OnPublisherStatusChanged;
                }
                catch (Exception)
                {
                    // ロールバック時の解除失敗は無視する。
                }
            }

            _wfdListener = null;
            _wfdPublisher = null;
            _wfdPublisherStatus?.TrySetResult(WiFiDirectAdvertisementPublisherStatus.Aborted);
            _wfdPublisherStatus = null;
            error = ex.Message.Trim();
            return false;
        }
    }

    /// <summary>Legacy SSID = wifi_direct_ssid_prefix + ランダム 4 桁 16 進 (32 バイト以内)。</summary>
    private string CreateLegacySsid()
    {
        string suffix = RandomNumberGenerator.GetHexString(LegacySsidSuffixLength);
        string prefix = _ssidPrefix;
        while (prefix.Length > 0 && Encoding.UTF8.GetByteCount(prefix) > MaxSsidBytes - suffix.Length)
        {
            prefix = prefix.Substring(0, prefix.Length - 1);
        }

        return prefix + suffix;
    }

    private void OnConnectionRequested(WiFiDirectConnectionListener sender, WiFiDirectConnectionRequestedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _onConnectionRequested(sender, args);
    }

    private void OnPublisherStatusChanged(WiFiDirectAdvertisementPublisher sender, WiFiDirectAdvertisementPublisherStatusChangedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (args.Status is not (WiFiDirectAdvertisementPublisherStatus.Started or WiFiDirectAdvertisementPublisherStatus.Aborted))
        {
            return;
        }

        // _sessionGate と _wfdGate を入れ子にしないため、_wfdGate を取る前に確認する。
        bool linkBusy = _isLinkInUse();
        bool wasAutonomous;
        WiFiDirectAdvertisementPublisher? detachPublisher = null;
        WiFiDirectConnectionListener? detachListener = null;
        string? diag1 = null;
        string? diag2 = null;
        bool handledInLock = false;

        lock (_wfdGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(sender, _wfdPublisher))
            {
                return;
            }

            _wfdPublisherStatus?.TrySetResult(args.Status);
            if (args.Status == WiFiDirectAdvertisementPublisherStatus.Started)
            {
                return;
            }

            wasAutonomous = _wfdLegacySsid != null;
            if (linkBusy || _wfdAcceptCts != null)
            {
                detachPublisher = sender;
                detachListener = _wfdListener;
                ClearPublisherStateLocked();
                diag1 = $"[ INFO ] WIFI-DIRECT publisher stopped ({args.Error}) while a Wi-Fi Direct connection is in progress, not restarting";
                handledInLock = true;
            }
            else if (args.Error == WiFiDirectError.Success)
            {
                detachPublisher = sender;
                detachListener = _wfdListener;
                RestartPublisherAfterNormalAbortLocked(wasAutonomous, out diag1, out diag2);
                handledInLock = true;
            }
        }

        if (detachPublisher != null)
        {
            DetachPublisher(detachPublisher);
        }

        if (detachListener != null)
        {
            DetachListener(detachListener);
        }

        if (diag1 != null)
        {
            _reportDiagnostic(diag1);
        }

        if (diag2 != null)
        {
            _reportDiagnostic(diag2);
        }

        if (handledInLock)
        {
            return;
        }

        StopListening();
        if (wasAutonomous)
        {
            _reportDiagnostic($"[ INFO ] WIFI-DIRECT autonomous group owner aborted ({args.Error}), restarting in listen mode");
            string? listenError = null;
            bool failed = false;
            lock (_wfdGate)
            {
                _wfdAutonomousUnavailable = true;
                if (Volatile.Read(ref _disposed) != 0 || _wfdPublisher != null || _wfdJoinActive || _wfdAcceptCts != null)
                {
                    return;
                }

                if (!TryStartPublisherLocked(autonomous: false, null, null, out string err))
                {
                    listenError = err;
                    failed = true;
                }
            }

            if (failed)
            {
                _reportDiagnostic(WfdUnsupportedMessage + " (publisher: " + listenError + ")");
            }

            return;
        }

        _reportDiagnostic(WfdUnsupportedMessage + " (publisher aborted: " + args.Error.ToString() + ")");
    }

    private void ClearPublisherStateLocked()
    {
        _wfdPublisher = null;
        _wfdListener = null;
        _wfdPublisherStatus = null;
        _wfdLegacySsid = null;
        _wfdLegacyPassphrase = null;
        MarkReleased();
    }

    private void RestartPublisherAfterNormalAbortLocked(bool autonomous, out string? diag1, out string? diag2)
    {
        diag1 = null;
        diag2 = null;
        _wfdPublisher = null;
        _wfdListener = null;
        MarkReleased();
        string? ssid = _wfdLegacySsid;
        string? passphrase = _wfdLegacyPassphrase;
        if (_wfdJoinActive || _wfdAcceptCts != null)
        {
            _wfdPublisherStatus = null;
            _wfdLegacySsid = null;
            _wfdLegacyPassphrase = null;
            diag1 = "[ INFO ] WIFI-DIRECT publisher stopped (no error) while a Wi-Fi Direct connection is in progress, not restarting";
            return;
        }

        if (_wfdPublisherNormalAbortRestarted)
        {
            _wfdPublisherStatus = null;
            _wfdLegacySsid = null;
            _wfdLegacyPassphrase = null;
            diag1 = "[ INFO ] WIFI-DIRECT publisher stopped again (no error), not restarting until the next request";
            return;
        }

        _wfdPublisherNormalAbortRestarted = true;
        diag1 = $"[ INFO ] WIFI-DIRECT publisher stopped without an error, restarting the same {(autonomous ? "autonomous group owner" : "listen mode")} once";
        if (TryStartPublisherLocked(autonomous, ssid, passphrase, out string error))
        {
            return;
        }

        _wfdLegacySsid = null;
        _wfdLegacyPassphrase = null;
        diag2 = WfdUnsupportedMessage + " (publisher restart: " + error + ")";
    }

    /// <summary>Listener の接続要求イベント購読を解除する。</summary>
    internal void DetachListener(WiFiDirectConnectionListener? listener)
    {
        if (listener == null)
        {
            return;
        }

        try
        {
            listener.ConnectionRequested -= OnConnectionRequested;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
        {
            _reportDiagnostic($"[ INFO ] WIFI-DIRECT listener detach skipped ({ex.GetType().Name}: {ex.Message})");
        }
    }

    /// <summary>Publisher の状態通知イベント購読を解除する。</summary>
    internal void DetachPublisher(WiFiDirectAdvertisementPublisher publisher)
    {
        try
        {
            publisher.StatusChanged -= OnPublisherStatusChanged;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
        {
            _reportDiagnostic($"[ INFO ] WIFI-DIRECT publisher detach skipped ({ex.GetType().Name}: {ex.Message})");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancellationTokenSource? acceptCts;
        lock (_wfdGate)
        {
            acceptCts = _wfdAcceptCts;
            _wfdAcceptCts = null;
        }

        if (acceptCts != null)
        {
            try
            {
                acceptCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 既に破棄済み。
            }
        }

        StopListening();
        _wfdRequestGate.Dispose();
    }
}
