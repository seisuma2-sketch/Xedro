using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Radios;
using Windows.Networking;
using Windows.Networking.Sockets;

namespace _1210M14R10;

/// <summary>
/// Bluetooth 経路 (ユーザー指示により Wi-Fi Direct 直結を置き換え)。
/// - 起動時に Bluetooth ラジオを ON にし、BluetoothAdapter の Public アドレスを取得して BLE ペイロードで交換する
/// - Windows にペアリング済みの PC (Class of Device の Major Class = Computer) をピア一覧へ追加する
/// - RFCOMM サーバー (サービス UUID 4F46B374-DAAE-4089-AD19-0BCD9F1C426E) を常時待ち受ける
///   (以前は DynamicCapsule と同じ UUID を使っており、同じ PC で両方が動くと相手からの接続が DynamicCapsule へ届いていた。
///    1210M14R10 専用の UUID に変更し、JSON ヘッダーの App が 1210M14R10 でない接続は受け付けない)
/// - 操作ごとに RFCOMM ソケットを張り、1 行目の JSON ヘッダー + ペイロード + 応答 1 行で
///   接続要求 (CONNECT_REQ -> APPROVED / REJECTED)、ファイル / 写真 (FILE / IMAGE)、クリップボード (TEXT / IMAGE) を送受信する
/// </summary>
public sealed partial class P2PNetworkEngine
{
    /// <summary>1210M14R10 専用の RFCOMM サービス UUID (他アプリと共有しない)。</summary>
    private static readonly Guid RfcommServiceUuid = new("4F46B374-DAAE-4089-AD19-0BCD9F1C426E");

    private const int RfcommStartAttempts = 3;
    private const int BluetoothDeviceLookupAttempts = 3;
    private const int MaxRfcommHeaderBytes = 4096;
    /// <summary>UTF-16 の 1 文字は UTF-8 で最大 3 バイト。</summary>
    private const int MaxClipboardTextBytes = MaxClipboardTextChars * 3;
    private const int ErrorNoMoreItems = 259;
    private const uint MajorDeviceClassComputer = 0x01;

    // RFCOMM の JSON ヘッダー Type。DISCONNECT は接続状態を持たない RFCOMM 経路で切断を相手へ伝えるための補助種別。
    // LAN_REQ / WFD_REQ は接続完了後にデータ経路を LAN TCP / Wi-Fi Direct へ切り替えるための Out-of-Band の合図。
    private const string RfcommTypeConnectReq = P2PWireProtocol.RfcommTypeConnectReq;
    private const string RfcommTypeLanRequest = "LAN_REQ";
    /// <summary>LAN_REQ への応答 ("LAN_READY:&lt;承認側の物理 LAN の IPv4&gt;")。</summary>
    private const string LanReadyPrefix = "LAN_READY:";
    private const string RfcommTypeFile = "FILE";
    private const string RfcommTypeImage = "IMAGE";
    private const string RfcommTypeText = "TEXT";
    private const string RfcommTypeHandoffUrl = "HANDOFF_URL";
    private const string RfcommTypeHandoffText = "HANDOFF_TEXT";
    private const string RfcommTypeDisconnect = "DISCONNECT";

    // RFCOMM の応答行。BUSY / FAIL は別の相手と処理中 / 保存失敗を区別するための補助応答。
    private const string RfcommReplyOk = "OK";
    private const string RfcommReplyApproved = "APPROVED";
    /// <summary>
    /// V-07: 承認側が RFCOMM の鍵交換に対応した応答 ("APPROVED:SECURE:&lt;承認側の鍵交換の行&gt;")。以後の RFCOMM の要求のヘッダーの機密、
    /// WFD_READY の応答、TEXT / IMAGE の本体を、導出した鍵で封じる。
    /// </summary>
    private const string RfcommReplyApprovedSecurePrefix = "APPROVED:SECURE:";
    /// <summary>初回接続の承認待ちに入る前に承認側が送る鍵交換の行 ("SAS_HELLO:&lt;鍵交換の行&gt;")。両端の画面に同じ 6 桁 SAS コードを出すために使う。</summary>
    private const string RfcommReplySasHelloPrefix = "SAS_HELLO:";
    private const string RfcommReplyRejected = "REJECTED";
    private const string RfcommReplyBusy = "BUSY";
    private const string RfcommReplyFail = "FAIL";
    /// <summary>FILE / IMAGE (ファイル): 受信側が受信を決めた (承認済み / 自動受信) ので本体を送ってよい。</summary>
    private const string RfcommReplyReady = P2PWireProtocol.RfcommReplyReady;
    /// <summary>再試行 (同じ TransferId) の応答: "READY:&lt;受信済みバイト数&gt;" (その位置から本体を送る)。</summary>
    private const string RfcommReadyOffsetPrefix = P2PWireProtocol.RfcommReadyOffsetPrefix;
    /// <summary>RFCOMM のファイル送信の試行回数 (初回 + 再試行)。</summary>
    private const int RfcommSendAttempts = 3;
    /// <summary>受信側が保持する途中までの受信ファイル (再開用) の上限件数。</summary>
    private const int MaxRfcommPartials = 8;

    private static readonly TimeSpan RfcommRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RfcommServerRetryDelay = TimeSpan.FromSeconds(2);
    /// <summary>RFCOMM の ConnectAsync の上限 (未ペアリング時の OS 側の確認を含む)。</summary>
    private static readonly TimeSpan RfcommConnectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RfcommNotifyTimeout = TimeSpan.FromSeconds(30);
    /// <summary>受信側の承認待ちで送信がフロー制御により止まる時間を含めた、チャンク書き込みの停止検知時間。</summary>
    /// <remarks>
    /// static readonly のフィールド初期化子で別ファイル (P2PNetworkEngine.cs) の ApprovalTimeout / ReplyMargin を参照すると、
    /// partial クラスのファイル間の初期化順序は保証されないため、未初期化の TimeSpan.Zero を読んで 0 秒になっていた
    /// (1 チャンク目の 64KB だけ届いて 2 チャンク目の書き込みが即時キャンセルされ、受信側で RFCOMM BODY TRUNCATED)。
    /// 参照のたびに計算するプロパティにして順序に依存しないようにする。
    /// </remarks>
    private static TimeSpan RfcommWriteStallTimeout => ApprovalTimeout + ReplyMargin;
    private static readonly TimeSpan RfcommRejectReadWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RfcommResendDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RfcommAddressInUseRetryDelay = TimeSpan.FromSeconds(1);
    /// <summary>WSAEADDRINUSE (0x80072740): 同じ相手への RFCOMM 接続が重なった。</summary>
    private const int HResultAddressInUse = unchecked((int)0x80072740);
    /// <summary>途中までの受信ファイル / 受信完了の記録を再開用に保持する時間。</summary>
    private static readonly TimeSpan RfcommPartialLifetime = TimeSpan.FromMinutes(10);

    private static readonly string[] s_imageExtensions = { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".heic", ".heif", ".tif", ".tiff" };

    /// <summary>ウォームアップ失敗後の再試行間隔 (失敗ごとに倍、上限 WarmupBackoffMax)。</summary>
    private static readonly TimeSpan WarmupBackoffBase = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan WarmupBackoffMax = TimeSpan.FromMinutes(30);
    private static readonly BluetoothCacheMode[] s_cachedFirstModes = { BluetoothCacheMode.Cached, BluetoothCacheMode.Uncached };
    private static readonly BluetoothCacheMode[] s_uncachedFirstModes = { BluetoothCacheMode.Uncached, BluetoothCacheMode.Cached };
    private static readonly BluetoothCacheMode[] s_cachedOnlyModes = { BluetoothCacheMode.Cached };

    private readonly object _btGate = new();
    // 事前解決済みの RFCOMM エンドポイント / 解決中のタスク / 失敗後の再試行時刻 (Public アドレス別、_btGate で保護)。
    private readonly Dictionary<ulong, RfcommEndpoint> _rfcommEndpoints = new();
    private readonly Dictionary<ulong, Task> _rfcommWarmups = new();
    private readonly Dictionary<ulong, WarmupBackoff> _rfcommWarmupBackoff = new();
    /// <summary>送信側の RFCOMM 接続を 1 本ずつにするゲート (ConnectRfcommAsync で取得し、RfcommConnection の Dispose で解放)。</summary>
    private readonly SemaphoreSlim _rfcommOutgoingGate = new(1, 1);
    // 受信側: TransferId 別の途中までの受信ファイル / 受信完了の記録 (送信側の再試行で続きから受ける。_btGate で保護)。
    private readonly Dictionary<string, RfcommPartial> _rfcommPartials = new(StringComparer.Ordinal);
    /// <summary>Classic Bluetooth 対応のアダプタを確認済み (RFCOMM クライアントを使える)。</summary>
    private volatile bool _rfcommClientReady;
    private RfcommServiceProvider? _rfcommProvider;
    private StreamSocketListener? _rfcommListener;
    private CancellationTokenSource? _bluetoothCts;
    private string _bluetoothStatus = "[ WAIT ]";
    // ulong の Public アドレスを Interlocked で読み書きするため long で保持する。
    private long _localBluetoothAddress;

    /// <summary>Bluetooth (ラジオ / アダプタ / RFCOMM サーバー) の状態表示が変わった。</summary>
    public event Action<string>? BluetoothStatusChanged;

    public string BluetoothStatus
    {
        get
        {
            lock (_btGate)
            {
                return _bluetoothStatus;
            }
        }
    }

    /// <summary>自機の Public Bluetooth アドレス (取得前は 0)。</summary>
    public ulong LocalBluetoothAddress => unchecked((ulong)Interlocked.Read(ref _localBluetoothAddress));

    /// <summary>"BLE:" + 12 桁 16 進の表示形式。</summary>
    public static string FormatBluetoothAddress(ulong address)
    {
        return "BLE:" + address.ToString("X12", CultureInfo.InvariantCulture);
    }

    // ==================================================================
    // 初期化 / 停止
    // ==================================================================

    private void StartBluetooth()
    {
        var cts = new CancellationTokenSource();
        lock (_btGate)
        {
            _bluetoothCts = cts;
        }

        Observe(InitializeBluetoothAsync(cts.Token));
    }

    private void StopBluetooth()
    {
        CancellationTokenSource? cts;
        RfcommServiceProvider? provider;
        StreamSocketListener? listener;
        RfcommEndpoint[] endpoints;
        lock (_btGate)
        {
            cts = _bluetoothCts;
            _bluetoothCts = null;
            provider = _rfcommProvider;
            _rfcommProvider = null;
            listener = _rfcommListener;
            _rfcommListener = null;
            _rfcommClientReady = false;
            endpoints = new RfcommEndpoint[_rfcommEndpoints.Count];
            _rfcommEndpoints.Values.CopyTo(endpoints, 0);
            _rfcommEndpoints.Clear();
            _rfcommWarmupBackoff.Clear();
        }

        cts?.Cancel();
        ReleaseRfcommServer(provider, listener);
        for (int i = 0; i < endpoints.Length; i++)
        {
            endpoints[i].Dispose();
        }

        DeleteAllRfcommPartials();
        cts?.Dispose();
    }

    // ==================================================================
    // 受信側: 途中で切れた RFCOMM 受信の再開 (TransferId)
    // ==================================================================

    /// <summary>
    /// TransferId に対応する途中までの受信 (または受信完了の記録) を取り出す。送信元・名前・サイズが一致しない場合は破棄して null。
    /// 期限切れの記録はここで一緒に破棄する (周期処理はしない)。
    /// </summary>
    private RfcommPartial? TakeRfcommPartial(string transferId, string sender, string name, long size)
    {
        List<string>? stale = null;
        RfcommPartial? match = null;
        lock (_btGate)
        {
            stale = CollectExpiredRfcommPartialsLocked(DateTime.UtcNow);
            if (_rfcommPartials.Remove(transferId, out RfcommPartial? entry))
            {
                if (P2PWireProtocol.NamesMatch(entry.Sender, sender) && string.Equals(entry.Name, name, StringComparison.Ordinal) && entry.Size == size)
                {
                    match = entry;
                }
                else if (entry.TempPath != null)
                {
                    (stale ??= new List<string>(1)).Add(entry.TempPath);
                }
            }
        }

        P2PFileReceiver.DeleteFiles(stale);
        return match;
    }

    /// <summary>途中までの受信 (TempPath あり) / 受信完了の記録 (TempPath なし) を保持する。Bluetooth 停止後はファイルを消して保持しない。</summary>
    private void StoreRfcommPartial(string transferId, RfcommPartial partial)
    {
        List<string>? stale;
        bool rejected = false;
        lock (_btGate)
        {
            stale = CollectExpiredRfcommPartialsLocked(DateTime.UtcNow);
            if (_bluetoothCts == null || _disposed)
            {
                rejected = true;
            }
            else
            {
                if (_rfcommPartials.Count >= MaxRfcommPartials && !_rfcommPartials.ContainsKey(transferId))
                {
                    // 上限: 期限が最も近い記録を捨てる。
                    string? oldestKey = null;
                    DateTime oldest = DateTime.MaxValue;
                    foreach (KeyValuePair<string, RfcommPartial> pair in _rfcommPartials)
                    {
                        if (pair.Value.ExpiresUtc < oldest)
                        {
                            oldest = pair.Value.ExpiresUtc;
                            oldestKey = pair.Key;
                        }
                    }

                    if (oldestKey != null && _rfcommPartials.Remove(oldestKey, out RfcommPartial? dropped) && dropped.TempPath != null)
                    {
                        (stale ??= new List<string>(1)).Add(dropped.TempPath);
                    }
                }

                if (_rfcommPartials.Remove(transferId, out RfcommPartial? replaced) &&
                    replaced.TempPath != null &&
                    !string.Equals(replaced.TempPath, partial.TempPath, StringComparison.OrdinalIgnoreCase))
                {
                    (stale ??= new List<string>(1)).Add(replaced.TempPath);
                }

                _rfcommPartials[transferId] = partial;
            }
        }

        if (rejected && partial.TempPath != null)
        {
            (stale ??= new List<string>(1)).Add(partial.TempPath);
        }

        P2PFileReceiver.DeleteFiles(stale);
    }

    /// <summary>期限切れの記録を外し、削除すべき途中ファイルのパスを返す。_btGate を保持した状態で呼ぶこと。</summary>
    private List<string>? CollectExpiredRfcommPartialsLocked(DateTime now)
    {
        List<string>? expiredKeys = null;
        foreach (KeyValuePair<string, RfcommPartial> pair in _rfcommPartials)
        {
            if (pair.Value.ExpiresUtc <= now)
            {
                (expiredKeys ??= new List<string>(1)).Add(pair.Key);
            }
        }

        if (expiredKeys == null)
        {
            return null;
        }

        List<string>? files = null;
        for (int i = 0; i < expiredKeys.Count; i++)
        {
            if (_rfcommPartials.Remove(expiredKeys[i], out RfcommPartial? entry) && entry.TempPath != null)
            {
                (files ??= new List<string>(1)).Add(entry.TempPath);
            }
        }

        return files;
    }

    private void DeleteAllRfcommPartials()
    {
        List<string>? files = null;
        lock (_btGate)
        {
            foreach (RfcommPartial entry in _rfcommPartials.Values)
            {
                if (entry.TempPath != null)
                {
                    (files ??= new List<string>(_rfcommPartials.Count)).Add(entry.TempPath);
                }
            }

            _rfcommPartials.Clear();
        }

        P2PFileReceiver.DeleteFiles(files);
    }

    /// <summary>再開用の記録。TempPath が null なら受信・保存まで完了済み (送信側が OK を受け取れずに再試行した場合に OK だけ返す)。</summary>
    private sealed record RfcommPartial(string Sender, string Name, long Size, string? TempPath, DateTime ExpiresUtc);

    /// <summary>
    /// 1. Bluetooth ラジオが OFF なら ON にする (Windows.Devices.Radios)
    /// 2. BluetoothAdapter.GetDefaultAsync で Public アドレスを取得し、BLE ペイロードへ載せて発信し直す
    /// 3. ペアリング済み PC をピア一覧へ追加する
    /// 4. RFCOMM サーバーを開始する (最大 3 回)
    /// </summary>
    private async Task InitializeBluetoothAsync(CancellationToken token)
    {
        try
        {
            bool radioSwitched = await EnsureBluetoothRadioOnAsync(token).ConfigureAwait(false);
            if (radioSwitched && _started && !_disposed)
            {
                // ラジオ OFF の間に開始した Watcher / Publisher は停止しているため作り直す。
                StopBle();
                StartBle();
            }

            BluetoothAdapter? adapter;
            try
            {
                adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                SetBluetoothStatus("[ FAIL ] ADAPTER " + ex.Message);
                ReportDiagnostic($"[ FAIL ] BLUETOOTH adapter: {ex.Message}");
                return;
            }

            if (adapter == null)
            {
                SetBluetoothStatus("[ FAIL ] NO ADAPTER");
                ReportDiagnostic("[ FAIL ] BLUETOOTH adapter not found (RFCOMM unavailable)");
                return;
            }

            ulong address = adapter.BluetoothAddress;
            Interlocked.Exchange(ref _localBluetoothAddress, unchecked((long)address));
            ReportDiagnostic($"[ OK ] BLUETOOTH adapter {FormatBluetoothAddress(address)} (classic={adapter.IsClassicSupported}, le={adapter.IsLowEnergySupported})");
            if (_started && !_disposed)
            {
                // BLE ペイロードへ Public アドレスを載せて発信し直す。
                RestartPublisher();
            }

            if (!adapter.IsClassicSupported)
            {
                SetBluetoothStatus("[ FAIL ] NO CLASSIC (RFCOMM)  " + FormatBluetoothAddress(address));
                ReportDiagnostic("[ FAIL ] BLUETOOTH adapter does not support classic Bluetooth (RFCOMM unavailable)");
                return;
            }

            _rfcommClientReady = true;
            // アプリが入っていない・未起動のペアリング済み PC を一覧へ出さないため、
            // Windows のペアリング済み PC 無条件追加 (AddPairedComputers) は行わず、
            // 本アプリ固有の BLE 広告 (Manufacturer ID 4624) を発信している相手だけを発見対象にする。
            ReportDiagnostic("[ INFO ] BLUETOOTH discovery: app-only (BLE advertisement required; paired-only PCs hidden)");
            await StartRfcommServerAsync(address, token).ConfigureAwait(false);
            WarmUpKnownPeers();
        }
        catch (OperationCanceledException)
        {
            // 停止要求。
        }
    }

    /// <summary>Bluetooth ラジオが OFF なら ON にする。切り替えた場合 true。</summary>
    private async Task<bool> EnsureBluetoothRadioOnAsync(CancellationToken token)
    {
        try
        {
            RadioAccessStatus access = await Radio.RequestAccessAsync().AsTask(token).ConfigureAwait(false);
            if (access != RadioAccessStatus.Allowed)
            {
                ReportDiagnostic($"[ WARN ] BLUETOOTH radio access {access}");
                return false;
            }

            IReadOnlyList<Radio> radios = await Radio.GetRadiosAsync().AsTask(token).ConfigureAwait(false);
            bool switched = false;
            for (int i = 0; i < radios.Count; i++)
            {
                Radio radio = radios[i];
                if (radio.Kind != RadioKind.Bluetooth || radio.State == RadioState.On)
                {
                    continue;
                }

                RadioAccessStatus result = await radio.SetStateAsync(RadioState.On).AsTask(token).ConfigureAwait(false);
                if (result == RadioAccessStatus.Allowed)
                {
                    switched = true;
                    ReportDiagnostic($"[ OK ] BLUETOOTH radio {radio.Name} switched on");
                }
                else
                {
                    ReportDiagnostic($"[ WARN ] BLUETOOTH radio {radio.Name} could not be switched on ({result})");
                }
            }

            return switched;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportDiagnostic($"[ WARN ] BLUETOOTH radio: {ex.Message}");
            return false;
        }
    }

    /// <summary>RFCOMM サーバーを開始して常時待ち受ける (失敗時は最大 3 回まで再試行)。</summary>
    private async Task StartRfcommServerAsync(ulong localAddress, CancellationToken token)
    {
        string lastError = "";
        for (int attempt = 1; attempt <= RfcommStartAttempts; attempt++)
        {
            RfcommServiceProvider? provider = null;
            StreamSocketListener? listener = null;
            try
            {
                provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(RfcommServiceUuid)).AsTask(token).ConfigureAwait(false);
                listener = new StreamSocketListener();
                listener.ConnectionReceived += OnRfcommConnectionReceived;
                await listener.BindServiceNameAsync(
                        provider.ServiceId.AsString(),
                        SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)
                    .AsTask(token)
                    .ConfigureAwait(false);
                provider.StartAdvertising(listener, true);

                lock (_btGate)
                {
                    if (_bluetoothCts == null || _disposed)
                    {
                        // 起動中に停止された。
                        ReleaseRfcommServer(provider, listener);
                        return;
                    }

                    _rfcommProvider = provider;
                    _rfcommListener = listener;
                }

                SetBluetoothStatus("[ OK ] RFCOMM  " + FormatBluetoothAddress(localAddress));
                ReportDiagnostic($"[ OK ] RFCOMM server listening (service {RfcommServiceUuid.ToString("D", CultureInfo.InvariantCulture).ToUpperInvariant()})");
                return;
            }
            catch (OperationCanceledException)
            {
                ReleaseRfcommServer(provider, listener);
                throw;
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                ReleaseRfcommServer(provider, listener);
                lastError = ex.Message;
                ReportDiagnostic($"[ WARN ] RFCOMM server start {attempt}/{RfcommStartAttempts}: {ex.Message}");
            }

            if (attempt < RfcommStartAttempts)
            {
                await Task.Delay(RfcommServerRetryDelay, token).ConfigureAwait(false);
            }
        }

        SetBluetoothStatus("[ FAIL ] RFCOMM SERVER  " + FormatBluetoothAddress(localAddress));
        ReportDiagnostic($"[ FAIL ] RFCOMM server could not be started: {lastError}");
    }

    private void ReleaseRfcommServer(RfcommServiceProvider? provider, StreamSocketListener? listener)
    {
        if (provider != null)
        {
            try
            {
                provider.StopAdvertising();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                // 広告を開始する前に失敗した / 既に停止している。
            }
        }

        if (listener != null)
        {
            listener.ConnectionReceived -= OnRfcommConnectionReceived;
            listener.Dispose();
        }
    }

    private void SetBluetoothStatus(string status)
    {
        lock (_btGate)
        {
            _bluetoothStatus = status;
        }

        BluetoothStatusChanged?.Invoke(status);
    }

    // ==================================================================
    // ペアリング済み PC (bthprops.cpl)
    // ==================================================================

    /// <summary>
    /// Windows にペアリング済み (記憶済み) の Bluetooth デバイスのうち Major Device Class = Computer のものをピア一覧へ追加する。
    /// fIssueInquiry = FALSE のため電波での探索 (Inquiry) は行わない。
    /// </summary>
    private void AddPairedComputers()
    {
        List<(string Name, ulong Address)> computers;
        try
        {
            computers = EnumeratePairedComputers();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            ReportDiagnostic($"[ WARN ] BLUETOOTH paired device enumeration unavailable: {ex.Message}");
            return;
        }

        DateTime now = DateTime.UtcNow;
        for (int i = 0; i < computers.Count; i++)
        {
            string name = P2PWireProtocol.SanitizePeerName(computers[i].Name.AsSpan());
            ulong address = computers[i].Address;
            if (name.Length == 0 || address == 0 || IsSelfName(name))
            {
                continue;
            }

            PeerInfo updated;
            lock (_peerGate)
            {
                PeerInfo? existing = FindPeerForBleName(name) ?? FindPeerByBluetoothAddress(address);
                if (existing != null)
                {
                    updated = existing with
                    {
                        BluetoothAddress = existing.BluetoothAddress != 0 ? existing.BluetoothAddress : address,
                        Sources = existing.Sources | PeerSource.Paired,
                    };
                    _peers[existing.MachineName] = updated;
                }
                else
                {
                    updated = new PeerInfo(name, null, address, 0, 0, PeerSource.Paired, now, DateTime.MinValue);
                    _peers[name] = updated;
                }
            }

            ReportDiagnostic($"[ INFO ] BLUETOOTH paired PC {name} {FormatBluetoothAddress(address)}");
            PeerUpdated?.Invoke(updated);
            OnPeerSeen(updated);
        }
    }

    private List<(string Name, ulong Address)> EnumeratePairedComputers()
    {
        var result = new List<(string Name, ulong Address)>();
        var search = new NativeMethods.BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            dwSize = (uint)Marshal.SizeOf<NativeMethods.BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
            fReturnAuthenticated = 1,
            fReturnRemembered = 1,
            fReturnUnknown = 0,
            fReturnConnected = 1,
            fIssueInquiry = 0,
            cTimeoutMultiplier = 0,
            hRadio = IntPtr.Zero,
        };
        var info = new NativeMethods.BLUETOOTH_DEVICE_INFO
        {
            dwSize = (uint)Marshal.SizeOf<NativeMethods.BLUETOOTH_DEVICE_INFO>(),
            szName = "",
        };

        IntPtr find = NativeMethods.BluetoothFindFirstDevice(ref search, ref info);
        if (find == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            if (error != ErrorNoMoreItems)
            {
                ReportDiagnostic($"[ WARN ] BLUETOOTH paired device enumeration failed (error {error})");
            }

            return result;
        }

        try
        {
            do
            {
                uint majorClass = (info.ulClassofDevice >> 8) & 0x1F;
                if (majorClass == MajorDeviceClassComputer && info.Address != 0)
                {
                    result.Add((info.szName ?? "", info.Address));
                }

                info.dwSize = (uint)Marshal.SizeOf<NativeMethods.BLUETOOTH_DEVICE_INFO>();
            }
            while (NativeMethods.BluetoothFindNextDevice(find, ref info));
        }
        finally
        {
            NativeMethods.BluetoothFindDeviceClose(find);
        }

        return result;
    }

    /// <summary>Public Bluetooth アドレスが一致する登録済みピアを返す。_peerGate を保持した状態で呼ぶこと。</summary>
    private PeerInfo? FindPeerByBluetoothAddress(ulong address)
    {
        foreach (PeerInfo peer in _peers.Values)
        {
            if (peer.BluetoothAddress == address)
            {
                return peer;
            }
        }

        return null;
    }

    /// <summary>PC 名 (BLE の切り詰め名を含む) から相手の Public Bluetooth アドレスを引く。不明なら 0。</summary>
    private ulong FindPeerBluetoothAddress(string peerName)
    {
        lock (_peerGate)
        {
            return FindPeerForBleName(peerName)?.BluetoothAddress ?? 0;
        }
    }

    // ==================================================================
    // Bluetooth 経路のセッション
    // ==================================================================

    /// <summary>
    /// 承認済みのセッションを Bluetooth 経路の Connected にする (要求中 / 承認待ち / 接続処理中から)。
    /// 既に別経路 (LAN TCP) で確立済み、またはセッションが終わっている場合は false。
    /// </summary>
    private bool EstablishBluetoothSession(Session session, ulong remoteAddress, string? rfcommToken, E2ee.RfcommCipher? rfcommCipher, string? peerAuthHash = null)
    {
        string peerName;
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session) ||
                session.Control != null ||
                State is P2PConnectionState.Connected or P2PConnectionState.Idle)
            {
                return false;
            }

            session.Link = P2PLinkKind.Bluetooth;
            session.InitialUpgradeSettled = !ShouldWaitForInitialUpgrade();
            session.PeerBluetoothAddress = remoteAddress;
            // RFCOMM セッション トークン (V-02。旧版の相手とは null = アドレスの照合だけ)。
            session.RfcommToken = rfcommToken;
            // RFCOMM の暗号 (V-07。旧版の相手とは null = 平文のヘッダーのまま)。
            session.RfcommCipher = rfcommCipher;
            session.MarkRfcommActivity();
            State = P2PConnectionState.Connected;
            peerName = session.PeerName;
        }

        string candidates = (_allowLanPath || _smartLanProbeEnabled) ? "LAN TCP / Wi-Fi Direct" : "Wi-Fi Direct";
        SetDataPath(session.Role == P2PRole.Client
            ? "BLUETOOTH RFCOMM (checking " + candidates + ")"
            : "BLUETOOTH RFCOMM (waiting for peer's " + candidates + " request)");
        OnStateChanged(P2PConnectionState.Connected, peerName);
        ReportDiagnostic($"[ OK ] LINK connected {peerName} {FormatBluetoothAddress(remoteAddress)} (BLUETOOTH RFCOMM, {(session.Role == P2PRole.Client ? "CLIENT" : "GROUP OWNER")})");
        RecordTrustedPeer(peerName, remoteAddress, peerAuthHash);
        if (session.Role == P2PRole.Client)
        {
            // データ経路を LAN TCP、届かなければ Wi-Fi Direct へ切り替える (合図は RFCOMM で送る)。どちらも使えなければ RFCOMM のまま。
            // 相手側の Bluetooth の後処理と重ねないよう少し置いてから始め、常時高速モードの失敗は 1 回だけ再試行する (P2PNetworkEngine.Warmup.cs)。
            Observe(AutoUpgradeAfterConnectAsync(session));
        }
        else
        {
            // 承認側: 常時高速モードで相手から昇格要求が来なければ、自分から昇格する。
            Observe(GroupOwnerSelfUpgradeAsync(session));
        }

        return true;
    }

    /// <summary>このセッションが Bluetooth 経路で接続完了しているか。</summary>
    private bool IsBluetoothConnected(Session session)
    {
        lock (_sessionGate)
        {
            return ReferenceEquals(_session, session) &&
                   State == P2PConnectionState.Connected &&
                   session.Link == P2PLinkKind.Bluetooth;
        }
    }

    private bool IsSessionConnected(Session session)
    {
        lock (_sessionGate)
        {
            return ReferenceEquals(_session, session) && State == P2PConnectionState.Connected;
        }
    }

    /// <summary>
    /// Bluetooth 経路で接続中の相手のセッション (PC 名が一致し、相手の Bluetooth アドレスが分かっていれば RFCOMM の接続元のアドレスも一致する。V-02)。
    /// それ以外は null。
    /// </summary>
    private Session? GetBluetoothSession(string peerName, ulong callerAddress)
    {
        lock (_sessionGate)
        {
            Session? session = _session;
            if (session == null ||
                State != P2PConnectionState.Connected ||
                session.Link != P2PLinkKind.Bluetooth ||
                !P2PWireProtocol.NamesMatch(session.PeerName, peerName))
            {
                return null;
            }

            if (session.PeerBluetoothAddress != 0 && (callerAddress == 0 || session.PeerBluetoothAddress != callerAddress))
            {
                return null;
            }

            return session;
        }
    }

    private ulong GetSessionBluetoothAddress(Session session)
    {
        lock (_sessionGate)
        {
            return session.PeerBluetoothAddress;
        }
    }

    /// <summary>
    /// Bluetooth 経路で接続中で、BLE が途絶えても切断しない相手の名前。それ以外は null。切断しないのは次のいずれか:
    /// - RFCOMM が通じている (転送中 / RfcommLinkGrace 以内に通信)
    /// - データ経路の切り替え中 (自分の昇格処理 / 承認側の WFD_REQ / LAN_REQ の受付中)
    /// - 切り替えが終わってから DataPathSwitchLinkGrace (WfdUpgradeWindow + RfcommLinkGrace) 以内
    /// Wi-Fi と Bluetooth が同じ無線チップの PC では、相手がまだ Wi-Fi Direct の探索 / 再試行を続けている間 BLE の発信が欠落するため、
    /// 自分側の集中が終わった直後に「BLE signal timeout」で閉じていた (2026-10-29 の VAIO_WATERFALL との実機ログ)。
    /// </summary>
    private string? GetRfcommAlivePeerName()
    {
        lock (_sessionGate)
        {
            Session? session = _session;
            if (session == null || State != P2PConnectionState.Connected || session.Link != P2PLinkKind.Bluetooth)
            {
                return null;
            }

            bool protectedLink = session.IsRfcommAlive(RfcommLinkGrace) ||
                                 session.IsUpgradeInProgress ||
                                 session.WfdUpgradePending ||
                                 session.LanUpgradePending ||
                                 session.IsWithinDataPathSwitchGrace(DataPathSwitchLinkGrace);
            return protectedLink ? session.PeerName : null;
        }
    }

    /// <summary>Bluetooth 経路で接続中のセッションがあれば、RFCOMM の生存猶予とデータ経路の切り替え後の猶予を起点し直す。</summary>
    private void MarkBluetoothSessionSwitchEnded()
    {
        lock (_sessionGate)
        {
            Session? session = _session;
            if (session != null && State == P2PConnectionState.Connected && session.Link == P2PLinkKind.Bluetooth)
            {
                session.MarkDataPathSwitchEnded();
            }
        }
    }

    /// <summary>Bluetooth 経路で接続中の相手と RFCOMM で通信できたことを記録する (BLE 途絶時の猶予の起点)。</summary>
    private void MarkRfcommActivity(string peerName, ulong address)
    {
        lock (_sessionGate)
        {
            Session? session = _session;
            if (session != null &&
                session.Link == P2PLinkKind.Bluetooth &&
                ((address != 0 && session.PeerBluetoothAddress == address) || (peerName.Length > 0 && P2PWireProtocol.NamesMatch(session.PeerName, peerName))))
            {
                session.MarkRfcommActivity();
            }
        }
    }

    /// <summary>Bluetooth 経路は常時接続を持たないため、相手の BLE が途絶えたら接続を閉じる (PruneExpiredPeers から呼ぶ)。</summary>
    private void CloseBluetoothSessionIfPeerLost(string peerName)
    {
        Session? session;
        lock (_sessionGate)
        {
            session = _session;
            if (session == null ||
                State != P2PConnectionState.Connected ||
                session.Link != P2PLinkKind.Bluetooth ||
                !P2PWireProtocol.NamesMatch(session.PeerName, peerName))
            {
                return;
            }
        }

        CloseSession(session, $"[ WARN ] LINK lost {peerName} (BLE signal timeout)");
    }

    // ==================================================================
    // RFCOMM クライアント & エンドポイントの事前ウォームアップ (Pre-Cache)
    // ==================================================================

    /// <summary>
    /// ピアの Public Bluetooth アドレスが判明した時点 (BLE / ペアリング済み一覧での発見) に、バックグラウンドで
    /// BluetoothDevice と RFCOMM サービス (ConnectionHostName / ConnectionServiceName) を解決してキャッシュする。
    /// [ 接続 ] / [ 承認 ] / 送信時は StreamSocket.ConnectAsync だけで済むため、SDP クエリの待ち時間が無くなる。
    /// - 解決順は Cached (電波を使わない) -> Uncached (SDP クエリ)。allowUncached が false (ペアリング済み一覧のみで発見) なら Cached だけ
    /// - 同じアドレスは同時に 1 件だけ解決し、解決済みなら何もしない (BLE 受信のたびに呼ばれても辞書の参照だけ)
    /// - 失敗したアドレスは 1 分から倍々 (上限 30 分) の間隔を空けて、次の発見イベントで再試行する (周期処理はしない)
    /// - Wi-Fi Direct の探索 / 接続中 (IsWfdRadioFocused) は始めない (アンテナを Wi-Fi Direct に譲る。失敗扱いにはせず、次の発見イベントで解決する)
    /// </summary>
    private void WarmUpRfcommEndpoint(ulong address, bool allowUncached)
    {
        if (address == 0 || _disposed || IsWfdRadioFocused)
        {
            return;
        }

        Task warmup;
        lock (_btGate)
        {
            CancellationTokenSource? cts = _bluetoothCts;
            if (cts == null ||
                !_rfcommClientReady ||
                _rfcommEndpoints.ContainsKey(address) ||
                _rfcommWarmups.ContainsKey(address) ||
                (_rfcommWarmupBackoff.TryGetValue(address, out WarmupBackoff backoff) && DateTime.UtcNow < backoff.NextAttemptUtc))
            {
                return;
            }

            CancellationToken token = cts.Token;
            warmup = Task.Run(() => WarmUpRfcommEndpointCoreAsync(address, allowUncached, token), CancellationToken.None);
            _rfcommWarmups[address] = warmup;
        }

        Observe(warmup);
    }

    private async Task WarmUpRfcommEndpointCoreAsync(ulong address, bool allowUncached, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        RfcommEndpoint? endpoint = null;
        try
        {
            BluetoothCacheMode[] modes = allowUncached ? s_cachedFirstModes : s_cachedOnlyModes;
            endpoint = await ResolveRfcommEndpointAsync(address, modes, lookupAttempts: 1, quiet: true, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 停止要求。
        }
        finally
        {
            bool stored = false;
            int failures = 0;
            lock (_btGate)
            {
                _rfcommWarmups.Remove(address);
                if (endpoint != null && _bluetoothCts != null && !_disposed)
                {
                    StoreRfcommEndpointLocked(address, endpoint);
                    _rfcommWarmupBackoff.Remove(address);
                    stored = true;
                }
                else if (!token.IsCancellationRequested)
                {
                    failures = _rfcommWarmupBackoff.TryGetValue(address, out WarmupBackoff previous) ? previous.Failures + 1 : 1;
                    TimeSpan wait = TimeSpan.FromTicks(Math.Min(WarmupBackoffMax.Ticks, WarmupBackoffBase.Ticks << Math.Min(failures - 1, 10)));
                    _rfcommWarmupBackoff[address] = new WarmupBackoff(DateTime.UtcNow + wait, failures);
                }
            }

            if (!stored)
            {
                endpoint?.Dispose();
            }

            if (stored)
            {
                ReportDiagnostic($"[ OK ] RFCOMM endpoint cached {FormatBluetoothAddress(address)} ({Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)} ms)");
            }
            else if (failures == 1)
            {
                // 初回の失敗だけ記録する (再試行のたびにログを増やさない)。
                ReportDiagnostic($"[ INFO ] RFCOMM endpoint {FormatBluetoothAddress(address)} not resolved yet (resolved on connect)");
            }
        }
    }

    /// <summary>キャッシュへ登録する (既存のエンドポイントは解放する)。_btGate を保持した状態で呼ぶこと。</summary>
    private void StoreRfcommEndpointLocked(ulong address, RfcommEndpoint endpoint)
    {
        if (_rfcommEndpoints.TryGetValue(address, out RfcommEndpoint? old) && !ReferenceEquals(old, endpoint))
        {
            old.Dispose();
        }

        _rfcommEndpoints[address] = endpoint;
    }

    /// <summary>キャッシュから外して解放する。expected を指定した場合は同じインスタンスの時だけ外す。</summary>
    private void InvalidateRfcommEndpoint(ulong address, RfcommEndpoint? expected)
    {
        RfcommEndpoint? removed = null;
        lock (_btGate)
        {
            if (_rfcommEndpoints.TryGetValue(address, out RfcommEndpoint? current) &&
                (expected == null || ReferenceEquals(current, expected)))
            {
                _rfcommEndpoints.Remove(address);
                removed = current;
            }
        }

        removed?.Dispose();
    }

    /// <summary>
    /// 相手の RFCOMM サービスへ接続する。
    /// 1. 事前ウォームアップ済みのエンドポイントがあれば StreamSocket.ConnectAsync だけを行う
    /// 2. ウォームアップ中なら完了を待ってから 1 へ (同じ SDP クエリを二重に走らせない)
    /// 3. キャッシュが無い / キャッシュでの接続に失敗した場合だけ解決し直す
    ///    (キャッシュ失敗後は Uncached を先に試す。キャッシュ無しは Cached -> Uncached -> 全サービス走査)
    /// 失敗時は null。
    /// </summary>
    /// <remarks>
    /// 送信側の RFCOMM 接続は同時に 1 本だけにする (接続の Dispose まで _rfcommOutgoingGate を保持する)。
    /// 同じ相手へ 2 本同時に ConnectAsync すると 0x80072740 (WSAEADDRINUSE) で後の接続が失敗し、
    /// ファイル送信と同時に送った WFD_LISTEN_REQ が届かなかったため (2026-10-23 の実機ログ)。
    /// </remarks>
    private async Task<RfcommConnection?> ConnectRfcommAsync(ulong address, CancellationToken token)
    {
        await _rfcommOutgoingGate.WaitAsync(token).ConfigureAwait(false);
        RfcommConnection? connection = null;
        try
        {
            connection = await ConnectRfcommCoreAsync(address, token).ConfigureAwait(false);
            connection?.ReleaseOnDispose(_rfcommOutgoingGate);
            return connection;
        }
        finally
        {
            if (connection == null)
            {
                _rfcommOutgoingGate.Release();
            }
        }
    }

    private async Task<RfcommConnection?> ConnectRfcommCoreAsync(ulong address, CancellationToken token)
    {
        Task? warmup;
        lock (_btGate)
        {
            _rfcommWarmups.TryGetValue(address, out warmup);
        }

        if (warmup != null)
        {
            try
            {
                await warmup.WaitAsync(RfcommConnectTimeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // ウォームアップが長引いている場合は待たずに解決し直す。
            }
        }

        RfcommEndpoint? cached;
        lock (_btGate)
        {
            _rfcommEndpoints.TryGetValue(address, out cached);
        }

        if (cached != null)
        {
            StreamSocket? socket = await TryConnectEndpointAsync(cached, address, quiet: true, token).ConfigureAwait(false);
            if (socket != null)
            {
                MarkRfcommActivity("", address);
                return new RfcommConnection(socket, null, null, address);
            }

            InvalidateRfcommEndpoint(address, cached);
            ReportDiagnostic($"[ INFO ] RFCOMM cached endpoint {FormatBluetoothAddress(address)} failed, refreshing (Uncached)");
        }

        BluetoothCacheMode[] modes = cached != null ? s_uncachedFirstModes : s_cachedFirstModes;
        RfcommEndpoint? fresh = await ResolveRfcommEndpointAsync(address, modes, BluetoothDeviceLookupAttempts, quiet: false, token).ConfigureAwait(false);
        if (fresh == null)
        {
            return null;
        }

        lock (_btGate)
        {
            if (_bluetoothCts == null || _disposed)
            {
                fresh.Dispose();
                return null;
            }

            StoreRfcommEndpointLocked(address, fresh);
            _rfcommWarmupBackoff.Remove(address);
        }

        StreamSocket? freshSocket = await TryConnectEndpointAsync(fresh, address, quiet: false, token).ConfigureAwait(false);
        if (freshSocket == null)
        {
            InvalidateRfcommEndpoint(address, fresh);
            return null;
        }

        MarkRfcommActivity("", address);
        return new RfcommConnection(freshSocket, null, null, address);
    }

    /// <summary>
    /// エンドポイントへ StreamSocket.ConnectAsync する (1 回の上限 RfcommConnectTimeout)。失敗時は null。
    /// 0x80072740 (WSAEADDRINUSE、相手からの RFCOMM 接続と重なった等の一時的な衝突) の場合だけ、少し待って 1 回だけ再接続する。
    /// </summary>
    private async Task<StreamSocket?> TryConnectEndpointAsync(RfcommEndpoint endpoint, ulong address, bool quiet, CancellationToken token)
    {
        RfcommConnectAttempt first = await TryConnectEndpointOnceAsync(endpoint, token).ConfigureAwait(false);
        if (first.Socket != null)
        {
            return first.Socket;
        }

        RfcommConnectAttempt result = first;
        if (first.AddressInUse)
        {
            ReportDiagnostic($"[ INFO ] RFCOMM connect {FormatBluetoothAddress(address)}: address in use, retrying once");
            await Task.Delay(RfcommAddressInUseRetryDelay, token).ConfigureAwait(false);
            result = await TryConnectEndpointOnceAsync(endpoint, token).ConfigureAwait(false);
            if (result.Socket != null)
            {
                return result.Socket;
            }
        }

        if (!quiet)
        {
            ReportDiagnostic($"[ FAIL ] RFCOMM connect {FormatBluetoothAddress(address)}{result.Error}");
        }

        return null;
    }

    /// <summary>
    /// V-07: OS でペアリング済みの相手には、まず認証付きの暗号化 (BluetoothEncryptionWithAuthentication) で接続し、
    /// 失敗した場合 (相手の環境がリンク キーを持たない等) と未ペアリングの相手は BluetoothEncryptionAllowNullAuthentication で接続する。
    /// </summary>
    private static async Task<RfcommConnectAttempt> TryConnectEndpointOnceAsync(RfcommEndpoint endpoint, CancellationToken token)
    {
        if (endpoint.IsPaired)
        {
            RfcommConnectAttempt authenticated = await TryConnectEndpointWithLevelAsync(endpoint, SocketProtectionLevel.BluetoothEncryptionWithAuthentication, token).ConfigureAwait(false);
            if (authenticated.Socket != null)
            {
                return authenticated;
            }
        }

        return await TryConnectEndpointWithLevelAsync(endpoint, SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication, token).ConfigureAwait(false);
    }

    private static async Task<RfcommConnectAttempt> TryConnectEndpointWithLevelAsync(RfcommEndpoint endpoint, SocketProtectionLevel level, CancellationToken token)
    {
        var socket = new StreamSocket();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectCts.CancelAfter(RfcommConnectTimeout);
            await socket.ConnectAsync(
                    endpoint.Host,
                    endpoint.ServiceName,
                    level)
                .AsTask(connectCts.Token)
                .ConfigureAwait(false);
            return new RfcommConnectAttempt(socket, "", false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            socket.Dispose();
            return new RfcommConnectAttempt(null, ": timeout", false);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            // IOException: WinRT は 0x80070002 (ERROR_FILE_NOT_FOUND、相手の SDP にキャッシュしたサービスが無い = 相手のアプリの
            // 再起動 / 更新で古くなったエンドポイント) を FileNotFoundException として投げる。接続の失敗として扱い、
            // 呼び出し側でキャッシュを捨てて Uncached で解決し直させる (2026-10-26 の実機ログで、これが外へ漏れて
            // 古いエンドポイントへの接続を繰り返し、送信と接続要求がすべて失敗していた)。
            socket.Dispose();
            return new RfcommConnectAttempt(null, " (" + DescribeException(ex) + ")", ex.HResult == HResultAddressInUse);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>ConnectAsync 1 回の結果。Error はログ用の接尾辞 (": timeout" / " (例外)")。</summary>
    private readonly record struct RfcommConnectAttempt(StreamSocket? Socket, string Error, bool AddressInUse);

    /// <summary>BluetoothDevice を取得し、サービス UUID の RFCOMM サービスを modes の順に探す。見つからなければ null。</summary>
    private async Task<RfcommEndpoint?> ResolveRfcommEndpointAsync(ulong address, BluetoothCacheMode[] modes, int lookupAttempts, bool quiet, CancellationToken token)
    {
        BluetoothDevice? device = null;
        for (int attempt = 1; attempt <= lookupAttempts && device == null; attempt++)
        {
            try
            {
                device = await BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is COMException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                if (!quiet)
                {
                    ReportDiagnostic($"[ WARN ] RFCOMM device {FormatBluetoothAddress(address)} lookup {attempt}/{lookupAttempts}: {ex.Message}");
                }
            }

            if (device == null && attempt < lookupAttempts)
            {
                await Task.Delay(RfcommRetryDelay, token).ConfigureAwait(false);
            }
        }

        if (device == null)
        {
            if (!quiet)
            {
                ReportDiagnostic($"[ FAIL ] RFCOMM device {FormatBluetoothAddress(address)} not found");
            }

            return null;
        }

        RfcommDeviceService? service;
        try
        {
            service = await FindRfcommServiceAsync(device, modes, scanAll: !quiet, quiet, token).ConfigureAwait(false);
        }
        catch
        {
            device.Dispose();
            throw;
        }

        if (service == null)
        {
            device.Dispose();
            if (!quiet)
            {
                ReportDiagnostic($"[ FAIL ] RFCOMM service not found on {FormatBluetoothAddress(address)} (1210M14R10 not running?)");
            }

            return null;
        }

        return new RfcommEndpoint(device, service);
    }

    private async Task<RfcommDeviceService?> FindRfcommServiceAsync(BluetoothDevice device, BluetoothCacheMode[] modes, bool scanAll, bool quiet, CancellationToken token)
    {
        RfcommServiceId serviceId = RfcommServiceId.FromUuid(RfcommServiceUuid);
        for (int m = 0; m < modes.Length; m++)
        {
            try
            {
                RfcommDeviceServicesResult result = await device.GetRfcommServicesForIdAsync(serviceId, modes[m]).AsTask(token).ConfigureAwait(false);
                RfcommDeviceService? found = TakeMatchingService(result);
                if (found != null)
                {
                    return found;
                }

                if (!quiet)
                {
                    ReportDiagnostic($"[ INFO ] RFCOMM service query ({modes[m]}): {result.Error}, {result.Services.Count} service(s)");
                }
            }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (!quiet)
                {
                    ReportDiagnostic($"[ WARN ] RFCOMM service query ({modes[m]}): {ex.Message}");
                }
            }
        }

        if (!scanAll)
        {
            return null;
        }

        try
        {
            RfcommDeviceServicesResult all = await device.GetRfcommServicesAsync(BluetoothCacheMode.Cached).AsTask(token).ConfigureAwait(false);
            return TakeMatchingService(all);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportDiagnostic($"[ WARN ] RFCOMM service scan: {ex.Message}");
            return null;
        }
    }

    /// <summary>結果からサービス UUID が一致する最初のサービスを返し、それ以外は解放する。</summary>
    private static RfcommDeviceService? TakeMatchingService(RfcommDeviceServicesResult result)
    {
        if (result.Error != BluetoothError.Success)
        {
            return null;
        }

        RfcommDeviceService? match = null;
        IReadOnlyList<RfcommDeviceService> services = result.Services;
        for (int i = 0; i < services.Count; i++)
        {
            RfcommDeviceService service = services[i];
            if (match == null && service.ServiceId.Uuid == RfcommServiceUuid)
            {
                match = service;
            }
            else
            {
                service.Dispose();
            }
        }

        return match;
    }

    /// <summary>
    /// RFCOMM で CONNECT_REQ を送り、相手ユーザーの承認結果 (APPROVED / REJECTED / BUSY) を待つ。
    /// V-07: ヘッダーに鍵交換の行 (KeyExchange) を入れ、承認側が "APPROVED:SECURE:&lt;鍵交換の行&gt;" で答えたら RFCOMM の暗号を導出して返す
    /// (セッション トークンは導出した値を使う)。旧版の承認側 ("APPROVED" / "APPROVED:TOKEN") とは暗号なしで従来どおり。
    /// </summary>
    private async Task<RfcommLinkReply> RequestLinkOverRfcommAsync(string peerName, ulong address, CancellationToken token, string sessionToken)
    {
        RfcommConnection? connection = await ConnectRfcommAsync(address, token).ConfigureAwait(false);
        if (connection == null)
        {
            return new RfcommLinkReply(RfcommRequestResult.Unreachable, null, null);
        }

        using (connection)
        using (E2ee.Hello hello = E2ee.Hello.Create())
        {
            E2ee.RfcommCipher? preDerivedCipher = null;
            try
            {
                (string idPub, string idSig) = CreateConnectIdentityProof(hello.Line);
                await WriteRfcommHeaderAsync(
                    connection,
                    RfcommTypeConnectReq,
                    null,
                    0,
                    token,
                    sessionToken: sessionToken,
                    keyExchange: hello.Line,
                    sasSupported: true,
                    identityPublicKey: idPub.Length > 0 ? idPub : null,
                    identitySignature: idSig.Length > 0 ? idSig : null).ConfigureAwait(false);
                ReportDiagnostic($"[ INFO ] LINK CONNECT_REQ sent to {peerName} via RFCOMM, waiting for approval");
                string? reply = await ReadRfcommLineWithTimeoutAsync(connection, ApprovalTimeout + ReplyMargin, token).ConfigureAwait(false);
                if (reply != null && reply.StartsWith(RfcommReplySasHelloPrefix, StringComparison.Ordinal))
                {
                    string sasHelloLine = reply.Substring(RfcommReplySasHelloPrefix.Length);
                    if (!E2ee.TryParseHello(sasHelloLine, out byte[] sasPub, out byte[] sasNonce))
                    {
                        ReportDiagnostic($"[ WARN ] LINK {peerName}: RFCOMM SAS_HELLO is malformed");
                        return new RfcommLinkReply(RfcommRequestResult.NoReply, null, null);
                    }

                    try
                    {
                        preDerivedCipher = E2ee.DeriveRfcomm(hello, sasPub, sasNonce, initiator: true);
                        ReportDiagnostic($"[ INFO ] LINK verification code with {peerName}: {preDerivedCipher.SasCode}");
                        PairingVerificationCode?.Invoke(peerName, preDerivedCipher.SasCode);
                    }
                    catch (CryptographicException ex)
                    {
                        ReportDiagnostic($"[ WARN ] LINK {peerName}: RFCOMM SAS derivation failed ({ex.Message})");
                        return new RfcommLinkReply(RfcommRequestResult.NoReply, null, null);
                    }

                    reply = await ReadRfcommLineWithTimeoutAsync(connection, ApprovalTimeout + ReplyMargin, token).ConfigureAwait(false);
                }

                if (reply != null && reply.StartsWith(RfcommReplyApprovedSecurePrefix, StringComparison.Ordinal))
                {
                    string[] segments = reply.Substring(RfcommReplyApprovedSecurePrefix.Length).Split('|');
                    string responderHelloLine = segments[0];
                    if (!E2ee.TryParseHello(responderHelloLine, out byte[] publicKey, out byte[] nonce))
                    {
                        preDerivedCipher?.Dispose();
                        ReportDiagnostic($"[ WARN ] LINK {peerName}: RFCOMM key exchange reply is malformed");
                        return new RfcommLinkReply(RfcommRequestResult.NoReply, null, null);
                    }

                    string? peerAuthHash = null;
                    if (segments.Length >= 3 &&
                        VerifyApproveIdentityProof(segments[1], segments[2], hello.Line, responderHelloLine, out string verifiedHash))
                    {
                        peerAuthHash = verifiedHash;
                    }

                    try
                    {
                        E2ee.RfcommCipher cipher = preDerivedCipher ?? E2ee.DeriveRfcomm(hello, publicKey, nonce, initiator: true);
                        preDerivedCipher = null;
                        return new RfcommLinkReply(RfcommRequestResult.ApprovedSecure, cipher, peerAuthHash);
                    }
                    catch (CryptographicException ex)
                    {
                        preDerivedCipher?.Dispose();
                        ReportDiagnostic($"[ WARN ] LINK {peerName}: RFCOMM key exchange failed ({ex.Message})");
                        return new RfcommLinkReply(RfcommRequestResult.NoReply, null, null);
                    }
                }

                preDerivedCipher?.Dispose();
                RfcommRequestResult result = reply switch
                {
                    RfcommReplyApprovedToken => RfcommRequestResult.ApprovedWithToken,
                    RfcommReplyApproved => RfcommRequestResult.Approved,
                    RfcommReplyRejected => RfcommRequestResult.Rejected,
                    RfcommReplyBusy => RfcommRequestResult.Busy,
                    _ => RfcommRequestResult.NoReply,
                };
                return new RfcommLinkReply(result, null, null);
            }
            catch (Exception ex) when (IsRfcommFailure(ex, token))
            {
                preDerivedCipher?.Dispose();
                ReportDiagnostic($"[ WARN ] LINK RFCOMM request to {peerName} failed ({DescribeException(ex)})");
                return new RfcommLinkReply(RfcommRequestResult.NoReply, null, null);
            }
        }
    }

    /// <summary>CONNECT_REQ の結果と、RFCOMM の鍵交換に成功した時の暗号・相手長期認証ハッシュ。</summary>
    private readonly record struct RfcommLinkReply(RfcommRequestResult Result, E2ee.RfcommCipher? Cipher, string? PeerAuthHash);

    /// <summary>切断を RFCOMM の DISCONNECT で相手へ通知する (セッションは閉じた後)。</summary>
    private async Task NotifyRfcommDisconnectAsync(string peerName, ulong address, string? rfcommToken, E2ee.RfcommCipher? rfcommCipher)
    {
        using var cts = new CancellationTokenSource(RfcommNotifyTimeout);
        try
        {
            RfcommConnection? connection = await ConnectRfcommAsync(address, cts.Token).ConfigureAwait(false);
            if (connection == null)
            {
                return;
            }

            using (connection)
            {
                // セッションは閉じた後のため、閉じる前に控えたセッション トークンを付ける (V-02)。
                await WriteRfcommHeaderAsync(connection, RfcommTypeDisconnect, null, 0, cts.Token, sessionToken: rfcommToken, cipher: rfcommCipher).ConfigureAwait(false);
                await ReadRfcommLineWithTimeoutAsync(connection, HandshakeTimeout, cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or COMException or ObjectDisposedException or InvalidDataException)
        {
            // 通知できなくても相手は BLE の途絶で切断を検知する。
            ReportDiagnostic($"[ INFO ] LINK DISCONNECT notice to {peerName} not delivered ({DescribeException(ex)})");
        }
        finally
        {
            // D-01: セッションから引き渡された RFCOMM の鍵を消す。
            rfcommCipher?.Dispose();
        }
    }

    /// <summary>
    /// ファイル / 写真を RFCOMM で送る: [JSON ヘッダー (FILE / IMAGE, FileName, TotalBytes, TransferId)] -> 受信側の "READY" / "READY:&lt;offset&gt;"
    /// -> [本体 (offset 以降)] -> 応答 "OK"。呼び出し側で OutgoingGate を取得していること。
    /// 接続 / 本体 / 応答の段階で RFCOMM が切れた場合は、同じ TransferId で最大 RfcommSendAttempts 回まで送り直す。
    /// 受信側は受信済みの位置 (READY:&lt;offset&gt;) を返すため、承認を繰り返さずに続きから再開する (旧版の受信側は READY で最初から)。
    /// 転送中は Session の RFCOMM 転送中フラグを立て、BLE の途絶だけで接続を閉じない / Wi-Fi Direct の探索を始めないようにする。
    /// </summary>
    private async Task<bool> SendRfcommFileAsync(Session session, string path, string wireName, long size, CancellationToken token)
    {
        string transferId = Guid.NewGuid().ToString("N");
        string fileSha256;
        try
        {
            fileSha256 = await ComputeFileSha256HexAsync(path, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ReportDiagnostic($"[ INFO ] SEND {wireName} cancelled");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportDiagnostic($"[ FAIL ] SEND {wireName}: could not hash file ({ex.Message})");
            return false;
        }

        session.BeginRfcommTransfer();
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                RfcommSendResult result = await SendRfcommFileOnceAsync(session, path, wireName, size, transferId, fileSha256, attempt, token).ConfigureAwait(false);
                if (result != RfcommSendResult.Retry)
                {
                    return result == RfcommSendResult.Sent;
                }

                if (attempt >= RfcommSendAttempts || !IsBluetoothConnected(session))
                {
                    ReportDiagnostic($"[ FAIL ] SEND {wireName}: gave up after {attempt.ToString(CultureInfo.InvariantCulture)} attempt(s) via BLUETOOTH RFCOMM");
                    return false;
                }

                ReportDiagnostic($"[ INFO ] SEND {wireName}: retrying via BLUETOOTH RFCOMM ({(attempt + 1).ToString(CultureInfo.InvariantCulture)}/{RfcommSendAttempts.ToString(CultureInfo.InvariantCulture)}, resumes where the receiver stopped)");
                try
                {
                    await Task.Delay(RfcommResendDelay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    ReportDiagnostic($"[ INFO ] SEND {wireName} cancelled");
                    return false;
                }
            }
        }
        finally
        {
            session.EndRfcommTransfer();
        }
    }

    /// <summary>
    /// RFCOMM での送信 1 回。受信側は承認を待ってから READY を返すため、READY を受けるまで本体を書かない
    /// (承認待ちの間に本体を書き続けると、受信側が読まないまま RFCOMM の送信が失敗するため)。
    /// 本体の書き込み中は応答を並行して読まない (同じソケットでの読み書きの競合を避ける)。応答は本体を書き終えてから読む。
    /// 受信側が拒否して切断した場合は書き込みが失敗するため、その後に届いている "REJECTED" を短時間だけ確認する。
    /// 失敗時は失敗した段階 (CONNECT / HEADER / APPROVAL / BODY / REPLY) と実際の例外をログへ出す。
    /// </summary>
    private async Task<RfcommSendResult> SendRfcommFileOnceAsync(Session session, string path, string wireName, long size, string transferId, string fileSha256, int attempt, CancellationToken token)
    {
        ulong address = GetSessionBluetoothAddress(session);
        if (address == 0)
        {
            ReportDiagnostic("[ WARN ] SEND bluetooth address unknown");
            return RfcommSendResult.Failed;
        }

        RfcommConnection? connection;
        try
        {
            connection = await ConnectRfcommAsync(address, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ReportDiagnostic($"[ INFO ] SEND {wireName} cancelled");
            return RfcommSendResult.Failed;
        }
        catch (Exception ex) when (IsRfcommFailure(ex, token))
        {
            ReportDiagnostic($"[ FAIL ] SEND {wireName}: RFCOMM CONNECT failed ({DescribeException(ex)})");
            return RfcommSendResult.Retry;
        }

        if (connection == null)
        {
            ReportDiagnostic($"[ FAIL ] SEND {wireName}: RFCOMM CONNECT failed (unreachable)");
            return RfcommSendResult.Retry;
        }

        using (connection)
        {
            E2ee.RfcommCipher? cipher = GetRfcommCipher(session);
            string type = IsImageFileName(wireName) ? RfcommTypeImage : RfcommTypeFile;
            string step = "HEADER";
            try
            {
                await WriteRfcommHeaderAsync(
                    connection,
                    type,
                    wireName,
                    size,
                    token,
                    transferId,
                    cipher: cipher,
                    sha256: fileSha256,
                    encryptedBody: cipher != null).ConfigureAwait(false);
                if (attempt == 1)
                {
                    ReportDiagnostic(P2PFileReceiver.RequiresReceiveApproval(wireName, size)
                        ? $"[ INFO ] SEND offer {wireName} ({FormatBytes(size)}) via BLUETOOTH RFCOMM, waiting for approval"
                        : $"[ INFO ] SEND {wireName} ({FormatBytes(size)}) -> {session.PeerName} via BLUETOOTH RFCOMM");
                }

                step = "APPROVAL";
                string? ready = await ReadRfcommLineWithTimeoutAsync(connection, ApprovalTimeout + ReplyMargin, token).ConfigureAwait(false);
                long offset = P2PWireProtocol.ParseReadyOffset(ready, size);
                if (offset < 0)
                {
                    if (ready == RfcommReplyRejected)
                    {
                        ReportDiagnostic($"[ INFO ] SEND {wireName} declined by {session.PeerName}");
                        return RfcommSendResult.Failed;
                    }

                    ReportDiagnostic($"[ FAIL ] SEND {wireName}: RFCOMM APPROVAL failed ({ready ?? "no response within " + (ApprovalTimeout + ReplyMargin).TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s or connection closed"})");
                    // 初回の承認待ちの失敗 (応答なし / 拒否以外) は利用者の操作待ちの結果のため送り直さない。再試行中の失敗は送り直す。
                    return attempt > 1 && ready == null ? RfcommSendResult.Retry : RfcommSendResult.Failed;
                }

                if (offset > 0)
                {
                    ReportDiagnostic($"[ INFO ] SEND {wireName}: receiver has {FormatBytes(offset)} / {FormatBytes(size)}, resuming");
                }

                step = "BODY";
                long bodyStarted = Stopwatch.GetTimestamp();
                await StreamRfcommFileAsync(connection, session, path, wireName, size, offset, transferId, cipher, token).ConfigureAwait(false);

                step = "REPLY";
                string? reply = await ReadRfcommLineWithTimeoutAsync(connection, DataStallTimeout, token).ConfigureAwait(false);
                switch (reply)
                {
                    case RfcommReplyOk:
                        // 転送速度の実測: 書き込みの完了は OS のバッファへ渡した時点のため、受信側の OK までを本体の転送時間とする。
                        RecordBluetoothThroughput(size - offset, Stopwatch.GetElapsedTime(bodyStarted));
                        ReportDiagnostic($"[ OK ] SENT {wireName} ({FormatBytes(size)}) -> {session.PeerName} (BLUETOOTH RFCOMM)");
                        return RfcommSendResult.Sent;
                    case RfcommReplyRejected:
                        ReportDiagnostic($"[ INFO ] SEND {wireName} declined by {session.PeerName}");
                        return RfcommSendResult.Failed;
                    case null:
                        ReportDiagnostic($"[ FAIL ] SEND {wireName}: RFCOMM REPLY failed (no response within {DataStallTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s or connection closed)");
                        return RfcommSendResult.Retry;
                    default:
                        ReportDiagnostic($"[ FAIL ] SEND {wireName}: receiver reported {reply}");
                        return reply == RfcommReplyFail ? RfcommSendResult.Retry : RfcommSendResult.Failed;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                ReportDiagnostic($"[ INFO ] SEND {wireName} cancelled");
                return RfcommSendResult.Failed;
            }
            catch (Exception ex) when (IsRfcommFailure(ex, token))
            {
                if (step == "BODY" && await TryReadLateReplyAsync(connection, token).ConfigureAwait(false) == RfcommReplyRejected)
                {
                    ReportDiagnostic($"[ INFO ] SEND {wireName} declined by {session.PeerName}");
                    return RfcommSendResult.Failed;
                }

                ReportDiagnostic($"[ FAIL ] SEND {wireName}: RFCOMM {step} failed ({DescribeException(ex)})");
                return step == "APPROVAL" && attempt == 1 ? RfcommSendResult.Failed : RfcommSendResult.Retry;
            }
        }
    }

    private enum RfcommSendResult
    {
        Sent,
        Failed,
        /// <summary>RFCOMM の接続 / 本体 / 応答の段階で切れた (同じ TransferId で送り直せる)。</summary>
        Retry,
    }

    /// <summary>書き込み失敗後、受信側が切断前に返した応答行 (拒否など) を短時間だけ確認する。読めなければ null。</summary>
    private static async Task<string?> TryReadLateReplyAsync(RfcommConnection connection, CancellationToken token)
    {
        try
        {
            return await ReadRfcommLineWithTimeoutAsync(connection, RfcommRejectReadWindow, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRfcommFailure(ex, token))
        {
            return null;
        }
    }

    /// <summary>RFCOMM の入出力失敗か (呼び出し元のキャンセル以外の OperationCanceledException を含む。WinRT の中断はこの形で届く)。</summary>
    private static bool IsRfcommFailure(Exception ex, CancellationToken token)
    {
        return ex is IOException or COMException or ObjectDisposedException or UnauthorizedAccessException or InvalidDataException ||
               (ex is OperationCanceledException && !token.IsCancellationRequested);
    }

    /// <summary>ログ用: 例外の型名・HRESULT・メッセージ (内部例外があれば併記)。</summary>
    private static string DescribeException(Exception ex)
    {
        string text = ex.GetType().Name + " 0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture) + ": " + ex.Message.Trim();
        Exception? inner = ex.InnerException;
        if (inner != null)
        {
            text += " <- " + inner.GetType().Name + " 0x" + inner.HResult.ToString("X8", CultureInfo.InvariantCulture) + ": " + inner.Message.Trim();
        }

        return text;
    }

    /// <summary>
    /// 本体の offset 以降をチャンクで書き込み、最後に Flush する。
    /// cipher がある場合は 16 バイトの試行ソルトを先に送り、RfcommFileCipher でチャンクごとに AES-256-GCM 暗号化して送る。
    /// </summary>
    private async Task StreamRfcommFileAsync(RfcommConnection connection, Session session, string path, string wireName, long size, long offset,
        string transferId, E2ee.RfcommCipher? cipher, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        byte[]? frameBuffer = cipher != null ? ArrayPool<byte>.Shared.Rent(ChunkSize + E2ee.RfcommFileChunkOverhead) : null;
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
            var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // D-04: DisposeAsync の継続も UI スレッドへ戻さない。
            await using ConfiguredAsyncDisposable sourceScope = source.ConfigureAwait(false);
            if (offset > 0)
            {
                source.Seek(offset, SeekOrigin.Begin);
            }

            long remaining = size - offset;
            long sent = offset;
            int lastPercent = -1;
            E2ee.RfcommFileCipher? fileCipher = null;
            try
            {
                if (cipher != null && remaining > 0)
                {
                    byte[] attemptSalt = RandomNumberGenerator.GetBytes(E2ee.RfcommFileSaltSize);
                    fileCipher = cipher.CreateFileSender(transferId, attemptSalt);
                    stall.CancelAfter(RfcommWriteStallTimeout);
                    await connection.Output.WriteAsync(attemptSalt, stall.Token).ConfigureAwait(false);
                }

                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(ChunkSize, remaining);
                    int read = await source.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new IOException("File was truncated while sending.");
                    }

                    stall.CancelAfter(RfcommWriteStallTimeout);
                    try
                    {
                        if (fileCipher != null && frameBuffer != null)
                        {
                            int frameLen = fileCipher.SealChunk((ulong)sent, buffer.AsSpan(0, read), frameBuffer);
                            await connection.Output.WriteAsync(frameBuffer.AsMemory(0, frameLen), stall.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            await connection.Output.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (stall.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                        // 受信側の承認待ちを含めても書き込みが進まない (相手が停止 / 応答しない)。
                        throw new IOException($"RFCOMM write stalled for {RfcommWriteStallTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s at {sent} / {size} bytes.");
                    }

                    session.MarkRfcommActivity();
                    remaining -= read;
                    sent += read;
                    lastPercent = ReportProgress(wireName, sent, size, outgoing: true, P2PLinkKind.Bluetooth, lastPercent);
                }
            }
            finally
            {
                fileCipher?.Dispose();
            }

            if (size == 0 || offset == size)
            {
                ReportProgress(wireName, size, size, outgoing: true, P2PLinkKind.Bluetooth, lastPercent);
            }

            stall.CancelAfter(RfcommWriteStallTimeout);
            await connection.Output.FlushAsync(stall.Token).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (frameBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(frameBuffer);
            }
        }
    }

    private static async Task<string> ComputeFileSha256HexAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    /// <summary>クリップボード (TEXT / IMAGE) を RFCOMM で送る: [JSON ヘッダー][本体] -> 応答 "OK"。</summary>
    private async Task<bool> SendRfcommBytesAsync(Session session, string type, byte[] data, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Cts.Token);
        CancellationToken token = linked.Token;
        try
        {
            await session.OutgoingGate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            ulong address = GetSessionBluetoothAddress(session);
            RfcommConnection? connection = address != 0 ? await ConnectRfcommAsync(address, token).ConfigureAwait(false) : null;
            if (connection == null)
            {
                ReportDiagnostic($"[ WARN ] CLIPBOARD {type} not sent: RFCOMM unreachable");
                return false;
            }

            using (connection)
            {
                // V-07: RFCOMM の鍵交換を済ませた相手には、本体を封じて送る (用途 = TEXT / IMAGE)。
                E2ee.RfcommCipher? cipher = GetRfcommCipher(session);
                byte[] body = cipher != null ? cipher.Seal(type, data) : data;
                await WriteRfcommHeaderAsync(connection, type, null, body.Length, token, cipher: cipher).ConfigureAwait(false);
                using (var stall = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    stall.CancelAfter(DataStallTimeout);
                    await connection.Output.WriteAsync(body, stall.Token).ConfigureAwait(false);
                    await connection.Output.FlushAsync(stall.Token).ConfigureAwait(false);
                }

                string? reply = await ReadRfcommLineWithTimeoutAsync(connection, DataStallTimeout, token).ConfigureAwait(false);
                if (reply != RfcommReplyOk)
                {
                    ReportDiagnostic($"[ WARN ] CLIPBOARD {type} not accepted by {session.PeerName} ({reply ?? "NO_REPLY"})");
                    return false;
                }

                return true;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (IsRfcommFailure(ex, token))
        {
            ReportDiagnostic($"[ WARN ] CLIPBOARD {type} send failed ({DescribeException(ex)})");
            return false;
        }
        finally
        {
            session.OutgoingGate.Release();
        }
    }

    // ==================================================================
    // RFCOMM サーバー (受信)
    // ==================================================================

    private void OnRfcommConnectionReceived(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
    {
        StreamSocket socket;
        try
        {
            socket = args.Socket;
        }
        catch (COMException ex)
        {
            ReportDiagnostic($"[ WARN ] RFCOMM accept: {ex.Message}");
            return;
        }

        if (_disposed)
        {
            socket.Dispose();
            return;
        }

        Observe(HandleRfcommConnectionAsync(socket));
    }

    /// <summary>1 接続 = 1 操作。1 行目の JSON ヘッダーの Type で振り分け、応答 1 行を返して閉じる。</summary>
    private async Task HandleRfcommConnectionAsync(StreamSocket socket)
    {
        CancellationToken token;
        lock (_btGate)
        {
            token = _bluetoothCts?.Token ?? new CancellationToken(canceled: true);
        }

        var connection = new RfcommConnection(socket, null, null, ParseBluetoothHostName(socket));
        using (connection)
        {
            try
            {
                string? line = await ReadRfcommLineWithTimeoutAsync(connection, HandshakeTimeout, token).ConfigureAwait(false);
                if (line == null)
                {
                    return;
                }

                RfcommHeader? header = P2PWireProtocol.ParseRfcommHeader(line, out string sender);
                if (header == null)
                {
                    ReportDiagnostic("[ WARN ] RFCOMM invalid header rejected");
                    await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                    return;
                }

                if (!P2PWireProtocol.IsOwnApp(header))
                {
                    // 1210M14R10 以外 (同じ形式のヘッダーを使う他アプリ、または旧版) からの接続は処理しない。
                    ReportDiagnostic($"[ WARN ] RFCOMM connection from {sender} rejected (not a 1210M14R10 client: App={header.App ?? "none"})");
                    await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                    return;
                }

                // V-07: RFCOMM の鍵交換を済ませた相手からの要求は、封じたヘッダーを開いて中身を使う (封じていない要求は断る)。
                if (!string.Equals(header.Type, RfcommTypeConnectReq, StringComparison.Ordinal))
                {
                    RfcommHeader? opened = OpenRfcommHeader(header, sender, out string sealFailure);
                    if (opened == null)
                    {
                        ReportDiagnostic($"[ WARN ] BT RFCOMM rejected: {sealFailure} ({header.Type} from {sender})");
                        await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                        return;
                    }

                    header = opened;
                }

                // V-02: CONNECT_REQ 以外は、接続元の Bluetooth アドレスとセッション トークンを今のセッションと照合する
                // (ヘッダーの SenderName の自己申告だけで今の相手として扱わない)。
                if (!string.Equals(header.Type, RfcommTypeConnectReq, StringComparison.Ordinal) &&
                    !VerifyRfcommCaller(sender, connection.RemoteAddress, header.SessionToken, out string mismatch))
                {
                    ReportDiagnostic($"[ WARN ] BT RFCOMM rejected: {mismatch} ({header.Type} from {sender})");
                    await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                    return;
                }

                MarkRfcommActivity(sender, connection.RemoteAddress);
                switch (header.Type)
                {
                    case RfcommTypeConnectReq:
                        await HandleRfcommConnectRequestAsync(connection, sender, header, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeLanRequest:
                        await HandleRfcommLanRequestAsync(connection, sender, header, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeFile:
                        await HandleRfcommFileAsync(connection, sender, header, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeImage when string.IsNullOrEmpty(header.FileName):
                        await HandleRfcommClipboardAsync(connection, sender, P2PClipboardKind.Image, header.TotalBytes, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeImage:
                        await HandleRfcommFileAsync(connection, sender, header, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeText:
                        await HandleRfcommClipboardAsync(connection, sender, P2PClipboardKind.Text, header.TotalBytes, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeHandoffUrl:
                        await HandleRfcommHandoffAsync(connection, sender, requestedUrl: true, header.TotalBytes, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeHandoffText:
                        await HandleRfcommHandoffAsync(connection, sender, requestedUrl: false, header.TotalBytes, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeDisconnect:
                        await HandleRfcommDisconnectAsync(connection, sender, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeWfdRequest:
                        await HandleRfcommWfdRequestAsync(connection, sender, header, token).ConfigureAwait(false);
                        break;
                    case RfcommTypeWfdListenRequest:
                        await HandleRfcommWfdRequestAsync(connection, sender, header, token, listenMode: true).ConfigureAwait(false);
                        break;
                    case RfcommTypeWfdFirewallQuery:
                        await HandleRfcommWfdFirewallQueryAsync(connection, sender, token).ConfigureAwait(false);
                        break;
                    default:
                        ReportDiagnostic($"[ WARN ] RFCOMM unknown type from {sender}");
                        await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 停止要求。
            }
            catch (Exception ex) when (IsRfcommFailure(ex, token))
            {
                ReportDiagnostic($"[ WARN ] RFCOMM incoming failed ({DescribeException(ex)})");
            }
        }
    }

    /// <summary>
    /// RFCOMM の CONNECT_REQ を処理する (自分 = GroupOwner 固定)。接続要求を受け付ける唯一の経路 (LAN TCP / UDP では受け付けない):
    /// - Idle: 承認要求を UI へ出し ([ 承認 ] / [ 拒否 ]。信頼済みなら自動承認)、結果を APPROVED / REJECTED で返す。承認で Bluetooth 経路の接続完了
    /// - 同じ相手へ自分も要求中 (同時要求): PC 名の比較で負けた側が承認側へ回る
    /// - それ以外 (別の相手と処理中 / 接続中): BUSY
    /// </summary>
    private async Task HandleRfcommConnectRequestAsync(RfcommConnection connection, string name, RfcommHeader header, CancellationToken token)
    {
        if (IsInRejectCooldown(name))
        {
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        ulong remote = connection.RemoteAddress != 0 ? connection.RemoteAddress : FindPeerBluetoothAddress(name);
        if (remote == 0)
        {
            ReportDiagnostic($"[ FAIL ] LINK request from {name} via RFCOMM: bluetooth address unknown");
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        Session? yieldFrom = null;
        Session? stale = null;
        bool busy = false;
        lock (_sessionGate)
        {
            Session? current = _session;
            if (current == null)
            {
                // Idle: 通常の承認フローへ。
            }
            else if (current.Role == P2PRole.Client &&
                     State == P2PConnectionState.Requesting &&
                     P2PWireProtocol.NamesMatch(current.PeerName, name) &&
                     ShouldYieldTo(name))
            {
                yieldFrom = current;
            }
            else if (State == P2PConnectionState.Connected &&
                     current.Link == P2PLinkKind.Bluetooth &&
                     P2PWireProtocol.NamesMatch(current.PeerName, name) &&
                     !current.IsRfcommTransferActive)
            {
                // 接続中のはずの相手から接続要求が来た: 相手側では接続が切れている (BLE 途絶での切断は相手へ通知されない)。
                // BUSY で断ると片側だけ接続中のまま二度とつながらないため、古いセッションを閉じて要求を受け直す。
                stale = current;
            }
            else
            {
                busy = true;
            }
        }

        if (busy)
        {
            await TryWriteRfcommLineAsync(connection, RfcommReplyBusy, token).ConfigureAwait(false);
            return;
        }

        if (yieldFrom != null)
        {
            CloseSession(yieldFrom, $"[ INFO ] LINK simultaneous request with {name}, switching to GroupOwner");
        }

        if (stale != null)
        {
            CloseSession(stale, $"[ INFO ] LINK {name} reconnecting over RFCOMM, replacing the previous Bluetooth session");
        }

        Session? session = TryBeginSession(name, P2PRole.GroupOwner, P2PLinkKind.Bluetooth, P2PConnectionState.WaitingApproval);
        if (session == null)
        {
            await TryWriteRfcommLineAsync(connection, RfcommReplyBusy, token).ConfigureAwait(false);
            return;
        }

        string? peerAuthHash = null;
        if (VerifyConnectIdentityProof(header.IdentityPublicKey, header.IdentitySignature, header.KeyExchange, out string verifiedHash))
        {
            peerAuthHash = verifiedHash;
        }

        E2ee.Hello? preResponderHello = null;
        E2ee.RfcommCipher? preCipher = null;
        string? sasCode = null;
        if (E2ee.TryParseHello(header.KeyExchange, out byte[] peerPub, out byte[] peerNonce))
        {
            preResponderHello = E2ee.Hello.Create();
            try
            {
                preCipher = E2ee.DeriveRfcomm(preResponderHello, peerPub, peerNonce, initiator: false);
                sasCode = preCipher.SasCode;
            }
            catch (CryptographicException ex)
            {
                preResponderHello.Dispose();
                preResponderHello = null;
                ReportDiagnostic($"[ WARN ] LINK {name}: RFCOMM key exchange failed ({ex.Message})");
            }
        }

        try
        {
            var request = new P2PApprovalRequest(P2PApprovalKind.Connection, name, null, 0, ApprovalTimeout, sasCode);
            session.Approval = request;
            if (!TryAutoApprove(request, name, remote, peerAuthHash))
            {
                if (header.SasSupported == true && preResponderHello != null)
                {
                    await TryWriteRfcommLineAsync(connection, RfcommReplySasHelloPrefix + preResponderHello.Line, token).ConfigureAwait(false);
                }

                ReportDiagnostic($"[ INFO ] LINK request from {name} ({FormatBluetoothAddress(remote)}, BLUETOOTH RFCOMM{(sasCode != null ? ", SAS " + sasCode : "")}), waiting for approval");
                ApprovalRequested?.Invoke(request);
            }

            bool accepted;
            try
            {
                accepted = await WaitApprovalAsync(connection, request, rejectOnDisconnect: true, session.Cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                preCipher?.Dispose();
                preCipher = null;
                CloseSession(session, null);
                throw;
            }

            if (!accepted)
            {
                preCipher?.Dispose();
                preCipher = null;
                await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                // 同じ相手からの要求をしばらく無視し、承認バーを続けて出さない。
                StartRejectCooldown(name);
                CloseSession(session, $"[ INFO ] LINK request from {name} declined");
                return;
            }

            E2ee.RfcommCipher? handoffCipher = preCipher;
            preCipher = null;
            await ReplyApprovedAsync(
                connection,
                session,
                remote,
                NormalizeAuthToken(header.SessionToken),
                header.KeyExchange,
                preResponderHello?.Line,
                handoffCipher,
                peerAuthHash,
                token).ConfigureAwait(false);
        }
        finally
        {
            preResponderHello?.Dispose();
            preCipher?.Dispose();
        }
    }

    /// <summary>
    /// 承認済みのセッションを Bluetooth 経路で確立して APPROVED を返す。返せなかった場合はセッションを閉じる。
    /// V-07: 要求側が鍵交換の行を送ってきた (新しい版) なら、自分の鍵交換の行と長期識別署名で "APPROVED:SECURE:..." と答え、
    /// 導出した暗号とセッション トークンをセッションに保存する。
    /// </summary>
    private async Task ReplyApprovedAsync(
        RfcommConnection connection,
        Session session,
        ulong remote,
        string? sessionToken,
        string? keyExchange,
        string? preparedHelloLine,
        E2ee.RfcommCipher? preparedCipher,
        string? peerAuthHash,
        CancellationToken token)
    {
        E2ee.RfcommCipher? cipher = preparedCipher;
        string? responderHelloLine = preparedHelloLine;
        string? secureReply = null;
        if (cipher == null && E2ee.TryParseHello(keyExchange, out byte[] publicKey, out byte[] nonce))
        {
            using E2ee.Hello hello = E2ee.Hello.Create();
            try
            {
                cipher = E2ee.DeriveRfcomm(hello, publicKey, nonce, initiator: false);
                responderHelloLine = hello.Line;
            }
            catch (CryptographicException ex)
            {
                ReportDiagnostic($"[ WARN ] LINK {session.PeerName}: RFCOMM key exchange failed ({ex.Message}), continuing without RFCOMM encryption");
            }
        }

        if (cipher != null && responderHelloLine != null)
        {
            if (!string.IsNullOrEmpty(keyExchange))
            {
                (string idPub, string idSig) = CreateApproveIdentityProof(keyExchange, responderHelloLine);
                secureReply = idPub.Length > 0 && idSig.Length > 0
                    ? RfcommReplyApprovedSecurePrefix + responderHelloLine + "|" + idPub + "|" + idSig
                    : RfcommReplyApprovedSecurePrefix + responderHelloLine;
            }
            else
            {
                secureReply = RfcommReplyApprovedSecurePrefix + responderHelloLine;
            }
        }

        bool established = EstablishBluetoothSession(session, remote, cipher?.SessionToken ?? sessionToken, cipher, peerAuthHash);
        if (!established)
        {
            // D-01: セッションに渡せなかった RFCOMM の鍵は消す。
            cipher?.Dispose();
        }

        if (!established && !IsBluetoothConnected(session))
        {
            // 承認の間にセッションが終わった (要求側の取り消し / 切断)。
            await TryWriteRfcommLineAsync(connection, RfcommReplyBusy, token).ConfigureAwait(false);
            return;
        }

        try
        {
            // 鍵を保存できた時だけ SECURE で答える。要求側がセッション トークンを送ってきた (新しい版) なら "APPROVED:TOKEN"
            // (旧版の要求側には "APPROVED")。
            string reply = established && secureReply != null
                ? secureReply
                : sessionToken != null ? RfcommReplyApprovedToken : RfcommReplyApproved;
            await connection.WriteLineAsync(reply, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or COMException or ObjectDisposedException)
        {
            CloseSession(session, $"[ FAIL ] LINK {session.PeerName}: APPROVED reply failed ({ex.Message})");
        }
    }

    /// <summary>
    /// 承認 UI の結果を待つ。要求側が RFCOMM を切断 (取り消し) したら承認表示を閉じるため、1 バイト読み取りで切断を検知する。
    /// 期限切れ、または rejectOnDisconnect で切断された場合は拒否として扱う。
    /// </summary>
    private static async Task<bool> WaitApprovalAsync(RfcommConnection connection, P2PApprovalRequest request, bool rejectOnDisconnect, CancellationToken token)
    {
        TimeSpan remaining = request.ExpiresUtc - DateTime.UtcNow;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        byte[] probe = new byte[1];
        Task<int> disconnect = connection.Input.ReadAsync(probe, 0, 1, token);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task timeout = Task.Delay(remaining, timeoutCts.Token);
        Task first = await Task.WhenAny(request.Completion, disconnect, timeout).ConfigureAwait(false);
        timeoutCts.Cancel();
        _ = disconnect.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        if (token.IsCancellationRequested && !request.IsCompleted)
        {
            if (rejectOnDisconnect)
            {
                // セッション終了: 承認表示を閉じる (共有の承認はシグナル側の処理が閉じる)。
                request.Reject();
            }

            token.ThrowIfCancellationRequested();
        }

        if (first != request.Completion)
        {
            if (first == timeout || rejectOnDisconnect)
            {
                request.Reject();
            }
            else
            {
                return false;
            }
        }

        return await request.Completion.ConfigureAwait(false);
    }

    /// <summary>
    /// FILE / IMAGE (FileName あり) を受信する。接続中の相手からのみ受け付け、受信側ユーザーの承認後に本体を読み、
    /// received_files へ保存 (同名は (1), (2) でリネーム) して "OK" を返す。拒否なら "REJECTED"、保存失敗なら "FAIL"。
    /// ヘッダーに TransferId がある場合:
    /// - 途中で切れた受信は一時ファイルを残し、同じ TransferId の再試行では承認を繰り返さずに "READY:&lt;受信済みバイト数&gt;" で続きから受ける
    /// - 受信完了後に同じ TransferId が届いた (送信側が OK を受け取れなかった) 場合は保存し直さずに "READY:&lt;size&gt;" + "OK" を返す
    /// </summary>
    private async Task HandleRfcommFileAsync(RfcommConnection connection, string sender, RfcommHeader header, CancellationToken token)
    {
        Session? session = GetBluetoothSession(sender, connection.RemoteAddress);
        if (session == null)
        {
            ReportDiagnostic($"[ WARN ] RECV from {sender} via RFCOMM rejected (not linked)");
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        E2ee.RfcommCipher? cipher = GetRfcommCipher(session);
        bool encryptedBody = header.EncryptedBody == true;
        string? expectedSha256 = !string.IsNullOrEmpty(header.Sha256) && header.Sha256.Length == 64 && P2PWireProtocol.IsHex(header.Sha256)
            ? header.Sha256
            : null;
        if (cipher != null && (!encryptedBody || expectedSha256 == null))
        {
            ReportDiagnostic($"[ WARN ] RECV from {sender} via RFCOMM rejected: encrypted session requires encrypted body and SHA-256");
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }
        if (cipher == null && encryptedBody)
        {
            ReportDiagnostic($"[ WARN ] RECV from {sender} via RFCOMM rejected: encrypted body without cipher");
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        string name = P2PFileReceiver.SanitizeFileName(header.FileName ?? "");
        long size = header.TotalBytes;
        string? transferId = P2PWireProtocol.IsValidTransferId(header.TransferId) ? header.TransferId : null;
        RfcommPartial? resume = transferId != null ? TakeRfcommPartial(transferId, sender, name, size) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, session.Cts.Token);

        if (resume != null && resume.TempPath == null)
        {
            // 前回の試行で受信・保存まで完了済み: 本体は受け取らずに完了だけを返す。
            StoreRfcommPartial(transferId!, resume with { ExpiresUtc = DateTime.UtcNow + RfcommPartialLifetime });
            ReportDiagnostic($"[ INFO ] RECV {name} already received from {session.PeerName}, confirming retry");
            await TryWriteRfcommLineAsync(connection, RfcommReadyOffsetPrefix + size.ToString(CultureInfo.InvariantCulture), linked.Token).ConfigureAwait(false);
            await TryWriteRfcommLineAsync(connection, RfcommReplyOk, linked.Token).ConfigureAwait(false);
            return;
        }

        long offset = 0;
        string tempPath;
        if (resume != null)
        {
            tempPath = resume.TempPath!;
            offset = P2PFileReceiver.GetResumeOffset(tempPath, size);
            ReportDiagnostic($"[ INFO ] RECV {name} resuming at {FormatBytes(offset)} / {FormatBytes(size)} (retry from {session.PeerName} via RFCOMM)");
        }
        else
        {
            if (!P2PFileReceiver.HasFreeSpace(_receivedDirectory, size))
            {
                ReportDiagnostic($"[ WARN ] RECV {name} rejected: insufficient disk space");
                await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                return;
            }

            if (P2PFileReceiver.RequiresReceiveApproval(name, size))
            {
                var approval = new P2PApprovalRequest(P2PApprovalKind.File, session.PeerName, name, size, ApprovalTimeout);
                ReportDiagnostic($"[ INFO ] RECV offer {name} ({FormatBytes(size)}) from {session.PeerName} via RFCOMM, waiting for approval");
                ApprovalRequested?.Invoke(approval);
                if (!await approval.WaitAsync(linked.Token).ConfigureAwait(false))
                {
                    ReportDiagnostic($"[ INFO ] RECV {name} declined");
                    await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, linked.Token).ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                ReportDiagnostic($"[ INFO ] RECV {name} ({FormatBytes(size)}) from {session.PeerName} via RFCOMM, auto-accepted (linked peer)");
            }

            tempPath = P2PFileReceiver.NewTempPath(_receivedDirectory);
        }

        string? finalPath = null;
        bool hashFailed = false;
        session.BeginRfcommTransfer();
        try
        {
            // 受信を決めたことを伝えてから本体を読む (送信側は READY を受けるまで本体を書かない)。
            await connection.WriteLineAsync(offset > 0 ? RfcommReadyOffsetPrefix + offset.ToString(CultureInfo.InvariantCulture) : RfcommReplyReady, linked.Token).ConfigureAwait(false);
            if (await ReceiveRfcommFileAsync(connection, session, name, size, tempPath, offset, transferId, encryptedBody ? cipher : null, linked.Token).ConfigureAwait(false))
            {
                if (expectedSha256 != null)
                {
                    byte[] expectedBytes = Convert.FromHexString(expectedSha256);
                    byte[] actualBytes;
                    await using (var verifyStream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        actualBytes = await SHA256.HashDataAsync(verifyStream, linked.Token).ConfigureAwait(false);
                    }

                    if (!P2PFileReceiver.DigestMatches(actualBytes, expectedBytes))
                    {
                        hashFailed = true;
                        ReportDiagnostic($"[ FAIL ] RECV {name}: RFCOMM SHA-256 mismatch (corrupted or tampered), discarding file");
                    }
                }

                if (!hashFailed)
                {
                    finalPath = P2PFileReceiver.MoveToUniquePath(tempPath, _receivedDirectory, name);
                }
            }
        }
        catch (IOException ex) when (!linked.Token.IsCancellationRequested && File.Exists(tempPath) && P2PFileReceiver.GetResumeOffset(tempPath, size) == size)
        {
            // 本体は受信済みで、保存先への移動だけに失敗した。
            ReportDiagnostic($"[ FAIL ] RECV {name}: save failed ({DescribeException(ex)})");
        }
        finally
        {
            session.EndRfcommTransfer();
            if (finalPath != null)
            {
                if (transferId != null)
                {
                    StoreRfcommPartial(transferId, new RfcommPartial(sender, name, size, null, DateTime.UtcNow + RfcommPartialLifetime));
                }
            }
            else if (!hashFailed && transferId != null && File.Exists(tempPath))
            {
                // 再試行で続きから受けられるよう、途中までのファイルを残す (ハッシュ不一致時は壊れた一時ファイルを残さない)。
                StoreRfcommPartial(transferId, new RfcommPartial(sender, name, size, tempPath, DateTime.UtcNow + RfcommPartialLifetime));
            }
            else
            {
                P2PFileReceiver.TryDeleteFile(tempPath);
            }
        }

        await TryWriteRfcommLineAsync(connection, finalPath != null ? RfcommReplyOk : RfcommReplyFail, linked.Token).ConfigureAwait(false);
        if (finalPath != null)
        {
            // 仕様書 3.9: 受信側 PC ではカメラを起動しない。
            OnFileReceived(new FileReceivedEventArgs(session.PeerName, finalPath, name, size, wakeCamera: false, P2PLinkKind.Bluetooth));
        }
    }

    /// <summary>
    /// 本体の offset 以降を一時ファイルへ受信する (offset より後ろの残りは切り捨ててから追記)。
    /// cipher がある場合は先頭 16 バイトの試行ソルトを読み、RfcommFileCipher でチャンクごとに認証・復号して書き込む。
    /// </summary>
    private async Task<bool> ReceiveRfcommFileAsync(RfcommConnection connection, Session session, string name, long size, string tempPath, long offset,
        string? transferId, E2ee.RfcommCipher? cipher, CancellationToken token)
    {
        long received = offset;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        // D-01: 返却する finally の直前で借りる (間で例外が出ても漏らさない)。
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        byte[]? frameBuffer = cipher != null ? ArrayPool<byte>.Shared.Rent(ChunkSize + E2ee.RfcommFileChunkOverhead) : null;
        try
        {
            // 一時ファイルは受信を決めた時点の保存先に作る (途中で保存先を変えても、完了時に新しい保存先へ移す)。
            Directory.CreateDirectory(Path.GetDirectoryName(tempPath) ?? _receivedDirectory);
            var target = new FileStream(tempPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // D-04: DisposeAsync の継続も UI スレッドへ戻さない。
            await using (target.ConfigureAwait(false))
            {
                target.SetLength(offset);
                target.Seek(offset, SeekOrigin.Begin);
                long remaining = size - offset;
                int lastPercent = -1;
                long bodyStarted = Stopwatch.GetTimestamp();
                E2ee.RfcommFileCipher? fileCipher = null;
                try
                {
                    if (cipher != null && remaining > 0)
                    {
                        byte[] attemptSalt = new byte[E2ee.RfcommFileSaltSize];
                        stall.CancelAfter(DataStallTimeout);
                        await connection.Input.ReadExactlyAsync(attemptSalt, stall.Token).ConfigureAwait(false);
                        fileCipher = cipher.CreateFileReceiver(transferId, attemptSalt);
                    }

                    while (remaining > 0)
                    {
                        stall.CancelAfter(DataStallTimeout);
                        int read;
                        if (fileCipher != null && frameBuffer != null)
                        {
                            await connection.Input.ReadExactlyAsync(frameBuffer.AsMemory(0, E2ee.LengthPrefixSize), stall.Token).ConfigureAwait(false);
                            int plainLen = BinaryPrimitives.ReadInt32BigEndian(frameBuffer.AsSpan(0, E2ee.LengthPrefixSize));
                            if (plainLen <= 0 || plainLen > ChunkSize || plainLen > remaining)
                            {
                                throw new InvalidDataException("E2EE RFCOMM file chunk has an invalid length.");
                            }

                            await connection.Input.ReadExactlyAsync(frameBuffer.AsMemory(E2ee.LengthPrefixSize, plainLen + E2ee.TagSize), stall.Token).ConfigureAwait(false);
                            fileCipher.OpenChunk(
                                (ulong)received,
                                frameBuffer.AsSpan(0, E2ee.LengthPrefixSize),
                                frameBuffer.AsSpan(E2ee.LengthPrefixSize, plainLen + E2ee.TagSize),
                                buffer.AsSpan(0, plainLen));
                            read = plainLen;
                        }
                        else
                        {
                            read = await connection.Input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(ChunkSize, remaining)), stall.Token).ConfigureAwait(false);
                            if (read == 0)
                            {
                                throw new EndOfStreamException("Sender closed the RFCOMM connection early.");
                            }
                        }

                        await target.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                        session.MarkRfcommActivity();
                        remaining -= read;
                        received += read;
                        lastPercent = ReportProgress(name, received, size, outgoing: false, P2PLinkKind.Bluetooth, lastPercent);
                    }
                }
                finally
                {
                    fileCipher?.Dispose();
                }

                if (size == 0 || offset == size)
                {
                    ReportProgress(name, size, size, outgoing: false, P2PLinkKind.Bluetooth, lastPercent);
                }

                RecordBluetoothThroughput(size - offset, Stopwatch.GetElapsedTime(bodyStarted));
            }

            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (stall.IsCancellationRequested)
        {
            ReportDiagnostic($"[ FAIL ] RECV {name}: RFCOMM BODY STALLED (no data for {DataStallTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s at {received} / {size} bytes, waiting for sender retry)");
            return false;
        }
        catch (EndOfStreamException)
        {
            ReportDiagnostic($"[ FAIL ] RECV {name}: RFCOMM BODY TRUNCATED (sender closed at {received} / {size} bytes, waiting for sender retry)");
            return false;
        }
        catch (Exception ex) when (IsRfcommFailure(ex, token))
        {
            ReportDiagnostic($"[ FAIL ] RECV {name}: RFCOMM BODY failed at {received} / {size} bytes ({DescribeException(ex)}, waiting for sender retry)");
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (frameBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(frameBuffer);
            }
        }
    }

    /// <summary>TEXT / IMAGE (FileName なし) のクリップボード同期を受信する。接続中の相手からのみ受け付ける。</summary>
    private async Task HandleRfcommClipboardAsync(RfcommConnection connection, string sender, P2PClipboardKind kind, long size, CancellationToken token)
    {
        // クリップボード共有が OFF の間は、本体を読まずに拒否を返して破棄する (1 接続 = 1 操作のため、この接続は呼び出し側で閉じる)。
        if (!FeatureFlags.EnableClipboardShare || !_clipboardShareEnabled)
        {
            ReportDiagnostic($"[ INFO ] CLIPBOARD from {sender} via RFCOMM dropped (clipboard share disabled)");
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        Session? session = GetBluetoothSession(sender, connection.RemoteAddress);
        E2ee.RfcommCipher? cipher = session != null ? GetRfcommCipher(session) : null;
        long limit = (kind == P2PClipboardKind.Text ? MaxClipboardTextBytes : MaxClipboardImageBytes) + (cipher != null ? E2ee.RfcommSealOverhead : 0);
        if (session == null || size <= 0 || size > limit)
        {
            ReportDiagnostic($"[ WARN ] CLIPBOARD from {sender} via RFCOMM rejected");
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        byte[] data = new byte[size];
        using (var stall = CancellationTokenSource.CreateLinkedTokenSource(token, session.Cts.Token))
        {
            stall.CancelAfter(DataStallTimeout);
            await connection.Input.ReadExactlyAsync(data, stall.Token).ConfigureAwait(false);
        }

        if (cipher != null)
        {
            // V-07: 鍵交換を済ませた相手の本体は封じてある (用途 = TEXT / IMAGE)。開けなければ受け取らない。
            try
            {
                data = cipher.Open(kind == P2PClipboardKind.Text ? RfcommTypeText : RfcommTypeImage, data);
            }
            catch (InvalidDataException ex)
            {
                ReportDiagnostic($"[ WARN ] CLIPBOARD from {sender} via RFCOMM rejected ({ex.Message})");
                await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                return;
            }
        }

        await TryWriteRfcommLineAsync(connection, RfcommReplyOk, token).ConfigureAwait(false);
        if (kind == P2PClipboardKind.Text)
        {
            string text = Encoding.UTF8.GetString(data);
            if (text.Length is > 0 and <= MaxClipboardTextChars)
            {
                ClipboardReceived?.Invoke(new P2PClipboardData(session.PeerName, P2PClipboardKind.Text, text, null));
            }
        }
        else
        {
            ClipboardReceived?.Invoke(new P2PClipboardData(session.PeerName, P2PClipboardKind.Image, null, data));
        }
    }

    /// <summary>HANDOFF_URL / HANDOFF_TEXT のワンアクション・ハンドオフを受信する (E2EE 復号 + 再検証)。</summary>
    private async Task HandleRfcommHandoffAsync(RfcommConnection connection, string sender, bool requestedUrl, long size, CancellationToken token)
    {
        Session? session = GetBluetoothSession(sender, connection.RemoteAddress);
        E2ee.RfcommCipher? cipher = session != null ? GetRfcommCipher(session) : null;
        long limit = MaxClipboardTextBytes + (cipher != null ? E2ee.RfcommSealOverhead : 0);
        if (session == null || size <= 0 || size > limit)
        {
            ReportDiagnostic($"[ WARN ] HANDOFF from {sender} via RFCOMM rejected");
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        byte[] data = new byte[size];
        using (var stall = CancellationTokenSource.CreateLinkedTokenSource(token, session.Cts.Token))
        {
            stall.CancelAfter(DataStallTimeout);
            await connection.Input.ReadExactlyAsync(data, stall.Token).ConfigureAwait(false);
        }

        if (cipher != null)
        {
            try
            {
                data = cipher.Open(requestedUrl ? RfcommTypeHandoffUrl : RfcommTypeHandoffText, data);
            }
            catch (InvalidDataException ex)
            {
                ReportDiagnostic($"[ WARN ] HANDOFF from {sender} via RFCOMM rejected ({ex.Message})");
                await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                return;
            }
        }

        await TryWriteRfcommLineAsync(connection, RfcommReplyOk, token).ConfigureAwait(false);
        string text = Encoding.UTF8.GetString(data);
        DispatchReceivedHandoff(session, requestedUrl, text);
    }

    /// <summary>相手からの DISCONNECT: Bluetooth 経路の接続を閉じて "OK" を返す。</summary>
    private async Task HandleRfcommDisconnectAsync(RfcommConnection connection, string sender, CancellationToken token)
    {
        Session? session = GetBluetoothSession(sender, connection.RemoteAddress);
        await TryWriteRfcommLineAsync(connection, RfcommReplyOk, token).ConfigureAwait(false);
        if (session != null)
        {
            // 相手ユーザーが切断した: こちらから勝手に再接続しないよう自動リンクを一時停止する。
            SuspendAutoLink(sender, connection.RemoteAddress != 0 ? connection.RemoteAddress : FindPeerBluetoothAddress(sender), "peer disconnected");
            CloseSession(session, $"[ INFO ] LINK closed by {sender}");
        }
    }

    // ==================================================================
    // RFCOMM 共通
    // ==================================================================

    /// <summary>
    /// RFCOMM の要求のヘッダー (JSON 1 行) を書く。sessionToken を省くと、CONNECT_REQ 以外は今のセッションの RFCOMM セッション トークンを付ける
    /// (V-02)。upgradeToken / upgradeAddress は LAN_REQ / WFD_REQ / WFD_LISTEN_REQ の昇格の照合用 (V-03)。keyExchange は CONNECT_REQ の鍵交換の行。
    /// V-07: CONNECT_REQ 以外で RFCOMM の暗号 (cipher を省くと今のセッションの暗号) があれば、ヘッダー全体を封じて Sealed に入れ、
    /// 外側には App / SenderName / Type だけを平文で残す (トークン / IPv4 / ファイル名を平文で流さない)。
    /// </summary>
    private async Task WriteRfcommHeaderAsync(RfcommConnection connection, string type, string? fileName, long totalBytes, CancellationToken token,
        string? transferId = null, string? sessionToken = null, string? upgradeToken = null, string? upgradeAddress = null,
        string? keyExchange = null, E2ee.RfcommCipher? cipher = null, string? sha256 = null, bool encryptedBody = false,
        bool sasSupported = false, string? identityPublicKey = null, string? identitySignature = null)
    {
        bool connectRequest = type == RfcommTypeConnectReq;
        string? headerToken = sessionToken ?? (connectRequest ? null : CurrentRfcommToken());
        E2ee.RfcommCipher? sealer = connectRequest ? null : cipher ?? CurrentRfcommCipher();
        string line = P2PWireProtocol.BuildRfcommHeaderLine(_machineName, type, fileName, totalBytes, transferId,
            headerToken, upgradeToken, upgradeAddress, keyExchange, sealer, sha256, encryptedBody, sasSupported, identityPublicKey, identitySignature);
        await connection.WriteLineAsync(line, token).ConfigureAwait(false);
    }

    /// <summary>
    /// V-07: 受け取ったヘッダー (CONNECT_REQ 以外) を開く。今のセッションの相手 (同じ名前) が RFCOMM の暗号を持っていれば、Sealed を開いて
    /// 中のヘッダーを返す (封じていない / 開けない / 外側と中身の Type か送り手が違えば null と理由)。暗号を持たない (旧版の相手 /
    /// セッションの外) なら、そのまま返す (Sealed 付きは断る)。
    /// </summary>
    private RfcommHeader? OpenRfcommHeader(RfcommHeader header, string sender, out string failure)
    {
        E2ee.RfcommCipher? cipher;
        lock (_sessionGate)
        {
            Session? session = _session;
            cipher = session != null && P2PWireProtocol.NamesMatch(session.PeerName, sender) ? session.RfcommCipher : null;
        }

        return P2PWireProtocol.OpenRfcommHeader(header, sender, cipher, out failure);
    }

    /// <summary>今のセッションの RFCOMM の暗号 (無ければ null)。</summary>
    private E2ee.RfcommCipher? CurrentRfcommCipher()
    {
        lock (_sessionGate)
        {
            return _session?.RfcommCipher;
        }
    }

    /// <summary>指定のセッションの RFCOMM の暗号 (無ければ null)。</summary>
    private E2ee.RfcommCipher? GetRfcommCipher(Session session)
    {
        lock (_sessionGate)
        {
            return session.RfcommCipher;
        }
    }

    private static async Task<string?> ReadRfcommLineWithTimeoutAsync(RfcommConnection connection, TimeSpan timeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        try
        {
            return await connection.ReadLineAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // 時間切れ。WinRT 側の中断 (cts 未発火の OperationCanceledException) は呼び出し元へ伝える。
            return null;
        }
    }

    private static async Task TryWriteRfcommLineAsync(RfcommConnection connection, string line, CancellationToken token)
    {
        try
        {
            await connection.WriteLineAsync(line, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or COMException or ObjectDisposedException)
        {
            // 相手が既に切断している。
        }
    }

    private static bool IsImageFileName(string fileName)
    {
        string extension = Path.GetExtension(fileName);
        for (int i = 0; i < s_imageExtensions.Length; i++)
        {
            if (string.Equals(extension, s_imageExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>受信ソケットの相手 Bluetooth アドレス (RemoteHostName の "(XX:XX:XX:XX:XX:XX)" 形式)。解析できなければ 0。</summary>
    private static ulong ParseBluetoothHostName(StreamSocket socket)
    {
        HostName? host;
        try
        {
            host = socket.Information.RemoteHostName;
        }
        catch (COMException)
        {
            return 0;
        }

        string raw = host?.RawName ?? "";
        ulong value = 0;
        int digits = 0;
        foreach (char c in raw)
        {
            int nibble = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1,
            };
            if (nibble < 0)
            {
                continue;
            }

            value = (value << 4) | (uint)nibble;
            digits++;
        }

        return digits == 12 ? value : 0;
    }

    private enum RfcommRequestResult
    {
        Approved,
        /// <summary>承認され、要求側が送ったセッション トークンを相手も保存した ("APPROVED:TOKEN")。</summary>
        ApprovedWithToken,
        /// <summary>V-07: 承認され、RFCOMM の鍵交換も済んだ ("APPROVED:SECURE:...")。セッション トークンは導出した値。</summary>
        ApprovedSecure,
        Rejected,
        Busy,
        NoReply,
        Unreachable,
    }

    private readonly record struct WarmupBackoff(DateTime NextAttemptUtc, int Failures);

    /// <summary>事前解決した RFCOMM エンドポイント。BluetoothDevice / RfcommDeviceService をキャッシュの寿命で保持する。</summary>
    private sealed class RfcommEndpoint : IDisposable
    {
        private readonly BluetoothDevice _device;
        private readonly RfcommDeviceService _service;
        private int _disposed;

        public RfcommEndpoint(BluetoothDevice device, RfcommDeviceService service)
        {
            _device = device;
            _service = service;
            Host = service.ConnectionHostName;
            ServiceName = service.ConnectionServiceName;
            IsPaired = ReadIsPaired(device);
        }

        public HostName Host { get; }

        /// <summary>OS でペアリング済みの相手か (V-07: 認証付きの暗号化を先に試す)。解決した時点の値。</summary>
        public bool IsPaired { get; }

        private static bool ReadIsPaired(BluetoothDevice device)
        {
            try
            {
                return device.DeviceInformation?.Pairing?.IsPaired == true;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        public string ServiceName { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _service.Dispose();
            _device.Dispose();
        }
    }

    /// <summary>
    /// 1 回の操作の RFCOMM 接続。ヘッダー行は 1 バイトずつ読んで本体を先読みしない。
    /// クライアント側で取得した BluetoothDevice / RfcommDeviceService は接続と同じ寿命で保持し、Dispose で解放する。
    /// </summary>
    private sealed class RfcommConnection : IDisposable
    {
        private readonly StreamSocket _socket;
        private readonly BluetoothDevice? _device;
        private readonly RfcommDeviceService? _service;
        private readonly byte[] _lineBuffer = new byte[MaxRfcommHeaderBytes];
        private SemaphoreSlim? _releaseOnDispose;
        private int _disposed;

        public RfcommConnection(StreamSocket socket, BluetoothDevice? device, RfcommDeviceService? service, ulong remoteAddress)
        {
            _socket = socket;
            _device = device;
            _service = service;
            RemoteAddress = remoteAddress;
            Input = socket.InputStream.AsStreamForRead(ChunkSize);
            Output = socket.OutputStream.AsStreamForWrite(ChunkSize);
        }

        public Stream Input { get; }

        public Stream Output { get; }

        /// <summary>相手の Public Bluetooth アドレス (不明なら 0)。</summary>
        public ulong RemoteAddress { get; }

        /// <summary>UTF-8 の 1 行 (LF 区切り、CR は除去) を読む。行の前に切断された場合は null。</summary>
        public async Task<string?> ReadLineAsync(CancellationToken token)
        {
            int length = 0;
            while (true)
            {
                int read = await Input.ReadAsync(_lineBuffer.AsMemory(length, 1), token).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                if (_lineBuffer[length] == (byte)'\n')
                {
                    int end = length > 0 && _lineBuffer[length - 1] == (byte)'\r' ? length - 1 : length;
                    return Encoding.UTF8.GetString(_lineBuffer, 0, end);
                }

                length++;
                if (length >= _lineBuffer.Length)
                {
                    throw new InvalidDataException("RFCOMM line too long.");
                }
            }
        }

        /// <summary>Dispose 時に 1 回だけ解放するゲート (送信側の接続を 1 本ずつにするため)。</summary>
        public void ReleaseOnDispose(SemaphoreSlim gate)
        {
            _releaseOnDispose = gate;
        }

        public async Task WriteLineAsync(string line, CancellationToken token)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            await Output.WriteAsync(bytes, token).ConfigureAwait(false);
            await Output.FlushAsync(token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                Output.Dispose();
            }
            catch (Exception ex) when (ex is IOException or COMException or ObjectDisposedException)
            {
                // 相手が先に切断しており未送信分を書き出せない。
            }

            try
            {
                Input.Dispose();
            }
            catch (Exception ex) when (ex is IOException or COMException or ObjectDisposedException)
            {
                // 既に切断済み。
            }

            _socket.Dispose();
            _service?.Dispose();
            _device?.Dispose();
            _releaseOnDispose?.Release();
        }
    }
}
