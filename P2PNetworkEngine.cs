using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace _1210M14R10;

/// <summary>ハイブリッド接続ステートマシン (仕様書 5.3)。Connecting は承認後に経路 (LAN TCP / Bluetooth RFCOMM) を確立中。</summary>
public enum P2PConnectionState
{
    Idle,
    Requesting,
    WaitingApproval,
    Connecting,
    Connected,
}

/// <summary>接続時の役割。要求側は Client、承認側は GroupOwner に固定する (仕様書 5.3 競合防止)。</summary>
public enum P2PRole
{
    None,
    Client,
    GroupOwner,
}

/// <summary>
/// セッションがデータに使用している経路 (優先順位 Lan &gt; WiFiDirect &gt; Bluetooth)。
/// 接続は常に Bluetooth (RFCOMM) で始まり、その後 RFCOMM の Out-of-Band の合図で Lan / WiFiDirect へ切り替わる。
/// Bluetooth は操作ごとに RFCOMM ソケットを張る (常時接続の制御チャネルを持たない)。
/// Lan / WiFiDirect は TCP 50055 / 50056 を使い、切れた場合は Bluetooth へ切り戻す。
/// </summary>
public enum P2PLinkKind
{
    None,
    Lan,
    Bluetooth,
    WiFiDirect,
}

public enum P2PApprovalKind
{
    Connection,
    File,
    HotSync,
}

public enum P2PClipboardKind
{
    Text,
    Image,
}

public enum HotSyncDirection
{
    Same,
    LocalNewer,
    RemoteNewer,
    LocalOnly,
    RemoteOnly,
    /// <summary>ハッシュは異なるが更新日時が許容誤差内で同じ。自動同期しない。</summary>
    Conflict,
}

[Flags]
public enum PeerSource
{
    None = 0,
    Ble = 1,
    Udp = 2,
    /// <summary>Windows にペアリング済みの PC (bthprops.cpl の BluetoothFindFirstDevice で列挙)。タイムアウトで消去しない。</summary>
    Paired = 4,
}

public enum NicKind
{
    WiFiDirect = 0,
    Wireless = 1,
    Ethernet = 2,
    Other = 3,
}

/// <summary>仮想 NIC 除外フィルタを通過したローカル IPv4 インターフェース。</summary>
public sealed record LocalNic(
    string Id,
    string Name,
    string Description,
    NicKind Kind,
    IPAddress Address,
    IPAddress Mask,
    IPAddress Broadcast);

/// <summary>
/// 近接ピア。BLE / UDP / ペアリング済み一覧の情報をマージして保持する。
/// BluetoothAddress は BLE ペイロードで交換した相手の Public Bluetooth アドレス (RFCOMM の接続先。不明なら 0)。
/// </summary>
public sealed record PeerInfo(
    string MachineName,
    IPAddress? Address,
    ulong BluetoothAddress,
    short Rssi,
    byte Status,
    PeerSource Sources,
    DateTime LastSeenUtc,
    DateTime LastUdpSeenUtc)
{
    // 検出時刻は受信ごとに更新されるため、レコードを作り直さずに上書きできるよう可変の ticks で保持する
    // (UDP 受信ループのアロケーション回避。表示用の値が変わった時だけ with で新インスタンスを作る)。
    private long _lastSeenTicks = LastSeenUtc.Ticks;
    private long _lastUdpSeenTicks = LastUdpSeenUtc.Ticks;

    public DateTime LastSeenUtc
    {
        get => new(Volatile.Read(ref _lastSeenTicks), DateTimeKind.Utc);
        init => _lastSeenTicks = value.Ticks;
    }

    public DateTime LastUdpSeenUtc
    {
        get => new(Volatile.Read(ref _lastUdpSeenTicks), DateTimeKind.Utc);
        init => _lastUdpSeenTicks = value.Ticks;
    }

    /// <summary>表示内容が変わらない UDP 再受信時に検出時刻だけを更新する。</summary>
    internal void TouchUdp(DateTime nowUtc)
    {
        Volatile.Write(ref _lastSeenTicks, nowUtc.Ticks);
        Volatile.Write(ref _lastUdpSeenTicks, nowUtc.Ticks);
    }

    public string DisplayLine
    {
        get
        {
            string source = (Sources & (PeerSource.Ble | PeerSource.Udp)) switch
            {
                PeerSource.Ble | PeerSource.Udp => "BLE+UDP",
                PeerSource.Ble => "BLE    ",
                PeerSource.Udp => "UDP    ",
                _ => (Sources & PeerSource.Paired) != 0 ? "PAIRED " : "-      ",
            };
            string address = Address?.ToString() ??
                             (BluetoothAddress != 0 ? "BLE:" + BluetoothAddress.ToString("X12", CultureInfo.InvariantCulture) : "-");
            string rssi = (Sources & PeerSource.Ble) != 0 ? Rssi.ToString("0", CultureInfo.InvariantCulture) + " dBm" : "";
            return $"● {MachineName,-15} {source} {address,-16} {rssi}";
        }
    }
}

/// <summary>
/// 受信側ユーザーに提示する承認要求 (接続 / ファイル / HotSync)。
/// Accept / Reject のいずれか、または期限切れで 1 回だけ完了する。UI は Completion を待って表示を閉じる。
/// </summary>
public sealed class P2PApprovalRequest
{
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal P2PApprovalRequest(P2PApprovalKind kind, string peerName, string? fileName, long fileSize, TimeSpan timeout)
    {
        Kind = kind;
        PeerName = peerName;
        FileName = fileName;
        FileSize = fileSize;
        ExpiresUtc = DateTime.UtcNow + timeout;
    }

    public P2PApprovalKind Kind { get; }
    public string PeerName { get; }
    public string? FileName { get; }
    public long FileSize { get; }
    public DateTime ExpiresUtc { get; }
    public bool IsCompleted => _completion.Task.IsCompleted;

    /// <summary>承認結果 (true: 承認)。期限切れ・相手の取り消し・切断時は false で完了する。</summary>
    public Task<bool> Completion => _completion.Task;

    public void Accept() => _completion.TrySetResult(true);

    public void Reject() => _completion.TrySetResult(false);

    internal async Task<bool> WaitAsync(CancellationToken token)
    {
        TimeSpan remaining = ExpiresUtc - DateTime.UtcNow;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        try
        {
            return await _completion.Task.WaitAsync(remaining, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Reject();
            // 期限と同時に Accept された場合はその結果を優先する。
            return await _completion.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Reject();
            throw;
        }
    }
}

/// <summary>ファイル受信完了通知。</summary>
public sealed class FileReceivedEventArgs : EventArgs
{
    public FileReceivedEventArgs(string peerName, string filePath, string originalName, long size, bool wakeCamera, P2PLinkKind route)
    {
        PeerName = peerName;
        FilePath = filePath;
        OriginalName = originalName;
        Size = size;
        WakeCamera = wakeCamera;
        Route = route;
    }

    /// <summary>受信に使った経路 (LAN TCP / Wi-Fi Direct / Bluetooth RFCOMM)。</summary>
    public P2PLinkKind Route { get; }

    public string PeerName { get; }
    /// <summary>received_files 内の保存先 (リネーム後) の絶対パス。</summary>
    public string FilePath { get; }
    /// <summary>送信側が通知したファイル名。</summary>
    public string OriginalName { get; }
    public long Size { get; }
    /// <summary>仕様書 3.9 片側カメラ起動の原則。受信側では常に false。</summary>
    public bool WakeCamera { get; }
}

/// <summary>送受信の進捗。Route は使用中の経路 (LAN TCP / Wi-Fi Direct / Bluetooth RFCOMM)。</summary>
public sealed record TransferProgress(string FileName, long Transferred, long Total, bool Outgoing, P2PLinkKind Route);

/// <summary>送信 1 件の結果 (成否、使用した経路、サイズ、所要時間)。</summary>
/// <summary>送信 1 件の結果。Detail は失敗の理由をステータス欄にそのまま出す時の文言 (大きなファイルの送信中止など。無ければ null)。</summary>
public sealed record TransferResult(string FileName, bool Success, P2PLinkKind Route, long Bytes, TimeSpan Elapsed, string? Detail = null,
    TransferFailureKind FailureKind = TransferFailureKind.None);

/// <summary>送信の失敗の分類 (画面の診断カードで理由と対処を選ぶため)。</summary>
public enum TransferFailureKind
{
    /// <summary>成功 / 分類なし (Detail の文言で判断する従来の経路)。</summary>
    None,
    /// <summary>相手が時間内に受信の開始 (FILE_ACK) を返さなかった (相手のアプリが応答しない / 制御ポートのブロック)。</summary>
    OfferTimeout,
    /// <summary>相手のデータポート (TCP 50056) に接続できなかった (相手のファイアウォールの可能性が高い)。</summary>
    DataPortUnreachable,
    /// <summary>データは送り終えたが、受信完了の応答 (FILE_DONE) が時間内に届かなかった (相手の保存処理の遅れ / 経路の切断)。</summary>
    CompletionTimeout,
    /// <summary>転送中に Wi-Fi Direct / LAN の経路が切れた。</summary>
    PathBroken,
}

public sealed record P2PClipboardData(string PeerName, P2PClipboardKind Kind, string? Text, byte[]? PngBytes);

/// <summary>HotSync 対象ファイルの照合情報 (仕様書 5.5)。</summary>
public sealed record HotSyncEntry(string FileName, string Sha256, DateTime LastWriteUtc, long Size);

public sealed record HotSyncDifference(string FileName, HotSyncDirection Direction, HotSyncEntry? Local, HotSyncEntry? Remote);

/// <summary>
/// 近接 P2P エンジン (仕様書 5 章)。
/// - 物理 NIC 最優先取得と仮想 NIC の徹底排除 (5.2)
/// - BLE Advertisement の発信 / 受信 (カンパニー ID 0x1210, ペイロード 20 バイト以内) (5.1)
/// - UDP 50057 ローカルブロードキャスト相互発見 (0.5 秒周期) (5.1)
/// - ピア表の管理 (BLE / UDP / ペアリング済み PC のマージ、タイムアウト消去)
/// - 接続ステートマシンと役割固定 (要求側 = Client / 承認側 = GroupOwner) (5.3)
/// - 接続要求と承認は Bluetooth Classic (RFCOMM) だけで行う (LAN TCP / UDP は接続に使わない。P2PNetworkEngine.Bluetooth.cs)
/// - 接続後のデータ経路は LAN TCP (届けば) &gt; Wi-Fi Direct (P2PNetworkEngine.WiFiDirect.cs) &gt; RFCOMM の順に切り替える
///   (LAN / Wi-Fi Direct では TCP 50055 制御 (UTF-8 行指向) / TCP 50056 データ (64KB チャンク) を使う) (5.4)
/// - クリップボード同期、HotSync 照合 / 転送 (5.5。HotSync は LAN / Wi-Fi Direct 経路のみ)
/// イベントはスレッドプールから発火するため、UI 側で Dispatcher へ戻すこと。
/// </summary>
public sealed partial class P2PNetworkEngine : IDisposable
{
    public const int DiscoveryPort = 50057;
    public const int BlePayloadLimit = 20;
    public const byte ProtocolVersion = 1;
    public const int ChunkSize = 65536;
    public const string ReceivedFolderName = "received_files";
    /// <summary>
    /// TCP 50056 のデータ接続の送受信ソケット バッファ (4 MB)。接続直後や無線の再送バーストで ACK が遅れた時に送信が止まり、
    /// TCP ウィンドウが縮んだまま転送が低速に落ち込むのを防ぐ。安定モード (Stable10M) と省電力 / Bluetooth のみの経路で使う。
    /// </summary>
    private const int StableSocketBufferSize = 4 * 1024 * 1024;
    /// <summary>超高速ターボ (Turbo20M) のデータ接続の送受信ソケット バッファ (8 MB)。</summary>
    private const int TurboSocketBufferSize = 8 * 1024 * 1024;
    /// <summary>
    /// 安定モードの送受信パイプラインで溜めておける 64KB チャンクの数 (16 個 = 1 MiB)。キューを深くしすぎて
    /// 詰まった分がまとめて失われる (バッファブローティング) と急減速するため、10-15 MB/s を息継ぎなく保てる深さに留める。
    /// </summary>
    private const int StablePipelineDepth = 16;
    /// <summary>超高速ターボの送受信パイプラインの深さ (64 個 = 4 MiB)。ディスクの一時的な遅れの間もソケットを止めない。</summary>
    private const int TurboPipelineDepth = 64;
    /// <summary>送信側でチャネルに溜まった暗号化フレームを一括でソケットへ書き込む最大数 (最大 8 フレーム = 約 512 KB)。</summary>
    private const int SendBatchMaxFrames = 8;
    private const int MaxFrameBytes = ChunkSize + E2ee.FrameOverhead;
    private const int SendBatchBufferSize = SendBatchMaxFrames * MaxFrameBytes;
    /// <summary>受信側でチャネルに溜まったチャンクをまとめてディスクへ書く時の上限 (1 MiB = 64KB x 16)。チャンクの大きさ (ChunkSize) は変えない。</summary>
    private const int ReceiveBatchWriteBytes = 16 * ChunkSize;

    private const string DiscoveryMagic = "M14R10";
    private const string DiscoveryHello = "HELLO";
    private const int DiscoveryReceiveBufferSize = 512;
    // BLE ペイロード: [版 / 状態 1][Public Bluetooth アドレス 6][PC 名長 1][PC 名 12 以内] = 20 バイト以内
    private const int BleHeaderSize = 8;
    private const int BleAddressOffset = 1;
    private const int BleAddressLength = 6;
    private const int BleNameLengthOffset = 7;
    private const int BleNameLimit = BlePayloadLimit - BleHeaderSize;
    /// <summary>BLE ペイロード形式の版 (Public Bluetooth アドレス交換 = 4)。UDP の版 (ProtocolVersion) とは独立。</summary>
    private const byte BleProtocolVersion = 4;
    private const int MaxDiscoveryNameBytes = 128;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private const int RssiChangeThreshold = 6;

    // 制御プロトコル (仕様書 5.4)。FILE_DONE / FILE_FAIL / FILE_NAK / CONNECT_BUSY / HOTSYNC_INFO /
    // DISCONNECT は拒否・完了確認・切断通知のための補助コマンド。
    // TCP の CONNECT_REQ / CONNECT_ACK は、Bluetooth RFCOMM で接続完了した後のデータ経路の切り替え (LAN / Wi-Fi Direct) にだけ使う。
    private const string CmdConnectReq = "CONNECT_REQ:";
    private const string CmdConnectAck = "CONNECT_ACK";
    private const string CmdConnectBusy = "CONNECT_BUSY";
    private const string CmdFileStart = "FILE_START:";
    private const string CmdFileAck = "FILE_ACK";
    private const string CmdFileNak = "FILE_NAK";
    private const string CmdFileDone = "FILE_DONE";
    private const string CmdFileFail = "FILE_FAIL";
    private const string CmdClipboardSync = "CLIPBOARD_SYNC:";
    private const string CmdHotSyncCheck = "HOTSYNC_CHECK:";
    private const string CmdHotSyncInfo = "HOTSYNC_INFO:";
    private const string CmdHotSyncTrigger = "HOTSYNC_TRIGGER:";
    private const string CmdDisconnect = "DISCONNECT";
    private const string ClipboardKindText = "TEXT";
    private const string ClipboardKindImage = "IMAGE";

    private const int Sha256Length = P2PFileReceiver.Sha256Length;
    private const int MaxClipboardTextChars = 1_000_000;
    private const int MaxClipboardImageBytes = 8 * 1024 * 1024;
    private const long MaxHotSyncFileBytes = P2PWireProtocol.MaxHotSyncFileBytes;

    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(10);
    /// <summary>
    /// Bluetooth 経路で接続中の相手は、BLE が途絶えても RFCOMM の転送中、またはこの時間以内に RFCOMM で通信できていれば消去しない。
    /// RFCOMM の大きな転送や Wi-Fi Direct の探索中は同じ無線チップの BLE スキャンが止まりがちで、10 秒の途絶だけで
    /// 接続を閉じると送信中の RFCOMM まで打ち切ってしまうため (受信側で RFCOMM BODY TRUNCATED になっていた)。
    /// </summary>
    private static readonly TimeSpan RfcommLinkGrace = TimeSpan.FromSeconds(30);
    /// <summary>
    /// データ経路の切り替え (Wi-Fi Direct への昇格の試行 / 受付) が終わってから、BLE が途絶えても Bluetooth 経路の接続を閉じない期間。
    /// 相手側は受付期間 (WfdUpgradeWindow) いっぱいまで Wi-Fi Direct の探索 / 再試行を続けることがあるため、その長さに RfcommLinkGrace を足す。
    /// partial クラスの別ファイルの静的フィールドに依存するため、初期化順に左右されないようプロパティで求める。
    /// </summary>
    private static TimeSpan DataPathSwitchLinkGrace => WfdUpgradeWindow + RfcommLinkGrace;
    /// <summary>UDP 探索を行わない時のピアのタイムアウト確認間隔 (PeerTimeout の半分)。</summary>
    private static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(5);
    /// <summary>拒否した相手からの接続要求を無視する時間 (相手の承認待ち上限と同じ)。</summary>
    private static readonly TimeSpan RejectCooldown = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ReplyMargin = TimeSpan.FromSeconds(15);
    /// <summary>データ経路を LAN TCP へ切り替える時の TCP 接続の上限。超過 / 拒否時は Wi-Fi Direct を試す。</summary>
    private static readonly TimeSpan LanConnectTimeout = TimeSpan.FromMilliseconds(1500);
    /// <summary>
    /// LAN TCP への昇格 (TryUpgradeToLanAsync) の TCP 50055 の接続の上限。最初の SYN が 1 回失われても (Wi-Fi の省電力からの復帰 /
    /// ARP の解決待ち) 再送の SYN で届くよう、Wi-Fi Direct の制御チャネル用の LanConnectTimeout (1.5 秒) より長くする
    /// (2026-11-11 ユーザー指示: LAN が使える環境で不必要に Wi-Fi Direct へ落とさない)。
    /// </summary>
    private static readonly TimeSpan LanUpgradeConnectTimeout = TimeSpan.FromMilliseconds(2500);
    /// <summary>
    /// TCP のデータ転送の間 BLE の発信と受信を休ませる (BeginTransferRadioFocus) ファイルの大きさの下限 (1 MiB)。
    /// これより小さい転送は 1 秒もかからず、BLE の停止 / 再開の切り替えの方が無線の負担になるため対象にしない。
    /// </summary>
    private const long TransferRadioFocusMinBytes = 1024L * 1024;
    /// <summary>承認側が LAN_REQ の後に TCP 50055 での切り替えを受け付ける期間。</summary>
    private static readonly TimeSpan LanUpgradeWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DataConnectWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DataStallTimeout = TimeSpan.FromSeconds(30);
    /// <summary>
    /// V-10: データ接続を受け付けてから、ソルトと認証フレームが届くまでの上限。届かない / 照合できない接続はその接続だけを閉じ、
    /// 承認済みのオファー (PendingIncoming) は残す (同じ IP を名乗る第三者が先に接続しても正規の送信を妨げない)。
    /// </summary>
    private static readonly TimeSpan DataAuthTimeout = TimeSpan.FromSeconds(10);
    /// <summary>V-10: データの待ち受けの backlog (認証前の接続が並んでも正規の接続が受け付けられるよう 1 より大きくする)。</summary>
    private const int DataListenBacklog = 8;
    /// <summary>V-10: 同時に認証を待つデータ接続の上限 (超えた接続は即座に閉じる)。</summary>
    private const int MaxPendingDataAuth = 8;
    /// <summary>V-10: データ接続の認証フレームの平文 ("DATA1" + ファイルの大きさ 8 バイト、ビッグエンディアン)。</summary>
    private static readonly byte[] s_dataAuthMagic = Encoding.ASCII.GetBytes("DATA1");
    private static int DataAuthPlainSize => s_dataAuthMagic.Length + sizeof(long);
    /// <summary>
    /// 受信完了の応答 (FILE_DONE) を待つ時間の、大きさに応じた上乗せの基準 (受信側が残りを受け取り、SHA-256 を検証し、ファイルを閉じて
    /// 移すまでの時間。遅い HDD でも足りるよう 8 MiB/s で見積もる) と上限。2026-11-09: 動画 (数 GB) の送信で、受信側の保存が終わる前に
    /// 固定 30 秒で「no response」と判断して経路の切断扱いにしていたため。
    /// </summary>
    private const double CompletionAllowanceBytesPerSecond = 8.0 * 1024 * 1024;
    private static readonly TimeSpan CompletionTimeoutMax = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DisconnectNotifyTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HotSyncClockTolerance = TimeSpan.FromSeconds(2);

    /// <summary>HotSync 対象 (仕様書 5.5)。このホワイトリスト以外は上書きしない。</summary>
    // HotSync の対象一覧は P2PWireProtocol.HotSyncFiles (settings.json だけ。2026-11-09 セキュリティ修正)。

    private readonly string _machineName = Environment.MachineName;
    private readonly byte[] _machineNameBytes = Encoding.UTF8.GetBytes(Environment.MachineName);
    // 拒否した相手と、その相手からの接続要求を無視する期限。_rejectGate で保護する。
    private readonly object _rejectGate = new();
    private string? _rejectTarget;
    private DateTime _rejectCooldownUntil;
    private readonly ushort _companyId;
    private readonly TimeSpan _bleRefreshInterval;
    private readonly uint _wifiDirectNetwork;
    private readonly uint _wifiDirectMask;
    /// <summary>settings.json の wifi_direct_enabled (false なら Wi-Fi Direct への昇格を行わない)。</summary>
    // 設定画面の [ 保存 ] で ApplyRouteSettings が書き換える (起動後も反映する)。
    private bool _wifiDirectEnabled;
    /// <summary>settings.json の wifi_direct_ssid_prefix (自律 GroupOwner の Legacy SSID の接頭辞)。</summary>
    private readonly string _wifiDirectSsidPrefix;
    /// <summary>
    /// settings.json の allow_lan_path。false (既定) なら通常の LAN を使わない:
    /// UDP 50057 の探索を行わず、Wi-Fi Direct サブネット以外の IPv4 との TCP (送受信とも) を行わない。
    /// </summary>
    private readonly bool _allowLanPath;
    // UDP 探索を行わない時に、ピアのタイムアウト消去だけを行うワンショット再装填タイマー (ピアが居る間だけ動かす)。
    private Timer? _pruneTimer;
    private int _pruneTimerArmed;
    private readonly int _controlPort;
    private readonly int _dataPort;
    // 利用者のデータ (received_files\, trusted_peers.json, settings.json) のフォルダ (AppPaths.DataDirectory)。
    private readonly string _dataDirectory = AppPaths.DataDirectory;
    // 受信ファイルの保存先 (receive.save_directory。設定画面から実行中に変えられる)。転送ごとに読む。
    private volatile string _receivedDirectory;

    private readonly object _peerGate = new();
    private readonly Dictionary<string, PeerInfo> _peers = new(StringComparer.OrdinalIgnoreCase);
    // UDP 受信時に string を生成せず ReadOnlySpan<char> の PC 名で引くための代替キー参照。
    private readonly Dictionary<string, PeerInfo>.AlternateLookup<ReadOnlySpan<char>> _peerLookup;
    // D-05: スリープへ入る途中 (PBT_APMSUSPEND から復帰まで) は自動リンクを始めない。
    private int _systemSuspended;
    // D-05: 復帰後の作り直しの実行中 (同時に 1 回だけ)。
    private int _resumeInProgress;
    private readonly List<PeerInfo> _expiredScratch = new();
    private readonly List<PeerInfo> _demotedScratch = new();

    private readonly object _nicGate = new();
    private LocalNic[] _nics = Array.Empty<LocalNic>();
    private DiscoveryTarget[] _targets = Array.Empty<DiscoveryTarget>();
    // 自 PC の IPv4 (ビッグエンディアン uint)。受信元の自己判定を IPAddress 生成なしで行う。
    private HashSet<uint> _localIPv4 = new();
    // Wi-Fi Direct アダプタとは別に保持する物理 Wi-Fi / Ethernet の NIC と IPv4 (HELLO と LAN_READY で相手へ伝える)。
    private LocalNic? _lanNic;
    private uint _lanAddressValue;

    private readonly object _bleGate = new();
    private BluetoothLEAdvertisementPublisher? _publisher;
    private BluetoothLEAdvertisementWatcher? _watcher;
    private string _publisherStatus = "OFF";
    private string _watcherStatus = "OFF";

    private readonly object _sessionGate = new();
    private Session? _session;

    private Socket? _discoverySocket;
    private CancellationTokenSource? _cts;
    private Task? _broadcastTask;
    private Task? _receiveTask;

    private TcpListener? _controlListener;
    private CancellationTokenSource? _listenerCts;
    private Task? _controlAcceptTask;

    private byte _localStatus;
    private bool _started;
    private bool _disposed;
    // 画面 OFF (1) / ON (0)。SetDisplayOff から書き、接続状態の変化でも参照する。
    private int _displayOff;
    // 画面 OFF で探索 (BLE / UDP) を止めているか。_discoveryPauseGate で保護する。
    private readonly object _discoveryPauseGate = new();
    private bool _discoveryPaused;
    /// <summary>
    /// 実行中の network 設定 (設定画面の [ 保存 ] が同じインスタンスを書き換える)。転送ブーストは転送を始めるたびに
    /// ここから読むため、再起動なしで次の転送から反映される。
    /// </summary>
    private readonly NetworkSettings _networkSettings;

    public P2PNetworkEngine(NetworkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _networkSettings = settings;
        _peerLookup = _peers.GetAlternateLookup<ReadOnlySpan<char>>();
        _companyId = (ushort)Math.Clamp(settings.BleManufacturerId, 0, ushort.MaxValue);
        _bleRefreshInterval = TimeSpan.FromMilliseconds(Math.Max(50, settings.BleAdvertisementIntervalMs));
        _controlPort = settings.TcpControlPort is > 0 and <= ushort.MaxValue ? settings.TcpControlPort : 50055;
        _dataPort = settings.TcpDataPort is > 0 and <= ushort.MaxValue ? settings.TcpDataPort : 50056;
        _receivedDirectory = Path.Combine(_dataDirectory, ReceivedFolderName);
        if (!TryParseCidr(settings.WifiDirectSubnet, out _wifiDirectNetwork, out _wifiDirectMask))
        {
            TryParseCidr("192.168.137.0/24", out _wifiDirectNetwork, out _wifiDirectMask);
        }

        _wifiDirectEnabled = settings.WifiDirectEnabled;
        _wifiDirectSsidPrefix = string.IsNullOrWhiteSpace(settings.WifiDirectSsidPrefix) ? "DIRECT-1210-" : settings.WifiDirectSsidPrefix.Trim();
        _allowLanPath = settings.AllowLanPath;
        _wfdLargeTransferThreshold = double.IsFinite(settings.WifiDirectLargeTransferSeconds) && settings.WifiDirectLargeTransferSeconds > 0
            ? TimeSpan.FromSeconds(settings.WifiDirectLargeTransferSeconds)
            : TimeSpan.Zero;
        _wfdMinFileBytes = ResolveWfdMinFileBytes(settings);
        _wfdIdleTeardown = ResolveWfdIdleTeardown(settings);
        double rate = double.IsFinite(settings.BluetoothEstimatedBytesPerSecond) && settings.BluetoothEstimatedBytesPerSecond >= MinBluetoothRate
            ? settings.BluetoothEstimatedBytesPerSecond
            : DefaultBluetoothRate;
        _bluetoothRate = rate;
    }

    /// <summary>通常の LAN (UDP 探索 / LAN TCP) を使う設定か (settings.json の allow_lan_path)。</summary>
    public bool IsLanPathAllowed => _allowLanPath;

    public event Action<PeerInfo>? PeerUpdated;
    public event Action<PeerInfo>? PeerLost;
    public event Action<LocalNic?>? PreferredNicChanged;
    public event Action<string>? BleStatusChanged;
    public event Action<string>? DiagnosticMessage;

    /// <summary>接続状態の変化 (状態, 相手 PC 名。Idle 時は null)。</summary>
    public event Action<P2PConnectionState, string?>? ConnectionStateChanged;

    /// <summary>受信側ユーザーの承認が必要な要求。UI は Accept / Reject を呼ぶ。未応答は期限切れで拒否扱い。</summary>
    public event Action<P2PApprovalRequest>? ApprovalRequested;

    /// <summary>ファイル受信完了 (received_files へ保存済み)。WakeCamera は常に false。</summary>
    public event Action<FileReceivedEventArgs>? FileReceived;

    /// <summary>送受信の進捗 (1% 刻みで通知)。</summary>
    public event Action<TransferProgress>? TransferProgressChanged;

    /// <summary>ファイル / フォルダ送信 1 件が終わった (成否と使用した経路)。</summary>
    public event Action<TransferResult>? TransferFinished;

    /// <summary>データ経路の状態 (経路と、LAN / Wi-Fi Direct を使えなかった理由) が変わった。</summary>
    public event Action<string>? DataPathChanged;

    /// <summary>
    /// 大きなファイルの送信前に Wi-Fi Direct への切り替えを待っている (表示用の説明。例: "BT EST 7 min 30 s")。
    /// 切り替えの待ちが終わったら null。
    /// </summary>
    public event Action<string?>? LargeTransferSwitching;

    /// <summary>
    /// この PC の Windows ファイアウォールが 1210M14R10 の受信 (TCP 50055 / 50056) をパブリック ネットワークでブロックしている
    /// (Wi-Fi Direct で受け取れない)。引数は案内の文言と、相手からの Wi-Fi Direct の要求中か (true なら画面を前面に出して知らせる)。
    /// </summary>
    public event Action<string, bool>? LocalFirewallBlocking;

    /// <summary>現在のデータ経路の説明 (未接続は "-")。</summary>
    public string DataPathStatus { get; private set; } = "-";

    /// <summary>相手 PC からのクリップボード同期。</summary>
    public event Action<P2PClipboardData>? ClipboardReceived;

    /// <summary>HotSync 照合結果 (接続確立時に双方で発火)。</summary>
    public event Action<HotSyncDifference[]>? HotSyncCompared;

    /// <summary>HotSync によりローカルの対象ファイルが上書きされた (ファイル名)。</summary>
    public event Action<string>? HotSyncApplied;

    public P2PConnectionState State { get; private set; } = P2PConnectionState.Idle;

    public string BleStatus
    {
        get
        {
            lock (_bleGate)
            {
                return $"ADV {_publisherStatus} / SCAN {_watcherStatus}";
            }
        }
    }

    public bool IsUdpDiscoveryActive => _discoverySocket != null;

    public bool IsControlListenerActive => _controlListener != null;

    public int ControlPort => _controlPort;

    public int DataPort => _dataPort;

    public string ReceivedDirectory => _receivedDirectory;

    /// <summary>データフォルダの received_files (receive.save_directory = "" の時と、ダウンロード フォルダを使えない時の保存先)。</summary>
    public string DefaultReceivedDirectory => Path.Combine(_dataDirectory, ReceivedFolderName);

    /// <summary>
    /// 受信ファイルの保存先を変える (receive.save_directory を解決した絶対パス)。次の受信から使う
    /// (受信中のファイルは新しい保存先へ移して完了する)。
    /// </summary>
    public void SetReceivedDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string full = Path.GetFullPath(directory);
        if (!string.Equals(full, _receivedDirectory, StringComparison.OrdinalIgnoreCase))
        {
            _receivedDirectory = full;
            ReportDiagnostic("[ OK ] RECEIVE folder -> " + full);
        }
    }

    /// <summary>現在の (または接続試行中の) 相手 PC 名。</summary>
    public string? SessionPeerName
    {
        get
        {
            lock (_sessionGate)
            {
                return _session?.PeerName;
            }
        }
    }

    public P2PRole Role
    {
        get
        {
            lock (_sessionGate)
            {
                return _session?.Role ?? P2PRole.None;
            }
        }
    }

    public P2PLinkKind Link
    {
        get
        {
            lock (_sessionGate)
            {
                return _session?.Link ?? P2PLinkKind.None;
            }
        }
    }

    /// <summary>物理 Wi-Fi (Wireless80211) または Ethernet の NIC。Wi-Fi Direct が有効でも上書きされない。</summary>
    public LocalNic? LanNic
    {
        get
        {
            lock (_nicGate)
            {
                return _lanNic;
            }
        }
    }

    /// <summary>最優先 NIC (Wi-Fi Direct &gt; Wi-Fi &gt; Ethernet &gt; その他)。無ければ null。</summary>
    public LocalNic? PreferredNic
    {
        get
        {
            lock (_nicGate)
            {
                return _nics.Length > 0 ? _nics[0] : null;
            }
        }
    }

    /// <summary>
    /// 探索 (BLE 発信 / 受信、UDP 相互発見) と TCP 制御ポートの待ち受けを開始し、
    /// Bluetooth の初期化 (ラジオ ON、Public アドレス取得、ペアリング済み PC 列挙、RFCOMM サーバー) を非同期で行う。
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
        {
            return;
        }

        _started = true;
        // 発見イベントで自動リンクを評価するため、探索を始める前に信頼済みピアを読み込む。
        LoadTrustedPeers();
        RefreshNics(forceNotify: true);
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        if (_allowLanPath)
        {
            StartUdpDiscovery();
        }
        else
        {
            // 通常の LAN を使わない構成: UDP 50057 のブロードキャストを行わず、BLE とペアリング済み一覧だけで探索する。
            ReportDiagnostic("[ INFO ] LAN path disabled (allow_lan_path = false): no UDP 50057 discovery, no LAN TCP; using Bluetooth + Wi-Fi Direct only");
        }

        StartBle();
        StartControlListener();
        StartBluetooth();
        // ローカルの Wi-Fi Direct アダプタの有無だけを確認する (周囲の機器は探索しない)。
        Observe(DetectWiFiDirectSupportAsync());
    }

    /// <summary>BLE / UDP で告知する自ステータス (下位 4bit) を変更する。</summary>
    public void SetLocalStatus(byte status)
    {
        byte normalized = (byte)(status & 0x0F);
        if (normalized == _localStatus)
        {
            return;
        }

        _localStatus = normalized;
        RefreshNics(forceNotify: false);
        if (_started && !_disposed)
        {
            RestartPublisher();
        }
    }

    /// <summary>現在のピア一覧のスナップショット。</summary>
    public PeerInfo[] GetPeers()
    {
        lock (_peerGate)
        {
            var result = new PeerInfo[_peers.Count];
            _peers.Values.CopyTo(result, 0);
            return result;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;

        PeerUpdated = null;
        PeerLost = null;
        PreferredNicChanged = null;
        BleStatusChanged = null;
        DiagnosticMessage = null;
        ConnectionStateChanged = null;
        ApprovalRequested = null;
        FileReceived = null;
        TransferProgressChanged = null;
        TransferFinished = null;
        DataPathChanged = null;
        ClipboardReceived = null;
        HotSyncCompared = null;
        HotSyncApplied = null;
        BluetoothStatusChanged = null;

        Session? session;
        lock (_sessionGate)
        {
            session = _session;
        }

        if (session != null)
        {
            CloseSession(session, null);
        }

        StopControlListener();
        StopWiFiDirectListening();
        StopBluetooth();
        StopBle();
        StopUdpDiscovery();
        lock (_peerGate)
        {
            _pruneTimer?.Dispose();
            _pruneTimer = null;
        }
    }

    // ==================================================================
    // 物理 NIC 最優先取得 & 仮想 NIC 排除 (仕様書 5.2)
    // ==================================================================

    /// <summary>
    /// 仮想アダプタ判定。仕様書 5.2 の条件を緩めずに適用し、既知の仮想化 / VPN 製品を追加で除外する。
    /// 仕様書のコードは小文字化後に "vEthernet" と比較しており一致しないため、"vethernet" で比較する。
    /// </summary>
    public static bool IsVirtualAdapter(NetworkInterface nic)
    {
        string name = nic.Name.ToLowerInvariant();
        string desc = nic.Description.ToLowerInvariant();

        bool isVirtual = name.Contains("virtual") || name.Contains("vethernet") ||
                         name.Contains("vmware") || name.Contains("box") ||
                         name.Contains("wsl") || name.Contains("tap") ||
                         name.Contains("vpn") || desc.Contains("virtual") ||
                         desc.Contains("hyper-v");

        isVirtual |= desc.Contains("vmware") || desc.Contains("virtualbox") ||
                     desc.Contains("tap-windows") || desc.Contains("wintun") ||
                     desc.Contains("wireguard") || desc.Contains("tailscale") ||
                     desc.Contains("zerotier") || desc.Contains("docker") ||
                     desc.Contains("npcap") || desc.Contains("loopback") ||
                     desc.Contains("vpn");
        return isVirtual;
    }

    /// <summary>
    /// 稼働中の物理 IPv4 インターフェースを優先順 (Wi-Fi Direct &gt; Wi-Fi &gt; Ethernet &gt; その他) で列挙する。
    /// Wi-Fi Direct アダプタは説明に "virtual" を含むため、isVirtual 判定より先に評価して許可する。
    /// </summary>
    public LocalNic[] EnumeratePhysicalNics()
    {
        var result = new List<LocalNic>();
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException ex)
        {
            ReportDiagnostic($"[ FAIL ] NIC enumeration failed: {ex.Message}");
            return Array.Empty<LocalNic>();
        }

        foreach (NetworkInterface nic in interfaces)
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties properties;
            try
            {
                properties = nic.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            bool describedAsWiFiDirect = nic.Description.Contains("wi-fi direct", StringComparison.OrdinalIgnoreCase);
            foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                uint address = ToUInt32(unicast.Address);
                bool inWiFiDirectSubnet = (address & _wifiDirectMask) == _wifiDirectNetwork;
                bool isWiFiDirect = describedAsWiFiDirect || inWiFiDirectSubnet;

                if (!isWiFiDirect && IsVirtualAdapter(nic))
                {
                    break;
                }

                // 192.168.56.x: VirtualBox ホストオンリーを明示的に除外する。
                if ((address & 0xFFFFFF00u) == 0xC0A83800u)
                {
                    continue;
                }

                // 169.254.x.x (APIPA) は Wi-Fi Direct のリンクローカル接続でのみ許可する。
                if ((address & 0xFFFF0000u) == 0xA9FE0000u && !isWiFiDirect)
                {
                    continue;
                }

                uint mask = ResolveMask(unicast);
                var broadcast = FromUInt32(address | ~mask);
                NicKind kind = isWiFiDirect
                    ? NicKind.WiFiDirect
                    : nic.NetworkInterfaceType switch
                    {
                        NetworkInterfaceType.Wireless80211 => NicKind.Wireless,
                        NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or
                            NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx or
                            NetworkInterfaceType.Ethernet3Megabit => NicKind.Ethernet,
                        _ => NicKind.Other,
                    };

                result.Add(new LocalNic(nic.Id, nic.Name, nic.Description, kind, unicast.Address, FromUInt32(mask), broadcast));
            }
        }

        result.Sort(static (a, b) => a.Kind.CompareTo(b.Kind));
        return result.ToArray();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // HELLO に載せる LAN IPv4 と LAN_READY で返す LAN IPv4 を新しいアドレスへ更新する。
        RefreshNics(forceNotify: false);
    }

    /// <summary>
    /// NIC 一覧を更新する。Wi-Fi Direct (192.168.137.x) が有効になっても物理 Wi-Fi / Ethernet の IPv4 は
    /// LanNic として別に保持し、UDP 50057 はすべての物理 NIC のサブネットブロードキャストと 255.255.255.255 へ送る。
    /// </summary>
    /// <returns>LAN (物理 Wi-Fi / Ethernet) の IPv4 が変わった場合 true。</returns>
    private bool RefreshNics(bool forceNotify)
    {
        LocalNic[] nics = EnumeratePhysicalNics();
        LocalNic? lan = null;
        for (int i = 0; i < nics.Length; i++)
        {
            // EnumeratePhysicalNics は Wi-Fi Direct > Wi-Fi > Ethernet > その他 の順。最初の Wi-Fi / Ethernet を LAN とする。
            if (nics[i].Kind is NicKind.Wireless or NicKind.Ethernet)
            {
                lan = nics[i];
                break;
            }
        }

        // ペイロードの IP 欄には物理 LAN の IPv4 を入れる (無ければ各 NIC 自身のアドレス)。
        var targets = new List<DiscoveryTarget>(nics.Length + 1);
        var broadcasts = new HashSet<uint>();
        for (int i = 0; i < nics.Length; i++)
        {
            uint broadcast = ToUInt32(nics[i].Broadcast);
            if (broadcasts.Add(broadcast))
            {
                targets.Add(new DiscoveryTarget(new IPEndPoint(nics[i].Broadcast, DiscoveryPort), BuildHelloPacket(lan?.Address ?? nics[i].Address)));
            }
        }

        if (nics.Length > 0 && broadcasts.Add(uint.MaxValue))
        {
            // サブネットブロードキャストを落とすルーター構成向けにリミテッドブロードキャストも送る。
            targets.Add(new DiscoveryTarget(new IPEndPoint(IPAddress.Broadcast, DiscoveryPort), BuildHelloPacket((lan ?? nics[0]).Address)));
        }

        // 自己受信の除外用に全アダプタの自 IPv4 を集める (IP の選択には使わない。選択は EnumeratePhysicalNics のみ)。
        var localAddresses = new HashSet<uint>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        localAddresses.Add(ToUInt32(unicast.Address));
                    }
                }
            }
        }
        catch (NetworkInformationException ex)
        {
            ReportDiagnostic($"[ WARN ] Local address enumeration failed: {ex.Message}");
        }

        LocalNic? previous;
        LocalNic? current;
        uint lanValue = lan != null ? ToUInt32(lan.Address) : 0u;
        bool lanChanged;
        lock (_nicGate)
        {
            previous = _nics.Length > 0 ? _nics[0] : null;
            _nics = nics;
            _targets = targets.ToArray();
            _localIPv4 = localAddresses;
            lanChanged = lanValue != _lanAddressValue;
            _lanNic = lan;
            _lanAddressValue = lanValue;
            current = nics.Length > 0 ? nics[0] : null;
        }

        if (lanChanged)
        {
            // 別のネットワークへつなぎ直した: 端末間分離の記憶と、前のネットワークで LAN TCP が届かなかった記録を捨て、次の昇格で LAN を試し直す。
            lock (_nicGate)
            {
                _lanIsolatedNetworkKey = null;
                _lanIsolatedDetail = null;
            }

            Session? active;
            lock (_sessionGate)
            {
                active = _session;
            }

            if (active != null)
            {
                active.LanPathRuledOut = false;
            }
        }

        if (forceNotify || lanChanged || !Equals(previous?.Address, current?.Address) || previous?.Id != current?.Id)
        {
            PreferredNicChanged?.Invoke(current);
        }

        return lanChanged;
    }

    // ==================================================================
    // UDP 50057 ローカルブロードキャスト相互発見 (仕様書 5.1)
    // ==================================================================

    private void StartUdpDiscovery()
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.EnableBroadcast = true;
            // 到達不能 ICMP による ReceiveFrom の WSAECONNRESET を無効化する。
            socket.IOControl(SioUdpConnReset, new byte[4], null);
            socket.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
        }
        catch (SocketException ex)
        {
            socket?.Dispose();
            ReportDiagnostic($"[ FAIL ] UDP discovery bind {DiscoveryPort}: {ex.SocketErrorCode}");
            return;
        }

        _discoverySocket = socket;
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;
        _receiveTask = Task.Run(() => ReceiveLoopAsync(socket, token), token);
        _broadcastTask = Task.Run(() => BroadcastLoopAsync(socket, token), token);
        ReportDiagnostic($"[ OK ] UDP discovery listening on {DiscoveryPort}");
    }

    private void StopUdpDiscovery()
    {
        CancellationTokenSource? cts = _cts;
        _cts = null;
        if (cts != null)
        {
            cts.Cancel();
        }

        Socket? socket = _discoverySocket;
        _discoverySocket = null;
        socket?.Dispose();

        try
        {
            Task.WaitAll(new[] { _broadcastTask ?? Task.CompletedTask, _receiveTask ?? Task.CompletedTask }, TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // キャンセル / 破棄による終了はループ内で処理済み。
        }

        cts?.Dispose();
        _broadcastTask = null;
        _receiveTask = null;
    }

    private async Task BroadcastLoopAsync(Socket socket, CancellationToken token)
    {
        using var timer = new PeriodicTimer(DiscoveryInterval);
        try
        {
            do
            {
                DiscoveryTarget[] targets;
                lock (_nicGate)
                {
                    targets = _targets;
                }

                // UDP は探索 (HELLO) だけに使い、接続要求のシグナルは送らない (接続は Bluetooth RFCOMM のみ)。
                for (int i = 0; i < targets.Length; i++)
                {
                    try
                    {
                        await socket.SendToAsync(targets[i].Packet, SocketFlags.None, targets[i].EndPoint, token).ConfigureAwait(false);
                    }
                    catch (SocketException)
                    {
                        // インターフェースの切断直後など、一時的な送信失敗は次周期で再試行する。
                    }
                }

                PruneExpiredPeers();
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // 停止要求。
        }
        catch (ObjectDisposedException)
        {
            // ソケット破棄による停止。
        }
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken token)
    {
        byte[] buffer = new byte[DiscoveryReceiveBufferSize];
        // 送信元アドレスは SocketAddress を使い回して受け取る (受信ごとの IPEndPoint 生成を避ける)。
        var remote = new SocketAddress(AddressFamily.InterNetwork);
        while (!token.IsCancellationRequested)
        {
            int received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, remote, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                ReportDiagnostic($"[ WARN ] UDP discovery receive: {ex.SocketErrorCode}");
                continue;
            }

            // sockaddr_in: [0..1] family, [2..3] port, [4..7] IPv4 (ネットワークバイトオーダー)
            if (remote.Family == AddressFamily.InterNetwork && remote.Size >= 8)
            {
                uint address = BinaryPrimitives.ReadUInt32BigEndian(remote.Buffer.Span.Slice(4, 4));
                HandleDiscoveryPacket(buffer.AsSpan(0, received), address);
            }
        }
    }

    private byte[] BuildHelloPacket(IPAddress localAddress)
    {
        string text = string.Join(
            '|',
            DiscoveryMagic,
            ProtocolVersion.ToString(CultureInfo.InvariantCulture),
            DiscoveryHello,
            _machineName,
            localAddress.ToString(),
            _localStatus.ToString(CultureInfo.InvariantCulture));
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// "M14R10|1|HELLO|&lt;name&gt;|&lt;ip&gt;|&lt;status&gt;" を span のまま解析する。
    /// 既知ピアで表示内容が変わらない (定常の 0.5 秒周期受信) 場合はアロケーションなしで検出時刻だけを更新する。
    /// </summary>
    private void HandleDiscoveryPacket(ReadOnlySpan<byte> packet, uint remoteAddress)
    {
        HashSet<uint> localAddresses;
        lock (_nicGate)
        {
            localAddresses = _localIPv4;
        }

        if (localAddresses.Contains(remoteAddress))
        {
            return;
        }

        // 旧版が送る接続要求シグナル (SIG) などの HELLO 以外は無視する (接続は Bluetooth RFCOMM のみ)。
        ReadOnlySpan<byte> header = "M14R10|1|HELLO|"u8;
        if (!packet.StartsWith(header))
        {
            return;
        }

        ReadOnlySpan<byte> rest = packet.Slice(header.Length);
        int separator = rest.IndexOf((byte)'|');
        if (separator <= 0 || separator > MaxDiscoveryNameBytes)
        {
            return;
        }

        ReadOnlySpan<byte> nameBytes = rest.Slice(0, separator);
        rest = rest.Slice(separator + 1);
        separator = rest.IndexOf((byte)'|');
        if (separator < 0)
        {
            return;
        }

        byte status = byte.TryParse(rest.Slice(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out byte parsed)
            ? (byte)(parsed & 0x0F)
            : (byte)0;

        Span<char> nameBuffer = stackalloc char[MaxDiscoveryNameBytes];
        int nameLength = Encoding.UTF8.GetChars(nameBytes, nameBuffer);
        ReadOnlySpan<char> name = nameBuffer.Slice(0, nameLength);
        if (name.IsEmpty || name.Equals(_machineName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        PeerInfo? updated = null;
        PeerInfo? replaced = null;
        lock (_peerGate)
        {
            if (!_peerLookup.TryGetValue(name, out PeerInfo? existing))
            {
                // BLE で 12 バイトに切り詰められた名前で登録済みのピアなら、完全な PC 名のエントリへ統合する (初回のみ)。
                replaced = FindPeerByTruncatedName(new string(name));
                if (replaced != null)
                {
                    _peers.Remove(replaced.MachineName);
                    existing = replaced with { MachineName = new string(name) };
                    _peers[existing.MachineName] = existing;
                }
            }

            if (existing != null)
            {
                uint existingAddress = existing.Address != null ? ToUInt32(existing.Address) : 0u;
                // 双方が Wi-Fi Direct GO (192.168.137.x) と物理 LAN を持つ場合、両方の経路から届く。LAN 側のアドレスを優先して保持する。
                bool keepLanAddress = (existing.Sources & PeerSource.Udp) != 0 &&
                                      existingAddress != 0 &&
                                      !IsInWiFiDirectSubnet(existingAddress) &&
                                      IsInWiFiDirectSubnet(remoteAddress);
                bool unchanged = replaced == null &&
                                 (existing.Sources & PeerSource.Udp) != 0 &&
                                 existing.Status == status &&
                                 (existingAddress == remoteAddress || keepLanAddress);
                if (unchanged)
                {
                    existing.TouchUdp(now);
                }
                else if (keepLanAddress)
                {
                    existing.TouchUdp(now);
                    updated = existing with { Status = status };
                    _peers[existing.MachineName] = updated;
                }
                else
                {
                    updated = existing with
                    {
                        Address = FromUInt32(remoteAddress),
                        Status = status,
                        Sources = existing.Sources | PeerSource.Udp,
                        LastSeenUtc = now,
                        LastUdpSeenUtc = now,
                    };
                    _peers[existing.MachineName] = updated;
                }
            }
            else
            {
                string nameText = new string(name);
                updated = new PeerInfo(nameText, FromUInt32(remoteAddress), 0, 0, status, PeerSource.Udp, now, now);
                _peers[nameText] = updated;
            }
        }

        if (replaced != null)
        {
            // UI は PC 名をキーに一覧を持つため、切り詰め名のエントリを消してから完全名で追加する。
            PeerLost?.Invoke(replaced);
        }

        if (updated != null)
        {
            PeerUpdated?.Invoke(updated);
            OnPeerSeen(updated);
        }
    }

    /// <summary>
    /// BLE で切り詰められた名前で登録されているピアのうち、完全な PC 名 <paramref name="fullName"/> の先頭と一致するものを返す。
    /// _peerGate を保持した状態で呼ぶこと。
    /// </summary>
    private PeerInfo? FindPeerByTruncatedName(string fullName)
    {
        foreach (PeerInfo peer in _peers.Values)
        {
            if (!string.Equals(peer.MachineName, fullName, StringComparison.OrdinalIgnoreCase) &&
                P2PWireProtocol.NamesMatch(peer.MachineName, fullName) &&
                peer.MachineName.Length < fullName.Length)
            {
                return peer;
            }
        }

        return null;
    }

    /// <summary>BLE の切り詰め名 (または完全名) に一致する登録済みピアを返す。_peerGate を保持した状態で呼ぶこと。</summary>
    private PeerInfo? FindPeerForBleName(string bleName)
    {
        if (_peers.TryGetValue(bleName, out PeerInfo? exact))
        {
            return exact;
        }

        foreach (PeerInfo peer in _peers.Values)
        {
            if (P2PWireProtocol.NamesMatch(peer.MachineName, bleName))
            {
                return peer;
            }
        }

        return null;
    }

    /// <summary>
    /// UDP 探索を行わない構成 (allow_lan_path = false) でのピアのタイムアウト消去。
    /// UDP の 0.5 秒周期ループが無いため、BLE で生きているピアが居る間だけ PruneInterval ごとのワンショットを再装填する
    /// (ピアが居なくなれば止まる。周期処理を常時動かさない)。
    /// </summary>
    private void ArmPruneTimer()
    {
        if (_allowLanPath || _disposed || Interlocked.Exchange(ref _pruneTimerArmed, 1) != 0)
        {
            return;
        }

        lock (_peerGate)
        {
            if (_disposed)
            {
                return;
            }

            _pruneTimer ??= new Timer(static state => ((P2PNetworkEngine)state!).OnPruneTimer(), this, Timeout.Infinite, Timeout.Infinite);
            _pruneTimer.Change(PruneInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnPruneTimer()
    {
        Interlocked.Exchange(ref _pruneTimerArmed, 0);
        if (_disposed)
        {
            return;
        }

        PruneExpiredPeers();
        bool hasLivePeers = false;
        lock (_peerGate)
        {
            foreach (PeerInfo peer in _peers.Values)
            {
                if ((peer.Sources & (PeerSource.Ble | PeerSource.Udp)) != 0)
                {
                    hasLivePeers = true;
                    break;
                }
            }
        }

        if (hasLivePeers)
        {
            ArmPruneTimer();
        }
    }

    /// <summary>
    /// タイムアウトしたピアを消去する。BLE は届くが UDP が途絶えたピアは LAN 到達不能とみなし、
    /// アドレスを外して BLE 専用ピアへ降格する (以後の接続要求は Bluetooth RFCOMM 経路を使う)。
    /// ペアリング済み PC は消去せず、BLE / UDP の情報だけを外してペアリング済みエントリへ戻す。
    /// Bluetooth 経路で接続中の相手の BLE が途絶えた場合は、その接続を切断済みとして閉じる。
    /// </summary>
    private void PruneExpiredPeers()
    {
        if (IsBlePresenceSuspended())
        {
            // Wi-Fi Direct の探索 / 接続のため BLE の受信を止めている間 (と再開直後の PeerTimeout の間) は、
            // BLE が届かないことを圏外とみなさない (接続中の相手を「BLE signal timeout」で閉じない)。
            return;
        }

        DateTime threshold = DateTime.UtcNow - PeerTimeout;
        string? rfcommAlivePeer = GetRfcommAlivePeerName();
        PeerInfo[] expired;
        PeerInfo[] demoted;
        lock (_peerGate)
        {
            _expiredScratch.Clear();
            _demotedScratch.Clear();
            foreach (PeerInfo peer in _peers.Values)
            {
                if (rfcommAlivePeer != null && P2PWireProtocol.NamesMatch(peer.MachineName, rfcommAlivePeer))
                {
                    // BLE が途絶えていても RFCOMM が通じている接続相手は残す (次の確認で再評価する)。
                    continue;
                }

                if (peer.LastSeenUtc < threshold)
                {
                    if ((peer.Sources & PeerSource.Paired) == 0)
                    {
                        _expiredScratch.Add(peer);
                    }
                    else if (peer.Sources != PeerSource.Paired)
                    {
                        _demotedScratch.Add(peer with { Address = null, Rssi = 0, Sources = PeerSource.Paired });
                    }
                }
                else if ((peer.Sources & PeerSource.Udp) != 0 && peer.LastUdpSeenUtc < threshold)
                {
                    _demotedScratch.Add(peer with { Address = null, Sources = peer.Sources & ~PeerSource.Udp });
                }
            }

            for (int i = 0; i < _expiredScratch.Count; i++)
            {
                _peers.Remove(_expiredScratch[i].MachineName);
            }

            for (int i = 0; i < _demotedScratch.Count; i++)
            {
                _peers[_demotedScratch[i].MachineName] = _demotedScratch[i];
            }

            // D-02: 通知はロックの外で行うため、ロックの中で写しを取る (UDP の受信ループとタイマーから同時に呼ばれても、
            // 共有の作業リストが通知の途中で消されて PeerLost が抜け、一覧に消えたピアが残ることがないようにする)。
            expired = _expiredScratch.Count == 0 ? Array.Empty<PeerInfo>() : _expiredScratch.ToArray();
            demoted = _demotedScratch.Count == 0 ? Array.Empty<PeerInfo>() : _demotedScratch.ToArray();
            _expiredScratch.Clear();
            _demotedScratch.Clear();
        }

        for (int i = 0; i < expired.Length; i++)
        {
            PeerLost?.Invoke(expired[i]);
            CloseBluetoothSessionIfPeerLost(expired[i].MachineName);
            if (expired[i].BluetoothAddress != 0)
            {
                // 圏外へ去ったピアの事前解決済みエンドポイントは解放する (再発見時に解決し直す)。
                InvalidateRfcommEndpoint(expired[i].BluetoothAddress, null);
            }
        }

        for (int i = 0; i < demoted.Length; i++)
        {
            PeerUpdated?.Invoke(demoted[i]);
            if ((demoted[i].Sources & PeerSource.Ble) == 0)
            {
                CloseBluetoothSessionIfPeerLost(demoted[i].MachineName);
            }
        }
    }

    // ==================================================================
    // BLE Advertisement (仕様書 5.1)
    // ==================================================================

    private void StartBle()
    {
        lock (_bleGate)
        {
            StartBleWatcherLocked();
        }

        RestartPublisher();
    }

    /// <summary>
    /// BLE の受信 (Watcher) を作って開始する。_bleGate を保持した状態で呼ぶこと。既に動いていれば何もしない。
    /// Wi-Fi Direct の探索 / 接続中 (IsWfdRadioFocused) は無線を Wi-Fi Direct に譲るため開始せず、終わった時に EndWfdRadioFocus から開始する。
    /// </summary>
    private void StartBleWatcherLocked()
    {
        if (_watcher != null)
        {
            return;
        }

        if (IsWfdRadioFocused)
        {
            _watcherStatus = BleScanPausedForWfdStatus;
            return;
        }

        try
        {
            _watcher = new BluetoothLEAdvertisementWatcher
            {
                // Passive: スキャン要求を送信しない (送信電力を使わない)。
                ScanningMode = BluetoothLEScanningMode.Passive,
            };
            _watcher.AdvertisementFilter.Advertisement.ManufacturerData.Add(
                new BluetoothLEManufacturerData { CompanyId = _companyId });
            _watcher.Received += OnAdvertisementReceived;
            _watcher.Stopped += OnWatcherStopped;
            _watcher.Start();
            // Start() 直後の Status は非同期の遷移前で Created のままのことがある。例外が出なければ受信は開始済みとして表示する
            // (以前は "SCAN CREATED" と表示され、BLE の受信が止まっているように見えていた)。
            BluetoothLEAdvertisementWatcherStatus watcherStatus = _watcher.Status;
            _watcherStatus = watcherStatus == BluetoothLEAdvertisementWatcherStatus.Created
                ? "STARTED"
                : watcherStatus.ToString().ToUpperInvariant();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (_watcher != null)
            {
                _watcher.Received -= OnAdvertisementReceived;
                _watcher.Stopped -= OnWatcherStopped;
                _watcher = null;
            }

            _watcherStatus = "UNAVAILABLE";
            ReportDiagnostic($"[ FAIL ] BLE watcher: {ex.Message}");
        }
    }

    /// <summary>BLE の受信 (Watcher) だけを止める (Publisher は止めない)。_bleGate を保持した状態で呼ぶこと。止めた場合 true。</summary>
    private bool StopBleWatcherLocked()
    {
        if (_watcher == null)
        {
            return false;
        }

        _watcher.Received -= OnAdvertisementReceived;
        _watcher.Stopped -= OnWatcherStopped;
        try
        {
            _watcher.Stop();
        }
        catch (COMException)
        {
            // 既に停止済み / アダプタ消失。
        }

        _watcher = null;
        return true;
    }

    /// <summary>
    /// Wi-Fi Direct の探索 / 接続の間、BLE の受信 (Watcher) を止める (BeginWfdRadioFocus から呼ぶ)。
    /// Publisher は止めない (他の PC からは引き続き見える)。画面 OFF による一時停止の判定と競合しないよう _discoveryPauseGate を取る。
    /// </summary>
    private bool PauseBleScanForWiFiDirect()
    {
        bool stopped;
        lock (_discoveryPauseGate)
        {
            lock (_bleGate)
            {
                stopped = StopBleWatcherLocked();
                if (stopped)
                {
                    _watcherStatus = BleScanPausedForWfdStatus;
                }
            }
        }

        if (stopped)
        {
            BleStatusChanged?.Invoke(BleStatus);
        }

        return stopped;
    }

    /// <summary>
    /// Wi-Fi Direct の探索 / 接続が終わった時に BLE の受信を再開する (EndWfdRadioFocus から呼ぶ)。
    /// 画面 OFF で探索を止めている間 / 停止後 / 破棄後は再開しない (画面 ON の時に EvaluateDiscoveryPause が StartBle で再開する)。
    /// </summary>
    private bool ResumeBleScanAfterWiFiDirect()
    {
        bool started = false;
        lock (_discoveryPauseGate)
        {
            if (_disposed || !_started || _discoveryPaused)
            {
                return false;
            }

            lock (_bleGate)
            {
                // 集中の間に無線チップの切り替えで止まった (Stopped / Aborted) Watcher は作り直す。
                if (_watcher != null &&
                    _watcher.Status is BluetoothLEAdvertisementWatcherStatus.Stopped or BluetoothLEAdvertisementWatcherStatus.Aborted)
                {
                    StopBleWatcherLocked();
                }

                if (_watcher == null)
                {
                    StartBleWatcherLocked();
                    started = _watcher != null;
                }
            }
        }

        if (started)
        {
            BleStatusChanged?.Invoke(BleStatus);
        }

        return started;
    }

    /// <summary>
    /// Wi-Fi Direct の集中が終わった時に、自分の BLE 発信 (Publisher) が止まっていれば (Stopped / Aborted / 未作成) 作り直す (EndWfdRadioFocus から呼ぶ)。
    /// 画面 OFF で探索を止めている間 / 停止後 / 破棄後は何もしない。作り直した場合 true。
    /// </summary>
    private bool EnsureBlePublisherAfterWiFiDirect()
    {
        if (_disposed || !_started || Volatile.Read(ref _discoveryPaused))
        {
            return false;
        }

        bool restart;
        lock (_bleGate)
        {
            restart = _publisher == null ||
                      _publisher.Status is BluetoothLEAdvertisementPublisherStatus.Stopped or BluetoothLEAdvertisementPublisherStatus.Aborted;
        }

        if (restart)
        {
            RestartPublisher();
        }

        return restart;
    }

    private void RestartPublisher()
    {
        if (Volatile.Read(ref _discoveryPaused))
        {
            // 画面 OFF で発信を止めている間は、状態 nibble の更新でも再開しない (再開時に最新の状態で発信する)。
            return;
        }

        if (IsTransferRadioFocused)
        {
            // TCP のデータ転送で発信を止めている間も再開しない (EndTransferRadioFocus が最新の状態で発信し直す)。
            return;
        }

        lock (_bleGate)
        {
            if (_publisher != null)
            {
                _publisher.StatusChanged -= OnPublisherStatusChanged;
                if (_publisher.Status is BluetoothLEAdvertisementPublisherStatus.Started or BluetoothLEAdvertisementPublisherStatus.Waiting)
                {
                    _publisher.Stop();
                }

                _publisher = null;
            }

            try
            {
                var advertisement = new BluetoothLEAdvertisement();
                advertisement.ManufacturerData.Add(new BluetoothLEManufacturerData
                {
                    CompanyId = _companyId,
                    Data = BuildBlePayload(),
                });
                _publisher = new BluetoothLEAdvertisementPublisher(advertisement);
                _publisher.StatusChanged += OnPublisherStatusChanged;
                _publisher.Start();
                _publisherStatus = _publisher.Status.ToString().ToUpperInvariant();
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                _publisherStatus = "UNAVAILABLE";
                ReportDiagnostic($"[ FAIL ] BLE publisher: {ex.Message}");
            }
        }

        BleStatusChanged?.Invoke(BleStatus);
    }

    /// <summary>
    /// 画面 OFF / カバー閉じ / スリープ移行 (true) と復帰 (false) を伝える。画面 OFF の間、未接続なら BLE の発信と受信
    /// (と allow_lan_path = true の時の UDP 探索) を止めて無線を休ませる。Windows の BLE Publisher は発信間隔を変える API を
    /// 持たないため、間引きではなく一時停止とする。接続中 (要求中を含む) は相手との存在確認に BLE を使うため止めず、
    /// 画面 OFF のまま切断された時点で止める。
    /// </summary>
    public void SetDisplayOff(bool off)
    {
        if (_disposed || !_started)
        {
            return;
        }

        Volatile.Write(ref _displayOff, off ? 1 : 0);
        EvaluateDiscoveryPause();
    }

    /// <summary>
    /// D-05: Windows のスリープ (PBT_APMSUSPEND) の直前。未完了のセッション (要求中 / 承認待ち / 接続処理中) を閉じ、
    /// 復帰の通知 (OnSystemResumed) までは自動リンクを始めない (スリープへ入る途中で新しい接続要求を出さない)。
    /// 接続済み (Connected) のセッションは閉じない (復帰後に RFCOMM / TCP の途絶で通常どおり検知する)。
    /// </summary>
    public void OnSystemSuspending()
    {
        if (_disposed || !_started)
        {
            return;
        }

        Volatile.Write(ref _systemSuspended, 1);
        Session? pending = null;
        lock (_sessionGate)
        {
            if (_session != null && State != P2PConnectionState.Connected)
            {
                pending = _session;
            }
        }

        if (pending != null)
        {
            CloseSession(pending, "[ INFO ] LINK " + pending.PeerName + ": unfinished request closed, system is going to sleep");
        }

        ReportDiagnostic("[ INFO ] SUSPEND: auto link held until resume");
    }

    /// <summary>
    /// D-05: スリープからの復帰 (PBT_APMRESUMEAUTOMATIC / PBT_APMRESUMESUSPEND)。スリープの間に止まった / 壊れた可能性のあるものを
    /// スレッドプールで作り直す (UI スレッドを待たせない。同時に 1 回だけ):
    /// - Bluetooth: ラジオの状態の確認 (EnsureBluetoothRadioOnAsync) から RFCOMM の待ち受けと解決済みエンドポイントのキャッシュまで初期化し直す。
    /// - 探索: 画面 OFF で止めていなければ、BLE の Watcher / Publisher と (allow_lan_path = true の時だけ) UDP 50057 のソケットを作り直す。
    /// - 最後に自動リンクを 1 回だけ評価する。周期的な確認はしない。
    /// </summary>
    public void OnSystemResumed()
    {
        if (_disposed || !_started)
        {
            return;
        }

        Volatile.Write(ref _systemSuspended, 0);
        if (Interlocked.Exchange(ref _resumeInProgress, 1) != 0)
        {
            return;
        }

        Observe(Task.Run(ReinitializeAfterResume));
    }

    private void ReinitializeAfterResume()
    {
        try
        {
            if (_disposed)
            {
                return;
            }

            ReportDiagnostic("[ INFO ] RESUME: re-initializing Bluetooth (radio / RFCOMM) and discovery");
            StopBluetooth();
            StartBluetooth();
            bool restarted = false;
            lock (_discoveryPauseGate)
            {
                if (!_discoveryPaused && !_disposed)
                {
                    StopBle();
                    if (_allowLanPath)
                    {
                        StopUdpDiscovery();
                        StartUdpDiscovery();
                    }

                    StartBle();
                    restarted = true;
                }
            }

            ReportDiagnostic(restarted
                ? "[ OK ] RESUME: BLE advertise / scan restarted" + (_allowLanPath ? ", UDP discovery socket re-bound" : "")
                : "[ INFO ] RESUME: discovery stays paused until the display turns on");
            TryAutoLinkKnownPeers();
        }
        finally
        {
            Volatile.Write(ref _resumeInProgress, 0);
        }
    }

    /// <summary>画面の状態と接続状態から、探索 (BLE / UDP) を止めるか動かすかを決める。状態が変わった時だけ止める / 動かす。</summary>
    private void EvaluateDiscoveryPause()
    {
        bool pause = Volatile.Read(ref _displayOff) != 0 && State == P2PConnectionState.Idle && !_disposed;
        lock (_discoveryPauseGate)
        {
            if (pause == _discoveryPaused)
            {
                return;
            }

            _discoveryPaused = pause;
            if (pause)
            {
                StopBle();
                if (_allowLanPath)
                {
                    StopUdpDiscovery();
                }

                ReportDiagnostic("[ INFO ] DISPLAY OFF: BLE advertise / scan paused" + (_allowLanPath ? ", UDP discovery paused" : ""));
            }
            else
            {
                if (_allowLanPath)
                {
                    StartUdpDiscovery();
                }

                StartBle();
                ReportDiagnostic("[ OK ] BLE advertise / scan resumed");
            }
        }

        BleStatusChanged?.Invoke(BleStatus);
    }

    private void StopBle()
    {
        lock (_bleGate)
        {
            if (_publisher != null)
            {
                _publisher.StatusChanged -= OnPublisherStatusChanged;
                try
                {
                    _publisher.Stop();
                }
                catch (COMException)
                {
                    // 既に停止済み / アダプタ消失。
                }

                _publisher = null;
            }

            StopBleWatcherLocked();
            _publisherStatus = "OFF";
            _watcherStatus = "OFF";
        }
    }

    /// <summary>
    /// Manufacturer Data ペイロード (カンパニー ID = ble_manufacturer_id (0x1210)、20 バイト以内 / 仕様書 5.1)。
    /// Windows の BLE Advertisement の送信元は Random アドレスで RFCOMM 接続に使えないため、
    /// 本物の Public Bluetooth アドレス (BluetoothAdapter.BluetoothAddress) をペイロードで交換する。
    /// [0]     上位 4bit プロトコル版 (4) / 下位 4bit 接続状態
    /// [1..6]  自機の Public Bluetooth アドレスの下位 6 バイト (リトルエンディアン。取得前は 0)
    /// [7]     PC 名のバイト長
    /// [8..19] 自 PC 名 (UTF-8、文字境界で 12 バイト以内に切り詰め)
    /// 識別用のマジック 2 バイトはカンパニー ID が兼ねる (別途ペイロードへ入れると 20 バイトを超えるため)。
    /// </summary>
    private IBuffer BuildBlePayload()
    {
        int nameLength = P2PWireProtocol.GetTruncatedNameLength(_machineNameBytes, BleNameLimit);
        byte[] payload = new byte[BleHeaderSize + nameLength];
        Span<byte> address = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(address, LocalBluetoothAddress);

        payload[0] = (byte)((BleProtocolVersion << 4) | (_localStatus & 0x0F));
        address.Slice(0, BleAddressLength).CopyTo(payload.AsSpan(BleAddressOffset, BleAddressLength));
        payload[BleNameLengthOffset] = (byte)nameLength;
        _machineNameBytes.AsSpan(0, nameLength).CopyTo(payload.AsSpan(BleHeaderSize));

        var writer = new DataWriter();
        writer.WriteBytes(payload);
        return writer.DetachBuffer();
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        try
        {
            IReadOnlyList<BluetoothLEManufacturerData> sections = args.Advertisement.GetManufacturerDataByCompanyId(_companyId);
            if (sections.Count == 0)
            {
                return;
            }

            IBuffer data = sections[0].Data;
            if (data.Length < BleHeaderSize + 1 || data.Length > BlePayloadLimit)
            {
                return;
            }

            byte[] payload = new byte[data.Length];
            using (var reader = DataReader.FromBuffer(data))
            {
                reader.ReadBytes(payload);
            }

            if ((payload[0] >> 4) != BleProtocolVersion)
            {
                return;
            }

            int nameLength = payload[BleNameLengthOffset];
            if (nameLength == 0 || nameLength > payload.Length - BleHeaderSize)
            {
                return;
            }

            string name = Encoding.UTF8.GetString(payload, BleHeaderSize, nameLength);
            if (name.Length == 0 || IsSelfName(name))
            {
                return;
            }

            // 6 バイトの Public アドレスを 8 バイトへ広げて ulong に復元する (上位 2 バイトは 0)。
            Span<byte> mac8 = stackalloc byte[sizeof(ulong)];
            mac8.Clear();
            payload.AsSpan(BleAddressOffset, BleAddressLength).CopyTo(mac8);
            ulong publicAddress = BinaryPrimitives.ReadUInt64LittleEndian(mac8);
            byte status = (byte)(payload[0] & 0x0F);

            DateTime now = DateTime.UtcNow;
            short rssi = args.RawSignalStrengthInDBm;
            PeerInfo updated;
            PeerInfo? replaced = null;
            bool changed;
            lock (_peerGate)
            {
                PeerInfo? existing = FindPeerForBleName(name);
                if (existing == null && publicAddress != 0)
                {
                    // ペアリング済み一覧で別名 (Bluetooth のデバイス名) として登録済みの同じ PC を BLE の PC 名へ統合する。
                    replaced = FindPeerByBluetoothAddress(publicAddress);
                    if (replaced != null)
                    {
                        _peers.Remove(replaced.MachineName);
                        existing = replaced with { MachineName = name };
                        _peers[name] = existing;
                    }
                }

                if (existing != null)
                {
                    ulong address = publicAddress != 0 ? publicAddress : existing.BluetoothAddress;
                    bool sameAdvertisement = existing.Status == status && existing.BluetoothAddress == address;
                    if (replaced == null &&
                        (existing.Sources & PeerSource.Ble) != 0 &&
                        now - existing.LastSeenUtc < _bleRefreshInterval &&
                        sameAdvertisement)
                    {
                        return;
                    }

                    changed = replaced != null ||
                              (existing.Sources & PeerSource.Ble) == 0 ||
                              !sameAdvertisement ||
                              Math.Abs(existing.Rssi - rssi) >= RssiChangeThreshold;
                    updated = existing with
                    {
                        BluetoothAddress = address,
                        Rssi = changed ? rssi : existing.Rssi,
                        Status = status,
                        Sources = existing.Sources | PeerSource.Ble,
                        LastSeenUtc = now,
                    };
                    _peers[existing.MachineName] = updated;
                }
                else
                {
                    changed = true;
                    updated = new PeerInfo(name, null, publicAddress, rssi, status, PeerSource.Ble, now, DateTime.MinValue);
                    _peers[name] = updated;
                }
            }

            if (replaced != null)
            {
                // UI は PC 名をキーに一覧を持つため、旧名のエントリを消してから PC 名で追加する。
                PeerLost?.Invoke(replaced);
            }

            if (changed)
            {
                PeerUpdated?.Invoke(updated);
                OnPeerSeen(updated);
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            ReportDiagnostic($"[ WARN ] BLE receive: {ex.Message}");
        }
    }

    /// <summary>BLE 名は 12 バイトに切り詰められている可能性があるため、自 PC 名の先頭一致も自分とみなす。</summary>
    private bool IsSelfName(string name)
    {
        // 自己判定は他 PC を誤って除外しないよう、BLE の切り詰め長に近い名前だけ前方一致を許す。
        if (string.Equals(name, _machineName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        int bytes = Encoding.UTF8.GetByteCount(name);
        return bytes > BleNameLimit - 4 && bytes <= BleNameLimit &&
               _machineName.StartsWith(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>BLE で受け取った IPv4 が接続先として妥当か (0 / ループバック / マルチキャスト / ブロードキャスト / APIPA / 自 PC を除外)。</summary>
    private bool IsUsableUnicast(uint address)
    {
        if (address == 0 || address == uint.MaxValue ||
            (address >> 24) == 127 ||
            (address >> 28) == 0xE ||
            (address & 0xFFFF0000u) == 0xA9FE0000u)
        {
            return false;
        }

        lock (_nicGate)
        {
            return !_localIPv4.Contains(address);
        }
    }

    private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        lock (_bleGate)
        {
            _watcherStatus = args.Error == Windows.Devices.Bluetooth.BluetoothError.Success
                ? "STOPPED"
                : "ERR:" + args.Error.ToString().ToUpperInvariant();
        }

        BleStatusChanged?.Invoke(BleStatus);
    }

    private void OnPublisherStatusChanged(BluetoothLEAdvertisementPublisher sender, BluetoothLEAdvertisementPublisherStatusChangedEventArgs args)
    {
        lock (_bleGate)
        {
            _publisherStatus = args.Error == Windows.Devices.Bluetooth.BluetoothError.Success
                ? args.Status.ToString().ToUpperInvariant()
                : "ERR:" + args.Error.ToString().ToUpperInvariant();
        }

        BleStatusChanged?.Invoke(BleStatus);
    }

    // ==================================================================
    // 接続ステートマシン & 役割固定 (仕様書 5.3)
    // ==================================================================

    /// <summary>
    /// 指定ピアへ接続を要求する (自分 = Client 固定、手動の [ 接続 ])。
    /// 手動で要求した相手は自動再接続の一時停止を解除する (切断ボタンで止めた自動リンクを再開する)。
    /// </summary>
    public Task<bool> RequestConnectionAsync(PeerInfo peer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ResumeAutoLink(peer.MachineName, peer.BluetoothAddress);
        return RequestConnectionCoreAsync(peer, automatic: false, cancellationToken);
    }

    /// <summary>
    /// 接続要求の本体 (手動 / 信頼済みピアへの自動接続 AUTO_CONNECT の共通処理)。
    /// 接続要求と承認は Bluetooth Classic (RFCOMM) だけで行い、LAN TCP / UDP は接続に使わない:
    /// 1. BLE / ペアリング済み一覧で得た相手の Public Bluetooth アドレスへ RFCOMM で CONNECT_REQ を送る
    /// 2. 相手側で [ 承認 ] (信頼済みなら自動承認) されると APPROVED が返り、Bluetooth 経路で接続完了 (LINKED)
    /// 3. その後、データ経路を LAN TCP (届けば) &gt; Wi-Fi Direct &gt; RFCOMM の順に切り替える (UpgradeDataPathAsync)
    /// 相手の Bluetooth アドレスが不明 / RFCOMM が届かない / 拒否 / 承認期限切れなら Idle へ戻る。
    /// </summary>
    private async Task<bool> RequestConnectionCoreAsync(PeerInfo peer, bool automatic, CancellationToken cancellationToken)
    {
        Session? session = TryBeginSession(peer.MachineName, P2PRole.Client, P2PLinkKind.None, P2PConnectionState.Requesting);
        if (session == null)
        {
            if (!automatic)
            {
                ReportDiagnostic($"[ WARN ] LINK busy ({State}), request to {peer.MachineName} not sent");
            }

            return false;
        }

        CancellationToken token = session.Cts.Token;
        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state => ((Session)state!).Cts.Cancel(), session);
        try
        {
            ulong bluetoothAddress = peer.BluetoothAddress != 0 ? peer.BluetoothAddress : FindPeerBluetoothAddress(peer.MachineName);
            if (bluetoothAddress == 0)
            {
                CloseSession(session, $"[ FAIL ] LINK {peer.MachineName}: Bluetooth address unknown (not seen via BLE and not paired); connecting requires Bluetooth");
                return false;
            }

            if (!_rfcommClientReady)
            {
                CloseSession(session, $"[ FAIL ] LINK {peer.MachineName}: Bluetooth RFCOMM unavailable on this PC (radio off or no classic Bluetooth)");
                return false;
            }

            ReportDiagnostic($"[ INFO ] LINK {(automatic ? "AUTO_CONNECT" : "request")} -> {peer.MachineName} via BLUETOOTH RFCOMM {FormatBluetoothAddress(bluetoothAddress)}");
            long started = Stopwatch.GetTimestamp();
            // RFCOMM セッション トークン (V-02): 承認側が対応していれば ("APPROVED:TOKEN") 両端で共有し、以後の RFCOMM の要求に付ける。
            string rfcommToken = NewAuthToken();
            // V-07: 承認側が RFCOMM の鍵交換に対応していれば ("APPROVED:SECURE")、導出したトークンと暗号を使う。
            RfcommLinkReply reply = await RequestLinkOverRfcommAsync(peer.MachineName, bluetoothAddress, token, rfcommToken).ConfigureAwait(false);
            RfcommRequestResult result = reply.Result;
            string? sessionToken = result switch
            {
                RfcommRequestResult.ApprovedSecure => reply.Cipher!.SessionToken,
                RfcommRequestResult.ApprovedWithToken => rfcommToken,
                _ => null,
            };
            switch (result)
            {
                case RfcommRequestResult.Approved:
                case RfcommRequestResult.ApprovedWithToken:
                case RfcommRequestResult.ApprovedSecure:
                    if (EstablishBluetoothSession(session, bluetoothAddress, sessionToken, reply.Cipher))
                    {
                        ReportDiagnostic($"[ OK ] LINK approved via BLUETOOTH RFCOMM ({ElapsedMs(started)} ms)");
                        return true;
                    }

                    // D-01: セッションに渡せなかった RFCOMM の鍵は消す。
                    reply.Cipher?.Dispose();
                    return IsSessionConnected(session);
                case RfcommRequestResult.Rejected:
                    CloseSession(session, $"[ INFO ] LINK rejected by {peer.MachineName}");
                    return false;
                case RfcommRequestResult.Busy:
                    CloseSession(session, $"[ WARN ] LINK {peer.MachineName} is busy");
                    return false;
                case RfcommRequestResult.Unreachable:
                    CloseSession(session, $"[ FAIL ] LINK {peer.MachineName}: BLUETOOTH RFCOMM unreachable (out of range, Bluetooth off, or 1210M14R10 not running)");
                    return false;
                default:
                    CloseSession(session, $"[ FAIL ] LINK no approval from {peer.MachineName} (timeout)");
                    return false;
            }
        }
        catch (OperationCanceledException)
        {
            CloseSession(session, $"[ INFO ] LINK request to {peer.MachineName} cancelled");
            return false;
        }
        catch (Exception ex) when (ex is SocketException or IOException or InvalidDataException or COMException or ObjectDisposedException or UnauthorizedAccessException)
        {
            CloseSession(session, $"[ FAIL ] LINK {peer.MachineName}: {ex.Message}");
            return false;
        }
    }

    private static string ElapsedMs(long startTimestamp)
    {
        return Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture);
    }

    // ==================================================================
    // データ経路の切り替え (LINKED 後: LAN TCP > Wi-Fi Direct > Bluetooth RFCOMM)
    // ==================================================================

    /// <summary>
    /// RFCOMM で接続完了した要求側から呼ぶ。データ経路を LAN TCP、届かなければ Wi-Fi Direct へ切り替える。
    /// どちらも使えなければ RFCOMM のまま継続する (セッションは閉じない)。切り替えの合図はすべて RFCOMM で送る (Out-of-Band)。
    /// </summary>
    private async Task UpgradeDataPathAsync(Session session)
    {
        if (!session.TryBeginUpgrade())
        {
            return;
        }

        NotifyUpgradeStarted();
        try
        {
            await UpgradeDataPathCoreAsync(session).ConfigureAwait(false);
        }
        finally
        {
            // 切り替えの完了 (成功 / 失敗) を、完了を待っている大きなファイルの送信へ知らせる。
            session.EndUpgrade();
            NotifyUpgradeEnded();
        }
    }

    private async Task UpgradeDataPathCoreAsync(Session session)
    {
        var report = new DataPathReport();
        if (!_allowLanPath)
        {
            report.Lan = "disabled (allow_lan_path = false)";
        }
        else if (await TryUpgradeToLanAsync(session, report).ConfigureAwait(false))
        {
            return;
        }

        if (_wfdIdleTeardown > TimeSpan.Zero)
        {
            // オンデマンド: 接続直後には Wi-Fi Direct を張らない (Wi-Fi アダプタを省電力状態のまま保つ)。
            // 大きなファイル / HotSync の送信前にだけ昇格し (PrepareRouteForLargeTransferAsync)、アイドルが続いたら破棄する。
            report.WiFiDirect = _wifiDirectEnabled
                ? $"on demand (large files / HotSync; released after {FormatDuration(_wfdIdleTeardown)} idle)"
                : "disabled (wifi_direct_enabled = false)";
        }
        else if (await TryUpgradeToWiFiDirectAsync(session, report).ConfigureAwait(false))
        {
            return;
        }
        else
        {
            // 接続直後の昇格を待っていた大きなファイルの送信が、失敗の理由を参照できるようにする (EndUpgrade の前)。
            session.LastWiFiDirectFailure = report.WiFiDirect;
            session.LastWiFiDirectPeerFirewallBlocked = report.PeerFirewallBlocked;
        }

        if (report.YieldedToPeer)
        {
            // 相手の昇格要求を受けて承認側に回った: PATH 行は承認側の受付の表示のままにする。
            ReportDiagnostic($"[ INFO ] DATA PATH Wi-Fi Direct: {report.WiFiDirect}");
            return;
        }

        if (IsBluetoothConnected(session))
        {
            // LAN / Wi-Fi Direct を使えなかった理由を PATH 行とログに残す (どの経路で送るかを明確にする)。
            string summary = $"BLUETOOTH RFCOMM (LAN: {report.Lan}; Wi-Fi Direct: {report.WiFiDirect})";
            ReportDiagnostic("[ INFO ] DATA PATH " + summary);
            SetDataPath(summary);
        }
    }

    /// <summary>データ経路の切り替えを試した結果 (LAN / Wi-Fi Direct を使えなかった理由) を PATH 行に出すための記録。</summary>
    private sealed class DataPathReport
    {
        public string Lan { get; set; } = "not tried";
        public string WiFiDirect { get; set; } = "not tried";

        /// <summary>Wi-Fi Direct のリンクは確立したが、相手の Windows ファイアウォールが TCP 50055 / 50056 をブロックしていると相手が答えた。</summary>
        public bool PeerFirewallBlocked { get; set; }

        /// <summary>相手から先に Wi-Fi Direct の昇格要求が届いたため、自分の要求側の処理を始めずに (または中断して) 承認側に回った。</summary>
        public bool YieldedToPeer { get; set; }
    }

    /// <summary>
    /// LAN TCP への切り替え: RFCOMM で LAN_REQ を送って相手の LAN IPv4 (LAN_READY) を受け取り、TCP 50055 へ接続して
    /// CONNECT_REQ -> CONNECT_ACK を交わす。成功したら以後のデータ経路は TCP 50055 / 50056。届かなければ false。
    /// </summary>
    private async Task<bool> TryUpgradeToLanAsync(Session session, DataPathReport report)
    {
        CancellationToken token = session.Cts.Token;
        string peerName = session.PeerName;
        ulong bluetoothAddress = GetSessionBluetoothAddress(session);
        if (bluetoothAddress == 0)
        {
            return false;
        }

        // 端末間分離として記憶したネットワークでは、LAN_REQ と TCP の接続待ちを省く。
        if (SkipLanOnIsolatedNetwork(report))
        {
            return false;
        }

        P2PControlChannel? channel = null;
        bool adopted = false;
        try
        {
            // 昇格トークン (V-03): RFCOMM で相手へ渡し、TCP 50055 の CONNECT_REQ で HMAC として示す。
            string upgradeToken = NewAuthToken();
            lock (_sessionGate)
            {
                session.OutgoingUpgradeToken = upgradeToken;
            }

            IPAddress? address = await RequestLanReadyAsync(peerName, bluetoothAddress, report, token, upgradeToken).ConfigureAwait(false);
            if (address == null)
            {
                return false;
            }

            channel = await ConnectControlAsync(address, LanUpgradeConnectTimeout, token).ConfigureAwait(false);
            if (channel == null)
            {
                // このセッションの以後の再昇格では LAN を試さない (毎回の待ち時間を重ねない)。自分の LAN の IPv4 が変わったら試し直す。
                session.LanPathRuledOut = true;
                string milliseconds = LanUpgradeConnectTimeout.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture);
                report.Lan = $"TCP {address}:{_controlPort} unreachable from {LocalLanAddressText() ?? "-"} within {milliseconds} ms (AP isolation / firewall / other network)";
                ReportDiagnostic($"[ INFO ] DATA PATH LAN {report.Lan}, trying Wi-Fi Direct");
                RememberIsolatedLanNetwork(address, $"TCP {address}:{_controlPort} did not connect within {milliseconds} ms");
                return false;
            }

            string? refused = await SendAuthenticatedConnectAsync(channel, upgradeToken, token).ConfigureAwait(false);
            if (refused != null)
            {
                string reply = refused;
                report.Lan = $"refused by peer ({reply})";
                ReportDiagnostic($"[ INFO ] DATA PATH LAN TCP {report.Lan}, trying Wi-Fi Direct");
                return false;
            }

            if (!TryAdoptDataLink(session, channel, P2PLinkKind.Lan, null))
            {
                return false;
            }

            adopted = true;
            ReportDiagnostic($"[ OK ] DATA PATH switched to LAN TCP {address} ({peerName})");
            EstablishSession(session, channel, null);
            return true;
        }
        catch (OperationCanceledException)
        {
            // セッション終了: 以降の切り替えも行わない。
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidDataException)
        {
            report.Lan = "TCP failed: " + ex.Message;
            ReportDiagnostic($"[ WARN ] DATA PATH LAN TCP failed ({ex.Message}), trying Wi-Fi Direct");
            return false;
        }
        finally
        {
            if (!adopted)
            {
                channel?.Dispose();
            }
        }
    }

    // 端末間分離 (クライアント セパレーション) の記憶 (2026-11-11 ユーザー指示): 同じサブネットにいる相手の LAN の IPv4 へ TCP 50055 が
    // 届かなかったネットワークの識別子 (アダプタ ID | 自分の IPv4 / マスク | ゲートウェイ)。そのネットワークにつながっている間は
    // LAN の確認 (RFCOMM の LAN_REQ と TCP の接続待ち 2.5 秒) を省いて Wi-Fi Direct へ進む。メモリにだけ持ち、
    // 自分の LAN の IPv4 が変わった時 (RefreshNics) とアプリの再起動で忘れる。_nicGate で保護する。
    private string? _lanIsolatedNetworkKey;
    private string? _lanIsolatedDetail;

    /// <summary>
    /// 今の LAN (物理 Wi-Fi / Ethernet) の識別子と表示用の名前。LAN が無ければ null。
    /// 識別子はアダプタ ID、自分の IPv4 とマスク、既定のゲートウェイの IPv4 (同じ社内 Wi-Fi なら同じ値になる)。
    /// </summary>
    private string? CurrentLanNetworkKey(out string label)
    {
        LocalNic? lan;
        lock (_nicGate)
        {
            lan = _lanNic;
        }

        if (lan == null)
        {
            label = "-";
            return null;
        }

        string gateway = LookupIPv4Gateway(lan.Id) ?? "-";
        label = lan.Name + " " + lan.Address + " / " + lan.Mask + " gw " + gateway;
        return lan.Id + "|" + lan.Address + "/" + lan.Mask + "|" + gateway;
    }

    /// <summary>アダプタ (ID) の既定のゲートウェイの IPv4 (無ければ null)。LAN の確認の前に 1 回だけ調べる (周期的には調べない)。</summary>
    private static string? LookupIPv4Gateway(string nicId)
    {
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!string.Equals(nic.Id, nicId, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (GatewayIPAddressInformation gateway in nic.GetIPProperties().GatewayAddresses)
                {
                    if (gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any))
                    {
                        return gateway.Address.ToString();
                    }
                }

                return null;
            }
        }
        catch (NetworkInformationException)
        {
            // 調べられなければゲートウェイ無しの識別子にする (アダプタ ID と IPv4 だけでも同じネットワークを見分けられる)。
        }

        return null;
    }

    /// <summary>相手の LAN の IPv4 が自分の LAN と同じサブネットか (別のサブネットなら、届かないのは端末間分離ではなくルーティングのため記憶しない)。</summary>
    private bool IsOnLocalLanSubnet(IPAddress peer)
    {
        LocalNic? lan;
        lock (_nicGate)
        {
            lan = _lanNic;
        }

        if (lan == null || peer.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        uint mask = ToUInt32(lan.Mask);
        return (ToUInt32(peer) & mask) == (ToUInt32(lan.Address) & mask);
    }

    /// <summary>
    /// 今のネットワークが端末間分離として記憶されていれば、LAN の確認を省いた理由 (report.Lan とログ) を書いて true。
    /// </summary>
    private bool SkipLanOnIsolatedNetwork(DataPathReport report)
    {
        string? key = CurrentLanNetworkKey(out string label);
        string? detail;
        lock (_nicGate)
        {
            if (key == null || !string.Equals(key, _lanIsolatedNetworkKey, StringComparison.Ordinal))
            {
                return false;
            }

            detail = _lanIsolatedDetail;
        }

        report.Lan = "skipped (client-isolated network " + label + ": " + (detail ?? "TCP unreachable earlier") + ")";
        ReportDiagnostic("[ INFO ] DATA PATH LAN skipped on " + label + " (TCP to peers on this network was unreachable earlier: " +
                         (detail ?? "-") + "), going straight to Wi-Fi Direct");
        return true;
    }

    /// <summary>今のネットワークを端末間分離として記憶する (同じサブネットの相手へ TCP 50055 が届かなかった時)。</summary>
    private void RememberIsolatedLanNetwork(IPAddress peer, string detail)
    {
        if (!IsOnLocalLanSubnet(peer))
        {
            return;
        }

        string? key = CurrentLanNetworkKey(out string label);
        if (key == null)
        {
            return;
        }

        lock (_nicGate)
        {
            _lanIsolatedNetworkKey = key;
            _lanIsolatedDetail = detail;
        }

        ReportDiagnostic("[ INFO ] DATA PATH LAN: " + label + " remembered as client-isolated (peer " + peer +
                         " is on the same subnet but TCP did not connect); LAN checks are skipped on this network until it changes");
    }

    /// <summary>
    /// 再昇格 (送信前 / 装填時 / 接続直後の再試行 / 経路設定の変更) でも、Wi-Fi Direct より先に LAN TCP を試す
    /// (2026-11-11 ユーザー指示。以前は接続直後の 1 回しか LAN を試さず、その 1 回を逃すか LAN の制御チャネルが切れた後は
    /// 同じルーターにつながっていても Wi-Fi Direct だけを試していた)。次の時は試さずに false:
    /// - allow_lan_path = false
    /// - 承認側 (LAN への切り替えは要求側だけが始める。両側から同時に TCP 50055 へ接続し合って制御チャネルを取り違えないため)
    /// - このセッションで相手の LAN へ TCP が届かなかった (LanPathRuledOut)
    /// </summary>
    private async Task<bool> TryReupgradeToLanAsync(Session session, DataPathReport report)
    {
        if (!_allowLanPath)
        {
            report.Lan = "disabled (allow_lan_path = false)";
            return false;
        }

        if (session.Role != P2PRole.Client)
        {
            report.Lan = "not tried (the requesting side switches to LAN)";
            return false;
        }

        if (session.LanPathRuledOut)
        {
            report.Lan = "skipped (TCP unreachable earlier in this session)";
            return false;
        }

        return await TryUpgradeToLanAsync(session, report).ConfigureAwait(false);
    }

    /// <summary>RFCOMM で LAN_REQ を送り、相手の物理 LAN の IPv4 を受け取る。相手に LAN が無い / 断った場合は null。</summary>
    private async Task<IPAddress?> RequestLanReadyAsync(string peerName, ulong bluetoothAddress, DataPathReport report, CancellationToken token, string upgradeToken)
    {
        RfcommConnection? connection = await ConnectRfcommAsync(bluetoothAddress, token).ConfigureAwait(false);
        if (connection == null)
        {
            report.Lan = "request not delivered (RFCOMM unreachable)";
            ReportDiagnostic("[ WARN ] DATA PATH request not delivered (RFCOMM unreachable), staying on BLUETOOTH RFCOMM");
            return null;
        }

        using (connection)
        {
            try
            {
                await WriteRfcommHeaderAsync(connection, RfcommTypeLanRequest, null, 0, token, upgradeToken: upgradeToken, upgradeAddress: LocalLanAddressText()).ConfigureAwait(false);
                string? reply = await ReadRfcommLineWithTimeoutAsync(connection, HandshakeTimeout, token).ConfigureAwait(false);
                if (reply != null &&
                    reply.StartsWith(LanReadyPrefix, StringComparison.Ordinal) &&
                    IPAddress.TryParse(reply.AsSpan(LanReadyPrefix.Length), out IPAddress? address) &&
                    address.AddressFamily == AddressFamily.InterNetwork &&
                    IsUsableUnicast(ToUInt32(address)))
                {
                    return address;
                }

                report.Lan = $"not offered by peer ({reply ?? "NO_REPLY"})";
                ReportDiagnostic($"[ INFO ] DATA PATH LAN not offered by {peerName} ({reply ?? "NO_REPLY"}), trying Wi-Fi Direct");
                return null;
            }
            catch (Exception ex) when (IsRfcommFailure(ex, token))
            {
                report.Lan = "request failed: " + ex.Message;
                ReportDiagnostic($"[ WARN ] DATA PATH LAN request failed ({DescribeException(ex)}), trying Wi-Fi Direct");
                return null;
            }
        }
    }

    /// <summary>
    /// 承認側: RFCOMM の LAN_REQ を処理する。Bluetooth 経路で接続中の相手からのみ受け付け、自分の物理 LAN の IPv4 を
    /// "LAN_READY:&lt;IPv4&gt;" で返し、受付期間中だけ TCP 50055 での切り替えを受け入れる。LAN が無ければ REJECTED。
    /// </summary>
    private async Task HandleRfcommLanRequestAsync(RfcommConnection connection, string sender, RfcommHeader header, CancellationToken token)
    {
        Session? session = GetBluetoothSession(sender, connection.RemoteAddress);
        uint lanAddress;
        lock (_nicGate)
        {
            lanAddress = _lanAddressValue;
        }

        if (session == null || lanAddress == 0 || !_allowLanPath)
        {
            // 通常の LAN を使わない構成 (allow_lan_path = false) では LAN への切り替えを受け付けない。
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session))
            {
                session = null;
            }
            else
            {
                session.LanUpgradePending = true;
                // 昇格トークンと相手の LAN の IPv4 を覚え、TCP 50055 の CONNECT_REQ をこの 2 つで照合する (V-03)。
                session.IncomingUpgradeToken = NormalizeAuthToken(header.UpgradeToken);
                session.ExpectedUpgradeAddress = ParseUpgradeAddress(header.UpgradeAddress);
            }
        }

        if (session == null)
        {
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        Observe(ExpireLanUpgradeWindowAsync(session));
        await TryWriteRfcommLineAsync(connection, LanReadyPrefix + FromUInt32(lanAddress), token).ConfigureAwait(false);
    }

    /// <summary>LAN への切り替えの受付期間 (LanUpgradeWindow) が過ぎたら受付を閉じる。</summary>
    private async Task ExpireLanUpgradeWindowAsync(Session session)
    {
        try
        {
            await Task.Delay(LanUpgradeWindow, session.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_sessionGate)
        {
            if (ReferenceEquals(_session, session))
            {
                session.LanUpgradePending = false;
                session.ExpectedUpgradeAddress = null;
            }
        }

        session.SignalPathChange();
    }

    /// <summary>接続 (または接続試行・承認待ち) を終了し Idle へ戻す。接続中なら相手へ DISCONNECT を通知する。</summary>
    /// <remarks>ユーザー操作による切断のため、この相手への自動再接続 (AUTO_CONNECT / 自動承認) を一時停止する。</remarks>
    public async Task DisconnectAsync()
    {
        Session? session;
        lock (_sessionGate)
        {
            session = _session;
        }

        if (session == null)
        {
            return;
        }

        P2PControlChannel? control = session.Control;
        if (control != null && State == P2PConnectionState.Connected)
        {
            using var cts = new CancellationTokenSource(DisconnectNotifyTimeout);
            try
            {
                await control.WriteLineAsync(CmdDisconnect, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // 通知できなくても相手は TCP 切断 / KeepAlive で検知するため、そのまま閉じる。
            }
        }

        // Bluetooth 経路は常時接続のソケットを持たないため、閉じた後に RFCOMM で DISCONNECT を通知する。
        ulong bluetoothPeer = 0;
        string? rfcommToken = null;
        E2ee.RfcommCipher? rfcommCipher = null;
        string peerName = session.PeerName;
        lock (_sessionGate)
        {
            if (ReferenceEquals(_session, session) && State == P2PConnectionState.Connected && session.Link == P2PLinkKind.Bluetooth)
            {
                bluetoothPeer = session.PeerBluetoothAddress;
                rfcommToken = session.RfcommToken;
                // D-01: 鍵は DISCONNECT の通知に引き渡し、通知の後で消す (CloseSession では消さない)。
                rfcommCipher = session.RfcommCipher;
                session.RfcommCipher = null;
            }
        }

        SuspendAutoLink(peerName, bluetoothPeer != 0 ? bluetoothPeer : FindPeerBluetoothAddress(peerName), "manual disconnect");
        CloseSession(session, "[ INFO ] LINK disconnected");
        if (bluetoothPeer != 0)
        {
            Observe(NotifyRfcommDisconnectAsync(peerName, bluetoothPeer, rfcommToken, rfcommCipher));
        }
        else
        {
            // D-01: 通知しない場合は、引き渡しを受けた RFCOMM の鍵をここで消す。
            rfcommCipher?.Dispose();
        }
    }

    // ==================================================================
    // 拒否後のクールダウン
    // ==================================================================

    /// <summary>拒否した相手からの接続要求を一定時間 (RejectCooldown) 無視する (承認バーの連続表示を防ぐ)。</summary>
    private void StartRejectCooldown(string targetName)
    {
        lock (_rejectGate)
        {
            _rejectTarget = targetName;
            _rejectCooldownUntil = DateTime.UtcNow + RejectCooldown;
        }
    }

    private bool IsInRejectCooldown(string fromName)
    {
        lock (_rejectGate)
        {
            return _rejectTarget != null && DateTime.UtcNow < _rejectCooldownUntil && P2PWireProtocol.NamesMatch(_rejectTarget, fromName);
        }
    }

    // ==================================================================
    // TCP 50055: データ経路の切り替えの受け入れ (LAN TCP / Wi-Fi Direct)
    // ==================================================================

    /// <summary>
    /// TCP 50055 で受けた CONNECT_REQ を処理する。接続要求そのものは受け付けない (接続は Bluetooth RFCOMM のみ)。
    /// Bluetooth 経路で接続中の相手が、RFCOMM の LAN_REQ / WFD_REQ で予告したうえで切り替えに来た場合だけ受け入れ、
    /// PC 名を照合して CONNECT_ACK を返し、以後のデータ経路をこの TCP 接続 (と TCP 50056) に切り替える。それ以外は CONNECT_BUSY。
    /// </summary>
    private async Task HandleIncomingControlAsync(TcpClient client, CancellationToken listenerToken)
    {
        P2PControlChannel? channel = CreateChannel(client);
        if (channel == null)
        {
            return;
        }

        bool handedOff = false;
        try
        {
            // 鍵交換 (E2EE) を済ませてから CONNECT_REQ を読む。平文の CONNECT_REQ (1.4.7 より前の版) は受け付けない。
            try
            {
                await channel.NegotiateAsync(initiator: false, HandshakeTimeout, listenerToken).ConfigureAwait(false);
            }
            catch (E2eeHandshakeException ex)
            {
                if (ex.FirstPlainLine != null && ex.FirstPlainLine.StartsWith(CmdConnectReq, StringComparison.Ordinal))
                {
                    ReportDiagnostic($"[ WARN ] LINK TCP from {channel.RemoteAddress} refused: the peer does not support end-to-end encryption (update 1210M14R10 on the peer to 1.4.7 or later)");
                    await channel.WriteLineAsync(CmdConnectBusy, listenerToken).ConfigureAwait(false);
                }
                else
                {
                    ReportDiagnostic($"[ WARN ] E2EE key exchange from {channel.RemoteAddress} failed: {ex.Message}");
                }

                return;
            }

            string? line = await ReadLineWithTimeoutAsync(channel, HandshakeTimeout, listenerToken).ConfigureAwait(false);
            if (line == null || !line.StartsWith(CmdConnectReq, StringComparison.Ordinal))
            {
                return;
            }

            ParseConnectRequest(line.Substring(CmdConnectReq.Length), out string rawName, out string? requestMac);
            string name = P2PWireProtocol.SanitizePeerName(rawName.AsSpan());
            if (name.Length == 0)
            {
                return;
            }

            byte[]? transcript = channel.TranscriptHash;

            IPAddress remote = channel.RemoteAddress;
            if (!_allowLanPath && !IsInWiFiDirectSubnet(remote))
            {
                // 通常の LAN を使わない構成: Wi-Fi Direct サブネット以外からの TCP は処理しない。
                ReportDiagnostic($"[ INFO ] LINK TCP from {remote} refused (allow_lan_path = false: Wi-Fi Direct subnet only)");
                await channel.WriteLineAsync(CmdConnectBusy, listenerToken).ConfigureAwait(false);
                return;
            }

            Session? upgrade = null;
            P2PLinkKind kind = P2PLinkKind.None;
            string? denied = null;
            string? acceptedToken = null;
            lock (_sessionGate)
            {
                Session? current = _session;
                if (current != null &&
                    State == P2PConnectionState.Connected &&
                    current.Link == P2PLinkKind.Bluetooth &&
                    current.Control == null &&
                    P2PWireProtocol.NamesMatch(current.PeerName, name))
                {
                    if (current.WfdDevice != null && IsInWiFiDirectSubnet(remote))
                    {
                        kind = P2PLinkKind.WiFiDirect;
                    }
                    else if (current.LanUpgradePending)
                    {
                        kind = P2PLinkKind.Lan;
                    }
                    else if (current.WfdDevice != null)
                    {
                        kind = P2PLinkKind.WiFiDirect;
                    }

                    if (kind != P2PLinkKind.None)
                    {
                        // 昇格の照合 (V-03): RFCOMM で受け取った昇格トークンの HMAC (鍵交換のトランスクリプトに束縛) が一致し、
                        // LAN は接続元が LAN_REQ で通知された IPv4 と完全一致、Wi-Fi Direct はそのサブネットからの接続であること。
                        // トークンの無い旧形式は、LAN で通知された IPv4 と完全一致する時だけ受け付ける (Wi-Fi Direct は受け付けない)。
                        string? expectedToken = current.IncomingUpgradeToken;
                        bool macValid = requestMac != null && expectedToken != null && transcript != null &&
                                        SecretEquals(requestMac, ComputeUpgradeMac(expectedToken, transcript, s_upgradeRequestLabel, rawName));
                        bool addressValid = kind == P2PLinkKind.Lan
                            ? current.ExpectedUpgradeAddress == null ? macValid : remote.Equals(current.ExpectedUpgradeAddress)
                            : IsInWiFiDirectSubnet(remote);
                        bool legacyAllowed = requestMac == null && kind == P2PLinkKind.Lan && current.ExpectedUpgradeAddress != null &&
                                             remote.Equals(current.ExpectedUpgradeAddress);
                        if ((macValid && addressValid) || legacyAllowed)
                        {
                            current.Control = channel;
                            current.Link = kind;
                            current.LanUpgradePending = false;
                            current.WfdUpgradePending = false;
                            current.IncomingUpgradeToken = null;
                            current.ExpectedUpgradeAddress = null;
                            acceptedToken = macValid ? expectedToken : null;
                            upgrade = current;
                        }
                        else
                        {
                            // 受付中の状態 (Pending / トークン / 期待する IPv4) は壊さずに、この接続だけを断る。
                            denied = !macValid
                                ? (requestMac == null ? "no upgrade token" : "upgrade token mismatch")
                                : "source address mismatch";
                        }
                    }
                }
            }

            if (denied != null)
            {
                ReportDiagnostic($"[ WARN ] LINK TCP upgrade from {name} ({remote}) rejected: {denied}");
                await channel.WriteLineAsync(CmdConnectDeny, listenerToken).ConfigureAwait(false);
                return;
            }

            if (upgrade == null)
            {
                ReportDiagnostic($"[ INFO ] LINK TCP connect request from {name} ({remote}) refused (connecting is Bluetooth RFCOMM only)");
                await channel.WriteLineAsync(CmdConnectBusy, listenerToken).ConfigureAwait(false);
                return;
            }

            handedOff = true;
            try
            {
                // 受付側も昇格トークンの HMAC を付けて答え、要求側が中間者のいないことを確かめられるようにする。
                string ack = acceptedToken != null && transcript != null
                    ? CmdConnectAck + ":" + ComputeUpgradeMac(acceptedToken, transcript, s_upgradeAckLabel, rawName)
                    : CmdConnectAck;
                await channel.WriteLineAsync(ack, upgrade.Cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                TryFallBackToBluetooth(upgrade, channel, "handshake failed");
                return;
            }

            ReportDiagnostic($"[ OK ] DATA PATH {FormatLink(kind)} accepted from {name} ({remote})");
            EstablishSession(upgrade, channel, null);
            // 承認側で確立した: 確立の前から保っている Wi-Fi の省電力の解除は、最初の転送の終わりまで保つ (転送が始まらなければ時間切れで戻す)。
            ArmWfdPowerHoldExpiry(upgrade);
        }
        catch (OperationCanceledException)
        {
            // 停止要求。
        }
        catch (Exception ex) when (ex is SocketException or IOException or InvalidDataException or ObjectDisposedException)
        {
            ReportDiagnostic($"[ WARN ] LINK incoming TCP request failed: {ex.Message}");
        }
        finally
        {
            if (!handedOff)
            {
                channel.Dispose();
            }
        }
    }

    /// <summary>
    /// 承認後の共通処理: データポート 50056 を待ち受け、Connected へ遷移して制御ループを開始する。
    /// Client 側は続けて HotSync 照合を行う。
    /// </summary>
    private bool EstablishSession(Session session, P2PControlChannel channel, Task<string?>? firstRead)
    {
        TcpListener? dataListener = StartDataListener();
        if (dataListener == null)
        {
            if (firstRead != null)
            {
                ObserveRead(firstRead);
            }

            CloseSession(session, $"[ FAIL ] LINK data port {_dataPort} could not be opened");
            return false;
        }

        string peerName;
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session))
            {
                dataListener.Stop();
                if (firstRead != null)
                {
                    ObserveRead(firstRead);
                }

                return false;
            }

            session.PeerAddress = channel.RemoteAddress;
            session.DataListener = dataListener;
            State = P2PConnectionState.Connected;
            peerName = session.PeerName;
        }

        SetDataPath(FormatLink(session.Link) + " " + channel.RemoteAddress);
        session.SignalPathChange();
        OnStateChanged(P2PConnectionState.Connected, peerName);
        ReportDiagnostic($"[ OK ] LINK connected {peerName} {channel.RemoteAddress} ({FormatLink(session.Link)}, {(session.Role == P2PRole.Client ? "CLIENT" : "GROUP OWNER")})");
        RecordTrustedPeer(peerName, FindPeerBluetoothAddress(peerName));

        CancellationToken token = session.Cts.Token;
        if (session.Link == P2PLinkKind.WiFiDirect)
        {
            // 制御チャネルが確立した時点で、承認側の Publisher / ConnectionListener は不要になる (確立済みの WiFiDirectDevice は維持する)。
            // 動かしたままにすると、Windows が P2P の接続遷移で Publisher を止めた時に 2 つ目の Wi-Fi Direct セッションと競合する
            // (Windows の「Wi-Fi Direct application は Wi-Fi Direct application と共に使用することができない」の通知)。
            StopWiFiDirectListening();

            // オンデマンドの Wi-Fi Direct: 転送が無いまま wifi_direct_idle_teardown_seconds が過ぎたら Bluetooth へ戻す。
            ArmWfdIdleTeardown(session);
        }

        Observe(Task.Run(() => DataAcceptLoopAsync(session, dataListener, token), CancellationToken.None));
        Observe(Task.Run(() => SessionLoopAsync(session, channel, firstRead), CancellationToken.None));
        if (session.Role == P2PRole.Client)
        {
            Observe(Task.Run(() => RunInitialHotSyncCheckAsync(session), CancellationToken.None));
        }

        return true;
    }

    private Session? TryBeginSession(string peerName, P2PRole role, P2PLinkKind link, P2PConnectionState initialState)
    {
        Session session;
        lock (_sessionGate)
        {
            if (_session != null || _disposed)
            {
                return null;
            }

            session = new Session(peerName, role, link);
            _session = session;
            State = initialState;
        }

        OnStateChanged(initialState, peerName);
        return session;
    }

    private bool TrySetState(Session session, P2PConnectionState state)
    {
        string peerName;
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session))
            {
                return false;
            }

            State = state;
            peerName = session.PeerName;
        }

        OnStateChanged(state, peerName);
        return true;
    }

    /// <summary>現在の状態が <paramref name="expected"/> の時だけ遷移する (並行する承認経路で状態を巻き戻さないため)。</summary>
    private bool TrySetStateFrom(Session session, P2PConnectionState expected, P2PConnectionState state)
    {
        string peerName;
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session) || State != expected)
            {
                return false;
            }

            State = state;
            peerName = session.PeerName;
        }

        OnStateChanged(state, peerName);
        return true;
    }

    private bool AttachControl(Session session, P2PControlChannel channel)
    {
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session))
            {
                return false;
            }

            session.Control = channel;
            return true;
        }
    }

    private Session? GetConnectedSession()
    {
        lock (_sessionGate)
        {
            return State == P2PConnectionState.Connected ? _session : null;
        }
    }

    /// <summary>セッションを破棄して Idle へ戻す。既に別セッションへ切り替わっている場合は何もしない。</summary>
    private void CloseSession(Session session, string? reason)
    {
        TcpListener? dataListener;
        P2PControlChannel? control;
        Windows.Devices.WiFiDirect.WiFiDirectDevice? wfdDevice;
        E2ee.RfcommCipher? rfcommCipher;
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            _session = null;
            State = P2PConnectionState.Idle;
            dataListener = session.DataListener;
            session.DataListener = null;
            control = session.Control;
            session.Control = null;
            wfdDevice = session.WfdDevice;
            session.WfdDevice = null;
            session.WfdUpgradePending = false;
            rfcommCipher = session.RfcommCipher;
            session.RfcommCipher = null;
            DisposeWfdIdleTimerLocked(session);
        }

        // Wi-Fi Direct の確立のために外した Wi-Fi の省電力を、セッションの終了で必ず元へ戻す。
        ReleaseWfdPowerHold(session, "session closed");

        // D-02: 解放の各段階は前の段階の例外に関係なく必ず行う (キャンセルの登録先の例外 / ソケットの例外で
        // Wi-Fi Direct のリンクや待ち受けが残らないようにする)。セッションの CTS はキャンセルだけ行い、破棄はしない
        // (タイマーも待機ハンドルも持たないため解放するものが無く、閉じた後も他の処理が Token を参照するため)。
        try
        {
            try
            {
                session.Cts.Cancel();
            }
            catch (AggregateException ex)
            {
                ReportDiagnostic($"[ WARN ] LINK close: cancellation callback failed ({ex.InnerException?.Message ?? ex.Message})");
            }

            session.SignalPathChange();
            try
            {
                control?.Dispose();
                dataListener?.Stop();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                ReportDiagnostic($"[ INFO ] LINK close: socket release reported {ex.Message}");
            }

            SetDataPath("-");
        }
        finally
        {
            // D-01: RFCOMM の鍵を消す。
            rfcommCipher?.Dispose();
            // Wi-Fi Direct のリンクと受付 (Publisher / Listener) を必ず解放する (仮想アダプタのリソースを次回へ持ち越さない)。
            try
            {
                DisposeWiFiDirectDevice(wfdDevice);
            }
            finally
            {
                StopWiFiDirectListening();
            }
        }

        if (reason != null)
        {
            ReportDiagnostic(reason);
        }

        OnStateChanged(P2PConnectionState.Idle, null);
    }

    private void OnStateChanged(P2PConnectionState state, string? peerName)
    {
        if (_disposed)
        {
            return;
        }

        // BLE / UDP のステータス nibble で自分の接続状態を近接ピアへ告知する。
        SetLocalStatus((byte)state);
        ConnectionStateChanged?.Invoke(state, peerName);
        if (Volatile.Read(ref _displayOff) != 0)
        {
            // 画面 OFF の間に接続 / 切断された: 接続中は BLE を動かし、切断されたら止める。
            EvaluateDiscoveryPause();
        }

        if (state == P2PConnectionState.Idle)
        {
            // 未接続に戻ったら、近くにいる信頼済みピアへの自動リンクを評価する (イベント駆動。周期的な再試行はしない)。
            TryAutoLinkKnownPeers();
        }
    }

    /// <summary>同時要求時の役割決定: 自 PC 名が相手より大きい (序数比較) 側が要求を取り下げ GroupOwner へ回る。</summary>
    private bool ShouldYieldTo(string remoteName)
    {
        return string.Compare(_machineName, remoteName, StringComparison.OrdinalIgnoreCase) > 0;
    }

    // ==================================================================
    // TCP 50055 制御チャネル (仕様書 5.4)
    // ==================================================================

    private void StartControlListener()
    {
        var listener = new TcpListener(IPAddress.Any, _controlPort) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            listener.Stop();
            ReportDiagnostic($"[ FAIL ] TCP control bind {_controlPort}: {ex.SocketErrorCode}");
            return;
        }

        _controlListener = listener;
        _listenerCts = new CancellationTokenSource();
        CancellationToken token = _listenerCts.Token;
        // AcceptTcpClientAsync はカーネル待機 (ポーリングなし)。
        _controlAcceptTask = Task.Run(() => AcceptControlLoopAsync(listener, token), token);
        ReportDiagnostic($"[ OK ] TCP control listening on {_controlPort}");
    }

    private void StopControlListener()
    {
        CancellationTokenSource? cts = _listenerCts;
        _listenerCts = null;
        cts?.Cancel();

        TcpListener? listener = _controlListener;
        _controlListener = null;
        listener?.Stop();

        try
        {
            _controlAcceptTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // キャンセル / 破棄による終了はループ内で処理済み。
        }

        cts?.Dispose();
        _controlAcceptTask = null;
    }

    private async Task AcceptControlLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                // 待ち受けが停止済み (Stop() 後の AcceptTcpClientAsync は "Not listening" になる)。
                break;
            }
            catch (SocketException ex)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                ReportDiagnostic($"[ WARN ] TCP control accept: {ex.SocketErrorCode}");
                continue;
            }

            Observe(HandleIncomingControlAsync(client, token));
        }
    }

    /// <summary>Connected 中の制御行を受信して処理する。切断 / DISCONNECT でセッションを閉じる。</summary>
    private async Task SessionLoopAsync(Session session, P2PControlChannel channel, Task<string?>? firstRead)
    {
        CancellationToken token = session.Cts.Token;
        string reason = $"[ INFO ] LINK closed by {session.PeerName}";
        bool closedByPeerOrLocal = false;
        // 切断の診断 (2026-11-11 ユーザー指示): 相手の正常な切断 (FIN) か、例外 (RST / 無応答 / 復号の失敗) かを記録する。
        string? lossCause = "peer closed the TCP connection (FIN: end of stream, no error)";
        try
        {
            string? line = firstRead != null
                ? await firstRead.ConfigureAwait(false)
                : await channel.ReadLineAsync(token).ConfigureAwait(false);
            while (line != null)
            {
                if (!DispatchControlLine(session, line))
                {
                    // 相手ユーザーが切断した: こちらから勝手に再接続しないよう自動リンクを一時停止する。
                    SuspendAutoLink(session.PeerName, FindPeerBluetoothAddress(session.PeerName), "peer disconnected");
                    reason = $"[ INFO ] LINK {session.PeerName} disconnected";
                    closedByPeerOrLocal = true;
                    break;
                }

                line = await channel.ReadLineAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            reason = $"[ INFO ] LINK closed";
            closedByPeerOrLocal = true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidDataException)
        {
            reason = $"[ WARN ] LINK lost {session.PeerName}: {ex.Message}";
            lossCause = DescribeConnectionFailure(ex);
        }

        if (!closedByPeerOrLocal && session.Link is P2PLinkKind.WiFiDirect or P2PLinkKind.Lan && ReferenceEquals(session.Control, channel))
        {
            ReportDiagnostic(DescribeControlChannelLoss(session, channel, lossCause));
        }

        // Wi-Fi Direct の制御チャネルが切れただけ (相手の DISCONNECT / ローカルの切断ではない) なら、
        // セッションを閉じずに Bluetooth RFCOMM 経路へ戻す。リンク消失イベントで既に戻っている場合も閉じない。
        // オンデマンドの Wi-Fi Direct で転送が無い間に切れた場合は、相手側のアイドル ティアダウン (計画どおりの破棄) とみなす。
        bool peerIdleRelease = _wfdIdleTeardown > TimeSpan.Zero &&
                               session.Link == P2PLinkKind.WiFiDirect &&
                               !session.IsDataTransferActive;
        if (!closedByPeerOrLocal &&
            (IsDetachedByFallBack(session, channel) ||
             TryFallBackToBluetooth(
                 session,
                 channel,
                 peerIdleRelease ? "idle, closed by peer" : "control channel lost",
                 idleTeardown: peerIdleRelease)))
        {
            return;
        }

        // ローカルで既に閉じられている場合 CloseSession は何もしない。
        CloseSession(session, reason);
    }

    /// <summary>制御行を振り分ける。false を返すとセッションを閉じる。</summary>
    private bool DispatchControlLine(Session session, string line)
    {
        if (line.StartsWith(CmdFileStart, StringComparison.Ordinal))
        {
            Observe(HandleFileOfferAsync(session, line.Substring(CmdFileStart.Length), hotSync: false));
        }
        else if (line == CmdFileAck || line.StartsWith(CmdFileNak, StringComparison.Ordinal))
        {
            session.PendingFileReply?.TrySetResult(line);
        }
        else if (line == CmdFileDone || line.StartsWith(CmdFileFail, StringComparison.Ordinal))
        {
            session.PendingFileResult?.TrySetResult(line);
        }
        else if (line.StartsWith(CmdClipboardSync, StringComparison.Ordinal))
        {
            HandleClipboardLine(session, line.AsSpan(CmdClipboardSync.Length));
        }
        else if (line.StartsWith(CmdHotSyncCheck, StringComparison.Ordinal))
        {
            Observe(HandleHotSyncCheckAsync(session, line.Substring(CmdHotSyncCheck.Length)));
        }
        else if (line.StartsWith(CmdHotSyncInfo, StringComparison.Ordinal))
        {
            session.PendingHotSyncInfo?.TrySetResult(P2PWireProtocol.ParseManifest(line.Substring(CmdHotSyncInfo.Length)));
        }
        else if (line.StartsWith(CmdHotSyncTrigger, StringComparison.Ordinal))
        {
            Observe(HandleFileOfferAsync(session, line.Substring(CmdHotSyncTrigger.Length), hotSync: true));
        }
        else if (line == CmdDisconnect)
        {
            return false;
        }
        else if (line.Length > 0)
        {
            string head = line.Length > 32 ? line.Substring(0, 32) : line;
            ReportDiagnostic($"[ WARN ] LINK unknown command: {head}");
        }

        return true;
    }

    /// <summary>
    /// 相手の制御ポートへ接続し、鍵交換 (E2EE) まで済ませたチャネルを返す。接続できない / 鍵交換に失敗した (相手が古い版等) なら null。
    /// </summary>
    private async Task<P2PControlChannel?> ConnectControlAsync(IPAddress address, TimeSpan timeout, CancellationToken token)
    {
        TcpClient? client = await TryConnectAsync(address, _controlPort, timeout, token).ConfigureAwait(false);
        P2PControlChannel? channel = client == null ? null : CreateChannel(client);
        if (channel == null)
        {
            return null;
        }

        try
        {
            await channel.NegotiateAsync(initiator: true, HandshakeTimeout, token).ConfigureAwait(false);
            ReportDiagnostic($"[ OK ] E2EE control channel to {address} encrypted (ECDH P-256 + AES-256-GCM)");
            return channel;
        }
        catch (E2eeHandshakeException ex)
        {
            ReportDiagnostic($"[ WARN ] E2EE key exchange with {address} failed: {ex.Message}; not using this TCP path");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            ReportDiagnostic($"[ WARN ] E2EE key exchange with {address} failed: {ex.Message}");
        }

        channel.Dispose();
        return null;
    }

    private P2PControlChannel? CreateChannel(TcpClient client)
    {
        try
        {
            return new P2PControlChannel(client);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            client.Dispose();
            ReportDiagnostic($"[ WARN ] TCP control setup: {ex.Message}");
            return null;
        }
    }

    private static async Task<string?> ReadLineWithTimeoutAsync(P2PControlChannel channel, TimeSpan timeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        try
        {
            return await channel.ReadLineAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task TryWriteLineAsync(P2PControlChannel channel, string line, CancellationToken token)
    {
        try
        {
            await channel.WriteLineAsync(line, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // 相手が既に切断している。呼び出し側でセッションを閉じる。
        }
    }

    private async Task<bool> SendSessionLineAsync(string line, CancellationToken cancellationToken)
    {
        Session? session = GetConnectedSession();
        P2PControlChannel? control = session?.Control;
        if (session == null || control == null)
        {
            return false;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Cts.Token);
        try
        {
            await control.WriteLineAsync(line, linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            CloseSession(session, $"[ WARN ] LINK lost {session.PeerName}: {ex.Message}");
            return false;
        }
    }

    // ==================================================================
    // ファイル / フォルダ送信 (TCP 50056, 64KB チャンク)
    // ==================================================================

    /// <summary>ファイルを送信する。.zip は受信側ユーザーが承認した場合のみ、それ以外は即時に転送し、保存完了 (FILE_DONE) で true。</summary>
    public async Task<bool> SendFileAsync(string filePath, CancellationToken cancellationToken = default, bool forceBluetooth = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            ReportDiagnostic($"[ FAIL ] SEND file not found: {filePath}");
            return false;
        }

        string wireName = P2PFileReceiver.SanitizeFileName(info.Name);
        string header = CmdFileStart + wireName + ":" + info.Length.ToString(CultureInfo.InvariantCulture);
        return await SendPayloadAsync(info.FullName, wireName, info.Length, header, hotSync: false, cancellationToken, forceBluetooth).ConfigureAwait(false);
    }

    /// <summary>フォルダを ZipArchive で一時 ZIP に圧縮し、"フォルダ名.zip" として送信する。送信後に一時 ZIP を削除する。</summary>
    public async Task<bool> SendFolderAsync(string folderPath, CancellationToken cancellationToken = default, bool forceBluetooth = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderPath);
        var directory = new DirectoryInfo(folderPath);
        if (!directory.Exists)
        {
            ReportDiagnostic($"[ FAIL ] SEND folder not found: {folderPath}");
            return false;
        }

        return await SendZipBundleAsync(new[] { directory.FullName }, directory.Name + ".zip", cancellationToken, forceBluetooth).ConfigureAwait(false);
    }

    /// <summary>
    /// 複数のファイル / フォルダを 1 つの一時 ZIP にまとめて送信する (ドラッグ &amp; ドロップ / 複数選択 / エクスプローラーのコピー)。
    /// ZIP 名は "1210M14R10_&lt;日時&gt;_&lt;件数&gt;items.zip"。送信後に一時 ZIP を削除する。受信側では ZIP のため承認が必要。
    /// </summary>
    public async Task<bool> SendBundleAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default, bool forceBluetooth = false)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var existing = new List<string>(paths.Count);
        for (int i = 0; i < paths.Count; i++)
        {
            string path = paths[i];
            if (File.Exists(path) || Directory.Exists(path))
            {
                existing.Add(Path.GetFullPath(path));
            }
            else
            {
                ReportDiagnostic($"[ WARN ] SEND item not found, skipped: {path}");
            }
        }

        if (existing.Count == 0)
        {
            ReportDiagnostic("[ FAIL ] SEND bundle has no existing items");
            return false;
        }

        string archiveName = "1210M14R10_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" +
                             existing.Count.ToString(CultureInfo.InvariantCulture) + "items.zip";
        return await SendZipBundleAsync(existing, archiveName, cancellationToken, forceBluetooth).ConfigureAwait(false);
    }

    /// <summary>項目を一時 ZIP (%TEMP%\1210M14R10) に圧縮して archiveName として送信し、成否にかかわらず一時 ZIP を削除する。</summary>
    private async Task<bool> SendZipBundleAsync(IReadOnlyList<string> paths, string archiveName, CancellationToken cancellationToken, bool forceBluetooth)
    {
        if (GetConnectedSession() == null)
        {
            ReportDiagnostic("[ WARN ] SEND not connected");
            return false;
        }

        string wireName = P2PFileReceiver.SanitizeFileName(archiveName);
        string tempDirectory = Path.Combine(Path.GetTempPath(), "1210M14R10");
        string zipPath = Path.Combine(tempDirectory, Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            Directory.CreateDirectory(tempDirectory);
            ReportDiagnostic($"[ INFO ] SEND compressing {wireName} ({paths.Count} item(s))");
            int skipped = await Task.Run(() => CreateBundleZip(paths, zipPath, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (skipped > 0)
            {
                ReportDiagnostic($"[ WARN ] SEND {skipped} unreadable file(s) skipped");
            }

            long size = new FileInfo(zipPath).Length;
            string header = CmdFileStart + wireName + ":" + size.ToString(CultureInfo.InvariantCulture);
            return await SendPayloadAsync(zipPath, wireName, size, header, hotSync: false, cancellationToken, forceBluetooth).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ReportDiagnostic($"[ INFO ] SEND {wireName} cancelled");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ReportDiagnostic($"[ FAIL ] SEND {wireName}: {ex.Message}");
            return false;
        }
        finally
        {
            P2PFileReceiver.TryDeleteFile(zipPath);
        }
    }

    /// <summary>
    /// ファイル / フォルダを 1 つの ZIP にまとめる。ファイルは ZIP 直下、フォルダは "フォルダ名/..." 配下に入れる。
    /// 直下の名前が重複する場合は "名前 (1)" 形式で区別する。読み取れないファイルはスキップし、その件数を返す。
    /// </summary>
    private static int CreateBundleZip(IReadOnlyList<string> paths, string zipPath, CancellationToken token)
    {
        int skipped = 0;
        var rootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // シンボリックリンク / ジャンクションは循環や意図しない外部参照を避けるため辿らない。
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            using var zipStream = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, ChunkSize);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);
            for (int i = 0; i < paths.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                string path = paths[i];
                var directory = new DirectoryInfo(path);
                if (directory.Exists)
                {
                    string rootName = UniqueRootName(rootNames, P2PFileReceiver.SanitizeFileName(directory.Name));
                    string rootPath = directory.FullName;
                    archive.CreateEntry(rootName + "/");
                    foreach (FileSystemInfo item in directory.EnumerateFileSystemInfos("*", options))
                    {
                        token.ThrowIfCancellationRequested();
                        string entryName = rootName + "/" + Path.GetRelativePath(rootPath, item.FullName).Replace('\\', '/');
                        if (item is DirectoryInfo)
                        {
                            archive.CreateEntry(entryName + "/");
                        }
                        else if (!string.Equals(item.FullName, zipPath, StringComparison.OrdinalIgnoreCase) &&
                                 !AddZipFileEntry(archive, item.FullName, entryName, item.LastWriteTime, buffer, token))
                        {
                            skipped++;
                        }
                    }
                }
                else if (File.Exists(path))
                {
                    string entryName = UniqueRootName(rootNames, P2PFileReceiver.SanitizeFileName(Path.GetFileName(path)));
                    if (!AddZipFileEntry(archive, path, entryName, File.GetLastWriteTime(path), buffer, token))
                    {
                        skipped++;
                    }
                }
                else
                {
                    skipped++;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return skipped;
    }

    /// <summary>1 ファイルを ZIP エントリとして追加する。開けない場合は false (スキップ)。</summary>
    private static bool AddZipFileEntry(ZipArchive archive, string path, string entryName, DateTime lastWriteTime, byte[] buffer, CancellationToken token)
    {
        FileStream source;
        try
        {
            source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        using (source)
        {
            // CPU (= 電力) を抑えるため最速圧縮を使用する。
            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
            entry.LastWriteTime = ClampZipTime(lastWriteTime);
            using Stream target = entry.Open();
            int read;
            while ((read = source.Read(buffer, 0, ChunkSize)) > 0)
            {
                token.ThrowIfCancellationRequested();
                target.Write(buffer, 0, read);
            }
        }

        return true;
    }

    /// <summary>ZIP 直下の名前を重複しないようにする ("名前 (1).拡張子" 形式)。</summary>
    private static string UniqueRootName(HashSet<string> used, string name)
    {
        if (used.Add(name))
        {
            return name;
        }

        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            string candidate = stem + " (" + i.ToString(CultureInfo.InvariantCulture) + ")" + extension;
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static DateTimeOffset ClampZipTime(DateTime local)
    {
        // ZIP (DOS 日時) で表現できる範囲は 1980-2107 年。
        if (local.Year < 1980)
        {
            local = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Local);
        }
        else if (local.Year > 2107)
        {
            local = new DateTime(2107, 12, 31, 0, 0, 0, DateTimeKind.Local);
        }

        return new DateTimeOffset(local);
    }

    /// <summary>
    /// 送信共通処理: 制御ポートでオファー (FILE_START / HOTSYNC_TRIGGER) を送り、FILE_ACK を受けたらデータポートへ接続して
    /// [本体 size バイト][SHA-256 32 バイト] を 64KB チャンクで流す。受信側の FILE_DONE で完了。
    /// 送信は 1 件ずつ直列化する。Bluetooth 経路では RFCOMM の FILE / IMAGE ヘッダー + 本体で送る (HotSync は LAN 経路のみ)。
    /// 終了時に「どの経路で送ったか」をログ ([ OK ] ROUTE ... via ...) と TransferFinished で通知する。
    /// forceBluetooth = true (送信失敗の診断カードの「Bluetooth で強制送信する」= 利用者の明示の操作) は、Wi-Fi Direct / LAN への昇格をせず、
    /// 今 Wi-Fi Direct / LAN でつながっていれば Bluetooth RFCOMM へ切り戻してから送る (大きなファイルは時間がかかることを利用者が承知の上)。
    /// </summary>
    private async Task<bool> SendPayloadAsync(string path, string wireName, long size, string header, bool hotSync, CancellationToken cancellationToken, bool forceBluetooth = false)
    {
        long started = Stopwatch.GetTimestamp();
        if (forceBluetooth && !hotSync)
        {
            Session? current = GetConnectedSession();
            if (current != null && current.Link is P2PLinkKind.Lan or P2PLinkKind.WiFiDirect)
            {
                TryFallBackToBluetooth(current, null, "Bluetooth RFCOMM requested by the user for " + wireName);
            }

            ReportDiagnostic($"[ INFO ] ROUTE {wireName}: sending via BLUETOOTH RFCOMM on user request ({FormatBytes(size)}, estimate {FormatDuration(TimeSpan.FromSeconds(Math.Max(0, size) / BluetoothRateEstimate))})");
        }
        else
        {
            // wifi_direct_min_file_bytes 以上のファイル、または Bluetooth で wifi_direct_large_transfer_seconds 以上かかる見込みなら、
            // 送る前に Wi-Fi Direct へ切り替える (所要時間に含める)。HotSync は TCP 経路でしか送れないため、大きさに関係なく昇格を試す。
            // 切り替えられなければ Bluetooth RFCOMM へフォールバックして送る。中止するのは 25 MiB 以上かつ Bluetooth の見込み 10 分以上の巨大ファイルだけ (HotSync は従来どおり)。
            string? abortMessage = await PrepareRouteForLargeTransferAsync(wireName, size, cancellationToken, force: hotSync, blockBluetoothFallback: !hotSync).ConfigureAwait(false);
            if (abortMessage != null)
            {
                TimeSpan waited = Stopwatch.GetElapsedTime(started);
                TransferFinished?.Invoke(new TransferResult(wireName, false, P2PLinkKind.Bluetooth, size, waited, abortMessage));
                return false;
            }
        }

        P2PLinkKind route = GetConnectedSession()?.Link ?? P2PLinkKind.None;
        string? failureDetail = null;
        var failure = new SendFailure();
        if (route != P2PLinkKind.None)
        {
            ReportDiagnostic($"[ OK ] SENDing {wireName} via {DescribeRouteMode(route)} ({FormatBytes(size)})");
        }

        SendOutcome outcome = await SendPayloadCoreAsync(path, wireName, size, header, hotSync, cancellationToken, failure).ConfigureAwait(false);
        if (outcome == SendOutcome.PathBroken && !hotSync && route is P2PLinkKind.Lan or P2PLinkKind.WiFiDirect)
        {
            // Wi-Fi Direct / LAN のデータ経路が転送中に切れた: セッションは止めずに Bluetooth RFCOMM へ切り戻す。
            // 小さなファイルは同じファイルを RFCOMM で送り直す。巨大ファイル (RequiresFastPath) は RFCOMM では送り直さない
            // (送信前のフォールバック禁止と同じ理由: 数 GB を RFCOMM で送ると十数時間かかりバッテリーを浪費する)。
            Session? session = GetConnectedSession();
            if (session != null &&
                (TryFallBackToBluetooth(session, null, "broken during transfer") || session.Link == P2PLinkKind.Bluetooth))
            {
                if (RequiresFastPath(size) || IsFastRouteMode)
                {
                    // 高速モード (安定 / 超高速ターボ) では大きさに関係なく RFCOMM では送り直さない (黙って 1 MB/s 未満へ落とさない)。
                    // 理由 (完了応答の時間切れ / データポートに届かない / 経路の切断) を具体的に書く。Bluetooth で送るかは利用者が診断カードで選ぶ。
                    failureDetail = $"[ WARN ] ROUTE {wireName}: {FormatLink(route)} で送信できなかったため中止しました - {failure.Reason ?? "転送中に経路が切れました"} (Bluetooth RFCOMM では自動で送り直しません)";
                    ReportDiagnostic(failureDetail);
                }
                else
                {
                    ReportDiagnostic($"[ INFO ] ROUTE {wireName}: {FormatLink(route)} broken ({failure.Reason ?? "path broken"}), resending via BLUETOOTH RFCOMM");
                    route = P2PLinkKind.Bluetooth;
                    failure = new SendFailure();
                    outcome = await SendPayloadCoreAsync(path, wireName, size, header, hotSync, cancellationToken, failure).ConfigureAwait(false);
                }
            }
        }

        bool sent = outcome == SendOutcome.Sent;
        if (route == P2PLinkKind.None)
        {
            return sent;
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        string seconds = elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
        if (!sent && failureDetail == null && failure.Reason != null && route is P2PLinkKind.Lan or P2PLinkKind.WiFiDirect)
        {
            // 自動の送り直しをしなかった失敗も、理由を画面の診断カードへ渡す。
            failureDetail = $"[ WARN ] ROUTE {wireName}: {FormatLink(route)} で送信できませんでした - {failure.Reason}";
        }

        ReportDiagnostic(sent
            ? $"[ OK ] ROUTE {wireName} sent via {FormatLink(route)} / {DescribeRouteMode(route)} ({FormatBytes(size)}, {seconds} s, {FormatRate(size, elapsed)})"
            : $"[ FAIL ] ROUTE {wireName} not sent via {FormatLink(route)} ({seconds} s)" + (failure.Reason != null ? ": " + failure.Reason : ""));
        if (sent && failure.WireDuration > TimeSpan.Zero)
        {
            // 純粋なソケット通信の速度と、昇格待ち / 相手の承認待ち / 相手の検証と保存の待ちを分けて出す (2026-11-11 ユーザー指示。
            // ROUTE 行の速度は総所要時間で割った値のため、承認の必要な .exe / .zip / 100 MiB 超では実際の通信速度より低く出る)。
            ReportDiagnostic(FormatPureSpeed(size, failure.WireDuration, elapsed, failure.Stats));
            if (failure.Stats != null)
            {
                ReportDiagnostic(FormatWaitBreakdown(outgoing: true, failure.Stats, failure.WireDuration));
            }
        }
        TransferFinished?.Invoke(new TransferResult(wireName, sent, route, size, elapsed, sent ? null : failureDetail, sent ? TransferFailureKind.None : failure.Kind));
        return sent;
    }

    /// <summary>送信 1 回の失敗の分類と理由 (SendPayloadCoreAsync が書き、SendPayloadAsync が診断カード用の文言にする)。送信 1 回ごとに 1 つ作る。</summary>
    private sealed class SendFailure
    {
        public TransferFailureKind Kind { get; set; }
        public string? Reason { get; set; }

        /// <summary>
        /// TCP 経路で本体を送り終えた時の純粋な送信時間 (StreamFileAsync の戻り値)。本体を送り終えていない / Bluetooth RFCOMM で
        /// 送った時は TimeSpan.Zero (純速度のログを出さない)。失敗の情報ではないが、送信 1 回の結果を運ぶこの入れ物で一緒に返す。
        /// </summary>
        public TimeSpan WireDuration { get; set; }

        /// <summary>TCP 経路で本体を送り終えた時の計測 (待ち時間の内訳と瞬間速度の最小 / 最大)。送り終えていなければ null。</summary>
        public TransferStats? Stats { get; set; }

        public void Set(TransferFailureKind kind, string reason)
        {
            Kind = kind;
            Reason = reason;
        }
    }

    /// <summary>受信完了の応答 (FILE_DONE) を待つ時間: 30 秒 + 大きさ / 8 MiB/s (上限 15 分)。</summary>
    private static TimeSpan CompletionTimeout(long size)
    {
        double extra = Math.Max(0, size) / CompletionAllowanceBytesPerSecond;
        TimeSpan wait = DataStallTimeout + TimeSpan.FromSeconds(extra);
        return wait < CompletionTimeoutMax ? wait : CompletionTimeoutMax;
    }

    /// <summary>セッションが既に閉じられたか (切断による取り消しと、データ経路の切断を区別する)。</summary>
    private bool IsSessionClosed(Session session)
    {
        lock (_sessionGate)
        {
            return !ReferenceEquals(_session, session);
        }
    }

    private static string FormatRate(long bytes, TimeSpan elapsed)
    {
        return elapsed.TotalSeconds > 0.0 ? FormatBytes((long)(bytes / elapsed.TotalSeconds)) + "/s" : "-";
    }

    /// <summary>
    /// 純速度のログ行 (送信側): [ OK ] XFER pure_speed: 12.4 MB/s (min: 3.1, max: 14.0, avg: 12.4) wire: 9.4 s, total: 24.1 s [approval/prep: 14.7 s], size: 116.9 MB。
    /// wire = ソケットへ本体を書いていた時間、total = 送信の開始 (昇格待ちを含む) から相手の受信完了の応答まで、
    /// approval/prep = total - wire (昇格待ち + 相手の承認待ち + 相手の検証と保存の待ち)。
    /// min / max = 0.5 秒以上の区間ごとの瞬間速度の最小 / 最大、avg = size / wire (先頭の値と同じ)。区間を測れない短い転送は "-"。
    /// </summary>
    private static string FormatPureSpeed(long size, TimeSpan wire, TimeSpan total, TransferStats? stats)
    {
        TimeSpan other = total > wire ? total - wire : TimeSpan.Zero;
        return "[ OK ] XFER pure_speed: " + FormatMegabytesPerSecond(size, wire) + " MB/s " + FormatMinMaxAvg(size, wire, stats) +
               " wire: " + FormatSeconds(wire) +
               ", total: " + FormatSeconds(total) +
               " [approval/prep: " + FormatSeconds(other) +
               "], size: " + FormatBytes(size);
    }

    /// <summary>"(min: 3.1, max: 14.0, avg: 12.4)" (MB/s。MB = 1024 x 1024 バイト、FormatBytes と同じ単位)。</summary>
    private static string FormatMinMaxAvg(long size, TimeSpan wire, TransferStats? stats)
    {
        string avg = FormatMegabytesPerSecond(size, wire);
        if (stats == null || !stats.HasSamples)
        {
            return "(min: -, max: -, avg: " + avg + ")";
        }

        return "(min: " + FormatMegabytes(stats.MinBytesPerSecond) +
               ", max: " + FormatMegabytes(stats.MaxBytesPerSecond) +
               ", avg: " + avg + ")";
    }

    private static string FormatMegabytesPerSecond(long bytes, TimeSpan elapsed)
    {
        return elapsed.TotalSeconds > 0.0 ? FormatMegabytes(bytes / elapsed.TotalSeconds) : "-";
    }

    private static string FormatMegabytes(double bytesPerSecond)
    {
        return (bytesPerSecond / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 待ち時間の内訳のログ行 (2026-11-11 ユーザー指示):
    /// 送信側 [ OK ] XFER wait breakdown (send): disk_read_wait_ms=120 (1.0%), socket_write_wait_ms=11200 (97.4%), wire_ms=11500 -> bottleneck: network
    /// 受信側 [ OK ] XFER wait breakdown (recv): socket_read_wait_ms=11000 (95.6%), disk_write_wait_ms=300 (2.6%), wire_ms=11500 -> bottleneck: network
    /// 割合は wire (純粋な送受信の時間) に対する値。50% 以上を占めた側をボトルネックとして書く (どちらも 50% 未満なら "mixed / cpu")。
    /// </summary>
    private static string FormatWaitBreakdown(bool outgoing, TransferStats stats, TimeSpan wire)
    {
        long wireMs = (long)wire.TotalMilliseconds;
        long first = TransferStats.ToMilliseconds(outgoing ? stats.DiskReadWaitTicks : stats.SocketReadWaitTicks);
        long second = TransferStats.ToMilliseconds(outgoing ? stats.SocketWriteWaitTicks : stats.DiskWriteWaitTicks);
        string firstName = outgoing ? "disk_read_wait_ms" : "socket_read_wait_ms";
        string secondName = outgoing ? "socket_write_wait_ms" : "disk_write_wait_ms";
        long networkMs = outgoing ? second : first;
        long diskMs = outgoing ? first : second;
        string bottleneck = wireMs <= 0
            ? "unknown"
            : networkMs * 2 >= wireMs && networkMs >= diskMs ? "network"
            : diskMs * 2 >= wireMs ? "disk"
            : "mixed / cpu";
        return "[ OK ] XFER wait breakdown (" + (outgoing ? "send" : "recv") + "): " +
               firstName + "=" + first.ToString(CultureInfo.InvariantCulture) + " (" + FormatPercent(first, wireMs) + "), " +
               secondName + "=" + second.ToString(CultureInfo.InvariantCulture) + " (" + FormatPercent(second, wireMs) + "), " +
               "wire_ms=" + wireMs.ToString(CultureInfo.InvariantCulture) + " -> bottleneck: " + bottleneck;
    }

    private static string FormatPercent(long part, long whole)
    {
        return whole > 0 ? (part * 100.0 / whole).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "-";
    }

    /// <summary>秒数を小数 1 桁で書く (例: 9.4 s)。</summary>
    private static string FormatSeconds(TimeSpan duration)
    {
        return duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
    }

    /// <summary>
    /// 転送の開始時に、実際に使うデータ経路とそのネットワーク インターフェースのリンク速度を書く (診断用。2026-11-11 ユーザー指示):
    /// "LAN TCP (link: 866 Mbps)" / "Wi-Fi Direct (link: 144 Mbps)"。リンク速度はデータ接続のローカル IPv4 を持つアダプタの
    /// NetworkInterface.Speed (取得できなければ unknown)。転送 1 回につき 1 回だけ調べる (周期的には調べない)。
    /// </summary>
    private string DescribeTransferPath(P2PLinkKind route, Socket socket)
    {
        string name = route switch
        {
            P2PLinkKind.Lan => "LAN TCP",
            P2PLinkKind.WiFiDirect => "Wi-Fi Direct",
            P2PLinkKind.Bluetooth => "Bluetooth RFCOMM",
            _ => "-",
        };
        string speedText = DescribeLinkSpeed(socket, out double megabits);
        if (route == P2PLinkKind.WiFiDirect && megabits is > 0 and <= 150.0)
        {
            ReportDiagnostic("[ WARN ] WIFI-DIRECT 2.4 GHz / narrow link detected (" + speedText +
                "): physical limit is ~7-9 MB/s; disconnect normal Wi-Fi or reconnect WFD for 5 GHz 10+ MB/s");
        }

        return name + " (link: " + speedText + ")";
    }

    /// <summary>
    /// 制御チャネル (LAN / Wi-Fi Direct の TCP 50055) が切れた時の診断の 1 行 (2026-11-11 ユーザー指示)。
    /// 原因 (cause)、相手のアドレス、リンクの継続時間、最後に行を受け取って / 送ってからの時間、転送中か、Wi-Fi Direct のリンクの状態を書く。
    /// </summary>
    private string DescribeControlChannelLoss(Session session, P2PControlChannel channel, string cause)
    {
        string device = "-";
        lock (_sessionGate)
        {
            Windows.Devices.WiFiDirect.WiFiDirectDevice? wfd = session.WfdDevice;
            if (wfd != null)
            {
                try
                {
                    device = wfd.ConnectionStatus.ToString();
                }
                catch (COMException ex)
                {
                    device = "unavailable (0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture) + ")";
                }
                catch (ObjectDisposedException)
                {
                    device = "disposed";
                }
            }
        }

        return "[ WARN ] LINK DIAG " + FormatLink(session.Link) + " control channel to " + session.PeerName + " (" + channel.RemoteAddress + ") ended: " + cause +
               "; link age " + FormatDuration(Stopwatch.GetElapsedTime(channel.CreatedTimestamp)) +
               ", last line received " + FormatDuration(channel.SinceLastRead) + " ago" +
               ", last line sent " + FormatDuration(channel.SinceLastWrite) + " ago" +
               ", transfer active " + (session.IsDataTransferActive ? "yes" : "no") +
               ", Wi-Fi Direct device " + device;
    }

    /// <summary>
    /// ソケット / ストリームの例外 (と内側の例外) から、切断の原因の詳細を作る: SocketError の名前と番号、Win32 のエラー番号、HResult、
    /// 相手からの RST (接続のリセット) を受けたか、無応答 (キープアライブ / 再送の時間切れ) か、ローカルで閉じたか。
    /// </summary>
    internal static string DescribeConnectionFailure(Exception ex)
    {
        var builder = new StringBuilder();
        builder.Append(ex.GetType().Name)
               .Append(" HResult=0x").Append(ex.HResult.ToString("X8", CultureInfo.InvariantCulture));
        SocketException? socket = null;
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is SocketException found)
            {
                socket = found;
                break;
            }
        }

        if (socket != null)
        {
            builder.Append(", SocketError=").Append(socket.SocketErrorCode)
                   .Append(" (").Append(((int)socket.SocketErrorCode).ToString(CultureInfo.InvariantCulture)).Append(')')
                   .Append(", Win32=").Append(socket.NativeErrorCode.ToString(CultureInfo.InvariantCulture))
                   .Append(", RST received=").Append(socket.SocketErrorCode == SocketError.ConnectionReset ? "yes" : "no")
                   .Append(", meaning: ").Append(socket.SocketErrorCode switch
                   {
                       SocketError.ConnectionReset => "the peer (or a device in between) reset the connection",
                       SocketError.TimedOut => "no response: TCP keep-alive or retransmission timed out (the link went silent)",
                       SocketError.ConnectionAborted => "aborted by the local network stack (link down or adapter reset)",
                       SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.HostDown =>
                           "the network or the adapter went down",
                       SocketError.OperationAborted or SocketError.Interrupted => "the socket was closed locally",
                       SocketError.Shutdown => "the connection was already shut down",
                       _ => "other socket error",
                   });
        }
        else if (ex is ObjectDisposedException)
        {
            builder.Append(", meaning: the channel was closed locally");
        }
        else if (ex is InvalidDataException)
        {
            builder.Append(", meaning: a received frame was rejected (").Append(ex.Message).Append(')');
        }
        else
        {
            builder.Append(", message: ").Append(ex.Message);
        }

        return builder.ToString();
    }

    /// <summary>ソケットのローカル IPv4 を持つネットワーク インターフェースのリンク速度 (例: 866 Mbps)。分からなければ unknown。</summary>
    private static string DescribeLinkSpeed(Socket socket, out double megabits)
    {
        megabits = 0;
        try
        {
            if (socket.LocalEndPoint is not IPEndPoint local)
            {
                return "unknown";
            }

            IPAddress address = NormalizeAddress(local.Address);
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (!unicast.Address.Equals(address))
                    {
                        continue;
                    }

                    long bitsPerSecond = nic.Speed;
                    if (bitsPerSecond <= 0)
                    {
                        return "unknown";
                    }

                    megabits = bitsPerSecond / 1_000_000.0;
                    return megabits.ToString(megabits < 10.0 ? "0.0" : "0", CultureInfo.InvariantCulture) + " Mbps";
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // 診断用の情報のため、取得できなければ unknown と書いて転送を続ける。
        }

        return "unknown";
    }

    /// <summary>送信 1 回の結果。PathBroken は TCP のデータ経路 (LAN / Wi-Fi Direct) が切れた / 届かない (RFCOMM で送り直せる)。</summary>
    private enum SendOutcome
    {
        Sent,
        Failed,
        PathBroken,
    }

    private async Task<SendOutcome> SendPayloadCoreAsync(string path, string wireName, long size, string header, bool hotSync, CancellationToken cancellationToken, SendFailure failure)
    {
        Session? session = GetConnectedSession();
        if (session == null || (session.Control == null && session.Link != P2PLinkKind.Bluetooth))
        {
            ReportDiagnostic("[ WARN ] SEND not connected");
            return SendOutcome.Failed;
        }

        if (hotSync && session.Link == P2PLinkKind.Bluetooth)
        {
            ReportDiagnostic($"[ WARN ] HOTSYNC {wireName} is available over LAN / Wi-Fi Direct only (current link: BLUETOOTH RFCOMM)");
            return SendOutcome.Failed;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Cts.Token);
        CancellationToken token = linked.Token;
        try
        {
            await session.OutgoingGate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return SendOutcome.Failed;
        }

        if (session.Link == P2PLinkKind.Bluetooth)
        {
            try
            {
                return await SendRfcommFileAsync(session, path, wireName, size, token).ConfigureAwait(false) ? SendOutcome.Sent : SendOutcome.Failed;
            }
            finally
            {
                session.OutgoingGate.Release();
            }
        }

        BeginTcpTransfer(session);
        try
        {
            P2PControlChannel? control = session.Control;
            if (control == null)
            {
                return SendOutcome.PathBroken;
            }

            var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.PendingFileReply = reply;
            session.PendingFileResult = result;

            ReportDiagnostic(P2PFileReceiver.RequiresReceiveApproval(wireName, size) || header.StartsWith(CmdHotSyncTrigger, StringComparison.Ordinal)
                ? $"[ INFO ] SEND offer {wireName} ({FormatBytes(size)}), waiting for approval"
                : $"[ INFO ] SEND {wireName} ({FormatBytes(size)}) -> {session.PeerName}");
            await control.WriteLineAsync(header, token).ConfigureAwait(false);
            string answer;
            try
            {
                answer = await reply.Task.WaitAsync(ApprovalTimeout + ReplyMargin, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                int offerSeconds = (int)(ApprovalTimeout + ReplyMargin).TotalSeconds;
                failure.Set(TransferFailureKind.OfferTimeout,
                    $"相手が {offerSeconds} 秒以内に受信の開始 (FILE_ACK) を返しませんでした。相手のアプリが応答していないか、相手のファイアウォールが制御ポート (TCP {_controlPort}) をブロックしている可能性があります");
                ReportDiagnostic($"[ FAIL ] SEND {wireName}: no FILE_ACK from {session.PeerName} within {offerSeconds} s (peer not responding or control port {_controlPort} blocked)");
                return SendOutcome.PathBroken;
            }

            if (answer != CmdFileAck)
            {
                ReportDiagnostic($"[ INFO ] SEND {wireName} declined by {session.PeerName} ({P2PWireProtocol.StripCommand(answer, CmdFileNak)})");
                return SendOutcome.Failed;
            }

            IPAddress? address = session.PeerAddress;
            if (address == null)
            {
                return SendOutcome.PathBroken;
            }

            using TcpClient? client = await TryConnectAsync(address, _dataPort, HandshakeTimeout, token, dataSocketBufferSize: CurrentSocketBufferSize).ConfigureAwait(false);
            if (client == null)
            {
                failure.Set(TransferFailureKind.DataPortUnreachable,
                    $"相手のデータポート (TCP {_dataPort}) に接続できませんでした。相手の PC のファイアウォールがパブリック ネットワークでの受信をブロックしている可能性があります");
                ReportDiagnostic($"[ FAIL ] SEND data port {_dataPort} unreachable on {address}");
                return SendOutcome.PathBroken;
            }

            if (!control.IsEncrypted)
            {
                // 鍵交換を済ませていない制御チャネルでは送らない (平文で流さない)。
                failure.Set(TransferFailureKind.PathBroken, "制御チャネルの暗号化 (E2EE) が確立していないため送信しませんでした");
                ReportDiagnostic($"[ FAIL ] SEND {wireName}: control channel is not encrypted");
                return SendOutcome.PathBroken;
            }

            var stats = new TransferStats();
            failure.WireDuration = await StreamFileAsync(client, path, wireName, size, session.Link, control, stats, token).ConfigureAwait(false);
            failure.Stats = stats;
            // 大きな転送を送り終えた: 確立の前から保っている Wi-Fi の省電力の解除を戻す (この転送のスコープは StreamFileAsync の中で外した)。
            ReleaseWfdPowerHoldAfterTransfer(session, size);

            // 受信側の検証 / 保存完了を待つ間もデータ接続は維持する。受信側は残りの受信・SHA-256 の検証・ファイルを閉じて移す処理を
            // 終えてから FILE_DONE を返すため、大きなファイルほど長く待つ (CompletionTimeout)。
            TimeSpan completionWait = CompletionTimeout(size);
            string final;
            try
            {
                final = await result.Task.WaitAsync(completionWait, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                int waitSeconds = (int)completionWait.TotalSeconds;
                failure.Set(TransferFailureKind.CompletionTimeout,
                    $"データは送り終えましたが、相手の受信完了の応答 (FILE_DONE) が {waitSeconds} 秒以内に届きませんでした。相手側の受信処理 (保存 / 検証) のタイムアウト、経路の切断、またはファイアウォールによるブロックの可能性があります");
                ReportDiagnostic($"[ FAIL ] SEND {wireName}: all data sent but no FILE_DONE from {session.PeerName} within {waitSeconds} s (receiver still saving, path lost, or blocked)");
                return SendOutcome.PathBroken;
            }

            if (final == CmdFileDone)
            {
                ReportDiagnostic($"[ OK ] SENT {wireName} ({FormatBytes(size)}) -> {session.PeerName} ({FormatLink(session.Link)})");
                return SendOutcome.Sent;
            }

            ReportDiagnostic($"[ FAIL ] SEND {wireName}: receiver reported {P2PWireProtocol.StripCommand(final, CmdFileFail)}");
            return SendOutcome.Failed;
        }
        catch (TimeoutException)
        {
            failure.Set(TransferFailureKind.PathBroken, $"{session.PeerName} からの応答が時間内に届きませんでした (経路の切断の可能性があります)");
            ReportDiagnostic($"[ FAIL ] SEND {wireName}: no response from {session.PeerName}");
            return SendOutcome.PathBroken;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || IsSessionClosed(session))
        {
            ReportDiagnostic($"[ INFO ] SEND {wireName} cancelled");
            return SendOutcome.Failed;
        }
        catch (OperationCanceledException)
        {
            failure.Set(TransferFailureKind.PathBroken, "転送中にデータ経路が途切れました (Wi-Fi Direct / LAN の接続が切れた可能性があります)");
            ReportDiagnostic($"[ FAIL ] SEND {wireName}: data path interrupted");
            return SendOutcome.PathBroken;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            failure.Set(TransferFailureKind.PathBroken, "転送中にデータ経路が切れました (" + ex.Message + ")");
            ReportDiagnostic($"[ FAIL ] SEND {wireName}: {ex.Message}");
            return SendOutcome.PathBroken;
        }
        catch (UnauthorizedAccessException ex)
        {
            ReportDiagnostic($"[ FAIL ] SEND {wireName}: {ex.Message}");
            return SendOutcome.Failed;
        }
        finally
        {
            session.PendingFileReply = null;
            session.PendingFileResult = null;
            session.OutgoingGate.Release();
            EndTcpTransfer(session);
        }
    }

    /// <summary>
    /// ファイル本体を 64KB チャンクで送り、最後に SHA-256 (32 バイト) を送る。
    /// ディスクの読み出し + ハッシュ計算 (<see cref="ReadFileChunksAsync"/>) とソケットへの書き込みを有界チャネル
    /// (CurrentPipelineDepth 個。安定 16 / 超高速ターボ 64) でつないで並行させ、「読む -> 送る -> 次を読む」の直列待ちをしない。
    /// チャンクは ArrayPool から借り、送り終えたら (失敗時は残りもすべて) 返す。
    /// network.transfer_boost_enabled が true の時だけ、転送中に EcoQoS を外す。
    /// </summary>
    /// <returns>
    /// 純粋な送信時間 (wireDuration): 最初のフレーム (ソルト) をソケットへ書き始めてから、最後のフレーム (SHA-256) を書き終えて
    /// 送信方向を閉じるまで。昇格待ち / 相手の承認待ち / 相手の検証と保存の待ちは含まない。
    /// </returns>
    private async Task<TimeSpan> StreamFileAsync(TcpClient client, string path, string wireName, long size, P2PLinkKind route, P2PControlChannel control, TransferStats stats, CancellationToken token)
    {
        using EcoQos.TransferBoostScope? boost = BeginTransferBoostIfEnabled();
        // 転送の間だけ OS のスリープ / モダンスタンバイ省電力移行を防ぎ、現在の電源モードを診断 (可能環境なら昇格) する。
        using TransferPowerGuard.Scope? powerGuard = BeginTransferPowerGuardIfEnabled(size);
        // 転送の間だけ Wi-Fi の省電力モードを最大パフォーマンスにする (wifi_power_boost_enabled = true の場合のみ)。
        using WirelessPowerBoost.Scope? wifiPower = BeginWirelessPowerBoostIfEnabled(size);
        // 転送の間だけ BLE の発信と受信を休ませる (同じ無線チップの電波の時間を Wi-Fi に譲る。成功 / 失敗 / 取り消しのどの経路でも再開する)。
        using TransferRadioFocusScope? radioFocus = BeginTransferRadioFocus(size);
        ReportDiagnostic("[ INFO ] XFER path: " + DescribeTransferPath(route, client.Client));
        NetworkStream network = client.GetStream();
        // E2EE: 転送ごとのソルトを先に送り、制御チャネルの鍵交換で得た親鍵から転送ごとの鍵を作る。
        // 以後は 64KB のチャンクごとに [長さ 4][AES-256-GCM の暗号文][タグ 16] のフレームで送る (最大 8 フレームを一括で WriteAsync し、無線のまとめ送信効率を上げる)。
        byte[] salt = RandomNumberGenerator.GetBytes(E2ee.DataSaltSize);
        using E2ee.DataCipher cipher = E2ee.CreateDataCipher(control.DataMasterKey, salt);
        Channel<FileChunk> chunks = Channel.CreateBounded<FileChunk>(new BoundedChannelOptions(CurrentPipelineDepth)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        using var pipeline = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // D-01: バッチ送信用配列は返却する finally の直前で借りる (ソルト / 認証フレームの送信の失敗でも必ず返す)。
        byte[] batch = ArrayPool<byte>.Shared.Rent(SendBatchBufferSize);
        Task reader = ReadFileChunksAsync(path, size, hash, chunks.Writer, pipeline.Token);
        try
        {
            long wireStarted = Stopwatch.GetTimestamp();
            // V-10: ソルトと認証フレーム ("DATA1" + 大きさ) を 1 回にまとめて送る (小パケット分割を減らす)。
            salt.CopyTo(batch, 0);
            byte[] authPlain = new byte[DataAuthPlainSize];
            s_dataAuthMagic.CopyTo(authPlain, 0);
            BinaryPrimitives.WriteInt64BigEndian(authPlain.AsSpan(s_dataAuthMagic.Length), size);
            int authFrame = cipher.Seal(authPlain, batch.AsSpan(salt.Length, MaxFrameBytes));
            await network.WriteAsync(batch.AsMemory(0, salt.Length + authFrame), pipeline.Token).ConfigureAwait(false);
            long sent = 0;
            int lastPercent = -1;
            stats.Start();
            // 読み出し側が失敗するとチャネルがその例外で完了し、WaitToReadAsync がその例外を投げる。
            // 待ち時間の内訳: チャネルが空でチャンクを待った時間 = disk_read_wait、ソケットへの書き込みを待った時間 = socket_write_wait。
            long readWaitStarted = Stopwatch.GetTimestamp();
            while (await chunks.Reader.WaitToReadAsync(pipeline.Token).ConfigureAwait(false))
            {
                stats.DiskReadWaitTicks += Stopwatch.GetTimestamp() - readWaitStarted;
                while (chunks.Reader.TryRead(out FileChunk firstChunk))
                {
                    int batchedBytes = 0;
                    long batchedPlainBytes = 0;
                    int batchedFrames = 0;
                    FileChunk current = firstChunk;
                    while (true)
                    {
                        try
                        {
                            batchedBytes += cipher.Seal(current.Buffer.AsSpan(0, current.Count), batch.AsSpan(batchedBytes, MaxFrameBytes));
                            batchedPlainBytes += current.Count;
                            batchedFrames++;
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(current.Buffer);
                        }

                        if (batchedFrames >= SendBatchMaxFrames || !chunks.Reader.TryRead(out current))
                        {
                            break;
                        }
                    }

                    long writeStarted = Stopwatch.GetTimestamp();
                    await network.WriteAsync(batch.AsMemory(0, batchedBytes), pipeline.Token).ConfigureAwait(false);
                    stats.SocketWriteWaitTicks += Stopwatch.GetTimestamp() - writeStarted;

                    sent += batchedPlainBytes;
                    stats.Sample(sent);
                    // 進捗の通知は UI へ投げるだけで待たない (1% 刻み)。
                    lastPercent = ReportProgress(wireName, sent, size, outgoing: true, route, lastPercent);
                }

                readWaitStarted = Stopwatch.GetTimestamp();
            }

            await reader.ConfigureAwait(false);
            if (sent != size)
            {
                throw new IOException("File was truncated while sending.");
            }

            if (size == 0)
            {
                ReportProgress(wireName, 0, 0, outgoing: true, route, lastPercent);
            }

            // 末尾の SHA-256 も同じ形式のフレームで送る (暗号の認証タグに加えた完全性の二重確認)。
            byte[] digest = hash.GetHashAndReset();
            int digestFrame = cipher.Seal(digest, batch.AsSpan(0, MaxFrameBytes));
            await network.WriteAsync(batch.AsMemory(0, digestFrame), token).ConfigureAwait(false);
            client.Client.Shutdown(SocketShutdown.Send);
            return Stopwatch.GetElapsedTime(wireStarted);
        }
        finally
        {
            // 送信側が失敗した場合は読み出し側を止め、終わるのを待ってから (ハッシュ / CTS の破棄より前に) 残ったチャンクを返す。
            // 読み出し側の例外はチャネル経由で上へ伝えたか、ここでのキャンセルによるものなので、ここでは投げ直さない。
            pipeline.Cancel();
            await reader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            while (chunks.Reader.TryRead(out FileChunk rest))
            {
                ArrayPool<byte>.Shared.Return(rest.Buffer);
            }

            ArrayPool<byte>.Shared.Return(batch);
        }
    }

    /// <summary>
    /// 送信パイプラインの読み出し側: ファイルを 64KB ずつ読み、SHA-256 に足してからチャネルへ渡す (チャネルが満杯なら待つ)。
    /// 終了時 (正常 / 失敗 / キャンセル) は必ずチャネルを完了させる。失敗時はその例外で完了させ、送信側へ伝える。
    /// </summary>
    private static async Task ReadFileChunksAsync(string path, long size, IncrementalHash hash, ChannelWriter<FileChunk> writer, CancellationToken token)
    {
        Exception? failure = null;
        try
        {
            var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // D-04: DisposeAsync の継続も UI スレッドへ戻さない。
            await using ConfiguredAsyncDisposable sourceScope = source.ConfigureAwait(false);
            long remaining = size;
            while (remaining > 0)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
                int read;
                try
                {
                    read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(ChunkSize, remaining)), token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new IOException("File was truncated while sending.");
                    }

                    hash.AppendData(buffer, 0, read);
                    await writer.WriteAsync(new FileChunk(buffer, read), token).ConfigureAwait(false);
                }
                catch
                {
                    // チャネルへ渡せなかったチャンクだけをここで返す (渡したものは送信側が返す)。
                    ArrayPool<byte>.Shared.Return(buffer);
                    throw;
                }

                remaining -= read;
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            writer.TryComplete(failure);
        }
    }

    /// <summary>
    /// ファイル本体 (incoming.Size バイト) を受け取ってディスクへ書く。ソケットの読み出し + ハッシュ計算
    /// (<see cref="ReceiveNetworkChunksAsync"/>) とディスクへの書き込みを有界チャネル (CurrentPipelineDepth 個。安定 16 = 1 MiB / 超高速ターボ 64 = 4 MiB) でつないで並行させ、溜まった分は最大 1 MiB ずつまとめて書く。
    /// 「読む -> 書く -> 次を読む」の直列待ちで電波側の受信が止まらないようにする。
    /// チャンクは ArrayPool から借り、書き終えたら (失敗時は残りもすべて) 返す。末尾の SHA-256 はここでは読まない。
    /// </summary>
    private async Task ReceiveToFileAsync(NetworkStream network, FileStream target, IncrementalHash hash, IncomingTransfer incoming, P2PLinkKind route, E2ee.DataCipher cipher, TransferStats stats, CancellationToken token)
    {
        Channel<FileChunk> chunks = Channel.CreateBounded<FileChunk>(new BoundedChannelOptions(CurrentPipelineDepth)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        using var pipeline = CancellationTokenSource.CreateLinkedTokenSource(token);
        stats.Start();
        Task receiver = ReceiveNetworkChunksAsync(network, incoming.Size, hash, chunks.Writer, cipher, stats, pipeline.Token);
        // まとめ書き用の 1 MiB (ArrayPool から 1 回だけ借り、転送の終わりに返す)。
        byte[] batch = ArrayPool<byte>.Shared.Rent(ReceiveBatchWriteBytes);
        try
        {
            long written = 0;
            int lastPercent = -1;
            // 受信側が失敗 (途中切断 / 無通信) するとチャネルがその例外で完了し、WaitToReadAsync がその例外を投げる。
            while (await chunks.Reader.WaitToReadAsync(pipeline.Token).ConfigureAwait(false))
            {
                // ディスクが遅れてチャネルにチャンクが溜まっている時は、溜まっている分 (最大 1 MiB) をまとめて 1 回で書く。
                // 溜まっていなければ届いた分だけをすぐ書き、まとまるのを待たない。チャンクは写した時点で ArrayPool へ返す。
                int batched = 0;
                while (batched <= ReceiveBatchWriteBytes - ChunkSize && chunks.Reader.TryRead(out FileChunk chunk))
                {
                    chunk.Buffer.AsSpan(0, chunk.Count).CopyTo(batch.AsSpan(batched));
                    ArrayPool<byte>.Shared.Return(chunk.Buffer);
                    batched += chunk.Count;
                }

                if (batched == 0)
                {
                    continue;
                }

                // disk_write_wait: ファイルへの書き込みを待った時間 (ディスク / ウイルス対策が遅いとここが wire に近づく)。
                long writeStarted = Stopwatch.GetTimestamp();
                await target.WriteAsync(batch.AsMemory(0, batched), pipeline.Token).ConfigureAwait(false);
                stats.DiskWriteWaitTicks += Stopwatch.GetTimestamp() - writeStarted;
                written += batched;
                // 進捗の通知は UI へ投げるだけで待たない (1% 刻み)。
                lastPercent = ReportProgress(incoming.Name, written, incoming.Size, outgoing: false, route, lastPercent);
            }

            await receiver.ConfigureAwait(false);
            if (written != incoming.Size)
            {
                throw new EndOfStreamException("Sender closed the data connection early.");
            }

            if (incoming.Size == 0)
            {
                ReportProgress(incoming.Name, 0, 0, outgoing: false, route, lastPercent);
            }

            // フラッシュは全データを書き終えた後の 1 回だけ (ループ中はしない)。これもディスクへの書き込みの待ちとして数える。
            long flushStarted = Stopwatch.GetTimestamp();
            await target.FlushAsync(pipeline.Token).ConfigureAwait(false);
            stats.DiskWriteWaitTicks += Stopwatch.GetTimestamp() - flushStarted;
        }
        finally
        {
            // 書き込み側が失敗した場合は受信側を止め、終わるのを待ってから (ハッシュ / CTS の破棄より前に) 残ったチャンクを返す。
            // 受信側の例外はチャネル経由で上へ伝えたか、ここでのキャンセルによるものなので、ここでは投げ直さない。
            pipeline.Cancel();
            await receiver.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            while (chunks.Reader.TryRead(out FileChunk rest))
            {
                ArrayPool<byte>.Shared.Return(rest.Buffer);
            }

            ArrayPool<byte>.Shared.Return(batch);
        }
    }

    /// <summary>
    /// 受信パイプラインの読み出し側: ソケットから 64KB ずつ (届いた分を 64KB まで詰めて) 読み、SHA-256 に足してからチャネルへ渡す。
    /// 無通信の監視 (DataStallTimeout) はソケットの読み出し中だけ数え、ディスク側が詰まってチャネルが満杯の間は数えない。
    /// 終了時 (正常 / 失敗 / キャンセル) は必ずチャネルを完了させる。失敗時はその例外で完了させ、書き込み側へ伝える。
    /// </summary>
    private static async Task ReceiveNetworkChunksAsync(NetworkStream network, long size, IncrementalHash hash, ChannelWriter<FileChunk> writer, E2ee.DataCipher cipher, TransferStats stats, CancellationToken token)
    {
        Exception? failure = null;
        // E2EE のフレーム ([長さ 4][暗号文][タグ 16]) を受け取る配列 (転送ごとに 1 回だけ借りる)。
        byte[] frame = ArrayPool<byte>.Shared.Rent(ChunkSize + E2ee.FrameOverhead);
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
            long remaining = size;
            while (remaining > 0)
            {
                // 一定時間データが届かなければ中断する (停止したピアでの永久待機を防ぐ)。
                // socket_read_wait: ソケットからフレームが届くのを待った時間 (ネットワークが遅いとここが wire に近づく)。
                long readStarted = Stopwatch.GetTimestamp();
                int length = await ReadSealedFrameAsync(network, frame, (int)Math.Min(ChunkSize, remaining), stall).ConfigureAwait(false);
                stats.SocketReadWaitTicks += Stopwatch.GetTimestamp() - readStarted;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
                try
                {
                    // チャンクごとに認証タグを検証して復号する。改ざん / 順序の入れ替えは InvalidDataException で転送を中止する。
                    cipher.Open(frame.AsSpan(0, E2ee.LengthPrefixSize), frame.AsSpan(E2ee.LengthPrefixSize, length + E2ee.TagSize), buffer.AsSpan(0, length));
                    hash.AppendData(buffer, 0, length);
                    await writer.WriteAsync(new FileChunk(buffer, length), token).ConfigureAwait(false);
                }
                catch
                {
                    // チャネルへ渡せなかったチャンクだけをここで返す (渡したものは書き込み側が返す)。
                    ArrayPool<byte>.Shared.Return(buffer);
                    throw;
                }

                remaining -= length;
                // 瞬間速度は電波側 (ソケットから受け取ったバイト数) で測る。
                stats.Sample(size - remaining);
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
            writer.TryComplete(failure);
        }
    }

    /// <summary>
    /// E2EE のフレームを 1 つ読む (frame の先頭へ [長さ 4][暗号文][タグ 16])。暗号文の長さを返す。長さが 1 - maxLength の範囲外なら
    /// InvalidDataException。無通信が DataStallTimeout 続けば stall がキャンセルされる。途中で切れたら EndOfStreamException。
    /// </summary>
    private static async Task<int> ReadSealedFrameAsync(NetworkStream network, byte[] frame, int maxLength, CancellationTokenSource stall)
    {
        await ReadExactWithStallAsync(network, frame.AsMemory(0, E2ee.LengthPrefixSize), stall).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(0, E2ee.LengthPrefixSize));
        if (length <= 0 || length > maxLength || length + E2ee.FrameOverhead > frame.Length)
        {
            throw new InvalidDataException("E2EE data frame has an invalid length.");
        }

        await ReadExactWithStallAsync(network, frame.AsMemory(E2ee.LengthPrefixSize, length + E2ee.TagSize), stall).ConfigureAwait(false);
        return length;
    }

    /// <summary>buffer がいっぱいになるまで読む。読み出しの間だけ無通信の監視 (DataStallTimeout) を掛ける。</summary>
    private static async Task ReadExactWithStallAsync(NetworkStream network, Memory<byte> buffer, CancellationTokenSource stall)
    {
        int filled = 0;
        while (filled < buffer.Length)
        {
            stall.CancelAfter(DataStallTimeout);
            int read = await network.ReadAsync(buffer.Slice(filled), stall.Token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("Sender closed the data connection early.");
            }

            filled += read;
        }

        stall.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// 転送ブースト (network.transfer_boost_enabled) が有効なら EcoQoS を外すスコープを返す。無効なら null
    /// (送受信中も省電力のまま。using / Dispose は null でも安全)。
    /// </summary>
    private EcoQos.TransferBoostScope? BeginTransferBoostIfEnabled()
    {
        // 超高速ターボは transfer_boost_enabled に関係なく EcoQoS を外し、優先度クラスも ABOVE_NORMAL に上げる。
        if (IsTurboMode)
        {
            return EcoQos.BeginTransferBoost(turbo: true);
        }

        return _networkSettings.TransferBoostEnabled ? EcoQos.BeginTransferBoost() : null;
    }

    /// <summary>
    /// 転送ブースト (network.transfer_boost_enabled、または超高速ターボ) が有効で、size が TransferRadioFocusMinBytes (1 MiB) 以上なら、
    /// 転送の間だけ電源プランのワイヤレス アダプターの省電力モードを最大パフォーマンスにするスコープを返す (WirelessPowerBoost)。
    /// それ以外は null (using / Dispose は null でも安全)。2026-11-11 ユーザー指示: バッテリー駆動の「省電力 (中)」で Wi-Fi Direct が 1 MB/s 前後に落ちていた。
    /// </summary>
    private WirelessPowerBoost.Scope? BeginWirelessPowerBoostIfEnabled(long size)
    {
        if (size < TransferRadioFocusMinBytes || !WantsWirelessPowerBoost)
        {
            return null;
        }

        return WirelessPowerBoost.Begin(ReportDiagnostic);
    }

    private TransferPowerGuard.Scope? BeginTransferPowerGuardIfEnabled(long size)
    {
        if (size < TransferRadioFocusMinBytes)
        {
            return null;
        }

        return TransferPowerGuard.Begin(ReportDiagnostic, _networkSettings.PowerOverlayBoostEnabled);
    }

    /// <summary>
    /// 超高速ターボか: Wi-Fi Direct を常時維持する経路 (IsFastRouteMode) で network.transfer_speed_mode = Turbo20M。
    /// 転送を始めるたびに読む (設定画面の [ 保存 ] で次の転送から反映)。
    /// </summary>
    private bool IsTurboMode => IsFastRouteMode && TransferSpeedModes.IsTurbo(_networkSettings.TransferSpeedMode);

    /// <summary>
    /// 高速モード (安定 / 超高速ターボ) か: wifi_direct_enabled = true かつ wifi_direct_idle_teardown_seconds &lt;= 0 (常時維持)。
    /// この間はファイルを Wi-Fi Direct / LAN でしか送らない (Bluetooth RFCOMM へ黙ってフォールバックしない)。
    /// </summary>
    private bool IsFastRouteMode => _wifiDirectEnabled && _wfdIdleTeardown <= TimeSpan.Zero;

    /// <summary>今の転送速度モードの送受信パイプラインの深さ (64KB チャンクの数)。</summary>
    private int CurrentPipelineDepth => IsTurboMode ? TurboPipelineDepth : StablePipelineDepth;

    /// <summary>今の転送速度モードのデータ接続のソケット バッファの大きさ。</summary>
    private int CurrentSocketBufferSize => IsTurboMode ? TurboSocketBufferSize : StableSocketBufferSize;

    /// <summary>経路と転送速度モードの表示 (ログ / カプセル): WFD (Stable) / WFD (Turbo) / LAN (Stable) / BT (Bluetooth)。</summary>
    public string DescribeRouteMode(P2PLinkKind route)
    {
        string mode = IsTurboMode ? "Turbo" : IsFastRouteMode ? "Stable" : "Power save";
        return route switch
        {
            P2PLinkKind.WiFiDirect => "WFD (" + mode + ")",
            P2PLinkKind.Lan => "LAN (" + mode + ")",
            P2PLinkKind.Bluetooth => "BT (Bluetooth)",
            _ => "-",
        };
    }

    /// <summary>送受信パイプラインのチャンク (ArrayPool から借りた配列と、その中の有効なバイト数)。</summary>
    private readonly record struct FileChunk(byte[] Buffer, int Count);

    // ==================================================================
    // ファイル受信 (received_files) & 承認
    // ==================================================================

    /// <summary>
    /// FILE_START / HOTSYNC_TRIGGER のオファーを受ける。HotSync と .zip は承認 UI へ出して承認時のみ、
    /// それ以外のファイルは即時に FILE_ACK を返してデータ接続を待つ。
    /// </summary>
    private async Task HandleFileOfferAsync(Session session, string payload, bool hotSync)
    {
        CancellationToken token = session.Cts.Token;
        P2PControlChannel? control = session.Control;
        if (control == null)
        {
            return;
        }

        // オファーの承認待ちからデータ接続の開始までを転送中として数える (承認を待つ間に Wi-Fi Direct を破棄しない)。
        BeginTcpTransfer(session);
        try
        {
            if (!P2PWireProtocol.TryParseOffer(payload, hotSync, out string name, out long size, out DateTime lastWriteUtc))
            {
                await control.WriteLineAsync(CmdFileNak + ":BAD_REQUEST", token).ConfigureAwait(false);
                return;
            }

            if (Volatile.Read(ref session.PendingIncoming) != null)
            {
                await control.WriteLineAsync(CmdFileNak + ":BUSY", token).ConfigureAwait(false);
                return;
            }

            if (!P2PFileReceiver.HasFreeSpace(hotSync ? P2PFileReceiver.GetHotSyncDirectory(name) : _receivedDirectory, size))
            {
                ReportDiagnostic($"[ WARN ] RECV {name} rejected: insufficient disk space");
                await control.WriteLineAsync(CmdFileNak + ":DISK_FULL", token).ConfigureAwait(false);
                return;
            }

            if (hotSync || P2PFileReceiver.RequiresReceiveApproval(name, size))
            {
                var approval = new P2PApprovalRequest(hotSync ? P2PApprovalKind.HotSync : P2PApprovalKind.File, session.PeerName, name, size, ApprovalTimeout);
                ReportDiagnostic($"[ INFO ] RECV offer {name} ({FormatBytes(size)}) from {session.PeerName}, waiting for approval");
                ApprovalRequested?.Invoke(approval);
                if (!await approval.WaitAsync(token).ConfigureAwait(false))
                {
                    ReportDiagnostic($"[ INFO ] RECV {name} declined");
                    await control.WriteLineAsync(CmdFileNak + ":DECLINED", token).ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                ReportDiagnostic($"[ INFO ] RECV {name} ({FormatBytes(size)}) from {session.PeerName}, auto-accepted (linked peer)");
            }

            var incoming = new IncomingTransfer(name, size, hotSync, lastWriteUtc);
            if (Interlocked.CompareExchange(ref session.PendingIncoming, incoming, null) != null)
            {
                await control.WriteLineAsync(CmdFileNak + ":BUSY", token).ConfigureAwait(false);
                return;
            }

            await control.WriteLineAsync(CmdFileAck, token).ConfigureAwait(false);

            using var windowCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task window = Task.Delay(DataConnectWindow, windowCts.Token);
            Task started = incoming.Started.Task;
            Task first = await Task.WhenAny(started, window).ConfigureAwait(false);
            windowCts.Cancel();
            if (first != started &&
                ReferenceEquals(Interlocked.CompareExchange(ref session.PendingIncoming, null, incoming), incoming))
            {
                ReportDiagnostic($"[ WARN ] RECV {name}: data connection timeout");
            }
        }
        catch (OperationCanceledException)
        {
            // セッション終了。
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            CloseSession(session, $"[ WARN ] LINK lost {session.PeerName}: {ex.Message}");
        }
        finally
        {
            EndTcpTransfer(session);
        }
    }

    private TcpListener? StartDataListener()
    {
        var listener = new TcpListener(IPAddress.Any, _dataPort) { ExclusiveAddressUse = true };
        try
        {
            // 受け付けたソケットへ引き継がれるよう、待ち受けの開始前に受信バッファを広げる (接続時の TCP ウィンドウ スケールに反映される)。
            int bufferSize = CurrentSocketBufferSize;
            listener.Server.ReceiveBufferSize = bufferSize;
            listener.Server.SendBufferSize = bufferSize;
            listener.Start(DataListenBacklog);
            return listener;
        }
        catch (SocketException ex)
        {
            listener.Stop();
            ReportDiagnostic($"[ FAIL ] TCP data bind {_dataPort}: {ex.SocketErrorCode}");
            return null;
        }
    }

    /// <summary>
    /// データポートの待ち受け (Connected の間だけ)。接続相手の IP がセッション相手と一致し、
    /// かつ承認済みのオファーがある場合のみ受信する。それ以外は即座に切断する。
    /// </summary>
    private async Task DataAcceptLoopAsync(Session session, TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                // 待ち受けが停止済み (Stop() 後の AcceptTcpClientAsync は "Not listening" になる)。
                break;
            }
            catch (SocketException ex)
            {
                // セッション終了 / 経路の切り戻しで Stop() されたデータの待ち受け (セッションごと) は OperationAborted / Interrupted で戻る。
                // キャンセルより先に Stop() が届くと再度 Accept して "Not listening" になるため、ここで抜ける。
                if (token.IsCancellationRequested ||
                    ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted)
                {
                    break;
                }

                ReportDiagnostic($"[ WARN ] TCP data accept: {ex.SocketErrorCode}");
                continue;
            }

            bool accepted = false;
            try
            {
                IPAddress remote = NormalizeAddress(((IPEndPoint)client.Client.RemoteEndPoint!).Address);
                if (remote.Equals(session.PeerAddress))
                {
                    ConfigureDataSocket(client, CurrentSocketBufferSize);
                    accepted = true;
                }
                else
                {
                    ReportDiagnostic($"[ WARN ] TCP data connection from unexpected {remote} rejected");
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                accepted = false;
            }

            if (accepted && Interlocked.Increment(ref session.PendingDataAuth) > MaxPendingDataAuth)
            {
                Interlocked.Decrement(ref session.PendingDataAuth);
                ReportDiagnostic("[ WARN ] TCP data connection rejected: too many unauthenticated connections");
                accepted = false;
            }

            if (!accepted)
            {
                client.Dispose();
                continue;
            }

            // V-10: 認証は接続ごとに並行して行い、待ち受けはすぐ次の接続を受け付ける (先に来た不正な接続が受信の枠を奪わない)。
            Observe(AuthenticateDataConnectionAsync(session, client, token));
        }
    }

    /// <summary>
    /// V-10: 受け付けたデータ接続を認証してから受信する。ソルトと認証フレーム ("DATA1" + 大きさ) を DataAuthTimeout 以内に受け取り、
    /// 制御チャネルの親鍵で復号できること、承認済みのオファー (PendingIncoming) と大きさが一致すること、ソルトがこのセッションで
    /// 未使用であることを確かめた時だけ、オファーを CompareExchange で取り出して受信する。失敗した接続はその接続だけを閉じ、
    /// オファーは残す (正規の送信側の接続を引き続き待つ)。
    /// </summary>
    private async Task AuthenticateDataConnectionAsync(Session session, TcpClient client, CancellationToken token)
    {
        E2ee.DataCipher? cipher = null;
        IncomingTransfer? incoming = null;
        try
        {
            P2PControlChannel? secured = session.Control;
            if (secured == null || !secured.IsEncrypted)
            {
                ReportDiagnostic("[ WARN ] TCP data connection rejected: control channel is not encrypted");
                return;
            }

            NetworkStream network = client.GetStream();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(DataAuthTimeout);
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            byte[] salt = new byte[E2ee.DataSaltSize];
            await ReadExactWithStallAsync(network, salt, stall).ConfigureAwait(false);
            int plainSize = DataAuthPlainSize;
            byte[] frame = new byte[plainSize + E2ee.FrameOverhead];
            int length = await ReadSealedFrameAsync(network, frame, plainSize, stall).ConfigureAwait(false);
            if (length != plainSize)
            {
                throw new InvalidDataException("E2EE data authentication frame has an invalid length.");
            }

            cipher = E2ee.CreateDataCipher(secured.DataMasterKey, salt);
            byte[] plain = new byte[plainSize];
            cipher.Open(frame.AsSpan(0, E2ee.LengthPrefixSize), frame.AsSpan(E2ee.LengthPrefixSize, length + E2ee.TagSize), plain);
            if (!plain.AsSpan(0, s_dataAuthMagic.Length).SequenceEqual(s_dataAuthMagic))
            {
                throw new InvalidDataException("E2EE data authentication frame is not recognized.");
            }

            long size = BinaryPrimitives.ReadInt64BigEndian(plain.AsSpan(s_dataAuthMagic.Length));
            IncomingTransfer? expected = Volatile.Read(ref session.PendingIncoming);
            if (expected == null || expected.Size != size)
            {
                ReportDiagnostic("[ WARN ] TCP data connection rejected: no accepted offer matches the authenticated size");
                return;
            }

            string saltKey = Convert.ToHexString(salt);
            lock (session.UsedDataSalts)
            {
                if (!session.UsedDataSalts.Add(saltKey))
                {
                    ReportDiagnostic("[ WARN ] TCP data connection rejected: replayed data salt");
                    return;
                }
            }

            if (!ReferenceEquals(Interlocked.CompareExchange(ref session.PendingIncoming, null, expected), expected))
            {
                ReportDiagnostic("[ WARN ] TCP data connection rejected: the offer was already taken");
                return;
            }

            incoming = expected;
        }
        catch (OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
            {
                ReportDiagnostic("[ WARN ] TCP data connection rejected: authentication timeout");
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or SocketException or ObjectDisposedException)
        {
            ReportDiagnostic($"[ WARN ] TCP data connection rejected: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref session.PendingDataAuth);
            if (incoming == null)
            {
                cipher?.Dispose();
                client.Dispose();
            }
        }

        if (incoming == null || cipher == null)
        {
            return;
        }

        // オファー側の計数 (HandleFileOfferAsync) が外れる前に、受信本体の計数を始める。
        BeginTcpTransfer(session);
        try
        {
            incoming.Started.TrySetResult();
            await ReceivePayloadAsync(session, client, incoming, cipher, token).ConfigureAwait(false);
        }
        finally
        {
            EndTcpTransfer(session);
        }
    }

    /// <summary>認証済みのデータ接続から受信する (cipher は認証フレームを復号した転送ごとの暗号。この中で破棄する)。</summary>
    private async Task ReceivePayloadAsync(Session session, TcpClient client, IncomingTransfer incoming, E2ee.DataCipher cipher, CancellationToken token)
    {
        using E2ee.DataCipher ownedCipher = cipher;
        // HotSync の一時ファイルは置き換え先と同じフォルダに作る (File.Replace は同じボリューム内でのみ使える)。
        string targetDirectory = P2PFileReceiver.ResolveTargetDirectory(incoming.IsHotSync, incoming.Name, _receivedDirectory);
        string tempPath = P2PFileReceiver.NewTempPath(targetDirectory);
        string? finalPath = null;
        string failure = "IO_ERROR";
        bool cancelled = false;
        // 受信ループ + SHA-256 の検証 + 保存の間だけ EcoQoS を外す (network.transfer_boost_enabled が true の時だけ。
        // 最後の転送が終われば元の省電力設定へ戻る)。
        EcoQos.TransferBoostScope? boost = BeginTransferBoostIfEnabled();
        // 受信の間だけ OS のスリープ / モダンスタンバイ省電力移行を防ぎ、現在の電源モードを診断 (可能環境なら昇格) する。
        TransferPowerGuard.Scope? powerGuard = BeginTransferPowerGuardIfEnabled(incoming.Size);
        // 受信の間だけ Wi-Fi の省電力モードを最大パフォーマンスにする (finally で必ず元へ戻す)。
        WirelessPowerBoost.Scope? wifiPower = BeginWirelessPowerBoostIfEnabled(incoming.Size);
        // 受信の間だけ BLE の発信と受信を休ませる (同じ無線チップの電波の時間を Wi-Fi に譲る。finally で必ず再開する)。
        TransferRadioFocusScope? radioFocus = BeginTransferRadioFocus(incoming.Size);
        // 純粋な受信時間: 認証済みのデータ接続から本体を読み始めてから、末尾の SHA-256 のフレームを読み終えるまで (ディスクへの書き込みを含む)。
        TimeSpan wireDuration = TimeSpan.Zero;
        // 待ち時間の内訳 (socket_read_wait / disk_write_wait) と瞬間速度の最小 / 最大。
        var stats = new TransferStats();
        try
        {
            using (client)
            {
                Directory.CreateDirectory(targetDirectory);
                ReportDiagnostic("[ INFO ] XFER path: " + DescribeTransferPath(session.Link, client.Client));
                long wireStarted = Stopwatch.GetTimestamp();
                NetworkStream network = client.GetStream();
                // E2EE: ソルトと認証フレームは AuthenticateDataConnectionAsync で受け取り済み (暗号化された制御チャネルの親鍵で照合した)。
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                // FileStream のバッファは 64KB (ChunkSize)。64KB ちょうどの書き込みはそのまま OS へ渡り、端数の書き込みだけがまとめられる。
                // 受信開始時にファイル全体の領域を確保する (途中で失敗した場合は finally で一時ファイルごと消える)。
                FileStream target = P2PFileReceiver.CreateTempFile(tempPath, incoming.Size, ChunkSize);
                // D-04: DisposeAsync の継続も UI スレッドへ戻さない。
                await using (target.ConfigureAwait(false))
                {
                    await ReceiveToFileAsync(network, target, hash, incoming, session.Link, cipher, stats, token).ConfigureAwait(false);
                }

                // 末尾の SHA-256 も暗号化されたフレームで届く (認証タグの検証に加えた完全性の二重確認)。
                byte[] trailer = new byte[Sha256Length + E2ee.FrameOverhead];
                int trailerLength = await ReadSealedFrameAsync(network, trailer, Sha256Length, stall).ConfigureAwait(false);
                wireDuration = Stopwatch.GetElapsedTime(wireStarted);
                if (trailerLength != Sha256Length)
                {
                    failure = "HASH_MISMATCH";
                    throw new InvalidDataException("SHA-256 trailer has an invalid length.");
                }

                byte[] expected = new byte[Sha256Length];
                cipher.Open(trailer.AsSpan(0, E2ee.LengthPrefixSize), trailer.AsSpan(E2ee.LengthPrefixSize, Sha256Length + E2ee.TagSize), expected);
                byte[] digest = hash.GetHashAndReset();
                if (!P2PFileReceiver.DigestMatches(digest, expected))
                {
                    failure = "HASH_MISMATCH";
                    throw new InvalidDataException("SHA-256 mismatch.");
                }
            }

            finalPath = incoming.IsHotSync
                ? ApplyHotSyncFile(tempPath, incoming)
                : P2PFileReceiver.MoveToUniquePath(tempPath, _receivedDirectory, incoming.Name);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (OperationCanceledException)
        {
            failure = "STALLED";
        }
        catch (EndOfStreamException)
        {
            failure = "TRUNCATED";
        }
        catch (JsonException)
        {
            failure = "INVALID_SETTINGS";
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("E2EE", StringComparison.Ordinal))
        {
            // 認証タグの検証に失敗 (改ざん / 順序の入れ替え / 鍵の不一致): その場で転送を中止する。
            failure = "E2EE_AUTH_FAILED";
            ReportDiagnostic($"[ FAIL ] RECV {incoming.Name}: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException or InvalidDataException or ObjectDisposedException)
        {
            ReportDiagnostic($"[ FAIL ] RECV {incoming.Name}: {ex.Message}");
        }
        finally
        {
            radioFocus?.Dispose();
            wifiPower?.Dispose();
            powerGuard?.Dispose();
            // 大きな転送を受け終えた (失敗を含む): 確立の前から保っている Wi-Fi の省電力の解除を戻す。
            ReleaseWfdPowerHoldAfterTransfer(session, incoming.Size);
            boost?.Dispose();
            if (finalPath == null)
            {
                P2PFileReceiver.TryDeleteFile(tempPath);
            }
        }

        if (cancelled)
        {
            return;
        }

        P2PControlChannel? control = session.Control;
        if (control != null)
        {
            await TryWriteLineAsync(control, finalPath != null ? CmdFileDone : CmdFileFail + ":" + failure, token).ConfigureAwait(false);
        }

        if (finalPath == null)
        {
            ReportDiagnostic($"[ FAIL ] RECV {incoming.Name}: {failure}");
            return;
        }

        if (wireDuration > TimeSpan.Zero)
        {
            // 受信側の純速度 (承認待ちと保存後の処理を含まない)。送信側の値と違い、実際に届いて書き終えた時間で測る。
            ReportDiagnostic("[ OK ] XFER pure_speed (recv): " + FormatMegabytesPerSecond(incoming.Size, wireDuration) + " MB/s " +
                FormatMinMaxAvg(incoming.Size, wireDuration, stats) +
                " wire: " + FormatSeconds(wireDuration) + ", size: " + FormatBytes(incoming.Size));
            ReportDiagnostic(FormatWaitBreakdown(outgoing: false, stats, wireDuration));
        }

        if (incoming.IsHotSync)
        {
            ReportDiagnostic($"[ OK ] HOTSYNC applied {incoming.Name} from {session.PeerName}");
            HotSyncApplied?.Invoke(incoming.Name);
        }
        else
        {
            // 仕様書 3.9: 受信側 PC ではカメラを起動しない。
            OnFileReceived(new FileReceivedEventArgs(session.PeerName, finalPath, incoming.Name, incoming.Size, wakeCamera: false, session.Link));
        }
    }

    private void OnFileReceived(FileReceivedEventArgs args)
    {
        ReportDiagnostic($"[ OK ] RECEIVED {Path.GetFileName(args.FilePath)} ({FormatBytes(args.Size)}) from {args.PeerName} via {FormatLink(args.Route)}");
        FileReceived?.Invoke(args);
    }

    /// <summary>経路の表示名 (LAN TCP / WIFI-DIRECT / BLUETOOTH RFCOMM)。UI 表示用。</summary>
    public static string DescribeRoute(P2PLinkKind route) => FormatLink(route);

    /// <summary>データ経路の状態を更新して UI へ通知する (NETWORK の PATH 行)。</summary>
    private void SetDataPath(string text)
    {
        DataPathStatus = text;
        DataPathChanged?.Invoke(text);
    }

    // ==================================================================
    // クリップボード同期 (CLIPBOARD_SYNC)
    // ==================================================================

    private volatile bool _clipboardShareEnabled;

    /// <summary>クリップボード共有 (オンデマンド送受信) を有効にするか (既定 false)。設定画面の保存で即時反映する。</summary>
    public bool ClipboardShareEnabled
    {
        get => _clipboardShareEnabled;
        set => _clipboardShareEnabled = value;
    }

    /// <summary>
    /// テキストを相手 PC のクリップボードへ同期する。
    /// LAN: CLIPBOARD_SYNC:TEXT:&lt;Base64(UTF-8)&gt; / Bluetooth: RFCOMM の TEXT ヘッダー + UTF-8 本体。
    /// </summary>
    public Task<bool> SendClipboardTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!FeatureFlags.EnableClipboardShare || !_clipboardShareEnabled || text.Length == 0 || text.Length > MaxClipboardTextChars)
        {
            return Task.FromResult(false);
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        Session? session = GetConnectedSession();
        if (session != null && session.Link == P2PLinkKind.Bluetooth)
        {
            return SendRfcommBytesAsync(session, RfcommTypeText, utf8, cancellationToken);
        }

        string line = CmdClipboardSync + ClipboardKindText + ":" + Convert.ToBase64String(utf8);
        return SendSessionLineAsync(line, cancellationToken);
    }

    /// <summary>
    /// PNG 画像を相手 PC のクリップボードへ同期する。
    /// LAN: CLIPBOARD_SYNC:IMAGE:&lt;Base64(PNG)&gt; / Bluetooth: RFCOMM の IMAGE ヘッダー (FileName なし) + PNG 本体。
    /// </summary>
    public Task<bool> SendClipboardImageAsync(byte[] pngBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (!FeatureFlags.EnableClipboardShare || !_clipboardShareEnabled || pngBytes.Length == 0 || pngBytes.Length > MaxClipboardImageBytes)
        {
            return Task.FromResult(false);
        }

        Session? session = GetConnectedSession();
        if (session != null && session.Link == P2PLinkKind.Bluetooth)
        {
            return SendRfcommBytesAsync(session, RfcommTypeImage, pngBytes, cancellationToken);
        }

        string line = CmdClipboardSync + ClipboardKindImage + ":" + Convert.ToBase64String(pngBytes);
        return SendSessionLineAsync(line, cancellationToken);
    }

    private void HandleClipboardLine(Session session, ReadOnlySpan<char> payload)
    {
        // クリップボード共有が OFF の間は、相手から届いても復号・適用せずに破棄する。
        if (!FeatureFlags.EnableClipboardShare || !_clipboardShareEnabled)
        {
            ReportDiagnostic($"[ INFO ] CLIPBOARD from {session.PeerName} dropped (clipboard share disabled)");
            return;
        }

        int separator = payload.IndexOf(':');
        if (separator <= 0)
        {
            return;
        }

        ReadOnlySpan<char> kind = payload.Slice(0, separator);
        string encoded = payload.Slice(separator + 1).ToString();
        byte[] data;
        try
        {
            data = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            ReportDiagnostic("[ WARN ] CLIPBOARD invalid payload");
            return;
        }

        if (kind.SequenceEqual(ClipboardKindText))
        {
            string text = Encoding.UTF8.GetString(data);
            if (text.Length is > 0 and <= MaxClipboardTextChars)
            {
                ClipboardReceived?.Invoke(new P2PClipboardData(session.PeerName, P2PClipboardKind.Text, text, null));
            }
        }
        else if (kind.SequenceEqual(ClipboardKindImage))
        {
            if (data.Length is > 0 and <= MaxClipboardImageBytes)
            {
                ClipboardReceived?.Invoke(new P2PClipboardData(session.PeerName, P2PClipboardKind.Image, null, data));
            }
        }
    }

    // ==================================================================
    // 設定ファイル同期確認 (HotSync, 仕様書 5.5)
    // ==================================================================

    /// <summary>HotSync 対象ファイル (vision_engine.py, settings.json) の SHA-256 / 更新日時 / サイズを取得する。</summary>
    public HotSyncEntry[] GetLocalHotSyncManifest()
    {
        var entries = new List<HotSyncEntry>(P2PWireProtocol.HotSyncFiles.Count);
        foreach (string fileName in P2PWireProtocol.HotSyncFiles)
        {
            string path = P2PFileReceiver.GetHotSyncPath(fileName);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, ChunkSize, FileOptions.SequentialScan);
                byte[] hash = SHA256.HashData(stream);
                entries.Add(new HotSyncEntry(fileName, Convert.ToHexString(hash), File.GetLastWriteTimeUtc(path), stream.Length));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportDiagnostic($"[ WARN ] HOTSYNC hash {fileName}: {ex.Message}");
            }
        }

        return entries.ToArray();
    }

    /// <summary>
    /// ローカルとリモートの照合情報を比較する。ハッシュが一致すれば Same。
    /// 異なる場合は更新日時の新しい側を正とし (許容誤差 2 秒)、誤差内なら Conflict として自動同期しない。
    /// </summary>
    public static HotSyncDifference[] CompareHotSyncManifests(IReadOnlyList<HotSyncEntry> local, IReadOnlyList<HotSyncEntry> remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        var result = new List<HotSyncDifference>(P2PWireProtocol.HotSyncFiles.Count);
        foreach (string fileName in P2PWireProtocol.HotSyncFiles)
        {
            HotSyncEntry? localEntry = P2PWireProtocol.FindEntry(local, fileName);
            HotSyncEntry? remoteEntry = P2PWireProtocol.FindEntry(remote, fileName);
            if (localEntry == null && remoteEntry == null)
            {
                continue;
            }

            HotSyncDirection direction;
            if (remoteEntry == null)
            {
                direction = HotSyncDirection.LocalOnly;
            }
            else if (localEntry == null)
            {
                direction = HotSyncDirection.RemoteOnly;
            }
            else if (string.Equals(localEntry.Sha256, remoteEntry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                direction = HotSyncDirection.Same;
            }
            else
            {
                TimeSpan delta = localEntry.LastWriteUtc - remoteEntry.LastWriteUtc;
                direction = delta > HotSyncClockTolerance
                    ? HotSyncDirection.LocalNewer
                    : delta < -HotSyncClockTolerance
                        ? HotSyncDirection.RemoteNewer
                        : HotSyncDirection.Conflict;
            }

            result.Add(new HotSyncDifference(fileName, direction, localEntry, remoteEntry));
        }

        return result.ToArray();
    }

    /// <summary>接続中の相手と HotSync 照合を行う (HOTSYNC_CHECK -> HOTSYNC_INFO)。結果は HotSyncCompared でも通知する。</summary>
    public async Task<HotSyncDifference[]?> CheckHotSyncAsync(CancellationToken cancellationToken = default)
    {
        Session? session = GetConnectedSession();
        if (session == null)
        {
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Cts.Token);
        if (session.Link == P2PLinkKind.Bluetooth)
        {
            // HotSync は TCP 経路 (LAN / Wi-Fi Direct) で行う。オンデマンドの Wi-Fi Direct ではこの時だけ昇格する。
            // 昇格した場合は接続確立時の照合 (RunInitialHotSyncCheckAsync) が自動で走るため、ここでは重ねて照合しない。
            await PrepareRouteForLargeTransferAsync("HOTSYNC", 0, linked.Token, force: true).ConfigureAwait(false);
            if (session.Link == P2PLinkKind.Bluetooth)
            {
                ReportDiagnostic("[ INFO ] HOTSYNC is available over LAN / Wi-Fi Direct only (current link: BLUETOOTH RFCOMM)");
            }

            return null;
        }

        try
        {
            return await CheckHotSyncCoreAsync(session, linked.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ReportDiagnostic($"[ WARN ] HOTSYNC no response from {session.PeerName}");
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            ReportDiagnostic($"[ WARN ] HOTSYNC check failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// ローカルの方が新しい HotSync 対象ファイルを相手へ送る (HOTSYNC_TRIGGER)。
    /// 受信側ユーザーの承認後、受信側で SHA-256 検証・バックアップ (.bak) 作成のうえ上書きされる。
    /// </summary>
    public async Task<bool> PushHotSyncFileAsync(string fileName, CancellationToken cancellationToken = default)
    {
        if (!P2PWireProtocol.TryGetHotSyncFileName(fileName, out string canonical))
        {
            ReportDiagnostic($"[ WARN ] HOTSYNC {fileName} is not a sync target");
            return false;
        }

        var info = new FileInfo(P2PFileReceiver.GetHotSyncPath(canonical));
        if (!info.Exists || info.Length > MaxHotSyncFileBytes)
        {
            ReportDiagnostic($"[ WARN ] HOTSYNC {canonical} missing or too large");
            return false;
        }

        string header = CmdHotSyncTrigger + canonical + ":" +
                        info.Length.ToString(CultureInfo.InvariantCulture) + ":" +
                        info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        return await SendPayloadAsync(info.FullName, canonical, info.Length, header, hotSync: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunInitialHotSyncCheckAsync(Session session)
    {
        try
        {
            await CheckHotSyncCoreAsync(session, session.Cts.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ReportDiagnostic($"[ WARN ] HOTSYNC no response from {session.PeerName}");
        }
        catch (OperationCanceledException)
        {
            // セッション終了。
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            ReportDiagnostic($"[ WARN ] HOTSYNC check failed: {ex.Message}");
        }
    }

    private async Task<HotSyncDifference[]> CheckHotSyncCoreAsync(Session session, CancellationToken token)
    {
        P2PControlChannel control = session.Control ?? throw new ObjectDisposedException(nameof(P2PControlChannel));
        HotSyncEntry[] local = GetLocalHotSyncManifest();
        var pending = new TaskCompletionSource<HotSyncEntry[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.PendingHotSyncInfo = pending;
        BeginTcpTransfer(session);
        try
        {
            await control.WriteLineAsync(CmdHotSyncCheck + P2PWireProtocol.FormatManifest(local), token).ConfigureAwait(false);
            HotSyncEntry[] remote = await pending.Task.WaitAsync(HandshakeTimeout, token).ConfigureAwait(false);
            HotSyncDifference[] differences = CompareHotSyncManifests(local, remote);
            ReportHotSync(differences);
            return differences;
        }
        finally
        {
            Interlocked.CompareExchange(ref session.PendingHotSyncInfo, null, pending);
            EndTcpTransfer(session);
        }
    }

    private async Task HandleHotSyncCheckAsync(Session session, string payload)
    {
        CancellationToken token = session.Cts.Token;
        P2PControlChannel? control = session.Control;
        if (control == null)
        {
            return;
        }

        HotSyncEntry[] remote = P2PWireProtocol.ParseManifest(payload);
        HotSyncEntry[] local = GetLocalHotSyncManifest();
        try
        {
            await control.WriteLineAsync(CmdHotSyncInfo + P2PWireProtocol.FormatManifest(local), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            CloseSession(session, $"[ WARN ] LINK lost {session.PeerName}: {ex.Message}");
            return;
        }

        ReportHotSync(CompareHotSyncManifests(local, remote));
    }

    private void ReportHotSync(HotSyncDifference[] differences)
    {
        int changed = 0;
        for (int i = 0; i < differences.Length; i++)
        {
            if (differences[i].Direction != HotSyncDirection.Same)
            {
                changed++;
            }
        }

        ReportDiagnostic(changed == 0
            ? "[ OK ] HOTSYNC all files identical"
            : $"[ INFO ] HOTSYNC {changed} file(s) differ");
        HotSyncCompared?.Invoke(differences);
    }

    /// <summary>
    /// 検証済みの一時ファイルで HotSync 対象 (settings.json だけ) を取り込む。受け取ったファイルで丸ごと置き換えず、
    /// JSON として読めることを確認したうえで、今の設定に安全な項目 (操作感 / 見た目 / 転送モードなど) だけを
    /// AppSettings.MergeSafeHotSyncSettings でマージして保存する (2026-11-09 セキュリティ修正: Python の実行ファイル / モデル /
    /// 更新の取得元 / 受信の保存先 / ポートなどを相手から書き換えさせない)。保存前の設定は "settings.json.bak" に退避する。
    /// 一時ファイルは呼び出し側 (finalPath が null の時) ではなくここで消す。
    /// </summary>
    private string ApplyHotSyncFile(string tempPath, IncomingTransfer incoming)
    {
        if (!string.Equals(incoming.Name, AppPaths.SettingsFileName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("HotSync accepts settings.json only.");
        }

        AppSettings received;
        using (var stream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            received = JsonSerializer.Deserialize(stream, AppSettingsJsonContext.Default.AppSettings)
                ?? throw new InvalidDataException("settings.json is empty.");
        }

        string target = P2PFileReceiver.GetHotSyncPath(incoming.Name);
        AppSettings local = AppSettings.Load(target);
        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(local, received);
        if (File.Exists(target))
        {
            File.Copy(target, target + ".bak", overwrite: true);
        }

        if (!merged.TrySave(target, out string? error))
        {
            throw new IOException("settings.json could not be saved: " + error);
        }

        P2PFileReceiver.TryDeleteFile(tempPath);
        ReportDiagnostic("[ OK ] HOTSYNC settings.json merged (safe items only; python / model / update source / save folders / ports kept local)");
        return target;
    }

    // ==================================================================
    // ユーティリティ
    // ==================================================================

    private void ReportDiagnostic(string message)
    {
        Debug.WriteLine(message);
        DiagnosticMessage?.Invoke(message);
    }

    /// <summary>進捗を 1% 刻みで通知し、最後に通知したパーセントを返す。</summary>
    private int ReportProgress(string fileName, long transferred, long total, bool outgoing, P2PLinkKind route, int lastPercent)
    {
        int percent = total <= 0 ? 100 : (int)(transferred * 100 / total);
        if (percent == lastPercent)
        {
            return lastPercent;
        }

        TransferProgressChanged?.Invoke(new TransferProgress(fileName, transferred, total, outgoing, route));
        return percent;
    }

    /// <summary>投げっぱなしのタスクの例外を観測して診断ログへ出す (未観測例外を残さない)。</summary>
    private void Observe(Task task)
    {
        task.ContinueWith(
            static (t, state) => ((P2PNetworkEngine)state!).ReportDiagnostic("[ FAIL ] P2P task: " + t.Exception!.GetBaseException().Message),
            this,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>引き継がない先行読み取りの例外 (切断・キャンセル) を観測済みにする。</summary>
    private static void ObserveRead(Task<string?> read)
    {
        read.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// TCP で接続する。dataSocket が true (TCP 50056 のデータ接続) なら、接続前に送受信バッファを広げる
    /// (SYN で通知する TCP ウィンドウ スケールに反映させるため)。
    /// </summary>
    private static async Task<TcpClient?> TryConnectAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken token, int dataSocketBufferSize = 0)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        try
        {
            if (dataSocketBufferSize > 0)
            {
                ConfigureDataSocket(client, dataSocketBufferSize);
            }

            await client.ConnectAsync(address, port, cts.Token).ConfigureAwait(false);
            return client;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            client.Dispose();
            return null;
        }
        catch (SocketException)
        {
            client.Dispose();
            return null;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>TCP 50056 のデータ接続の送受信バッファを広げ、Nagle を無効にする。</summary>
    private static void ConfigureDataSocket(TcpClient client, int bufferSize)
    {
        client.SendBufferSize = bufferSize;
        client.ReceiveBufferSize = bufferSize;
        client.NoDelay = true;
    }

    /// <summary>
    /// 相手のハングアップを OS の TCP KeepAlive で検知する (アプリ側のハートビート送信 = ポーリングを行わない)。
    /// </summary>
    internal static void ConfigureKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException)
        {
            // 古い OS で個別設定が使えない場合は既定の KeepAlive (または無効) のまま。
        }
    }

    internal static IPAddress NormalizeAddress(IPAddress address)
    {
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    /// <summary>UI 用: 2 つの PC 名が同じ PC を指すか (BLE の切り詰め名を前方一致で同一視する)。</summary>
    public static bool IsSamePeerName(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return P2PWireProtocol.NamesMatch(a, b);
    }

    private bool IsInWiFiDirectSubnet(uint address)
    {
        return (address & _wifiDirectMask) == _wifiDirectNetwork;
    }

    private bool IsInWiFiDirectSubnet(IPAddress address)
    {
        return address.AddressFamily == AddressFamily.InterNetwork &&
               (ToUInt32(address) & _wifiDirectMask) == _wifiDirectNetwork;
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }

        if (bytes < 1024L * 1024)
        {
            return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        }

        return (bytes / (1024.0 * 1024 * 1024)).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
    }

    private static string FormatLink(P2PLinkKind link) => link switch
    {
        P2PLinkKind.Lan => "LAN TCP",
        P2PLinkKind.Bluetooth => "BLUETOOTH RFCOMM",
        P2PLinkKind.WiFiDirect => "WIFI-DIRECT",
        _ => "-",
    };

    private static uint ResolveMask(UnicastIPAddressInformation unicast)
    {
        uint mask = unicast.IPv4Mask != null ? ToUInt32(unicast.IPv4Mask) : 0u;
        if (mask == 0 && unicast.PrefixLength is > 0 and <= 32)
        {
            mask = unicast.PrefixLength == 32 ? uint.MaxValue : ~(uint.MaxValue >> unicast.PrefixLength);
        }

        return mask == 0 ? 0xFFFFFF00u : mask;
    }

    private static bool TryParseCidr(string cidr, out uint network, out uint mask)
    {
        network = 0;
        mask = 0;
        if (string.IsNullOrWhiteSpace(cidr))
        {
            return false;
        }

        int slash = cidr.IndexOf('/');
        if (slash <= 0 ||
            !IPAddress.TryParse(cidr.AsSpan(0, slash), out IPAddress? address) ||
            address.AddressFamily != AddressFamily.InterNetwork ||
            !int.TryParse(cidr.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int prefix) ||
            prefix is < 0 or > 32)
        {
            return false;
        }

        mask = prefix == 0 ? 0u : ~(uint.MaxValue >> prefix);
        network = ToUInt32(address) & mask;
        return true;
    }

    private static uint ToUInt32(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out int written) && written == 4
            ? BinaryPrimitives.ReadUInt32BigEndian(bytes)
            : 0u;
    }

    private static IPAddress FromUInt32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }

    private readonly record struct DiscoveryTarget(IPEndPoint EndPoint, byte[] Packet);

    /// <summary>1 回の接続試行 / 接続の状態。CloseSession 後の古い非同期処理は参照比較で無効化される。</summary>
    private sealed class Session
    {
        // タイマーを持たない CTS のため Dispose は不要 (閉じた後も登録解除や Token 参照が安全に行えるよう破棄しない)。
        public readonly CancellationTokenSource Cts = new();
        public readonly SemaphoreSlim OutgoingGate = new(1, 1);
        public readonly P2PRole Role;
        public volatile P2PLinkKind Link;
        public volatile string PeerName;
        public volatile P2PControlChannel? Control;
        public volatile IPAddress? PeerAddress;
        /// <summary>Bluetooth 経路の相手の Public Bluetooth アドレス (RFCOMM の接続先)。_sessionGate で保護する。</summary>
        public ulong PeerBluetoothAddress;
        /// <summary>Wi-Fi Direct のリンク (昇格の受付中 / Wi-Fi Direct 経路で接続中)。_sessionGate で保護する。</summary>
        public Windows.Devices.WiFiDirect.WiFiDirectDevice? WfdDevice;
        /// <summary>承認側: RFCOMM の WFD_REQ を受けて Wi-Fi Direct の接続を受付中。_sessionGate で保護する。</summary>
        public bool WfdUpgradePending;
        /// <summary>承認側: WFD_REQ / WFD_LISTEN_REQ を受けた回数 (受付期間の満了を最後の要求だけに合わせる)。_sessionGate で保護する。</summary>
        public int WfdUpgradeGeneration;
        /// <summary>
        /// 要求側: 自分の昇格処理が WFD_LISTEN_REQ / WFD_REQ を相手へ送り始めた。送る前に相手の要求を受けた場合は、
        /// 自分の要求側の処理を中断して承認側に回る (双方で Publisher を立て合わない)。_sessionGate で保護する。
        /// </summary>
        public bool WfdRequestSent;
        /// <summary>承認側: RFCOMM の LAN_REQ を受けて TCP 50055 での LAN への切り替えを受付中。_sessionGate で保護する。</summary>
        public bool LanUpgradePending;
        /// <summary>
        /// 要求側: このセッションで相手の LAN の IPv4 へ TCP 50055 が届かなかった (AP 隔離 / ファイアウォール / 別のネットワーク)。
        /// 以後の再昇格 (送信前 / 装填時) では LAN を試さず、すぐ Wi-Fi Direct へ進む。自分の LAN の IPv4 が変わったら戻す (RefreshNics)。
        /// </summary>
        public volatile bool LanPathRuledOut;
        /// <summary>
        /// 要求側: このセッションで最後に Wi-Fi Direct の昇格に失敗し終えた時刻 (Stopwatch のタイムスタンプ、0 = まだ無い)。
        /// 次の昇格は WfdRetryDebounce が過ぎるまで待ってから要求する (相手の Publisher の作り直しを短時間に繰り返させない)。
        /// </summary>
        public long LastWfdFailureTimestamp;
        /// <summary>要求側: このセッションで相手が Listen (WFD_LISTEN_REQ) を受け入れたことがある (= 相手は Listen に対応する版)。</summary>
        public volatile bool PeerAcceptedListenMode;
        /// <summary>
        /// Wi-Fi Direct の確立の前から最初の転送の終わりまで、Wi-Fi の省電力モードを最大パフォーマンスに保つスコープ
        /// (BeginWfdPowerHold。確立の失敗 / 中止 / 切り戻し / セッション終了 / 最初の転送の終わり / 無転送の時間切れで解放)。_sessionGate で保護する。
        /// </summary>
        public WirelessPowerBoost.Scope? WfdPowerHold;
        /// <summary>確立後に転送が始まらなかった時に WfdPowerHold を解放するワンショット タイマー (保持中で転送が無い間だけ動かす)。_sessionGate で保護する。</summary>
        public Timer? WfdPowerHoldTimer;
        /// <summary>RFCOMM のセッション トークン (V-02。CONNECT_REQ の承認で両端が共有。旧版の相手とは null)。_sessionGate で保護する。</summary>
        public string? RfcommToken;
        /// <summary>RFCOMM の暗号 (V-07。CONNECT_REQ の鍵交換で両端が導出。旧版の相手とは null)。_sessionGate で保護する。</summary>
        public E2ee.RfcommCipher? RfcommCipher;
        /// <summary>要求側: 自分が送った LAN_REQ / WFD_REQ の昇格トークン (CONNECT_REQ の HMAC の鍵)。_sessionGate で保護する。</summary>
        public string? OutgoingUpgradeToken;
        /// <summary>承認側: 相手の LAN_REQ / WFD_REQ で受け取った昇格トークン (CONNECT_REQ の HMAC の照合用)。_sessionGate で保護する。</summary>
        public string? IncomingUpgradeToken;
        /// <summary>承認側: 相手の LAN_REQ で通知された相手の LAN の IPv4 (TCP 50055 の接続元と完全一致を必須にする)。_sessionGate で保護する。</summary>
        public IPAddress? ExpectedUpgradeAddress;
        /// <summary>このセッションの接続承認要求 (承認バー)。</summary>
        public volatile P2PApprovalRequest? Approval;
        public volatile TcpListener? DataListener;
        public volatile TaskCompletionSource<string>? PendingFileReply;
        public volatile TaskCompletionSource<string>? PendingFileResult;
        public TaskCompletionSource<HotSyncEntry[]>? PendingHotSyncInfo;
        public IncomingTransfer? PendingIncoming;
        /// <summary>V-10: 認証待ちのデータ接続の件数 (Interlocked で増減する)。</summary>
        public int PendingDataAuth;
        /// <summary>V-10: このセッションで受け付けたデータ転送のソルト (同じソルト + 認証フレームの再送を断る)。自身で lock する。</summary>
        public readonly HashSet<string> UsedDataSalts = new(StringComparer.Ordinal);

        // Bluetooth RFCOMM の転送中の件数と最後に RFCOMM で通信できた時刻 (UTC Ticks)。
        // BLE のアドバタイズが届かない間も RFCOMM が通じていればリンクを生きているとみなすため、および
        // RFCOMM の転送中に Wi-Fi Direct の探索・接続 (同じ無線チップを使う) を始めないために使う。
        private readonly object _rfcommGate = new();
        private int _rfcommTransfers;
        private TaskCompletionSource? _rfcommIdle;
        private long _lastRfcommActivityTicks = DateTime.UtcNow.Ticks;

        // TCP 経路 (LAN / Wi-Fi Direct) の転送 / HotSync 照合の件数。Wi-Fi Direct のアイドル判定 (ティアダウン) に使う。
        private int _dataTransfers;
        /// <summary>Wi-Fi Direct のアイドル ティアダウンのワンショット タイマー (Wi-Fi Direct 経路でアイドルの間だけ動かす)。_sessionGate で保護する。</summary>
        public Timer? WfdIdleTimer;

        /// <summary>TCP 経路の転送が始まった (件数を返す)。</summary>
        public int BeginDataTransfer() => Interlocked.Increment(ref _dataTransfers);

        /// <summary>TCP 経路の転送が終わった (残りの件数を返す)。</summary>
        public int EndDataTransfer()
        {
            int remaining = Interlocked.Decrement(ref _dataTransfers);
            if (remaining < 0)
            {
                Interlocked.Exchange(ref _dataTransfers, 0);
                return 0;
            }

            return remaining;
        }

        public bool IsDataTransferActive => Volatile.Read(ref _dataTransfers) > 0;

        public Session(string peerName, P2PRole role, P2PLinkKind link)
        {
            PeerName = peerName;
            Role = role;
            Link = link;
        }

        // データ経路の切り替え (LAN / Wi-Fi Direct への昇格) を自分が実行中か (同時に 2 つ走らせない)。_pathGate の内側で書き換える。
        private int _upgradeInProgress;
        // データ経路の状態が変わるたびに完了する待ち合わせ (大きなファイルの送信が切り替えの完了を待つため)。
        private readonly object _pathGate = new();
        private TaskCompletionSource? _pathChanged;
        // 実行中の昇格処理の取り消し (相手の昇格要求を受けて承認側に回る時に使う。Cts と連動) と、その完了の待ち合わせ。_pathGate で保護する。
        private CancellationTokenSource? _upgradeCts;
        private TaskCompletionSource? _upgradeEnded;

        public bool IsUpgradeInProgress => Volatile.Read(ref _upgradeInProgress) != 0;

        private string? _lastWiFiDirectFailure;

        /// <summary>直近の Wi-Fi Direct への昇格が Bluetooth のまま終わった理由 (DataPathReport.WiFiDirect)。EndUpgrade より前に設定する。</summary>
        public string? LastWiFiDirectFailure
        {
            get => Volatile.Read(ref _lastWiFiDirectFailure);
            set => Volatile.Write(ref _lastWiFiDirectFailure, value);
        }

        /// <summary>直近の Wi-Fi Direct への昇格の失敗が、相手のファイアウォールによるものか (再試行しても通らない)。</summary>
        public bool LastWiFiDirectPeerFirewallBlocked;

        /// <summary>THROW DECK に装填した時に決める、Wi-Fi Direct のアイドル ティアダウンを延ばす期限 (UTC Ticks。0 = なし)。_sessionGate で保護する。</summary>
        public long WfdHoldUntilTicks;

        /// <summary>
        /// 直近のデータ経路の切り替え (自分の昇格 / 相手からの昇格要求の受付のどちらも) の終了から cooldown 以上たったか
        /// (一度も終わっていなければ true)。終わった直後に昇格し直して、相手の受付手順を壊さないために使う。
        /// </summary>
        public bool CanRetryUpgrade(TimeSpan cooldown) => !IsWithinDataPathSwitchGrace(cooldown);

        /// <summary>データ経路の切り替えを始める。既に実行中なら false。</summary>
        public bool TryBeginUpgrade()
        {
            lock (_pathGate)
            {
                if (_upgradeInProgress != 0)
                {
                    return false;
                }

                _upgradeCts = CancellationTokenSource.CreateLinkedTokenSource(Cts.Token);
                _upgradeEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _upgradeInProgress, 1);
                return true;
            }
        }

        public void EndUpgrade()
        {
            CancellationTokenSource? cts;
            TaskCompletionSource? ended;
            lock (_pathGate)
            {
                cts = _upgradeCts;
                _upgradeCts = null;
                ended = _upgradeEnded;
                _upgradeEnded = null;
                Volatile.Write(ref _upgradeInProgress, 0);
            }

            cts?.Dispose();
            MarkDataPathSwitchEnded();
            ended?.TrySetResult();
            SignalPathChange();
        }

        /// <summary>実行中の昇格処理が使う取り消しトークン (セッションの終了と、相手の要求による中断の両方で取り消される)。実行中でなければ Cts.Token。</summary>
        public CancellationToken UpgradeToken
        {
            get
            {
                lock (_pathGate)
                {
                    try
                    {
                        return _upgradeCts?.Token ?? Cts.Token;
                    }
                    catch (ObjectDisposedException)
                    {
                        return Cts.Token;
                    }
                }
            }
        }

        /// <summary>
        /// 実行中の昇格処理を取り消し、EndUpgrade が呼ばれた時に完了するタスクを返す (実行中でなければ完了済み)。
        /// 相手の WFD_LISTEN_REQ / WFD_REQ を受けて承認側に回る時に、自分の要求側の処理 (探索 / 接続) を止めるために使う。
        /// </summary>
        public Task CancelUpgrade()
        {
            CancellationTokenSource? cts;
            Task ended;
            lock (_pathGate)
            {
                cts = _upgradeCts;
                ended = _upgradeEnded?.Task ?? Task.CompletedTask;
            }

            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // EndUpgrade と重なった: 既に終わっている。
                }
            }

            return ended;
        }

        /// <summary>次にデータ経路の状態が変わった時に完了するタスク。状態を確認する前に取得すること (取りこぼし防止)。</summary>
        public Task WhenPathChanges()
        {
            lock (_pathGate)
            {
                _pathChanged ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _pathChanged.Task;
            }
        }

        /// <summary>データ経路の状態を変えた後に呼ぶ (待っている送信を起こす)。</summary>
        public void SignalPathChange()
        {
            TaskCompletionSource? changed;
            lock (_pathGate)
            {
                changed = _pathChanged;
                _pathChanged = null;
            }

            changed?.TrySetResult();
        }

        public void MarkRfcommActivity()
        {
            Interlocked.Exchange(ref _lastRfcommActivityTicks, DateTime.UtcNow.Ticks);
        }

        // 最後にデータ経路の切り替え (Wi-Fi Direct / LAN への昇格の試行、承認側の受付) が終わった時刻 (UTC Ticks、0 = まだ無い)。
        private long _lastDataPathSwitchEndedTicks;

        /// <summary>
        /// データ経路の切り替えが終わった (成功 / 失敗 / 受付期限切れ / 切り戻しを問わない) ことを記録する。
        /// RFCOMM の生存猶予も同時に起点し直す (相手の無線チップが Wi-Fi Direct から BLE の発信へ戻るまでの時間を確保する)。
        /// </summary>
        public void MarkDataPathSwitchEnded()
        {
            Interlocked.Exchange(ref _lastDataPathSwitchEndedTicks, DateTime.UtcNow.Ticks);
            MarkRfcommActivity();
        }

        /// <summary>データ経路の切り替えが終わってから grace 以内か。</summary>
        public bool IsWithinDataPathSwitchGrace(TimeSpan grace)
        {
            long ended = Interlocked.Read(ref _lastDataPathSwitchEndedTicks);
            return ended != 0 && DateTime.UtcNow.Ticks - ended < grace.Ticks;
        }

        public void BeginRfcommTransfer()
        {
            lock (_rfcommGate)
            {
                if (_rfcommTransfers++ == 0)
                {
                    _rfcommIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            MarkRfcommActivity();
        }

        public void EndRfcommTransfer()
        {
            TaskCompletionSource? idle = null;
            lock (_rfcommGate)
            {
                if (_rfcommTransfers > 0 && --_rfcommTransfers == 0)
                {
                    idle = _rfcommIdle;
                    _rfcommIdle = null;
                }
            }

            MarkRfcommActivity();
            idle?.TrySetResult();
        }

        /// <summary>RFCOMM の転送が 1 件も無くなった時に完了するタスク (転送が無ければ完了済み)。</summary>
        public Task WhenRfcommIdle()
        {
            lock (_rfcommGate)
            {
                return _rfcommIdle?.Task ?? Task.CompletedTask;
            }
        }

        public bool IsRfcommTransferActive
        {
            get
            {
                lock (_rfcommGate)
                {
                    return _rfcommTransfers > 0;
                }
            }
        }

        /// <summary>RFCOMM の転送中、または grace 以内に RFCOMM で通信できた。</summary>
        public bool IsRfcommAlive(TimeSpan grace)
        {
            return IsRfcommTransferActive ||
                   DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastRfcommActivityTicks) < grace.Ticks;
        }
    }

    private sealed class IncomingTransfer
    {
        public IncomingTransfer(string name, long size, bool isHotSync, DateTime lastWriteUtc)
        {
            Name = name;
            Size = size;
            IsHotSync = isHotSync;
            LastWriteUtc = lastWriteUtc;
        }

        public string Name { get; }
        public long Size { get; }
        public bool IsHotSync { get; }
        public DateTime LastWriteUtc { get; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>
/// TCP 50055 の UTF-8 行指向チャネル。読み取りは単一の読み手 (ハンドシェイク / 制御ループ) のみ、書き込みは排他。
/// 1 行の上限は 16MB (クリップボード画像の Base64 を含むため)。
/// 開いた直後に NegotiateAsync で鍵交換 (ECDH P-256 + HKDF-SHA256) を行い、以後の行はすべて AES-256-GCM のフレーム
/// ([長さ 4][暗号文][タグ 16]) で送受信する (2026-11-09 E2EE。P2PSecureChannel.cs)。鍵交換の行 (公開鍵と乱数) だけが平文。
/// </summary>
/// <summary>
/// TCP 50056 の転送 1 件の計測 (2026-11-11 ユーザー指示。ネットワークとディスクのどちらが詰まっているかの切り分け用)。
/// - 待ち時間の内訳 (Stopwatch のタイムスタンプの差の累積):
///   送信側 = DiskReadWait (読み出し側のチャネルにチャンクが無く待った時間) / SocketWriteWait (ソケットへの書き込みを待った時間)、
///   受信側 = SocketReadWait (ソケットからフレームが届くのを待った時間) / DiskWriteWait (ファイルへの書き込みを待った時間)。
///   送信側の 2 つは同じループで順に起きるため、合計 + 暗号化の時間 = wire。受信側の 2 つは別々のループで並行して起き、
///   それぞれを wire に対する割合で見る (ネットワークが遅ければ SocketReadWait が、ディスクが遅ければ DiskWriteWait が wire に近づく)。
/// - 瞬間速度: SampleInterval (0.5 秒) ごとに区切った区間の速度の最小 / 最大 (チャンクごとに Sample を呼ぶ。タイマーは使わない)。
/// 各フィールドは 1 つのループからだけ書き、読むのは両方のループが終わった後 (await の後) だけ。
/// </summary>
internal sealed class TransferStats
{
    /// <summary>瞬間速度を測る区間の最短の長さ (短すぎると TCP のバーストで値が暴れる)。</summary>
    private static readonly long SampleIntervalTicks = Stopwatch.Frequency / 2;

    public long DiskReadWaitTicks;
    public long SocketWriteWaitTicks;
    public long SocketReadWaitTicks;
    public long DiskWriteWaitTicks;

    private long _sampleStartTimestamp = Stopwatch.GetTimestamp();
    private long _sampleStartBytes;
    private double _minBytesPerSecond = double.MaxValue;
    private double _maxBytesPerSecond;

    /// <summary>区間の速度を 1 回以上測れたか (短い転送では測れない)。</summary>
    public bool HasSamples => _maxBytesPerSecond > 0;

    public double MinBytesPerSecond => HasSamples ? _minBytesPerSecond : 0;

    public double MaxBytesPerSecond => _maxBytesPerSecond;

    /// <summary>計測の起点を今にする (本体の送受信を始める直前に 1 回呼ぶ)。</summary>
    public void Start()
    {
        _sampleStartTimestamp = Stopwatch.GetTimestamp();
        _sampleStartBytes = 0;
    }

    /// <summary>ここまでに送った / 受け取ったバイト数を渡す。前の区切りから SampleInterval 以上たっていれば、その区間の速度で最小 / 最大を更新する。</summary>
    public void Sample(long transferredBytes)
    {
        long now = Stopwatch.GetTimestamp();
        long elapsed = now - _sampleStartTimestamp;
        if (elapsed < SampleIntervalTicks)
        {
            return;
        }

        long bytes = transferredBytes - _sampleStartBytes;
        if (bytes > 0)
        {
            double rate = bytes * (double)Stopwatch.Frequency / elapsed;
            if (rate < _minBytesPerSecond)
            {
                _minBytesPerSecond = rate;
            }

            if (rate > _maxBytesPerSecond)
            {
                _maxBytesPerSecond = rate;
            }
        }
        else
        {
            // 区間の間まったく進まなかった (息継ぎ / 停止): 最小速度は 0。
            _minBytesPerSecond = 0;
            if (_maxBytesPerSecond <= 0)
            {
                _maxBytesPerSecond = double.Epsilon;
            }
        }

        _sampleStartTimestamp = now;
        _sampleStartBytes = transferredBytes;
    }

    /// <summary>Stopwatch のタイムスタンプの差をミリ秒にする。</summary>
    public static long ToMilliseconds(long ticks) => ticks * 1000 / Stopwatch.Frequency;
}

internal sealed class P2PControlChannel : IDisposable
{
    public const int MaxLineBytes = 16 * 1024 * 1024;
    private const int InitialBufferSize = 4096;
    private const int ShrinkThreshold = InitialBufferSize * 16;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    // 破棄時に保留中の ReadAsync が書き込み中の可能性があるため、プール配列ではなく専有配列を使う。
    private byte[] _buffer = new byte[InitialBufferSize];
    private int _start;
    private int _end;
    private int _scanned;
    private int _disposed;
    // 鍵交換の後の暗号 (鍵交換の前は null = 平文の行)。
    private E2ee.ControlCipher? _cipher;

    public P2PControlChannel(TcpClient client)
    {
        _client = client;
        client.NoDelay = true;
        P2PNetworkEngine.ConfigureKeepAlive(client.Client);
        RemoteAddress = P2PNetworkEngine.NormalizeAddress(((IPEndPoint)client.Client.RemoteEndPoint!).Address);
        _stream = client.GetStream();
    }

    public IPAddress RemoteAddress { get; }

    /// <summary>このチャネルを作った時刻 (Stopwatch のタイムスタンプ)。切断の診断ログでリンクの継続時間を出すために使う。</summary>
    public long CreatedTimestamp { get; } = Stopwatch.GetTimestamp();

    // 最後に 1 行を読めた / 書けた時刻 (Stopwatch のタイムスタンプ)。切断の診断ログで「どれだけ無通信だったか」を出すために使う。
    private long _lastReadTimestamp = Stopwatch.GetTimestamp();
    private long _lastWriteTimestamp = Stopwatch.GetTimestamp();

    /// <summary>最後に相手から 1 行を受け取ってからの時間。</summary>
    public TimeSpan SinceLastRead => Stopwatch.GetElapsedTime(Volatile.Read(ref _lastReadTimestamp));

    /// <summary>最後に相手へ 1 行を送ってからの時間。</summary>
    public TimeSpan SinceLastWrite => Stopwatch.GetElapsedTime(Volatile.Read(ref _lastWriteTimestamp));

    /// <summary>鍵交換を終えて暗号化されているか。</summary>
    public bool IsEncrypted => _cipher != null;

    /// <summary>鍵交換のトランスクリプトのハッシュ (鍵交換の前は null)。昇格トークンの HMAC の対象 (P2PNetworkEngine.Auth.cs)。</summary>
    public byte[]? TranscriptHash => _cipher?.TranscriptHash;

    /// <summary>データ転送の親鍵 (鍵交換の前は空)。転送ごとの鍵はここからソルトで導出する。</summary>
    public ReadOnlySpan<byte> DataMasterKey => _cipher != null ? _cipher.DataMasterKey : ReadOnlySpan<byte>.Empty;

    /// <summary>
    /// 鍵交換 (E2EE)。initiator = true は TCP で接続した側 (要求側)、false は受け付けた側。
    /// 1. 要求側が「E2EE1:公開鍵:乱数」を平文で送り、受付側が同じ形式で返す。2. 両端で鍵を導出する。
    /// 3. 暗号化した「E2EE_OK」を要求側 -> 受付側 -> 要求側の順に交わし、同じ鍵になったことを確かめる。
    /// 相手が鍵交換に答えない (古い版) / 形式が違う / 確認が合わなければ E2eeHandshakeException (呼び出し側はチャネルを閉じる)。
    /// 受付側で、最初の行が鍵交換でなかった場合は、その行を FirstPlainLine に入れて投げる (古い版の相手の判別用)。
    /// </summary>
    public async Task NegotiateAsync(bool initiator, TimeSpan timeout, CancellationToken token)
    {
        if (_cipher != null)
        {
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        using E2ee.Hello hello = E2ee.Hello.Create();
        try
        {
            string? remoteLine;
            if (initiator)
            {
                await WriteLineAsync(hello.Line, cts.Token).ConfigureAwait(false);
                remoteLine = await ReadLineAsync(cts.Token).ConfigureAwait(false);
            }
            else
            {
                remoteLine = await ReadLineAsync(cts.Token).ConfigureAwait(false);
            }

            if (!E2ee.TryParseHello(remoteLine, out byte[] remoteKey, out byte[] remoteNonce))
            {
                throw new E2eeHandshakeException(remoteLine == null
                    ? "no key exchange reply (the peer may run a version older than 1.4.7)"
                    : "the peer did not start the key exchange (the peer may run a version older than 1.4.7)", remoteLine);
            }

            if (!initiator)
            {
                await WriteLineAsync(hello.Line, cts.Token).ConfigureAwait(false);
            }

            E2ee.ControlCipher cipher;
            try
            {
                cipher = E2ee.Derive(hello, remoteKey, remoteNonce, initiator);
            }
            catch (CryptographicException ex)
            {
                throw new E2eeHandshakeException("invalid peer key: " + ex.Message, null);
            }

            _cipher = cipher;
            if (initiator)
            {
                await WriteLineAsync(E2ee.ConfirmLine, cts.Token).ConfigureAwait(false);
                string? confirm = await ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (!string.Equals(confirm, E2ee.ConfirmLine, StringComparison.Ordinal))
                {
                    throw new E2eeHandshakeException("key confirmation failed", null);
                }
            }
            else
            {
                string? confirm = await ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (!string.Equals(confirm, E2ee.ConfirmLine, StringComparison.Ordinal))
                {
                    throw new E2eeHandshakeException("key confirmation failed", null);
                }

                await WriteLineAsync(E2ee.ConfirmLine, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new E2eeHandshakeException("key exchange timed out (the peer may run a version older than 1.4.7)", null);
        }
        catch (InvalidDataException ex)
        {
            throw new E2eeHandshakeException("key confirmation failed: " + ex.Message, null);
        }
    }

    /// <summary>1 行を読む。暗号化後は 1 フレームを復号した行、鍵交換の前は CR LF / LF 区切りの平文の行。相手が切断した場合は null。</summary>
    public async Task<string?> ReadLineAsync(CancellationToken token)
    {
        string? line = await ReadLineCoreAsync(token).ConfigureAwait(false);
        if (line != null)
        {
            Volatile.Write(ref _lastReadTimestamp, Stopwatch.GetTimestamp());
        }

        return line;
    }

    private async Task<string?> ReadLineCoreAsync(CancellationToken token)
    {
        E2ee.ControlCipher? cipher = _cipher;
        if (cipher != null)
        {
            return await ReadSealedLineAsync(cipher, token).ConfigureAwait(false);
        }

        while (true)
        {
            int searchFrom = Math.Max(_start, _scanned);
            int newline = Array.IndexOf(_buffer, (byte)'\n', searchFrom, _end - searchFrom);
            if (newline >= 0)
            {
                int length = newline - _start;
                if (length > 0 && _buffer[newline - 1] == (byte)'\r')
                {
                    length--;
                }

                string line = Encoding.UTF8.GetString(_buffer, _start, length);
                _start = newline + 1;
                _scanned = _start;
                if (_start == _end)
                {
                    _start = 0;
                    _end = 0;
                    _scanned = 0;
                    if (_buffer.Length > ShrinkThreshold)
                    {
                        _buffer = new byte[InitialBufferSize];
                    }
                }

                return line;
            }

            _scanned = _end;
            if (_start > 0)
            {
                int pending = _end - _start;
                _buffer.AsSpan(_start, pending).CopyTo(_buffer);
                _scanned -= _start;
                _start = 0;
                _end = pending;
            }

            if (_end == _buffer.Length)
            {
                if (_buffer.Length >= MaxLineBytes)
                {
                    throw new InvalidDataException("Control line exceeds the size limit.");
                }

                byte[] grown = new byte[Math.Min(_buffer.Length * 2, MaxLineBytes)];
                _buffer.AsSpan(0, _end).CopyTo(grown);
                _buffer = grown;
            }

            int read = await _stream.ReadAsync(_buffer.AsMemory(_end), token).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            _end += read;
        }
    }

    /// <summary>
    /// 暗号化後の 1 行 (1 フレーム) を読んで復号する。バッファに残っている分 (鍵交換の行の続きに届いたフレーム) から先に使う。
    /// 改ざん / 順序の入れ替えは InvalidDataException (制御ループはチャネルを閉じる)。相手が切断した場合は null。
    /// </summary>
    private async Task<string?> ReadSealedLineAsync(E2ee.ControlCipher cipher, CancellationToken token)
    {
        if (!await FillAsync(E2ee.LengthPrefixSize, token).ConfigureAwait(false))
        {
            return null;
        }

        int length = BinaryPrimitives.ReadInt32BigEndian(_buffer.AsSpan(_start, E2ee.LengthPrefixSize));
        if (length < 0 || length > MaxLineBytes)
        {
            throw new InvalidDataException("Encrypted control frame has an invalid length.");
        }

        int frame = E2ee.LengthPrefixSize + length + E2ee.TagSize;
        if (!await FillAsync(frame, token).ConfigureAwait(false))
        {
            throw new EndOfStreamException("Encrypted control frame was truncated.");
        }

        byte[] plain = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        try
        {
            cipher.Open(
                _buffer.AsSpan(_start, E2ee.LengthPrefixSize),
                _buffer.AsSpan(_start + E2ee.LengthPrefixSize, length + E2ee.TagSize),
                plain.AsSpan(0, length));
            _start += frame;
            if (_start == _end)
            {
                _start = 0;
                _end = 0;
                if (_buffer.Length > ShrinkThreshold)
                {
                    _buffer = new byte[InitialBufferSize];
                }
            }

            _scanned = _start;
            return Encoding.UTF8.GetString(plain, 0, length);
        }
        finally
        {
            // D-01: 復号した行 (トークン / HMAC を含む) を消してから返す。
            ArrayPool<byte>.Shared.Return(plain, clearArray: true);
        }
    }

    /// <summary>バッファに count バイト以上たまるまで読む (足りなければ詰め直す / 広げる)。相手が先に切断したら false。</summary>
    private async Task<bool> FillAsync(int count, CancellationToken token)
    {
        while (_end - _start < count)
        {
            if (_start > 0)
            {
                int pending = _end - _start;
                _buffer.AsSpan(_start, pending).CopyTo(_buffer);
                _start = 0;
                _end = pending;
                _scanned = 0;
            }

            if (count > _buffer.Length)
            {
                byte[] grown = new byte[Math.Max(count, Math.Min(_buffer.Length * 2, MaxLineBytes + E2ee.FrameOverhead))];
                _buffer.AsSpan(0, _end).CopyTo(grown);
                _buffer = grown;
            }

            int read = await _stream.ReadAsync(_buffer.AsMemory(_end), token).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            _end += read;
        }

        return true;
    }

    public async Task WriteLineAsync(string line, CancellationToken token)
    {
        if (line.Contains('\n') || line.Contains('\r'))
        {
            throw new ArgumentException("Control line must not contain line breaks.", nameof(line));
        }

        E2ee.ControlCipher? cipher = _cipher;
        if (cipher != null)
        {
            await WriteSealedLineAsync(cipher, line, token).ConfigureAwait(false);
            Volatile.Write(ref _lastWriteTimestamp, Stopwatch.GetTimestamp());
            return;
        }

        int count = Encoding.UTF8.GetByteCount(line) + 1;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            int written = Encoding.UTF8.GetBytes(line, 0, line.Length, buffer, 0);
            buffer[written] = (byte)'\n';
            await _writeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(buffer.AsMemory(0, written + 1), token).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }

            Volatile.Write(ref _lastWriteTimestamp, Stopwatch.GetTimestamp());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>1 行を暗号化して 1 フレームで書く (暗号化と書き込みは同じ排他の中で行い、送信の連番の順序を保つ)。</summary>
    private async Task WriteSealedLineAsync(E2ee.ControlCipher cipher, string line, CancellationToken token)
    {
        int count = Encoding.UTF8.GetByteCount(line);
        if (count > MaxLineBytes)
        {
            throw new InvalidDataException("Control line exceeds the size limit.");
        }

        byte[] plain = ArrayPool<byte>.Shared.Rent(Math.Max(1, count));
        byte[] frame = ArrayPool<byte>.Shared.Rent(count + E2ee.FrameOverhead);
        try
        {
            int written = Encoding.UTF8.GetBytes(line, 0, line.Length, plain, 0);
            await _writeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                int frameLength = cipher.Seal(plain.AsSpan(0, written), frame);
                await _stream.WriteAsync(frame.AsMemory(0, frameLength), token).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plain, clearArray: true);
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _client.Dispose();
            _cipher?.Dispose();
        }
    }
}

/// <summary>制御チャネルの鍵交換 (E2EE) の失敗。FirstPlainLine は受付側で最初に届いた平文の行 (古い版の相手の判別用、無ければ null)。</summary>
internal sealed class E2eeHandshakeException : Exception
{
    public E2eeHandshakeException(string message, string? firstPlainLine)
        : base(message)
    {
        FirstPlainLine = firstPlainLine;
    }

    public string? FirstPlainLine { get; }
}
