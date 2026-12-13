using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Devices.WiFiDirect;
using Windows.Foundation;

namespace _1210M14R10;

/// <summary>
/// Wi-Fi Direct の対応確認、ローカル FW 検査、無線フォーカス管理（BLE 競合回避）、
/// および WinRT Publisher / Listener のライフサイクル管理を担うサービス。
/// </summary>
internal sealed class WiFiDirectService : IDisposable
{
    internal const string WfdUnsupportedMessage = "[ WARN ] Wi-Fi Direct not supported, falling back to Bluetooth RFCOMM";
    private static readonly TimeSpan FirewallWarningInterval = TimeSpan.FromSeconds(60);

    // FromIdAsync の一時的な失敗を表す HRESULT。
    private const int HResultGenFailure = unchecked((int)0x8007001F);
    private const int HResultTimeout = unchecked((int)0x800705B4);
    private const int HResultWfdGroupFormation = unchecked((int)0x80070288);
    private const int HResultFail = unchecked((int)0x80004005);

    private readonly Action<string> _reportDiagnostic;
    private readonly Action<string, bool> _onFirewallBlocking;
    private readonly Func<bool> _isWiFiDirectEnabled;
    private readonly Action _pauseBleForWfd;
    private readonly Action _resumeBleAfterWfd;
    private readonly TypedEventHandler<WiFiDirectConnectionListener, WiFiDirectConnectionRequestedEventArgs> _onConnectionRequested;
    private readonly TypedEventHandler<WiFiDirectAdvertisementPublisher, WiFiDirectAdvertisementPublisherStatusChangedEventArgs> _onPublisherStatusChanged;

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
        Action<string> reportDiagnostic,
        Action<string, bool> onFirewallBlocking,
        Func<bool> isWiFiDirectEnabled,
        Action pauseBleForWfd,
        Action resumeBleAfterWfd,
        TypedEventHandler<WiFiDirectConnectionListener, WiFiDirectConnectionRequestedEventArgs> onConnectionRequested,
        TypedEventHandler<WiFiDirectAdvertisementPublisher, WiFiDirectAdvertisementPublisherStatusChangedEventArgs> onPublisherStatusChanged)
    {
        _reportDiagnostic = reportDiagnostic;
        _onFirewallBlocking = onFirewallBlocking;
        _isWiFiDirectEnabled = isWiFiDirectEnabled;
        _pauseBleForWfd = pauseBleForWfd;
        _resumeBleAfterWfd = resumeBleAfterWfd;
        _onConnectionRequested = onConnectionRequested;
        _onPublisherStatusChanged = onPublisherStatusChanged;
    }

    /// <summary>この PC で Wi-Fi Direct 経路を使えるか。</summary>
    public bool IsWiFiDirectAvailable => Volatile.Read(ref _wfdSupport) > 0;

    /// <summary>Wi-Fi Direct の探索 / 接続中か。</summary>
    public bool IsRadioFocused => Volatile.Read(ref _wfdRadioFocus) > 0;

    /// <summary>Wi-Fi Direct の状態保護ロック。</summary>
    internal object Gate => _wfdGate;

    /// <summary>承認側の WFD 要求を直列化するセマフォ。</summary>
    internal SemaphoreSlim RequestGate => _wfdRequestGate;

    internal WiFiDirectAdvertisementPublisher? Publisher
    {
        get => _wfdPublisher;
        set => _wfdPublisher = value;
    }

    internal WiFiDirectConnectionListener? Listener
    {
        get => _wfdListener;
        set => _wfdListener = value;
    }

    internal string? LegacySsid
    {
        get => _wfdLegacySsid;
        set => _wfdLegacySsid = value;
    }

    internal string? LegacyPassphrase
    {
        get => _wfdLegacyPassphrase;
        set => _wfdLegacyPassphrase = value;
    }

    internal bool AutonomousUnavailable
    {
        get => _wfdAutonomousUnavailable;
        set => _wfdAutonomousUnavailable = value;
    }

    internal bool PublisherNormalAbortRestarted
    {
        get => _wfdPublisherNormalAbortRestarted;
        set => _wfdPublisherNormalAbortRestarted = value;
    }

    internal TaskCompletionSource<WiFiDirectAdvertisementPublisherStatus>? PublisherStatus
    {
        get => _wfdPublisherStatus;
        set => _wfdPublisherStatus = value;
    }

    internal bool JoinActive
    {
        get => _wfdJoinActive;
        set => _wfdJoinActive = value;
    }

    internal CancellationTokenSource? AcceptCts
    {
        get => _wfdAcceptCts;
        set => _wfdAcceptCts = value;
    }

    internal TaskCompletionSource? AcceptDone
    {
        get => _wfdAcceptDone;
        set => _wfdAcceptDone = value;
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

    /// <summary>Listener の接続要求イベント購読を解除する。</summary>
    internal void DetachListener(WiFiDirectConnectionListener? listener)
    {
        if (listener == null)
        {
            return;
        }

        try
        {
            listener.ConnectionRequested -= _onConnectionRequested;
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
            publisher.StatusChanged -= _onPublisherStatusChanged;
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
