using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Devices.WiFiDirect;
using Windows.Foundation;
using Windows.Networking;
using Windows.Security.Credentials;

namespace _1210M14R10;

/// <summary>
/// Wi-Fi Direct (P2P Wi-Fi) 経路。経路の優先順位は LAN TCP &gt; Wi-Fi Direct &gt; Bluetooth RFCOMM。
///
/// 周囲のプリンター / テレビ (DIRECT-xx-...) を誤検出しないよう、無差別探索は行わない (仕様書 9.5 の廃止理由への対策)。
/// Bluetooth RFCOMM で LINKED になり、LAN TCP への切り替え (LAN_REQ) が届かなかった相手に対してだけ、
/// 次の Out-of-Band 方式でデータ経路を Wi-Fi Direct へ昇格する:
///   1. 要求側 (Client) が RFCOMM で "WFD_REQ" を送る
///   2. 承認側 (GroupOwner) は Wi-Fi Direct の Publisher (Listen) と ConnectionListener をこの時だけ起動し、
///      自分の Wi-Fi Direct 名の候補 (DNS ホスト名 / NetBIOS 名) を "WFD_READY:&lt;名前&gt;|&lt;名前&gt;" で返す
///   3. 要求側は受け取った名前と完全一致する Wi-Fi Direct デバイスだけを探し (名前が一致しない機器は一切選ばない)、
///      GroupOwnerIntent 0 でペアリング / 接続する。承認側は受付期間中の要求だけを GroupOwnerIntent 15 で受け入れる
///   4. GetConnectionEndpointPairs で相手の IPv4 を得て、既存の TCP 50055 (制御) / 50056 (データ) をそのまま使う
///      (ファイル転送 / HotSync / クリップボード同期は LAN 経路と同じロジック)
/// Wi-Fi Direct 非対応 / Wi-Fi OFF / 相手が旧版 / 失敗時は RFCOMM 経路のまま透過的に継続する。
/// Wi-Fi Direct リンクが切れた場合も、Public Bluetooth アドレスが分かっていれば RFCOMM 経路へ戻ってセッションを維持する。
/// Publisher / Listener は昇格の受付中と Wi-Fi Direct で接続している間だけ動かし、常時アドバタイズはしない。
/// </summary>
public sealed partial class P2PNetworkEngine
{
    private const string RfcommTypeWfdRequest = "WFD_REQ";
    /// <summary>自律 GroupOwner への参加に失敗した要求側が、承認側に Listen (GO Negotiation) での起動し直しを求める (応答は WFD_READY、SSID は空)。</summary>
    private const string RfcommTypeWfdListenRequest = "WFD_LISTEN_REQ";
    private const string WfdReadyPrefix = "WFD_READY:";
    /// <summary>V-07: RFCOMM の鍵交換を済ませた相手への WFD_READY ("WFD_READY_SEALED:&lt;WFD_READY: 以降を封じた Base64&gt;")。</summary>
    private const string WfdReadySealedPrefix = "WFD_READY_SEALED:";
    /// <summary>V-07: 封じた WFD_READY の用途 (AAD)。</summary>
    private const string WfdReadySealPurpose = "WFD_READY";
    /// <summary>
    /// Wi-Fi Direct のリンクは確立したのに制御ポートへ届かなかった要求側が、承認側に Windows ファイアウォールの判定を問い合わせる。
    /// 応答: "FW_OK" / "FW_BLOCKED:&lt;理由&gt;" / "FW_UNKNOWN"。この型を知らない旧版は REJECTED を返す (判定なしとして扱う)。
    /// </summary>
    private const string RfcommTypeWfdFirewallQuery = "WFD_FW_QUERY";
    private const string WfdFirewallOk = "FW_OK";
    private const string WfdFirewallBlockedPrefix = "FW_BLOCKED:";
    private const string WfdFirewallUnknown = "FW_UNKNOWN";
    private const int MaxRfcommReasonLength = 200;
    private const short GroupOwnerIntentClient = 0;
    private const short GroupOwnerIntentOwner = 15;
    private const int WfdControlConnectAttempts = 10;
    private const int MaxIgnoredWfdNames = 5;
    private const string WfdUnsupportedMessage = "[ WARN ] Wi-Fi Direct not supported, falling back to Bluetooth RFCOMM";
    private const int MaxSsidBytes = 32;
    private const int LegacySsidSuffixLength = 4;
    private const int LegacyPassphraseLength = 20;
    // 紛らわしい文字 (0 / O / 1 / l / I) と、WFD_READY の区切り (: |) を含まないパスフレーズ用文字。
    private const string LegacyPassphraseChars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    /// <summary>承認側が Wi-Fi Direct の接続を受け付ける期間 (要求側の探索 + ペアリング + IP 構成を含む)。</summary>
    private static readonly TimeSpan WfdUpgradeWindow = TimeSpan.FromSeconds(60);
    /// <summary>
    /// 要求側が相手の Wi-Fi Direct デバイスを探す上限 (名前が一致した時点で打ち切る)。Windows の Wi-Fi Direct の探索は
    /// チャネルの走査と相手の Listen チャネルの一致を待つため、15 秒では見つからないことがある (2026-10-27 の実機ログ)。
    /// Windows のチャネル巡回 (2.4 GHz の Social チャネル 1 / 6 / 11 と 5 GHz の走査) を数周確実に含む 30 秒とする
    /// (2026-10-27 ユーザー指示: 25 - 30 秒)。名前が一致した時点で打ち切るため、見つかる場合の待ち時間は増えない。
    /// </summary>
    private static readonly TimeSpan WfdDiscoveryTimeout = TimeSpan.FromSeconds(30);
    /// <summary>
    /// Wi-Fi Direct のリンクを解放 (WiFiDirectDevice.Dispose) してから、次の探索 / 昇格の要求を始めるまで空ける時間。
    /// Windows は Dispose の後もしばらくグループと仮想アダプタを片付けており、その間に探索すると相手が見つからない
    /// (2026-10-28 の実機ログ: 転送中に手動で切断し、3 秒後に接続し直して送ったところ peer not found で失敗)。
    /// 要求側が WFD_REQ を送る前に待つため、相手 (承認側) の片付けもこの間に進む。
    /// </summary>
    private static readonly TimeSpan WfdReleaseSettle = TimeSpan.FromSeconds(8);
    /// <summary>
    /// 承認側: publisher.Start() の後、StatusChanged が Started (または Aborted) になるのを待つ上限。
    /// 自律 GroupOwner では Started の後に仮想アダプタの IPv4 が付くため、待ってから WFD_READY の IPv4 を取得する。
    /// </summary>
    private static readonly TimeSpan WfdPublisherStartTimeout = TimeSpan.FromSeconds(3);
    /// <summary>取り消した受け入れ処理 (AcceptWiFiDirectDeviceAsync) / 自分の昇格処理が終わるのを待つ上限 (それぞれ)。</summary>
    private static readonly TimeSpan WfdCancelWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 要求側が WFD_LISTEN_REQ / WFD_REQ の応答 (WFD_READY) を待つ上限。承認側は応答の前に、前のリンク / 受け入れ処理の取り消しと
    /// 自分の昇格処理の中断を待ち (WfdCancelWait x 2)、Wi-Fi ラジオを ON にし (WiFiRadioOnWait)、Windows が前の Wi-Fi Direct セッションを
    /// 片付けるのを待って (WfdReleaseSettle) から Publisher を起動し、Started を待つ (WfdPublisherStartTimeout) ため、それらを含める。
    /// 静的フィールドの初期化順 (partial の別ファイルの HandshakeTimeout) に依存しないようプロパティで計算する。
    /// </summary>
    private static TimeSpan WfdReadyReplyTimeout => HandshakeTimeout + WfdCancelWait + WfdCancelWait + WiFiRadioOnWait + WfdReleaseSettle + WfdPublisherStartTimeout;
    /// <summary>Wi-Fi ラジオを ON にした後、State が On になるのを待つ上限 (承認側は RFCOMM の応答待ち HandshakeTimeout 10 秒の内に返す)。</summary>
    private static readonly TimeSpan WiFiRadioOnWait = TimeSpan.FromSeconds(5);
    /// <summary>Wi-Fi Direct の探索 / 接続のため BLE の受信を止めている間の SCAN 表示。</summary>
    private const string BleScanPausedForWfdStatus = "PAUSED (WIFI-DIRECT)";
    /// <summary>大きなファイルを Wi-Fi Direct で送れなかった時の通知の後半 (Bluetooth RFCOMM では送らずに中止する)。</summary>
    private const string LargeTransferAbortedSuffix = ": Wi-Fi Direct への接続に失敗したため送信を中止しました (相手のWi-FiがONか確認してください)";
    /// <summary>相手のファイアウォールが受信をブロックしていたため中止した時の通知の後半 (相手が WFD_FW_QUERY に FW_BLOCKED と答えた場合)。</summary>
    private const string LargeTransferFirewallSuffix = ": 相手 PC の Windows ファイアウォールが 1210M14R10 の受信をブロックしているため送信を中止しました (相手 PC の 1210M14R10 のフォルダにある firewall_allow.bat を実行してください)";
    /// <summary>ファイアウォールの設定を直す手順 (ログ / ステータス欄の ToolTip)。Wi-Fi Direct の接続はパブリック ネットワーク扱い。</summary>
    public const string FirewallFixSteps = "1210M14R10 のフォルダにある " + FirewallScriptName + " を実行してください (管理者の確認が出ます。全プロファイルで TCP 50055 / 50056 と 1210M14R10 を許可し、ブロックの規則を削除します)。手動の場合は Windows セキュリティ -> ファイアウォールとネットワーク保護 -> ファイアウォールによるアプリケーションの許可 -> 設定の変更 で、1210M14R10 の「パブリック」にチェックを入れてください (1210M14R10 のブロックの項目があれば削除)。Wi-Fi Direct の接続は Windows ではパブリック ネットワークとして扱われます。";
    /// <summary>ファイアウォールの規則を登録 / 修復する配布バッチ (利用者が管理者で実行する。アプリからは起動しない: CLAUDE.md 5)。</summary>
    public const string FirewallScriptName = "firewall_allow.bat";
    /// <summary>この PC のファイアウォールの警告を繰り返さない間隔 (WFD_LISTEN_REQ -> WFD_REQ の再試行や問い合わせで重ねて出さない)。</summary>
    private static readonly TimeSpan FirewallWarningInterval = TimeSpan.FromSeconds(60);
    /// <summary>Association Endpoint が今電波の届く範囲にいるか (OS の記憶だけのエントリーは false)。</summary>
    private const string AepIsPresentProperty = "System.Devices.Aep.IsPresent";
    /// <summary>Association Endpoint の表示名 (Name が空で通知されたエントリーの名前の照合に使う)。</summary>
    private const string ItemNameDisplayProperty = "System.ItemNameDisplay";
    private static readonly string[] WfdWatcherProperties = [AepIsPresentProperty, ItemNameDisplayProperty];
    /// <summary>
    /// V-08: ProvidePin で返す PIN の導出に使う用途ラベル。PIN は今回の昇格トークン (RFCOMM で両端だけが共有した 128 ビットの乱数) の
    /// HMAC-SHA256 から作る 7 桁 + WPS のチェックサム 1 桁 (固定の PIN "00000000" は使わない)。
    /// </summary>
    private static readonly byte[] s_wfdPinLabel = Encoding.ASCII.GetBytes("1210M14R10 WFD PIN v1");
    /// <summary>ペアリングで受け付ける確認方式 (プッシュボタン / 昇格トークンから導出した PIN。OS が作った PIN を表示する方式は受け付けない)。</summary>
    private const DevicePairingKinds WfdPairingKinds = DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ProvidePin;
    /// <summary>
    /// RFCOMM の転送中は Wi-Fi Direct への昇格 (承認側の GroupOwner 起動 / 要求側の探索・ペアリング) を始めずに待つ上限。
    /// Wi-Fi と Bluetooth が同じ無線チップ (Intel AX2xx 等) では、Wi-Fi Direct の探索・グループ形成の間 Bluetooth の通信が大きく妨げられるため。
    /// </summary>
    private static readonly TimeSpan WfdDeferLimit = TimeSpan.FromMinutes(2);
    /// <summary>ペアリング + WiFiDirectDevice.FromIdAsync の上限。</summary>
    private static readonly TimeSpan WfdConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WfdControlRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WfdConnectRetryDelay = TimeSpan.FromSeconds(2);
    /// <summary>ERROR_GEN_FAILURE (0x8007001F): FromIdAsync が相手のグループへ参加できなかった。</summary>
    private const int HResultGenFailure = unchecked((int)0x8007001F);
    /// <summary>ERROR_TIMEOUT (0x800705B4)。</summary>
    private const int HResultTimeout = unchecked((int)0x800705B4);
    /// <summary>0x80070288: GO Negotiation の途中でグループ形成が成立しなかった (2026-10-29 の実機ログ: 承認側の ACCEPT)。</summary>
    private const int HResultWfdGroupFormation = unchecked((int)0x80070288);
    /// <summary>E_FAIL (0x80004005): ドライバがグループ形成の途中で失敗を返した (2026-10-29 の実機ログ: 承認側の ACCEPT)。</summary>
    private const int HResultFail = unchecked((int)0x80004005);

    /// <summary>
    /// FromIdAsync の一時的な失敗 (WfdConnectRetryDelay の後に 1 回だけ再試行する):
    /// ERROR_GEN_FAILURE (0x8007001F) / ERROR_TIMEOUT (0x800705B4) / 0x80070288 / E_FAIL (0x80004005)。
    /// ERROR_TIMEOUT は WinRT の相互運用で COMException ではなく TimeoutException として届くため、以前は catch されずに
    /// 受け付けの処理ごと中断していた (2026-10-27 の実機ログ: accepting の 2 - 3 秒後に「[ FAIL ] P2P task: The operation has timed out.」)。
    /// 0x80070288 / E_FAIL は 2026-10-29 の VAIO_WATERFALL との実機ログで、再試行せずに即失敗扱いになっていた。
    /// </summary>
    private static bool IsWfdTransientFailure(Exception ex)
    {
        if (ex is TimeoutException)
        {
            return true;
        }

        return ex is COMException && ex.HResult is HResultGenFailure or HResultTimeout or HResultWfdGroupFormation or HResultFail;
    }

    /// <summary>
    /// Wi-Fi Direct へ切り替えられなかった時に Bluetooth RFCOMM へのフォールバックを禁止する (送信を中止する) 最小サイズ。
    /// wifi_direct_min_file_bytes (昇格を試す閾値。route always では 1 B) とは別の値で、推定時間の条件 (WfdAbortFallbackMinEstimate) と両方を満たす時だけ中止する。
    /// 2026-10-29 の実機ログ: route always で 347.9 KB (Bluetooth の見込み 8 秒) のファイルまで中止されていたため分離した。
    /// </summary>
    private const long WfdAbortFallbackMinBytes = 25L * 1024 * 1024;
    /// <summary>Bluetooth RFCOMM へのフォールバックを禁止する推定所要時間の下限 (WfdAbortFallbackMinBytes と両方を満たす時だけ中止する)。</summary>
    private static readonly TimeSpan WfdAbortFallbackMinEstimate = TimeSpan.FromMinutes(10);

    /// <summary>大きなファイルの送信前に、進行中の切り替え / その場での昇格を待つ上限 (それぞれ)。昇格 1 回 (探索 + 接続 + 制御チャネル) が収まる長さ。</summary>
    private static readonly TimeSpan WfdLargeTransferWait = TimeSpan.FromSeconds(90);
    private const double DefaultBluetoothRate = 50000.0;
    private const double MinBluetoothRate = 1000.0;
    private const long MinRateSampleBytes = 256 * 1024;
    private static readonly TimeSpan MinRateSampleTime = TimeSpan.FromSeconds(0.5);

    // Bluetooth で wifi_direct_large_transfer_seconds 以上かかる見込みのファイルは Wi-Fi Direct で送る (Zero で無効)。
    private readonly TimeSpan _wfdLargeTransferThreshold;
    // wifi_direct_min_file_bytes 以上のファイルは Wi-Fi Direct で送る (0 で無効)。
    private long _wfdMinFileBytes;
    // オンデマンドの Wi-Fi Direct: 最後の転送からリンクを破棄するまでのアイドル時間 (Zero なら従来どおり接続直後に昇格して維持)。
    private TimeSpan _wfdIdleTeardown;
    private readonly object _bluetoothRateGate = new();
    private double _bluetoothRate;
    private bool _bluetoothRateMeasured;

    private readonly object _wfdGate = new();
    // この PC のファイアウォールの警告を最後に出した時刻 (Stopwatch のタイムスタンプ。0 = 未通知)。Interlocked で読み書きする。
    private long _firewallWarnedAt;
    // 最後に Wi-Fi Direct のリンクを解放した時刻 (Stopwatch のタイムスタンプ。0 = 未解放)。Interlocked で読み書きする。
    private long _wfdReleasedAt;
    private WiFiDirectAdvertisementPublisher? _wfdPublisher;
    private WiFiDirectConnectionListener? _wfdListener;
    // 自律 GroupOwner の Legacy SSID / パスフレーズ (Publisher の起動中だけ保持。Listen モードでは null)。_wfdGate で保護する。
    private string? _wfdLegacySsid;
    private string? _wfdLegacyPassphrase;
    // この PC のアダプタが自律 GroupOwner / Legacy AP を拒否した (以後の自律 GroupOwner の要求には Listen のまま応じる)。_wfdGate で保護する。
    private bool _wfdAutonomousUnavailable;
    // Error = Success で止まった Publisher を起動し直したか (1 要求につき 1 回まで)。_wfdGate で保護する。
    private bool _wfdPublisherNormalAbortRestarted;
    // 現在の Publisher の StatusChanged が Started / Aborted になった時に完了する (起動完了の待ち合わせ。ポーリングしない)。_wfdGate で保護する。
    private TaskCompletionSource<WiFiDirectAdvertisementPublisherStatus>? _wfdPublisherStatus;
    // 要求側の探索 / ペアリング / 接続 (JoinWiFiDirectPeerAsync) の実行中。Publisher の稼働と同時には行わない (どちらも _wfdGate の内側で確認する)。
    private bool _wfdJoinActive;
    // 承認側の受け入れ処理 (AcceptWiFiDirectDeviceAsync) の取り消しと完了の待ち合わせ (実行中だけ非 null)。_wfdGate で保護する。
    private CancellationTokenSource? _wfdAcceptCts;
    private TaskCompletionSource? _wfdAcceptDone;
    // 承認側の WFD_LISTEN_REQ / WFD_REQ の処理を 1 件ずつにする (前の要求の後片付けと Publisher の起動を重ねない)。
    private readonly SemaphoreSlim _wfdRequestGate = new(1, 1);
    // Wi-Fi Direct の対応状況: 0 = 未確認, 1 = 対応, -1 = 非対応 / 無効 (settings.json の wifi_direct_enabled = false を含む)。
    private int _wfdSupport;
    private int _wfdUnsupportedLogged;
    // Wi-Fi Direct の探索 / 接続中 (BeginWfdRadioFocus - EndWfdRadioFocus) の入れ子の数。0 より大きい間は BLE の受信と
    // RFCOMM エンドポイントの事前解決を止め、同じ無線チップのアンテナを Wi-Fi Direct に譲る。
    private int _wfdRadioFocus;
    // 最後に Wi-Fi Direct の集中を終えた時刻 (Stopwatch のタイムスタンプ、0 = まだ無い)。再開直後の PeerTimeout の間は BLE の途絶を圏外とみなさない。
    private long _wfdRadioFocusEndedTicks;

    /// <summary>この PC で Wi-Fi Direct 経路を使えるか (起動時に確認)。</summary>
    public bool IsWiFiDirectAvailable => Volatile.Read(ref _wfdSupport) > 0;

    // ==================================================================
    // 起動時の対応確認 / 停止
    // ==================================================================

    /// <summary>
    /// 起動時の Wi-Fi Direct の確認。ローカルの Wi-Fi Direct デバイスインターフェースを列挙するが、結果では非対応と決めつけない:
    /// Windows は Wi-Fi Direct のインターフェースを使用時にだけ作るため、対応 PC (例: Intel AX211 + Wi-Fi Direct Virtual Adapter) でも
    /// 待機中は 0 件になる (以前はこれを理由に「非対応」と判定し、Wi-Fi Direct を一度も試していなかった)。
    /// 実際の対応可否は、Publisher の起動 (承認側) と接続 (要求側) の成否で判断する。周囲の機器の探索は行わない。
    /// </summary>
    private async Task DetectWiFiDirectSupportAsync()
    {
        if (!_wifiDirectEnabled)
        {
            Volatile.Write(ref _wfdSupport, -1);
            ReportDiagnostic("[ INFO ] WIFI-DIRECT disabled by settings (wifi_direct_enabled = false)");
            return;
        }

        Volatile.Write(ref _wfdSupport, 1);
        try
        {
            string selector = WiFiDirectDevice.GetDeviceSelector(WiFiDirectDeviceSelectorType.DeviceInterface);
            DeviceInformationCollection interfaces = await DeviceInformation.FindAllAsync(selector).AsTask().ConfigureAwait(false);
            ReportDiagnostic(interfaces.Count > 0
                ? $"[ OK ] WIFI-DIRECT enabled ({interfaces.Count} interface(s); used after a Bluetooth link)"
                : "[ INFO ] WIFI-DIRECT enabled (adapter is started on demand; tried after a Bluetooth link)");
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT interface query failed ({ex.Message}); tried after a Bluetooth link");
        }

        // 起動時に 1 回だけ、この PC が Wi-Fi Direct で受信できるか (ファイアウォール) を確認して知らせる (周期的には確認しない)。
        CheckLocalFirewall(null, force: true);
    }

    /// <summary>
    /// 設定画面の表示用: この PC がパブリック ネットワークで TCP 50055 / 50056 を受信できるかを判定するだけ (ログ / 警告は出さない)。
    /// 規則の列挙で数十 - 数百ミリ秒かかるため、UI スレッドからは Task.Run で呼ぶこと。
    /// </summary>
    internal FirewallCheckResult QueryLocalFirewall()
    {
        Span<int> ports = stackalloc int[2];
        ports[0] = _controlPort;
        ports[1] = _dataPort;
        return FirewallInspector.CheckInboundTcp(Environment.ProcessPath, ports);
    }

    /// <summary>
    /// この PC の Windows ファイアウォールが 1210M14R10 の受信 (TCP 50055 / 50056) をパブリック ネットワークでブロックしていないかを判定する。
    /// ブロックしていればログと画面 (LocalFirewallBlocking) で案内する (FirewallWarningInterval の間は重ねて出さない。force なら必ず出す)。
    /// requester は Wi-Fi Direct を要求してきた相手 (起動時の確認は null)。判定できなかった場合は INFO を記録するだけ。
    /// </summary>
    private FirewallCheckResult CheckLocalFirewall(string? requester, bool force = false)
    {
        Span<int> ports = stackalloc int[2];
        ports[0] = _controlPort;
        ports[1] = _dataPort;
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
                ReportDiagnostic($"[ WARN ] FIREWALL inbound TCP {_controlPort} / {_dataPort} blocked for 1210M14R10 on public networks ({result.Reason})" +
                                 (requester != null ? $": Wi-Fi Direct from {requester} cannot reach this PC" : ": Wi-Fi Direct transfers cannot reach this PC"));
                string guidance = "[ WARN ] ファイアウォールでパブリック通信がブロックされています。この PC の Windows ファイアウォールが 1210M14R10 の受信をブロックしているため、Wi-Fi Direct で受け取れません。" + FirewallFixSteps +
                                  " (" + Path.Combine(AppContext.BaseDirectory, FirewallScriptName) + ")";
                ReportDiagnostic(guidance);
                LocalFirewallBlocking?.Invoke(guidance, requester != null);
                break;
            case FirewallVerdict.Unknown:
                ReportDiagnostic($"[ INFO ] FIREWALL could not check inbound TCP {_controlPort} / {_dataPort} ({result.Reason})");
                break;
            default:
                if (force)
                {
                    ReportDiagnostic($"[ OK ] FIREWALL inbound TCP {_controlPort} / {_dataPort} allowed on public networks ({result.Reason})");
                }

                break;
        }

        return result;
    }

    // ==================================================================
    // Wi-Fi ラジオの確認 / Wi-Fi Direct の探索・接続中のアンテナの集中
    // ==================================================================

    /// <summary>
    /// 自機の Wi-Fi ラジオ (Windows.Devices.Radios の RadioKind.WiFi) が OFF なら ON にする (Bluetooth の EnsureBluetoothRadioOnAsync と同じ仕組み)。
    /// ON にした場合は State が On になるまで StateChanged で待つ (上限 WiFiRadioOnWait、ポーリングしない)。
    /// 戻り値は Wi-Fi Direct を試してよいか: Wi-Fi ラジオが On (または ON にできた) なら true。Wi-Fi ラジオが無い / ON にできない
    /// (機内モード・ハードウェアスイッチ・ポリシー等) なら false。ラジオへのアクセスが拒否された / 状態を取得できない場合は判断できないため true (従来どおり試す)。
    /// </summary>
    private async Task<bool> EnsureWiFiRadioOnAsync(CancellationToken token)
    {
        IReadOnlyList<Radio> radios;
        try
        {
            RadioAccessStatus access = await Radio.RequestAccessAsync().AsTask(token).ConfigureAwait(false);
            if (access != RadioAccessStatus.Allowed)
            {
                ReportDiagnostic($"[ WARN ] WI-FI radio access {access}, trying Wi-Fi Direct without checking the radio");
                return true;
            }

            radios = await Radio.GetRadiosAsync().AsTask(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportDiagnostic($"[ WARN ] WI-FI radio: {ex.Message}, trying Wi-Fi Direct without checking the radio");
            return true;
        }

        bool anyWiFi = false;
        bool anyOn = false;
        for (int i = 0; i < radios.Count; i++)
        {
            Radio radio = radios[i];
            if (radio.Kind != RadioKind.WiFi)
            {
                continue;
            }

            anyWiFi = true;
            if (radio.State == RadioState.On)
            {
                anyOn = true;
                continue;
            }

            if (radio.State != RadioState.Off)
            {
                // Disabled (機内モード / ハードウェアスイッチ / ドライバー無効) はアプリから ON にできない。
                ReportDiagnostic($"[ WARN ] WI-FI radio {radio.Name} is {radio.State.ToString().ToUpperInvariant()} (cannot be switched on by the app)");
                continue;
            }

            if (await SwitchWiFiRadioOnAsync(radio, token).ConfigureAwait(false))
            {
                anyOn = true;
            }
        }

        if (!anyWiFi)
        {
            ReportDiagnostic("[ WARN ] WI-FI radio not found on this PC");
        }

        return anyOn;
    }

    /// <summary>OFF の Wi-Fi ラジオを ON にし、State が On になるまで待つ。On になった場合 true。</summary>
    private async Task<bool> SwitchWiFiRadioOnAsync(Radio radio, CancellationToken token)
    {
        var turnedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TypedEventHandler<Radio, object> changed = (sender, _) =>
        {
            if (sender.State == RadioState.On)
            {
                turnedOn.TrySetResult();
            }
        };

        radio.StateChanged += changed;
        try
        {
            RadioAccessStatus result = await radio.SetStateAsync(RadioState.On).AsTask(token).ConfigureAwait(false);
            if (result != RadioAccessStatus.Allowed)
            {
                ReportDiagnostic($"[ WARN ] WI-FI radio {radio.Name} could not be switched on ({result})");
                return false;
            }

            if (radio.State != RadioState.On)
            {
                try
                {
                    await turnedOn.Task.WaitAsync(WiFiRadioOnWait, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    ReportDiagnostic($"[ WARN ] WI-FI radio {radio.Name} did not turn on within {WiFiRadioOnWait.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s");
                    return false;
                }
            }

            ReportDiagnostic($"[ OK ] WI-FI radio {radio.Name} switched on for Wi-Fi Direct");
            return true;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportDiagnostic($"[ WARN ] WI-FI radio {radio.Name} could not be switched on ({ex.Message})");
            return false;
        }
        finally
        {
            radio.StateChanged -= changed;
        }
    }

    /// <summary>Wi-Fi Direct の探索 / 接続中か (BLE の受信と RFCOMM の事前解決を止めている)。</summary>
    private bool IsWfdRadioFocused => Volatile.Read(ref _wfdRadioFocus) > 0;

    /// <summary>
    /// Wi-Fi Direct の探索 / 接続の開始。Wi-Fi と Bluetooth が同じ無線チップ (Intel AX2xx 等) では BLE のスキャンや SDP クエリが
    /// Wi-Fi Direct のチャネル巡回と電波の時間を奪い合うため、終わるまで次を止める (EndWfdRadioFocus と必ず対で呼ぶ):
    /// - BLE の受信 (Watcher)。Publisher は止めない (他の PC からは引き続き見える)
    /// - 別ピアの RFCOMM エンドポイントのバックグラウンド解決 (WarmUpRfcommEndpoint)
    /// - BLE の途絶によるピアの期限切れ判定 (止めている間に接続中の相手を「BLE signal timeout」で閉じない)
    /// </summary>
    private void BeginWfdRadioFocus()
    {
        if (Interlocked.Increment(ref _wfdRadioFocus) != 1)
        {
            return;
        }

        bool paused = PauseBleScanForWiFiDirect();
        ReportDiagnostic("[ INFO ] WIFI-DIRECT radio focus: " + (paused ? "BLE scan paused" : "BLE scan already off") + ", background RFCOMM warm-up deferred");
    }

    /// <summary>Wi-Fi Direct の探索 / 接続の終了。BLE の受信を再開する (画面 OFF の一時停止中を除く)。</summary>
    private void EndWfdRadioFocus()
    {
        if (Interlocked.Decrement(ref _wfdRadioFocus) != 0)
        {
            return;
        }

        Volatile.Write(ref _wfdRadioFocusEndedTicks, Stopwatch.GetTimestamp());
        // 相手の無線チップが Wi-Fi Direct から BLE の発信へ戻るまで、Bluetooth 経路の接続を BLE の途絶で閉じない。
        MarkBluetoothSessionSwitchEnded();
        if (ResumeBleScanAfterWiFiDirect())
        {
            ReportDiagnostic("[ OK ] WIFI-DIRECT radio focus ended: BLE scan resumed");
        }

        // 無線チップの切り替えで自分の BLE 発信 (Publisher) が止まっていれば再開する。
        if (EnsureBlePublisherAfterWiFiDirect())
        {
            ReportDiagnostic("[ OK ] WIFI-DIRECT radio focus ended: BLE advertising restarted");
        }
    }

    // ==================================================================
    // Wi-Fi Direct の確立の前からの Wi-Fi 省電力の解除 (2026-11-12 ユーザー指示「案 B」)
    // ==================================================================

    /// <summary>
    /// 要求側: 昇格に失敗し終えてから、次の WFD_LISTEN_REQ / WFD_REQ を送るまでの最短の間隔 (2026-11-12 ユーザー指示)。
    /// 承認側は要求のたびに Publisher を作り直し、前の Publisher の片付け (WfdReleaseSettle = 8 秒) を待つ。失敗の直後に送り直すと、
    /// 相手の Wi-Fi Direct が回復する前に作り直しが重なり、Publisher が「止まった (エラーなし)」を繰り返して送信が中止されていた
    /// (2026-11-12 12:03 の実機: 20 秒間に 4 回の切り替え要求)。8 秒の片付け + Publisher の起動 + 余裕で 15 秒とする。
    /// </summary>
    private static readonly TimeSpan WfdRetryDebounce = TimeSpan.FromSeconds(15);

    /// <summary>Wi-Fi Direct の確立後、転送が始まらないまま Wi-Fi の省電力の解除 (WfdPowerHold) を保つ上限。過ぎたら元の設定へ戻す。</summary>
    private static readonly TimeSpan WfdPowerHoldIdleLimit = TimeSpan.FromSeconds(30);

    /// <summary>転送ブースト (または超高速ターボ) が有効で、転送や確立の間に Wi-Fi の省電力モードを解除してよいか。</summary>
    private bool WantsWirelessPowerBoost => _networkSettings.WifiPowerBoostEnabled && (IsTurboMode || _networkSettings.TransferBoostEnabled);

    /// <summary>
    /// Wi-Fi Direct の確立 (探索 / アドバタイズ / 接続) を始める直前に呼ぶ。無線ドライバーが接続の確立時にだけ電源プランの値を読む場合に備え、
    /// 確立の前から Wi-Fi の省電力モードを最大パフォーマンスにしておく (WirelessPowerBoost は参照カウントのため、転送ごとのスコープと重ねてよい)。
    /// セッションにつき 1 つだけ持つ (既に持っていれば何もしない)。解放は ReleaseWfdPowerHold。
    /// </summary>
    private void BeginWfdPowerHold(Session session, string reason)
    {
        if (!WantsWirelessPowerBoost || _disposed)
        {
            return;
        }

        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session) || session.WfdPowerHold != null)
            {
                return;
            }

            // 確立の途中で前の無転送の時間切れが動かないよう、残っていれば止める。
            DisposeWfdPowerHoldTimerLocked(session);
        }

        ReportDiagnostic("[ INFO ] XFER Wi-Fi power hold: before the Wi-Fi Direct setup (" + reason + ")");
        WirelessPowerBoost.Scope scope = WirelessPowerBoost.Begin(ReportDiagnostic);
        bool keep = false;
        lock (_sessionGate)
        {
            if (ReferenceEquals(_session, session) && session.WfdPowerHold == null)
            {
                session.WfdPowerHold = scope;
                keep = true;
            }
        }

        if (!keep)
        {
            // 待っている間にセッションが閉じた / 別の経路で既に保持した: 取り直した分はすぐ戻す。
            scope.Dispose();
        }
    }

    /// <summary>
    /// Wi-Fi 省電力の解除 (WfdPowerHold) を解放して元の設定へ戻す。保持していなければ何もしない。
    /// 呼ぶ場所: 確立の失敗 / 中止、受付期間の満了、Bluetooth への切り戻し、セッションの終了、最初の転送の終わり、無転送の時間切れ。
    /// </summary>
    private void ReleaseWfdPowerHold(Session session, string reason)
    {
        WirelessPowerBoost.Scope? scope;
        lock (_sessionGate)
        {
            scope = session.WfdPowerHold;
            session.WfdPowerHold = null;
            DisposeWfdPowerHoldTimerLocked(session);
        }

        if (scope == null)
        {
            return;
        }

        ReportDiagnostic("[ INFO ] XFER Wi-Fi power hold released (" + reason + ")");
        scope.Dispose();
    }

    /// <summary>
    /// Wi-Fi Direct の確立に成功した後に呼ぶ。転送中なら何もしない (最初の転送の終わり = EndTcpTransfer で解放する)。
    /// 転送が無ければ WfdPowerHoldIdleLimit 後に 1 回だけ解放するワンショット タイマーを掛ける (周期タイマーではない)。
    /// </summary>
    private void ArmWfdPowerHoldExpiry(Session session)
    {
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session) || session.WfdPowerHold == null || session.IsDataTransferActive)
            {
                return;
            }

            session.WfdPowerHoldTimer ??= new Timer(
                static state =>
                {
                    var (owner, target) = ((P2PNetworkEngine, Session))state!;
                    owner.ReleaseWfdPowerHold(target, "no transfer within " + FormatDuration(WfdPowerHoldIdleLimit) + " after the Wi-Fi Direct setup");
                },
                (this, session),
                Timeout.Infinite,
                Timeout.Infinite);
            session.WfdPowerHoldTimer.Change(WfdPowerHoldIdleLimit, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>無転送の時間切れのタイマーを止めて破棄する。_sessionGate を保持した状態で呼ぶ。</summary>
    private static void DisposeWfdPowerHoldTimerLocked(Session session)
    {
        session.WfdPowerHoldTimer?.Dispose();
        session.WfdPowerHoldTimer = null;
    }

    /// <summary>
    /// 要求側: このセッションで直前の昇格に失敗し終えてから WfdRetryDebounce が過ぎていなければ、残りの時間だけ待つ
    /// (1 回の Task.Delay。ポーリングしない)。相手から昇格要求が届いて承認側に回る時は token で取り消される。
    /// </summary>
    private async Task WaitForWfdRetryDebounceAsync(Session session, CancellationToken token)
    {
        long failed = Interlocked.Read(ref session.LastWfdFailureTimestamp);
        if (failed == 0)
        {
            return;
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(failed);
        TimeSpan remaining = WfdRetryDebounce - elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        ReportDiagnostic($"[ INFO ] WIFI-DIRECT last attempt to {session.PeerName} failed {elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s ago, waiting {remaining.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s before asking again (lets the peer's Wi-Fi Direct settle)");
        await Task.Delay(remaining, token).ConfigureAwait(false);
    }

    // ==================================================================
    // TCP のデータ転送中の Radio Focus (BLE の発信と受信の一時停止)
    // ==================================================================

    // TCP のデータ転送 (LAN / Wi-Fi Direct の送信 / 受信) で BLE を休ませている件数。_transferFocusGate で保護する (読み出しだけは Volatile)。
    private int _transferRadioFocus;
    private readonly object _transferFocusGate = new();
    /// <summary>TCP のデータ転送のため BLE の発信 (Publisher) を止めている間の表示 (BleStatus の ADV 欄)。</summary>
    private const string BleAdvertisePausedForTransferStatus = "PAUSED (TRANSFER)";

    /// <summary>TCP のデータ転送のため BLE の発信を止めているか (この間は RestartPublisher で発信を始めない)。</summary>
    private bool IsTransferRadioFocused => Volatile.Read(ref _transferRadioFocus) > 0;

    /// <summary>
    /// TCP 50056 のデータ転送 (LAN / Wi-Fi Direct の送信 / 受信) の開始 (2026-11-11 ユーザー指示)。Wi-Fi と Bluetooth が同じ無線チップ
    /// (Intel AX211 等) では BLE の受信 (スキャン) と発信 (アドバタイズ) が Wi-Fi の電波の時間を奪うため、転送の間だけ両方を止める。
    /// - 受信 (Watcher) の停止、RFCOMM の事前解決の保留、BLE の途絶によるピアの期限切れ判定の停止は、Wi-Fi Direct の集中
    ///   (BeginWfdRadioFocus) と同じ仕組みを使う。終了後も PeerTimeout の間は期限切れ判定を止めたままにし、相手を一覧から消さない。
    /// - 発信 (Publisher) はここで止め、EndTransferRadioFocus (EndWfdRadioFocus の EnsureBlePublisherAfterWiFiDirect) で作り直す。
    /// TransferRadioFocusMinBytes より小さい転送は対象にしない (null を返す)。送信と受信が重なっても件数で数え、最後の 1 件の終了で再開する。
    /// 戻り値は using で囲み、完了 / 失敗 / 取り消し / 切断のすべての経路で必ず再開する。
    /// </summary>
    private TransferRadioFocusScope? BeginTransferRadioFocus(long size)
    {
        if (size < TransferRadioFocusMinBytes || _disposed)
        {
            return null;
        }

        lock (_transferFocusGate)
        {
            if (_transferRadioFocus++ == 0)
            {
                BeginWfdRadioFocus();
                bool advertisingPaused = PauseBlePublisherForTransfer();
                ReportDiagnostic("[ INFO ] XFER radio focus: BLE scan paused, BLE advertising " +
                    (advertisingPaused ? "paused" : "already off") + " for the TCP transfer");
            }
        }

        return new TransferRadioFocusScope(this);
    }

    private void EndTransferRadioFocus()
    {
        lock (_transferFocusGate)
        {
            if (_transferRadioFocus <= 0 || --_transferRadioFocus != 0)
            {
                return;
            }

            // 発信と受信の再開 (と再開直後の PeerTimeout の保護期間の起点) は Wi-Fi Direct の集中の終了と同じ処理で行う。
            EndWfdRadioFocus();
            ReportDiagnostic("[ OK ] XFER radio focus ended: BLE scan / advertising resumed");
        }
    }

    /// <summary>
    /// TCP のデータ転送の間、自分の BLE 発信 (Publisher) を止める。画面 OFF による一時停止の判定と競合しないよう _discoveryPauseGate を取る。
    /// 止めた場合 true (既に止まっている / 画面 OFF で停止中なら false)。
    /// </summary>
    private bool PauseBlePublisherForTransfer()
    {
        bool stopped = false;
        lock (_discoveryPauseGate)
        {
            lock (_bleGate)
            {
                if (_publisher != null)
                {
                    _publisher.StatusChanged -= OnPublisherStatusChanged;
                    try
                    {
                        if (_publisher.Status is BluetoothLEAdvertisementPublisherStatus.Started or BluetoothLEAdvertisementPublisherStatus.Waiting)
                        {
                            _publisher.Stop();
                        }
                    }
                    catch (COMException)
                    {
                        // 既に停止済み / アダプタ消失。
                    }

                    _publisher = null;
                    _publisherStatus = BleAdvertisePausedForTransferStatus;
                    stopped = true;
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
    /// <see cref="BeginTransferRadioFocus"/> のスコープ。Dispose で BLE の発信と受信を再開する (二重に Dispose しても 1 回だけ数える)。
    /// </summary>
    private sealed class TransferRadioFocusScope : IDisposable
    {
        private readonly P2PNetworkEngine _owner;
        private int _ended;

        public TransferRadioFocusScope(P2PNetworkEngine owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                _owner.EndTransferRadioFocus();
            }
        }
    }

    /// <summary>
    /// BLE の途絶を圏外とみなさない期間か: Wi-Fi Direct の集中中、または集中を終えてから PeerTimeout が経つまで
    /// (受信の再開直後は、まだ届いていないだけのピアを消さない)。
    /// </summary>
    private bool IsBlePresenceSuspended()
    {
        if (IsWfdRadioFocused)
        {
            return true;
        }

        long ended = Volatile.Read(ref _wfdRadioFocusEndedTicks);
        return ended != 0 && Stopwatch.GetElapsedTime(ended) < PeerTimeout;
    }

    /// <summary>非対応 / 失敗の警告は同じ内容を繰り返さないよう初回だけ詳細を出す。</summary>
    private void LogWiFiDirectUnsupported(string reason)
    {
        if (Interlocked.Exchange(ref _wfdUnsupportedLogged, 1) == 0)
        {
            ReportDiagnostic(WfdUnsupportedMessage + " (" + reason + ")");
        }
    }

    /// <summary>
    /// Publisher / Listener を停止する (セッション終了時、エンジン破棄時、受付期間の満了時、手順の切り替え時、
    /// Wi-Fi Direct の制御チャネルの確立時)。Publisher を止めた場合は、次の Wi-Fi Direct セッションを始める前に
    /// Windows の片付けを待たせる (WaitForWiFiDirectReleaseSettleAsync)。
    /// </summary>
    private void StopWiFiDirectListening()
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

        // 起動完了を待っている処理を起こす (停止済みとして扱わせる)。
        status?.TrySetResult(WiFiDirectAdvertisementPublisherStatus.Stopped);
        // D-02: どの段階で例外が出ても、残りの解除 / 停止と解放時刻の記録を必ず行う (フィールドは上で null 済み)。
        try
        {
            DetachWiFiDirectListener(listener);
        }
        finally
        {
            if (publisher != null)
            {
                try
                {
                    DetachWiFiDirectPublisher(publisher);
                    if (publisher.Status is WiFiDirectAdvertisementPublisherStatus.Started)
                    {
                        publisher.Stop();
                    }
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
                {
                    // アダプタ消失などで既に停止している。
                    ReportDiagnostic($"[ INFO ] WIFI-DIRECT publisher stop skipped ({DescribeException(ex)})");
                }
                finally
                {
                    MarkWiFiDirectReleased();
                }
            }
        }
    }

    /// <summary>D-02: Listener の接続要求の購読を外す (WinRT の例外は記録だけして続ける)。</summary>
    private void DetachWiFiDirectListener(WiFiDirectConnectionListener? listener)
    {
        if (listener == null)
        {
            return;
        }

        try
        {
            listener.ConnectionRequested -= OnWiFiDirectConnectionRequested;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
        {
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT listener detach skipped ({DescribeException(ex)})");
        }
    }

    /// <summary>D-02: Publisher の状態通知の購読を外す (WinRT の例外は記録だけして続ける)。</summary>
    private void DetachWiFiDirectPublisher(WiFiDirectAdvertisementPublisher publisher)
    {
        try
        {
            publisher.StatusChanged -= OnWiFiDirectPublisherStatusChanged;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
        {
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT publisher detach skipped ({DescribeException(ex)})");
        }
    }

    /// <summary>Publisher が動作中か (承認側の受付中)。</summary>
    private bool IsWiFiDirectPublisherActive()
    {
        lock (_wfdGate)
        {
            return _wfdPublisher != null;
        }
    }

    /// <summary>
    /// 要求側の探索 / 接続を始める。Publisher が動作中 (この PC が承認側として受付中) なら false を返し、始めない
    /// (1 台の PC で Publisher と要求側の接続処理を同時に動かすと、Windows の Wi-Fi Direct セッション同士が競合する)。
    /// true の場合は必ず EndWiFiDirectJoin と対で呼ぶ。
    /// </summary>
    private bool TryBeginWiFiDirectJoin()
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

    private void EndWiFiDirectJoin()
    {
        lock (_wfdGate)
        {
            _wfdJoinActive = false;
        }
    }

    /// <summary>
    /// 承認側の受け入れ処理 (AcceptWiFiDirectDeviceAsync) が実行中なら取り消し、終わるまで待つ (上限 WfdCancelWait)。
    /// 新しい WFD_LISTEN_REQ / WFD_REQ で受付をやり直す前に呼ぶ (前の FromIdAsync を残したまま次の Publisher を起動しない)。
    /// </summary>
    private async Task CancelWiFiDirectAcceptAsync()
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

        ReportDiagnostic("[ INFO ] WIFI-DIRECT cancelling the previous accept before restarting the listener");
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
            await done.Task.WaitAsync(WfdCancelWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT previous accept did not finish within {WfdCancelWait.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s");
        }
    }

    // ==================================================================
    // 要求側 (Client): RFCOMM で LINKED になった後の Wi-Fi Direct への昇格
    // ==================================================================

    /// <summary>
    /// RFCOMM 経路で接続完了した要求側から呼ぶ。Wi-Fi Direct へ昇格できればデータ経路を TCP 50055 / 50056 に切り替える。
    /// 失敗時は RFCOMM 経路のまま継続する (セッションは閉じない)。切り替えた場合 true (セッション終了時も true で以降を打ち切る)。
    /// 使えなかった理由は report.WiFiDirect に記録する (PATH 行に表示)。
    /// </summary>
    private async Task<bool> TryUpgradeToWiFiDirectAsync(Session session, DataPathReport report)
    {
        if (!IsWiFiDirectAvailable)
        {
            report.WiFiDirect = _wifiDirectEnabled ? "not supported on this PC" : "disabled (wifi_direct_enabled = false)";
            if (_wifiDirectEnabled)
            {
                LogWiFiDirectUnsupported("Wi-Fi Direct unavailable on this PC");
            }

            return false;
        }

        // セッションの終了と、相手の昇格要求を受けて承認側に回る時の中断 (Session.CancelUpgrade) の両方で取り消される。
        CancellationToken token = session.UpgradeToken;
        string peerName = session.PeerName;
        ulong bluetoothAddress = GetSessionBluetoothAddress(session);
        if (bluetoothAddress == 0)
        {
            return false;
        }

        lock (_sessionGate)
        {
            session.WfdRequestSent = false;
        }

        if (ShouldWaitForPeerWiFiDirectUpgrade(session, report))
        {
            return false;
        }

        if (session.IsRfcommTransferActive)
        {
            ReportDiagnostic("[ INFO ] WIFI-DIRECT upgrade deferred until the BLUETOOTH RFCOMM transfer finishes (Wi-Fi and Bluetooth share the radio)");
            try
            {
                await session.WhenRfcommIdle().WaitAsync(WfdDeferLimit, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                report.WiFiDirect = "skipped (Bluetooth transfer in progress)";
                return false;
            }
            catch (OperationCanceledException) when (!session.Cts.IsCancellationRequested)
            {
                MarkYieldedToPeer(session, report);
                return false;
            }
            catch (OperationCanceledException)
            {
                // セッション終了。
                return true;
            }
        }

        WiFiDirectDevice? device = null;
        P2PControlChannel? channel = null;
        bool adopted = false;
        bool focused = false;
        // 相手へ WFD_LISTEN_REQ / WFD_REQ を 1 回でも送ったか (送った後の失敗だけを再試行の間隔の起点にする)。
        bool attempted = false;
        try
        {
            // 直前の昇格に失敗した直後なら、相手の Wi-Fi Direct が回復するまで (WfdRetryDebounce) 待ってから要求する。
            // 送信前の昇格 / 装填時 / 接続直後の再試行 / 経路設定の変更のどこから呼ばれても同じ間隔を守る。
            await WaitForWfdRetryDebounceAsync(session, token).ConfigureAwait(false);

            // 案 B (2026-11-12 ユーザー指示): 探索 / アドバタイズ / 接続を始める前に Wi-Fi の省電力モードを最大パフォーマンスにする
            // (無線ドライバーが接続の確立時にだけ値を読む場合に備える)。確立に失敗 / 中止したら finally で戻す。
            BeginWfdPowerHold(session, "requesting side");

            // 直前の切断 / 切り戻しで解放したリンクの片付けが終わるまで待つ (待たずに探索すると相手が見つからない)。
            await WaitForWiFiDirectReleaseSettleAsync(token).ConfigureAwait(false);

            // 自機の Wi-Fi ラジオが OFF だと Wi-Fi Direct の探索が 1 件も見つからずに時間切れになるため、要求を送る前に ON にする。
            if (!await EnsureWiFiRadioOnAsync(token).ConfigureAwait(false))
            {
                report.WiFiDirect = "Wi-Fi radio is off on this PC";
                ReportDiagnostic(WfdUnsupportedMessage + " (Wi-Fi radio is off on this PC)");
                return false;
            }

            // 要求を送る直前にもう一度確認する: 待っている間に相手から WFD_LISTEN_REQ / WFD_REQ が届いていれば、自分からは送らず承認側に徹する。
            // 確認と「送り始めた」の記録は _sessionGate の内側でまとめて行い、承認側の HandleRfcommWfdRequestAsync の判定と順序を揃える。
            if (!TryMarkWiFiDirectRequestSent(session, report))
            {
                return false;
            }

            // 手順の順番: 1. Listen (GO Negotiation、承認側 intent 15 / 要求側 intent 0) 2. 失敗したら自律 GroupOwner + Legacy AP。
            // 2026-10-23 の実機 (Intel AX211 同士) では自律 GroupOwner への参加が 3 回続けて FromIdAsync 0x8007001F で失敗し、
            // 承認側に接続要求が届かなかったため、Windows で最も標準的な Listen を先に試す。旧版の相手は WFD_LISTEN_REQ を断るため 2 から試す。
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT upgrade -> {peerName} (out-of-band request via RFCOMM, GO negotiation first)");
            // 昇格トークン (V-03): RFCOMM で相手へ渡し、TCP 50055 の CONNECT_REQ で HMAC として示す (2 つの手順で同じ値を使う)。
            string upgradeToken = NewAuthToken();
            lock (_sessionGate)
            {
                session.OutgoingUpgradeToken = upgradeToken;
            }

            attempted = true;
            WfdReadyInfo? ready = await RequestWiFiDirectReadyAsync(peerName, bluetoothAddress, token, upgradeToken, RfcommTypeWfdListenRequest).ConfigureAwait(false);
            // 相手の要求を受けて中断された場合 (RFCOMM の接続が null で返ることがある) は、次の手順へ進まずに承認側へ回る。
            token.ThrowIfCancellationRequested();
            bool listenFirst = ready != null;
            if (ready != null)
            {
                session.PeerAcceptedListenMode = true;
            }
            else if (session.PeerAcceptedListenMode)
            {
                // このセッションで相手は Listen を受け入れたことがある (旧版ではない): 断られたのは相手の Wi-Fi Direct が
                // 直前の失敗から回復していないため。続けて自律 GroupOwner を要求すると、相手に Publisher をもう 1 回作り直させるだけなので要求しない
                // (2026-11-12 12:03 の実機: Listen と自律 GroupOwner の要求が 1 秒おきに交互に届き、相手の Publisher が止まり続けた)。
                report.WiFiDirect = "declined by peer (its Wi-Fi Direct has not recovered from the previous attempt; retried after " + FormatDuration(WfdRetryDebounce) + ")";
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT listen mode declined by {peerName}, which accepted it earlier in this session: not switching to autonomous group owner (the peer's Wi-Fi Direct is still recovering)");
                return false;
            }
            else
            {
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT listen mode not accepted by {peerName} (older version?), trying autonomous group owner");
                ready = await RequestWiFiDirectReadyAsync(peerName, bluetoothAddress, token, upgradeToken).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (ready == null)
                {
                    report.WiFiDirect = "declined or unsupported by peer";
                    return false;
                }
            }

            if (!IsSameWiFiDirectPeer(ready, bluetoothAddress))
            {
                report.WiFiDirect = "peer identity mismatch";
                return false;
            }

            ReportDiagnostic($"[ INFO ] WIFI-DIRECT ready from {peerName}: {(ready.Ssid.Length > 0 ? "SSID " + ready.Ssid : "listen mode")}, GO {(ready.GroupOwnerAddress?.ToString() ?? "-")}, names {string.Join(" / ", ready.Names)}");
            // 探索とペアリング / 接続の間は、BLE の受信と別ピアの RFCOMM の事前解決を止めてアンテナを Wi-Fi Direct に集中させる。
            BeginWfdRadioFocus();
            focused = true;
            WfdJoinResult join = await JoinWiFiDirectPeerAsync(ready, listenFirst ? "GO negotiation" : "autonomous GO", token).ConfigureAwait(false);
            device = join.Device;
            bool found = join.Found;
            if (device == null && listenFirst)
            {
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT GO negotiation failed, retrying with autonomous group owner (asking {peerName} via RFCOMM)");
                // 失敗した GO Negotiation のセッション (取り消した FromIdAsync / PairAsync とペアリングの解除) を Windows の WLAN ドライバが
                // 片付ける前に次の手順を始めると、2 つの Wi-Fi Direct セッションが競合する
                // (「Wi-Fi Direct application は Wi-Fi Direct application と共に使用することができない」の通知)。承認側も手順を切り替える前に待つ。
                MarkWiFiDirectReleased();
                await WaitForWiFiDirectReleaseSettleAsync(token).ConfigureAwait(false);
                WfdReadyInfo? autonomous = await RequestWiFiDirectReadyAsync(peerName, bluetoothAddress, token, upgradeToken).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (autonomous != null && autonomous.Ssid.Length > 0 && IsSameWiFiDirectPeer(autonomous, bluetoothAddress))
                {
                    ready = autonomous;
                    ReportDiagnostic($"[ INFO ] WIFI-DIRECT ready from {peerName}: SSID {autonomous.Ssid}, GO {(autonomous.GroupOwnerAddress?.ToString() ?? "-")}");
                    join = await JoinWiFiDirectPeerAsync(autonomous, "autonomous GO", token).ConfigureAwait(false);
                    device = join.Device;
                    found |= join.Found;
                }
            }

            focused = false;
            EndWfdRadioFocus();
            if (device == null)
            {
                report.WiFiDirect = found ? "pairing / connect failed (GO negotiation and autonomous GO)" : "peer not found by exact name / SSID";
                return false;
            }

            IPAddress? remote = GetWiFiDirectRemoteAddress(device);
            if (remote == null)
            {
                report.WiFiDirect = "link up but no remote IPv4";
                ReportDiagnostic("[ WARN ] WIFI-DIRECT link up but no remote IPv4, staying on BLUETOOTH RFCOMM");
                return false;
            }

            ReportDiagnostic($"[ OK ] WIFI-DIRECT link up {peerName} {remote}, opening control channel");
            // 制御チャネルの接続先: エンドポイントの相手 IPv4、届かなければ承認側が通知した GroupOwner の IPv4 (無ければゲートウェイ推定)。
            IPAddress? alternate = ready.GroupOwnerAddress ?? GetWiFiDirectGatewayAddress();
            channel = await ConnectWiFiDirectControlAsync(remote, alternate != null && !alternate.Equals(remote) ? alternate : null, token).ConfigureAwait(false);
            if (channel == null)
            {
                report.WiFiDirect = $"control port {_controlPort} unreachable on {remote}";
                ReportDiagnostic($"[ WARN ] WIFI-DIRECT control port {_controlPort} unreachable on {remote}, staying on BLUETOOTH RFCOMM");
                // リンクは確立しているのに無応答: 相手のファイアウォールによる破棄が典型 (2026-10-27 の実機ログ)。相手に判定を問い合わせる。
                string? firewall = await QueryPeerFirewallAsync(peerName, bluetoothAddress, token).ConfigureAwait(false);
                if (firewall != null)
                {
                    report.PeerFirewallBlocked = true;
                    report.WiFiDirect += $" (blocked by the Windows Firewall on {peerName}: {firewall})";
                    ReportDiagnostic($"[ WARN ] WIFI-DIRECT the Windows Firewall on {peerName} blocks 1210M14R10 ({firewall}); allow 1210M14R10 on public networks on {peerName}");
                }

                return false;
            }

            string? reply = await SendAuthenticatedConnectAsync(channel, upgradeToken, token).ConfigureAwait(false);
            if (reply != null)
            {
                report.WiFiDirect = $"handshake refused ({reply ?? "NO_REPLY"})";
                ReportDiagnostic($"[ WARN ] WIFI-DIRECT handshake refused ({reply ?? "NO_REPLY"}), staying on BLUETOOTH RFCOMM");
                return false;
            }

            if (!TryAdoptDataLink(session, channel, P2PLinkKind.WiFiDirect, device))
            {
                report.WiFiDirect = "session changed during upgrade";
                return false;
            }

            adopted = true;
            EstablishSession(session, channel, null);
            return true;
        }
        catch (OperationCanceledException) when (!session.Cts.IsCancellationRequested)
        {
            // 相手の WFD_LISTEN_REQ / WFD_REQ を受けて承認側に回った (HandleRfcommWfdRequestAsync が Session.CancelUpgrade で中断した)。
            MarkYieldedToPeer(session, report);
            return false;
        }
        catch (OperationCanceledException)
        {
            // セッション終了。
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or COMException or ObjectDisposedException or InvalidDataException or UnauthorizedAccessException)
        {
            report.WiFiDirect = "failed: " + ex.Message;
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT upgrade failed ({DescribeException(ex)}), staying on BLUETOOTH RFCOMM");
            return false;
        }
        finally
        {
            if (focused)
            {
                EndWfdRadioFocus();
            }

            if (!adopted)
            {
                channel?.Dispose();
                DisposeWiFiDirectDevice(device);
                // 確立に失敗 / 中止した: 確立のために外した Wi-Fi の省電力を元へ戻す。承認側に回った場合は、承認側の処理が改めて保持する。
                ReleaseWfdPowerHold(session, report.YieldedToPeer ? "yielded to the peer's request" : "Wi-Fi Direct setup did not complete");
                if (attempted && !report.YieldedToPeer && !session.Cts.IsCancellationRequested)
                {
                    // 次の昇格は WfdRetryDebounce が過ぎるまで要求しない。
                    Interlocked.Exchange(ref session.LastWfdFailureTimestamp, Stopwatch.GetTimestamp());
                }
            }
            else
            {
                // 確立した: 最初の転送の終わり (EndTcpTransfer) まで保つ。転送が始まらなければ時間切れで戻す。
                Interlocked.Exchange(ref session.LastWfdFailureTimestamp, 0);
                ArmWfdPowerHoldExpiry(session);
            }

            lock (_sessionGate)
            {
                session.WfdRequestSent = false;
            }
        }
    }

    /// <summary>
    /// 自分から昇格を始めずに相手からの昇格を待つべきか: 相手の WFD_LISTEN_REQ / WFD_REQ を受付中 (WfdUpgradePending)、
    /// またはこの PC の Publisher が動作中なら true (双方の PC で同時に昇格を始めた時に、両方で Publisher を立て合わない)。
    /// true の場合は report に理由を記録する。
    /// </summary>
    private bool ShouldWaitForPeerWiFiDirectUpgrade(Session session, DataPathReport report)
    {
        bool pending;
        lock (_sessionGate)
        {
            pending = session.WfdUpgradePending;
        }

        if (!pending && !IsWiFiDirectPublisherActive())
        {
            return false;
        }

        MarkYieldedToPeer(session, report);
        return true;
    }

    /// <summary>
    /// 要求を送り始めたことを記録する。相手の要求を受付中なら記録せずに false (承認側に徹する)。
    /// HandleRfcommWfdRequestAsync は同じ _sessionGate の内側で WfdRequestSent を見て、送る前なら自分の要求側の処理を中断させる。
    /// </summary>
    private bool TryMarkWiFiDirectRequestSent(Session session, DataPathReport report)
    {
        bool sent;
        lock (_sessionGate)
        {
            sent = !session.WfdUpgradePending;
            session.WfdRequestSent = sent;
        }

        if (sent && !IsWiFiDirectPublisherActive())
        {
            return true;
        }

        if (sent)
        {
            lock (_sessionGate)
            {
                session.WfdRequestSent = false;
            }
        }

        MarkYieldedToPeer(session, report);
        return false;
    }

    /// <summary>相手からの昇格要求を受けて承認側に回ったことを記録する (相手の昇格の完了を待つ)。</summary>
    private void MarkYieldedToPeer(Session session, DataPathReport report)
    {
        report.YieldedToPeer = true;
        report.WiFiDirect = $"accepting {session.PeerName}'s Wi-Fi Direct request instead (this PC is the group owner side)";
        ReportDiagnostic($"[ INFO ] WIFI-DIRECT own upgrade not started / stopped: {session.PeerName} is already upgrading, waiting for it as the accepting side");
    }

    /// <summary>
    /// RFCOMM で WFD_REQ を送り、承認側の Wi-Fi Direct の情報を受け取る。相手が対応していない / 断った場合は null。
    /// 応答: "WFD_READY:&lt;SSID&gt;:&lt;Passphrase&gt;:&lt;承認側の Public Bluetooth アドレス 12 桁 16 進&gt;:&lt;GroupOwner の IPv4 または -&gt;:&lt;名前&gt;|&lt;名前&gt;"
    /// </summary>
    private async Task<WfdReadyInfo?> RequestWiFiDirectReadyAsync(string peerName, ulong bluetoothAddress, CancellationToken token, string upgradeToken, string requestType = RfcommTypeWfdRequest)
    {
        RfcommConnection? connection = await ConnectRfcommAsync(bluetoothAddress, token).ConfigureAwait(false);
        if (connection == null)
        {
            ReportDiagnostic("[ WARN ] WIFI-DIRECT out-of-band request not delivered (RFCOMM unreachable), staying on BLUETOOTH RFCOMM");
            return null;
        }

        using (connection)
        {
            try
            {
                await WriteRfcommHeaderAsync(connection, requestType, null, 0, token, upgradeToken: upgradeToken).ConfigureAwait(false);
                // 承認側は前のセッションの片付けと Publisher の起動完了を待ってから応答するため、HandshakeTimeout より長く待つ。
                string? reply = await ReadRfcommLineWithTimeoutAsync(connection, WfdReadyReplyTimeout, token).ConfigureAwait(false);
                // V-07: RFCOMM の鍵交換を済ませた相手の WFD_READY (SSID / パスフレーズを含む) は封じてある。平文の WFD_READY は受け付けない。
                E2ee.RfcommCipher? cipher = CurrentRfcommCipher();
                string? payload = null;
                if (reply != null && cipher != null && reply.StartsWith(WfdReadySealedPrefix, StringComparison.Ordinal))
                {
                    try
                    {
                        payload = cipher.OpenText(WfdReadySealPurpose, reply.Substring(WfdReadySealedPrefix.Length));
                    }
                    catch (InvalidDataException ex)
                    {
                        ReportDiagnostic($"[ WARN ] WIFI-DIRECT sealed ready reply rejected ({ex.Message}), staying on BLUETOOTH RFCOMM");
                        return null;
                    }
                }
                else if (reply != null && cipher == null && reply.StartsWith(WfdReadyPrefix, StringComparison.Ordinal))
                {
                    payload = reply.Substring(WfdReadyPrefix.Length);
                }

                if (payload == null)
                {
                    string shown = reply == null ? "NO_REPLY" : reply.StartsWith(WfdReadyPrefix, StringComparison.Ordinal) ? "unsealed WFD_READY" : reply;
                    ReportDiagnostic($"[ INFO ] WIFI-DIRECT declined by {peerName} ({shown}), staying on BLUETOOTH RFCOMM");
                    return null;
                }

                WfdReadyInfo? info = P2PWireProtocol.ParseWfdReady(payload);
                if (info == null)
                {
                    ReportDiagnostic("[ WARN ] WIFI-DIRECT ready reply malformed, staying on BLUETOOTH RFCOMM");
                    return null;
                }

                return info;
            }
            catch (Exception ex) when (IsRfcommFailure(ex, token))
            {
                ReportDiagnostic($"[ WARN ] WIFI-DIRECT out-of-band request failed ({DescribeException(ex)}), staying on BLUETOOTH RFCOMM");
                return null;
            }
        }
    }

    /// <summary>WFD_READY を返した相手が RFCOMM で接続中の相手と同じか (Bluetooth アドレスが一致しなければ別の機器へは接続しない)。</summary>
    private bool IsSameWiFiDirectPeer(WfdReadyInfo ready, ulong bluetoothAddress)
    {
        if (ready.BluetoothAddress == 0 || ready.BluetoothAddress == bluetoothAddress)
        {
            return true;
        }

        ReportDiagnostic($"[ WARN ] WIFI-DIRECT ready info from {FormatBluetoothAddress(ready.BluetoothAddress)} does not match {FormatBluetoothAddress(bluetoothAddress)}, staying on BLUETOOTH RFCOMM");
        return false;
    }

    /// <summary>
    /// 名前で相手を探してペアリング / 接続する (要求側 intent 0)。Found は相手を名前で見つけられたか。
    /// - 既にペアリング済みなら、まずそのまま接続 (ID だけの FromIdAsync) を試し、失敗した時だけペアリングを解除して探し直し、
    ///   ペアリングからやり直す (以前は無条件に解除して最大 30 秒の探索をやり直していた)。
    /// - 失敗した場合はペアリングを解除して次の手順へ持ち越さない。
    /// - この PC の Publisher が動作中 (承認側として受付中) の間は始めない (TryBeginWiFiDirectJoin)。
    /// </summary>
    private async Task<WfdJoinResult> JoinWiFiDirectPeerAsync(WfdReadyInfo ready, string procedure, CancellationToken token)
    {
        if (!TryBeginWiFiDirectJoin())
        {
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT {procedure} skipped: this PC is accepting a Wi-Fi Direct request (publisher running)");
            return new WfdJoinResult(null, false);
        }

        try
        {
            DeviceInformation? target = await FindWiFiDirectPeerAsync(ready.CandidateNames, token).ConfigureAwait(false);
            if (target == null)
            {
                return new WfdJoinResult(null, false);
            }

            // SSID がある WFD_READY は自律 GroupOwner (Legacy AP) で起動済みの相手 (GO Negotiation ではなく Invitation で参加する)。
            bool autonomous = ready.Ssid.Length > 0;
            string intent = GroupOwnerIntentClient.ToString(CultureInfo.InvariantCulture);
            WiFiDirectDevice? device;
            if (target.Pairing.IsPaired)
            {
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT connecting {target.Name} with the existing pairing ({procedure}, intent {intent})");
                device = await ConnectWiFiDirectDeviceAsync(target, GroupOwnerIntentClient, autonomous, token).ConfigureAwait(false);
                if (device != null)
                {
                    return new WfdJoinResult(device, true);
                }

                ReportDiagnostic($"[ INFO ] WIFI-DIRECT existing pairing with {target.Name} did not connect, removing it and pairing again");
                await UnpairWiFiDirectQuietlyAsync(target).ConfigureAwait(false);
                DeviceInformation? again = await FindWiFiDirectPeerAsync(ready.CandidateNames, token).ConfigureAwait(false);
                if (again == null)
                {
                    return new WfdJoinResult(null, true);
                }

                target = again;
            }

            ReportDiagnostic($"[ INFO ] WIFI-DIRECT connecting {target.Name} ({procedure}, intent {intent})");
            device = await ConnectWiFiDirectDeviceAsync(target, GroupOwnerIntentClient, autonomous, token).ConfigureAwait(false);
            if (device == null)
            {
                await UnpairWiFiDirectQuietlyAsync(target).ConfigureAwait(false);
            }

            return new WfdJoinResult(device, true);
        }
        finally
        {
            EndWiFiDirectJoin();
        }
    }

    private readonly record struct WfdJoinResult(WiFiDirectDevice? Device, bool Found);

    /// <summary>
    /// 承認側から受け取った名前 (PC 名 / SSID) と完全一致 (大文字小文字無視) する Wi-Fi Direct デバイスだけを探す。
    /// 名前が一致しない機器 (プリンター / テレビ等) は選ばない。
    /// - AQS で名前を絞り込まない: Association Endpoint は最初に名前なし (または古い名前) で Added になり、後から Updated で
    ///   名前が付くことがあり、名前条件付きの監視ではその相手を取りこぼす (2026-10-27 の実機ログ: 相手が Listen / 自律 GroupOwner で
    ///   起動済みでも 15 秒間 1 件も見つからない)。Added と Updated の両方で名前を照合する。
    /// - OS の記憶だけに残っている (今は電波が届かない) エントリーは System.Devices.Aep.IsPresent が false になる。
    ///   ペアリングしても時間切れになるため、在圏のエントリーを優先し、期限までに在圏のものが無い時だけ名前一致のエントリーを使う。
    /// - 期限切れの時は近くで見えた他の機器の名前をログへ出す (名前の不一致の診断用。接続先には選ばない)。
    /// </summary>
    private async Task<DeviceInformation?> FindWiFiDirectPeerAsync(string[] names, CancellationToken token)
    {
        string selector = WiFiDirectDevice.GetDeviceSelector(WiFiDirectDeviceSelectorType.AssociationEndpoint);
        DeviceWatcher watcher;
        try
        {
            watcher = DeviceInformation.CreateWatcher(selector, WfdWatcherProperties);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or UnauthorizedAccessException)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT discovery failed ({DescribeException(ex)}), staying on BLUETOOTH RFCOMM");
            return null;
        }

        var found = new TaskCompletionSource<DeviceInformation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new Dictionary<string, DeviceInformation>(StringComparer.Ordinal);
        var ignored = new List<string>(MaxIgnoredWfdNames);
        DeviceInformation? absentMatch = null;
        object gate = new();

        // 名前が一致すれば、在圏なら確定、OS の記憶だけのエントリーなら候補として保持する。gate を保持して呼ぶ。
        // 自律 GroupOwner の相手は Name が空 (または後から付く) で通知されることがあるため、表示名 (System.ItemNameDisplay) とも照合する。
        // どちらも承認側が WFD_READY で通知した名前 (PC 名 / SSID) との完全一致に限る (CLAUDE.md 7.5: 前方一致や「最初の候補」では選ばない)。
        void Evaluate(DeviceInformation info)
        {
            string name = info.Name ?? "";
            string display = info.Properties.TryGetValue(ItemNameDisplayProperty, out object? displayValue) && displayValue is string text ? text : "";
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(name, names[i], StringComparison.OrdinalIgnoreCase) ||
                    (display.Length > 0 && string.Equals(display, names[i], StringComparison.OrdinalIgnoreCase)))
                {
                    if (IsAepPresent(info))
                    {
                        found.TrySetResult(info);
                    }
                    else
                    {
                        absentMatch = info;
                    }

                    return;
                }
            }

            string shown = name.Length > 0 ? name : display.Length > 0 ? display : "(no name)";
            if (ignored.Count < MaxIgnoredWfdNames && !ignored.Contains(shown))
            {
                ignored.Add(shown);
            }
        }

        TypedEventHandler<DeviceWatcher, DeviceInformation> added = (sender, info) =>
        {
            lock (gate)
            {
                seen[info.Id] = info;
                Evaluate(info);
            }
        };
        TypedEventHandler<DeviceWatcher, DeviceInformationUpdate> updated = (sender, update) =>
        {
            lock (gate)
            {
                if (seen.TryGetValue(update.Id, out DeviceInformation? info))
                {
                    info.Update(update);
                    Evaluate(info);
                }
            }
        };

        watcher.Added += added;
        watcher.Updated += updated;
        try
        {
            watcher.Start();
            DeviceInformation target;
            try
            {
                target = await found.Task.WaitAsync(WfdDiscoveryTimeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                DeviceInformation? fallback;
                string others;
                lock (gate)
                {
                    fallback = absentMatch;
                    others = ignored.Count == 0 ? "none" : string.Join(", ", ignored);
                }

                if (fallback == null)
                {
                    ReportDiagnostic($"[ WARN ] WIFI-DIRECT peer not found (expected: {string.Join(" / ", names)}; other Wi-Fi Direct devices seen: {others}), staying on BLUETOOTH RFCOMM");
                    return null;
                }

                ReportDiagnostic($"[ INFO ] WIFI-DIRECT {fallback.Name} matched by name but not reported as present, trying it anyway");
                target = fallback;
            }

            ReportDiagnostic($"[ OK ] WIFI-DIRECT peer found by exact name: {target.Name} (paired={target.Pairing.IsPaired})");
            return target;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT discovery failed ({DescribeException(ex)}), staying on BLUETOOTH RFCOMM");
            return null;
        }
        finally
        {
            watcher.Added -= added;
            watcher.Updated -= updated;
            try
            {
                if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                {
                    watcher.Stop();
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                // 既に停止している。
            }
        }
    }

    /// <summary>Association Endpoint が今電波の届く範囲にいるか。プロパティを取得できなければ在圏とみなす (照合は名前で行う)。</summary>
    private static bool IsAepPresent(DeviceInformation info)
    {
        return !info.Properties.TryGetValue(AepIsPresentProperty, out object? value) || value is not bool present || present;
    }

    /// <summary>Wi-Fi Direct の制御ポートへ接続する。リンク直後は IP 構成が未完了のことがあるため、短い間隔で有限回だけ再試行する。</summary>
    private async Task<P2PControlChannel?> ConnectWiFiDirectControlAsync(IPAddress address, IPAddress? alternate, CancellationToken token)
    {
        for (int attempt = 0; attempt < WfdControlConnectAttempts; attempt++)
        {
            P2PControlChannel? channel = await ConnectControlAsync(address, LanConnectTimeout, token).ConfigureAwait(false);
            if (channel != null)
            {
                return channel;
            }

            if (alternate != null)
            {
                channel = await ConnectControlAsync(alternate, LanConnectTimeout, token).ConfigureAwait(false);
                if (channel != null)
                {
                    return channel;
                }
            }

            await Task.Delay(WfdControlRetryDelay, token).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// RFCOMM 経路で接続中のセッションのデータ経路を、LAN TCP または Wi-Fi Direct の制御チャネルへ切り替える
    /// (要求側。別の状態に変わっていれば false)。Wi-Fi Direct の場合はリンク (device) もセッションへ引き渡す。
    /// </summary>
    private bool TryAdoptDataLink(Session session, P2PControlChannel channel, P2PLinkKind kind, WiFiDirectDevice? device)
    {
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session) ||
                State != P2PConnectionState.Connected ||
                session.Link != P2PLinkKind.Bluetooth ||
                session.Control != null)
            {
                return false;
            }

            session.Control = channel;
            session.Link = kind;
            if (device != null)
            {
                session.WfdDevice = device;
            }
        }

        if (device != null)
        {
            device.ConnectionStatusChanged += OnWiFiDirectDeviceStatusChanged;
        }

        return true;
    }

    // ==================================================================
    // 承認側 (GroupOwner): Out-of-Band 要求の受付と Wi-Fi Direct 接続の受け入れ
    // ==================================================================

    /// <summary>
    /// RFCOMM の WFD_REQ を処理する。RFCOMM で接続中の相手からのみ受け付け、Publisher (自律 GroupOwner + Legacy AP) / Listener を起動して
    /// "WFD_READY:&lt;SSID&gt;:&lt;Passphrase&gt;:&lt;自分の Public Bluetooth アドレス&gt;:&lt;GroupOwner の IPv4 または -&gt;:&lt;DNS ホスト名&gt;|&lt;NetBIOS 名&gt;" を返す。
    /// 非対応なら REJECTED (相手は RFCOMM のまま継続する)。
    /// </summary>
    private async Task HandleRfcommWfdRequestAsync(RfcommConnection connection, string sender, RfcommHeader header, CancellationToken token, bool listenMode = false)
    {
        Session? session = GetBluetoothSession(sender, connection.RemoteAddress);
        if (session == null)
        {
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        // 昇格トークン (V-03): TCP 50055 の CONNECT_REQ の HMAC をこの値で照合する (Wi-Fi Direct の接続元は Wi-Fi Direct のサブネットに限る)。
        lock (_sessionGate)
        {
            if (ReferenceEquals(_session, session))
            {
                session.IncomingUpgradeToken = NormalizeAuthToken(header.UpgradeToken);
                session.ExpectedUpgradeAddress = null;
            }
        }

        if (!IsWiFiDirectAvailable)
        {
            if (_wifiDirectEnabled)
            {
                LogWiFiDirectUnsupported("Wi-Fi Direct unavailable on this PC");
            }

            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        // 前の要求の後片付けと Publisher の起動を重ねないよう、WFD_LISTEN_REQ / WFD_REQ は 1 件ずつ処理する。
        await _wfdRequestGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await HandleRfcommWfdRequestCoreAsync(connection, session, sender, token, listenMode).ConfigureAwait(false);
        }
        finally
        {
            _wfdRequestGate.Release();
        }
    }

    /// <summary>
    /// WFD_LISTEN_REQ / WFD_REQ の本体 (_wfdRequestGate の内側で呼ぶ)。Publisher を起動する前に次を必ず行い、
    /// 1 台の PC で 2 つの Wi-Fi Direct セッション (前回の Device / 受け入れ処理 / 自分の要求側の接続処理 と 新しい Publisher) が
    /// 重ならないようにする (Windows の「Wi-Fi Direct application は Wi-Fi Direct application と共に使用することができない」の競合対策):
    /// 1. 受付中 (WfdUpgradePending) を先に立てる。この PC の送信前昇格 (PrepareRouteForLargeTransferAsync) は、これを見て自分からは昇格しない
    /// 2. 自分の昇格処理が実行中なら: まだ要求を送っていない、または PC 名の比較で相手を優先する場合は中断させて終わるまで待つ。
    ///    双方とも要求を送り済みで、こちらが優先される場合は BUSY を返して自分の昇格を続ける
    /// 3. 実行中の受け入れ処理 (AcceptWiFiDirectDeviceAsync) を取り消して終わるまで待ち、前回の要求で受け入れた WiFiDirectDevice が残っていれば破棄する
    /// 4. Publisher を起動する前に、Windows が前のセッションを片付けるのを待つ (StartWiFiDirectListeningAsync 内の WaitForWiFiDirectReleaseSettleAsync)
    /// </summary>
    private async Task HandleRfcommWfdRequestCoreAsync(RfcommConnection connection, Session session, string sender, CancellationToken token, bool listenMode)
    {
        bool busy = false;
        bool rejected = false;
        bool cancelOwnUpgrade = false;
        int generation = 0;
        WiFiDirectDevice? staleDevice = null;
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session) || State != P2PConnectionState.Connected || session.Link != P2PLinkKind.Bluetooth)
            {
                rejected = true;
            }
            else if (session.IsUpgradeInProgress && session.WfdRequestSent && !ShouldYieldTo(sender))
            {
                // 双方が同時に昇格を要求した (大きなファイルを両方から送る等): PC 名の比較で片方だけが要求側になる。
                // 負けた側 (こちらを優先しない側) の要求は断り、自分の昇格を続ける。相手はこちらの要求を受け入れる。
                busy = true;
            }
            else
            {
                session.WfdUpgradePending = true;
                generation = ++session.WfdUpgradeGeneration;
                cancelOwnUpgrade = session.IsUpgradeInProgress;
            }
        }

        if (rejected)
        {
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        if (busy)
        {
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT request from {sender} declined (this PC is already switching the data path)");
            await TryWriteRfcommLineAsync(connection, RfcommReplyBusy, token).ConfigureAwait(false);
            return;
        }

        // 受付中になったことを、経路の切り替えを待っている送信 (WaitForDataPathSettledAsync) へ知らせる。
        session.SignalPathChange();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, session.Cts.Token);
        CancellationToken requestToken = linked.Token;
        bool accepted = false;
        try
        {
            if (cancelOwnUpgrade)
            {
                // 自分の要求側の処理 (探索 / ペアリング / 接続) を止めてから Publisher を起動する (同じ PC で同時に動かさない)。
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT request from {sender} received during this PC's own upgrade: stopping it and accepting instead");
                try
                {
                    await session.CancelUpgrade().WaitAsync(WfdCancelWait, requestToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    ReportDiagnostic($"[ WARN ] WIFI-DIRECT request from {sender} declined (this PC's own upgrade did not stop within {WfdCancelWait.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s)");
                    await TryWriteRfcommLineAsync(connection, RfcommReplyBusy, token).ConfigureAwait(false);
                    return;
                }
            }

            // 前回の受け入れ処理を取り消して終わるのを待ってから、その結果を含めて残っているリンクを外す
            // (取り消しの直前に受け入れが完了してセッションへ付いたリンクも取りこぼさない)。
            await CancelWiFiDirectAcceptAsync().ConfigureAwait(false);
            lock (_sessionGate)
            {
                if (ReferenceEquals(_session, session) && session.Link == P2PLinkKind.Bluetooth)
                {
                    staleDevice = session.WfdDevice;
                    session.WfdDevice = null;
                }
            }

            if (staleDevice != null)
            {
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT releasing the link from the previous request before accepting {sender} again");
                DisposeWiFiDirectDevice(staleDevice);
                staleDevice = null;
            }

            // 承認側の Wi-Fi ラジオが OFF だと Publisher / Listener を起動しても相手から見えないため、受け付ける前に ON にする。
            if (!await EnsureWiFiRadioOnAsync(requestToken).ConfigureAwait(false))
            {
                ReportDiagnostic($"[ WARN ] WIFI-DIRECT request from {sender} declined (Wi-Fi radio is off on this PC), staying on BLUETOOTH RFCOMM");
                await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                return;
            }

            // 受信がファイアウォールでブロックされていると、リンクが確立しても相手の TCP 50055 が無応答で時間切れになる
            // (2026-10-27 の実機ログ)。ここで判定して案内する。判定が外れている可能性もあるため、要求は断らずに続ける。
            CheckLocalFirewall(sender);

            // 案 B (2026-11-12 ユーザー指示): Publisher / Listener を起動する前に Wi-Fi の省電力モードを最大パフォーマンスにする。
            // 受け付けられなかった時 (下の finally) と受付期間の満了 (ExpireWiFiDirectUpgradeWindowAsync) で元へ戻す。
            BeginWfdPowerHold(session, "accepting side");

            // WFD_LISTEN_REQ = Listen (GO Negotiation)、WFD_REQ = 自律 GroupOwner + Legacy AP。別の手順で動作中なら止め、片付けを待ってから起動し直す。
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT {sender} requested {(listenMode ? "GO negotiation (listen mode)" : "autonomous group owner")}");
            WfdListenResult start = await StartWiFiDirectListeningAsync(listenMode, requestToken).ConfigureAwait(false);
            if (start != WfdListenResult.Started)
            {
                await TryWriteRfcommLineAsync(connection, start == WfdListenResult.Busy ? RfcommReplyBusy : RfcommReplyRejected, token).ConfigureAwait(false);
                return;
            }

            bool current;
            lock (_sessionGate)
            {
                current = ReferenceEquals(_session, session) &&
                          session.WfdUpgradePending &&
                          session.WfdUpgradeGeneration == generation &&
                          session.Link == P2PLinkKind.Bluetooth;
            }

            if (!current)
            {
                await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
                return;
            }

            accepted = true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // セッション終了。
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }
        finally
        {
            DisposeWiFiDirectDevice(staleDevice);
            if (!accepted)
            {
                AbandonWiFiDirectUpgradeRequest(session, generation);
                // 要求は 1 件ずつ処理する (_wfdRequestGate) ため、ここで断った時に受付中の別の要求は無い。既に Wi-Fi Direct で接続中なら保つ。
                bool onWiFiDirect;
                lock (_sessionGate)
                {
                    onWiFiDirect = session.Link == P2PLinkKind.WiFiDirect;
                }

                if (!onWiFiDirect)
                {
                    ReleaseWfdPowerHold(session, "Wi-Fi Direct request not accepted");
                }
            }
        }

        // 受付期間は最後の要求から数える (Listen での再試行で期間を延長する)。
        Observe(ExpireWiFiDirectUpgradeWindowAsync(session, generation));
        string hostName;
        try
        {
            hostName = Dns.GetHostName();
        }
        catch (SocketException)
        {
            hostName = _machineName;
        }

        string ssid;
        string passphrase;
        lock (_wfdGate)
        {
            ssid = _wfdLegacySsid ?? "";
            passphrase = _wfdLegacyPassphrase ?? "";
        }

        IPAddress? groupOwnerAddress = GetLocalWiFiDirectAddress();
        string readyPayload =
                       ssid + ":" +
                       passphrase + ":" +
                       LocalBluetoothAddress.ToString("X12", CultureInfo.InvariantCulture) + ":" +
                       (groupOwnerAddress?.ToString() ?? "-") + ":" +
                       P2PWireProtocol.SanitizeWiFiDirectName(hostName) + "|" + P2PWireProtocol.SanitizeWiFiDirectName(_machineName);
        // V-07: RFCOMM の鍵交換を済ませた相手には SSID / パスフレーズを封じて返す (旧版の相手には従来の平文)。
        E2ee.RfcommCipher? cipher = GetRfcommCipher(session);
        string reply = cipher != null
            ? WfdReadySealedPrefix + cipher.SealText(WfdReadySealPurpose, readyPayload)
            : WfdReadyPrefix + readyPayload;
        string window = WfdUpgradeWindow.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
        ReportDiagnostic($"[ INFO ] WIFI-DIRECT upgrade requested by {sender}: GO {(ssid.Length > 0 ? "SSID " + ssid : "(listen mode)")} {(groupOwnerAddress?.ToString() ?? "")}, waiting {window} s");
        SetDataPath($"BLUETOOTH RFCOMM (Wi-Fi Direct: {(ssid.Length > 0 ? "group owner " + ssid : "listen mode")} ready, waiting for {sender} up to {window} s)");
        await TryWriteRfcommLineAsync(connection, reply, token).ConfigureAwait(false);
    }

    /// <summary>
    /// WFD_LISTEN_REQ / WFD_REQ を受け付けられなかった時の後始末: この要求で立てた受付中 (WfdUpgradePending) を下ろし、
    /// この要求で起動した Publisher / Listener を止める (後の要求が来ていれば、その要求の受付には触らない)。
    /// </summary>
    private void AbandonWiFiDirectUpgradeRequest(Session session, int generation)
    {
        if (generation == 0)
        {
            return;
        }

        bool cleared = false;
        lock (_sessionGate)
        {
            if (ReferenceEquals(_session, session) &&
                session.WfdUpgradePending &&
                session.WfdUpgradeGeneration == generation &&
                session.Link != P2PLinkKind.WiFiDirect)
            {
                session.WfdUpgradePending = false;
                session.MarkDataPathSwitchEnded();
                cleared = true;
            }
        }

        if (cleared)
        {
            StopWiFiDirectListening();
        }

        session.SignalPathChange();
    }

    /// <summary>
    /// RFCOMM の WFD_FW_QUERY を処理する (RFCOMM で接続中の相手からのみ)。この PC のファイアウォールを判定し、
    /// "FW_OK" / "FW_BLOCKED:&lt;理由&gt;" / "FW_UNKNOWN" を返す。ブロックしていればこの PC でも案内する。
    /// </summary>
    private async Task HandleRfcommWfdFirewallQueryAsync(RfcommConnection connection, string sender, CancellationToken token)
    {
        if (GetBluetoothSession(sender, connection.RemoteAddress) == null)
        {
            await TryWriteRfcommLineAsync(connection, RfcommReplyRejected, token).ConfigureAwait(false);
            return;
        }

        FirewallCheckResult result = CheckLocalFirewall(sender);
        string reply = result.Verdict switch
        {
            FirewallVerdict.Allowed => WfdFirewallOk,
            FirewallVerdict.Blocked => WfdFirewallBlockedPrefix + SanitizeRfcommReason(result.Reason),
            _ => WfdFirewallUnknown,
        };
        await TryWriteRfcommLineAsync(connection, reply, token).ConfigureAwait(false);
    }

    /// <summary>RFCOMM の応答 1 行に載せる理由 (制御文字を空白にし、MaxRfcommReasonLength 文字まで)。</summary>
    private static string SanitizeRfcommReason(string reason)
    {
        int length = Math.Min(reason.Length, MaxRfcommReasonLength);
        var builder = new StringBuilder(length);
        for (int i = 0; i < length; i++)
        {
            char c = reason[i];
            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Wi-Fi Direct のリンク確立後に相手の制御ポートへ届かなかった時、RFCOMM で相手のファイアウォールの判定を問い合わせる。
    /// 相手がブロックしていると答えたら理由、それ以外 (許可 / 判定不能 / 旧版 / RFCOMM 不達) は null。
    /// </summary>
    private async Task<string?> QueryPeerFirewallAsync(string peerName, ulong bluetoothAddress, CancellationToken token)
    {
        RfcommConnection? connection = await ConnectRfcommAsync(bluetoothAddress, token).ConfigureAwait(false);
        if (connection == null)
        {
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT firewall check by {peerName} not delivered (RFCOMM unreachable)");
            return null;
        }

        using (connection)
        {
            try
            {
                await WriteRfcommHeaderAsync(connection, RfcommTypeWfdFirewallQuery, null, 0, token).ConfigureAwait(false);
                string? reply = await ReadRfcommLineWithTimeoutAsync(connection, HandshakeTimeout, token).ConfigureAwait(false);
                if (reply != null && reply.StartsWith(WfdFirewallBlockedPrefix, StringComparison.Ordinal))
                {
                    return reply.Substring(WfdFirewallBlockedPrefix.Length);
                }

                string verdict = reply switch
                {
                    WfdFirewallOk => "allowed",
                    WfdFirewallUnknown => "could not be checked",
                    null => "no reply",
                    _ => "not supported by the peer version (" + reply + ")",
                };
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT firewall check by {peerName}: {verdict}");
                return null;
            }
            catch (Exception ex) when (IsRfcommFailure(ex, token))
            {
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT firewall check by {peerName} failed ({DescribeException(ex)})");
                return null;
            }
        }
    }

    /// <summary>この PC の Wi-Fi Direct 仮想アダプタの IPv4 (wifi_direct_subnet 内。まだ立ち上がっていなければ null)。</summary>
    private IPAddress? GetLocalWiFiDirectAddress()
    {
        LocalNic[] nics = EnumeratePhysicalNics();
        for (int i = 0; i < nics.Length; i++)
        {
            if (nics[i].Kind == NicKind.WiFiDirect && IsInWiFiDirectSubnet(nics[i].Address))
            {
                return nics[i].Address;
            }
        }

        return null;
    }

    /// <summary>StartWiFiDirectListeningAsync の結果。</summary>
    private enum WfdListenResult
    {
        /// <summary>Publisher / Listener が動作中 (Started を確認済み、または同じ手順で動作中)。</summary>
        Started,
        /// <summary>この PC の要求側の接続処理が実行中のため起動しなかった (BUSY を返す)。</summary>
        Busy,
        /// <summary>非対応 / 起動失敗 (REJECTED を返す)。</summary>
        Failed,
    }

    /// <summary>
    /// Publisher と ConnectionListener を起動する。同じ手順で動作中なら何もせず、別の手順で動作中なら止めて起動し直す。
    /// listenOnly なら Listen (GO Negotiation) で起動する。そうでなければ自律 GroupOwner + Legacy AP
    /// (SSID = wifi_direct_ssid_prefix + 4 桁 16 進、ランダムなパスフレーズ) で起動し、
    /// アダプタが自律 GroupOwner / Legacy AP に対応しない場合は Listen で起動し直す。どちらも失敗したら Failed。
    /// SSID とパスフレーズは Publisher を止めるまで変えない (WFD_READY で相手へ通知する)。
    /// - 起動の前に、直前に止めた Publisher / 解放したリンクの片付けを Windows が終えるまで待つ (WaitForWiFiDirectReleaseSettleAsync)。
    /// - この PC の要求側の接続処理 (JoinWiFiDirectPeerAsync) が実行中なら起動しない (Busy)。確認は _wfdGate の内側で行う。
    /// - publisher.Start() の後、StatusChanged が Started / Aborted になるのを TaskCompletionSource で待つ (上限 WfdPublisherStartTimeout、
    ///   ポーリングしない)。待ってから WFD_READY の IPv4 (GetLocalWiFiDirectAddress) を取得させるため。
    /// </summary>
    private async Task<WfdListenResult> StartWiFiDirectListeningAsync(bool listenOnly, CancellationToken token)
    {
        bool restart = false;
        lock (_wfdGate)
        {
            if (_wfdPublisher != null)
            {
                // 要求された手順 (Listen / 自律 GroupOwner) で動作中ならそのまま。違う手順なら止めて起動し直す。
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
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT switching the publisher to {(listenOnly ? "listen mode" : "autonomous group owner")}");
            StopWiFiDirectListening();
        }

        // 前の Publisher / リンクの片付けが終わる前に次のセッションを始めると、Windows の Wi-Fi Direct セッション同士が競合する。
        await WaitForWiFiDirectReleaseSettleAsync(token).ConfigureAwait(false);
        lock (_wfdGate)
        {
            if (_wfdJoinActive)
            {
                ReportDiagnostic("[ INFO ] WIFI-DIRECT publisher not started: this PC is joining a peer's Wi-Fi Direct group");
                return WfdListenResult.Busy;
            }

            if (_wfdPublisher == null && !StartPublisherForRequestLocked(listenOnly))
            {
                return WfdListenResult.Failed;
            }
        }

        return await WaitForPublisherStartedAsync(token).ConfigureAwait(false) ? WfdListenResult.Started : WfdListenResult.Failed;
    }

    /// <summary>新しい要求のための Publisher を起動する (StartWiFiDirectListeningAsync から)。_wfdGate を保持した状態で呼ぶこと。</summary>
    private bool StartPublisherForRequestLocked(bool listenOnly)
    {
        // 新しい要求での起動: Error = Success の停止からの起動し直しを、また 1 回だけ許す。
        _wfdPublisherNormalAbortRestarted = false;
        if (listenOnly)
        {
            if (TryStartPublisherLocked(autonomous: false, null, null, out string error))
            {
                _wfdLegacySsid = null;
                _wfdLegacyPassphrase = null;
                ReportDiagnostic("[ OK ] WIFI-DIRECT listening (GO negotiation, intent 15)");
                return true;
            }

            ReportDiagnostic(WfdUnsupportedMessage + " (publisher: " + error + ")");
            return false;
        }

        string ssid = CreateLegacySsid();
        string passphrase = RandomNumberGenerator.GetString(LegacyPassphraseChars, LegacyPassphraseLength);
        if (TryStartPublisherLocked(autonomous: true, ssid, passphrase, out string autonomousError))
        {
            _wfdLegacySsid = ssid;
            _wfdLegacyPassphrase = passphrase;
            ReportDiagnostic($"[ OK ] WIFI-DIRECT group owner started (SSID {ssid}, autonomous + legacy AP)");
            return true;
        }

        ReportDiagnostic($"[ INFO ] WIFI-DIRECT autonomous group owner unavailable ({autonomousError}), using listen mode");
        _wfdAutonomousUnavailable = true;
        if (TryStartPublisherLocked(autonomous: false, null, null, out string listenError))
        {
            _wfdLegacySsid = null;
            _wfdLegacyPassphrase = null;
            return true;
        }

        ReportDiagnostic(WfdUnsupportedMessage + " (publisher: " + listenError + ")");
        return false;
    }

    /// <summary>
    /// 現在の Publisher の StatusChanged が Started になるのを待つ (上限 WfdPublisherStartTimeout)。Started なら true。
    /// 自律 GroupOwner が Aborted になって Listen で起動し直された場合は、起動し直した Publisher を続けて待つ (Publisher の数だけ、最大 3 回)。
    /// 時間内に Started / Aborted が届かなかった場合は、動作中として扱う (Started の通知が遅れるアダプタがあるため。WFD_READY の IPv4 は "-" になり得る)。
    /// </summary>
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
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT publisher did not report Started within {WfdPublisherStartTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s, continuing");
                return IsWiFiDirectPublisherActive();
            }

            if (result == WiFiDirectAdvertisementPublisherStatus.Started)
            {
                return true;
            }

            // Aborted / Stopped: StatusChanged のハンドラが Listen で起動し直していれば、その Publisher を待つ。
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

        return IsWiFiDirectPublisherActive();
    }

    /// <summary>Publisher を 1 つの構成で起動する。_wfdGate を保持した状態で呼ぶこと。</summary>
    private bool TryStartPublisherLocked(bool autonomous, string? ssid, string? passphrase, out string error)
    {
        WiFiDirectConnectionListener? listener = null;
        WiFiDirectAdvertisementPublisher? publisher = null;
        try
        {
            listener = new WiFiDirectConnectionListener();
            listener.ConnectionRequested += OnWiFiDirectConnectionRequested;
            publisher = new WiFiDirectAdvertisementPublisher();
            WiFiDirectAdvertisement advertisement = publisher.Advertisement;
            advertisement.ListenStateDiscoverability = WiFiDirectAdvertisementListenStateDiscoverability.Normal;
            if (autonomous && ssid != null && passphrase != null)
            {
                // 自律 GroupOwner: 承認側 = 親機が確定し、要求側は GroupOwnerIntent 0 で参加する。Legacy 設定は自律 GO の時のみ有効。
                advertisement.IsAutonomousGroupOwnerEnabled = true;
                WiFiDirectLegacySettings legacy = advertisement.LegacySettings;
                legacy.IsEnabled = true;
                legacy.Ssid = ssid;
                legacy.Passphrase = new PasswordCredential { Password = passphrase };
            }
            else
            {
                // Listen: GO Negotiation (承認側 intent 15 / 要求側 intent 0) で親機を決める。
                advertisement.IsAutonomousGroupOwnerEnabled = false;
            }

            publisher.StatusChanged += OnWiFiDirectPublisherStatusChanged;
            _wfdListener = listener;
            _wfdPublisher = publisher;
            // Start() より前に用意する (Started の通知を取りこぼさない)。前の Publisher の待ち合わせは停止済みとして起こす。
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
                listener.ConnectionRequested -= OnWiFiDirectConnectionRequested;
            }

            if (publisher != null)
            {
                publisher.StatusChanged -= OnWiFiDirectPublisherStatusChanged;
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
        string prefix = _wifiDirectSsidPrefix;
        while (prefix.Length > 0 && Encoding.UTF8.GetByteCount(prefix) > MaxSsidBytes - suffix.Length)
        {
            prefix = prefix.Substring(0, prefix.Length - 1);
        }

        return prefix + suffix;
    }

    /// <summary>
    /// Publisher の状態変化。Aborted だけを扱う。
    /// - 古い Publisher (StopWiFiDirectListening / 起動し直しで置き換え済み) からの遅延イベントは、ハンドラを Stop の前に解除した上で
    ///   ReferenceEquals でも破棄する (_wfdPublisher が現在の世代)。
    /// - Error が Success の Aborted は、停止の指示や OS による正常な終了で、アダプタが自律 GroupOwner を拒否したのではない。
    ///   自律 GroupOwner の失敗とはみなさない (Listen への切り替え・_wfdAutonomousUnavailable の設定はしない)。
    ///   2026-10-27 の実機ログ (16:18:20): 起動し直した直後の Aborted (Success) を失敗と誤認し、自律 GroupOwner の要求に Listen のまま応じていた。
    ///   現在の Publisher が止まった場合は、相手へ通知済みの SSID / パスフレーズのまま同じ手順で 1 回だけ起動し直す。
    /// </summary>
    private void OnWiFiDirectPublisherStatusChanged(WiFiDirectAdvertisementPublisher sender, WiFiDirectAdvertisementPublisherStatusChangedEventArgs args)
    {
        if (args.Status is not (WiFiDirectAdvertisementPublisherStatus.Started or WiFiDirectAdvertisementPublisherStatus.Aborted))
        {
            return;
        }

        // P2P の接続遷移中 (受け入れ処理の実行中 / リンク確立済み / Wi-Fi Direct 経路で接続中) かを、_wfdGate を取る前に調べる
        // (_sessionGate と _wfdGate を入れ子にしない)。
        bool linkBusy = IsWiFiDirectLinkInUse();
        bool wasAutonomous;
        lock (_wfdGate)
        {
            if (!ReferenceEquals(sender, _wfdPublisher))
            {
                return;
            }

            // 起動完了を待っている StartWiFiDirectListeningAsync を起こす。
            _wfdPublisherStatus?.TrySetResult(args.Status);
            if (args.Status == WiFiDirectAdvertisementPublisherStatus.Started)
            {
                return;
            }

            wasAutonomous = _wfdLegacySsid != null;
            if (linkBusy || _wfdAcceptCts != null)
            {
                // Windows が P2P の接続遷移に伴って Publisher を止めた: ここで新しい Publisher / Listener を起動すると、
                // 進行中の接続と 2 つ目の Wi-Fi Direct セッションが競合する。止まった Publisher を外すだけにする。
                DetachAbortedPublisherLocked(sender);
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT publisher stopped ({args.Error}) while a Wi-Fi Direct connection is in progress, not restarting");
                return;
            }

            if (args.Error == WiFiDirectError.Success)
            {
                RestartPublisherAfterNormalAbortLocked(sender, wasAutonomous);
                return;
            }
        }

        StopWiFiDirectListening();
        if (wasAutonomous)
        {
            // 自律 GroupOwner / Legacy AP を後から拒否するアダプタ: Listen (GO Negotiation) で受付を続ける
            // (相手は WFD_READY の PC 名で照合するため、SSID が無くても接続できる)。
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT autonomous group owner aborted ({args.Error}), restarting in listen mode");
            lock (_wfdGate)
            {
                _wfdAutonomousUnavailable = true;
                if (_wfdPublisher != null || _wfdJoinActive || _wfdAcceptCts != null)
                {
                    // 停止と起動の間に別の Publisher が起動された / 接続処理が始まった: 2 つ目の Publisher を立てない。
                    return;
                }

                if (TryStartPublisherLocked(autonomous: false, null, null, out string listenError))
                {
                    return;
                }

                ReportDiagnostic(WfdUnsupportedMessage + " (publisher: " + listenError + ")");
            }

            return;
        }

        // Wi-Fi OFF / アダプタ非対応: 受付を止めて RFCOMM のまま継続する。
        ReportDiagnostic(WfdUnsupportedMessage + " (publisher aborted: " + args.Error.ToString() + ")");
    }

    /// <summary>
    /// Wi-Fi Direct のリンクが使用中か: 現在のセッションに WiFiDirectDevice がある (受け入れ済み / 確立済み)、
    /// またはデータ経路が Wi-Fi Direct。この間は Publisher が止まっても起動し直さない。
    /// </summary>
    private bool IsWiFiDirectLinkInUse()
    {
        lock (_sessionGate)
        {
            Session? session = _session;
            return session != null && (session.WfdDevice != null || session.Link == P2PLinkKind.WiFiDirect);
        }
    }

    /// <summary>止まった Publisher と Listener を外す (起動し直さない)。_wfdGate を保持した状態で呼ぶ。</summary>
    private void DetachAbortedPublisherLocked(WiFiDirectAdvertisementPublisher publisher)
    {
        DetachWiFiDirectPublisher(publisher);
        DetachWiFiDirectListener(_wfdListener);
        _wfdPublisher = null;
        _wfdListener = null;
        _wfdPublisherStatus = null;
        _wfdLegacySsid = null;
        _wfdLegacyPassphrase = null;
        MarkWiFiDirectReleased();
    }

    /// <summary>
    /// 現在の Publisher が Error = Success で止まった時、同じ手順 (自律 GroupOwner なら同じ SSID / パスフレーズ) で 1 回だけ起動し直す。
    /// 2 回目以降は起動し直さずに止めたままにする (起動と停止を繰り返さない)。_wfdGate を保持した状態で呼ぶ。
    /// 受け入れ処理の実行中 / リンクの確立後 / 要求側の接続処理の実行中は起動し直さない (呼び出し側と、ここでの _wfdJoinActive の確認)。
    /// </summary>
    private void RestartPublisherAfterNormalAbortLocked(WiFiDirectAdvertisementPublisher publisher, bool autonomous)
    {
        DetachWiFiDirectPublisher(publisher);
        DetachWiFiDirectListener(_wfdListener);
        _wfdPublisher = null;
        _wfdListener = null;
        // 止まった Publisher も「解放した」として記録する。次の要求の Publisher は WfdReleaseSettle (8 秒) の片付けを待ってから起動する
        // (2026-11-12 12:03 の実機: 止まった直後の 1 秒後に次の要求で Publisher を作り直し、すぐまた止まるのを繰り返していた)。
        MarkWiFiDirectReleased();
        string? ssid = _wfdLegacySsid;
        string? passphrase = _wfdLegacyPassphrase;
        if (_wfdJoinActive || _wfdAcceptCts != null)
        {
            _wfdPublisherStatus = null;
            _wfdLegacySsid = null;
            _wfdLegacyPassphrase = null;
            ReportDiagnostic("[ INFO ] WIFI-DIRECT publisher stopped (no error) while a Wi-Fi Direct connection is in progress, not restarting");
            return;
        }

        if (_wfdPublisherNormalAbortRestarted)
        {
            _wfdPublisherStatus = null;
            _wfdLegacySsid = null;
            _wfdLegacyPassphrase = null;
            ReportDiagnostic("[ INFO ] WIFI-DIRECT publisher stopped again (no error), not restarting until the next request");
            return;
        }

        _wfdPublisherNormalAbortRestarted = true;
        ReportDiagnostic($"[ INFO ] WIFI-DIRECT publisher stopped without an error, restarting the same {(autonomous ? "autonomous group owner" : "listen mode")} once");
        if (TryStartPublisherLocked(autonomous, ssid, passphrase, out string error))
        {
            return;
        }

        _wfdLegacySsid = null;
        _wfdLegacyPassphrase = null;
        ReportDiagnostic(WfdUnsupportedMessage + " (publisher restart: " + error + ")");
    }

    private void OnWiFiDirectConnectionRequested(WiFiDirectConnectionListener sender, WiFiDirectConnectionRequestedEventArgs args)
    {
        WiFiDirectConnectionRequest request;
        try
        {
            request = args.GetConnectionRequest();
        }
        catch (COMException ex)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT request: {ex.Message}");
            return;
        }

        Observe(HandleWiFiDirectConnectionRequestAsync(request));
    }

    /// <summary>
    /// Wi-Fi Direct の接続要求を受け入れる。RFCOMM の WFD_REQ で受付中のセッションがある時だけ受け入れ、それ以外は拒否する。
    /// 受け入れた後、要求側からの TCP 50055 の CONNECT_REQ (PC 名を照合) でデータ経路を Wi-Fi Direct へ切り替える。
    /// - 要求元の名前 (Name / System.ItemNameDisplay) が取得できた場合は、RFCOMM で接続中の相手の PC 名 (または BLE で見えている名前) と
    ///   照合し、一致しなければ拒否する (受付中に近くの別の機器から届いた要求を受け入れない)。
    /// - 受け入れ処理は同時に 1 件だけ (実行中に届いた要求は受け入れない)。新しい WFD_LISTEN_REQ / WFD_REQ で取り消せるよう記録する。
    /// - 受け入れの間は BLE の受信を止める (BeginWfdRadioFocus。グループ形成中に BLE のスキャンが無線チップを奪わないように)。
    /// </summary>
    private async Task HandleWiFiDirectConnectionRequestAsync(WiFiDirectConnectionRequest request)
    {
        using (request)
        {
            DeviceInformation info = request.DeviceInformation;
            string requestName = GetWiFiDirectDeviceName(info);
            string name = requestName.Length == 0 ? "(no name)" : requestName;
            Session? session = null;
            lock (_sessionGate)
            {
                Session? current = _session;
                if (current != null &&
                    State == P2PConnectionState.Connected &&
                    current.Link == P2PLinkKind.Bluetooth &&
                    current.WfdUpgradePending &&
                    current.WfdDevice == null)
                {
                    session = current;
                }
            }

            if (session == null)
            {
                ReportDiagnostic($"[ WARN ] WIFI-DIRECT request from {name} ignored (no out-of-band request pending)");
                return;
            }

            if (P2PWireProtocol.SanitizeWiFiDirectName(requestName).Length == 0)
            {
                // V-08: 名前の無い要求は相手を照合できないため受け入れない (以前は無条件に受け入れていた)。
                ReportDiagnostic("[ WARN ] WIFI-DIRECT request with empty device name rejected");
                return;
            }

            if (!IsExpectedWiFiDirectRequester(session, requestName))
            {
                ReportDiagnostic($"[ WARN ] WIFI-DIRECT request from {name} rejected (does not match {session.PeerName})");
                return;
            }

            bool listenMode;
            CancellationTokenSource acceptCts;
            TaskCompletionSource acceptDone;
            lock (_wfdGate)
            {
                if (_wfdAcceptCts != null)
                {
                    ReportDiagnostic($"[ INFO ] WIFI-DIRECT request from {name} ignored (another accept is in progress)");
                    return;
                }

                // SSID が無い = Listen (GO Negotiation) で受付中。自律 GroupOwner + Legacy AP なら SSID がある。
                listenMode = _wfdLegacySsid == null;
                acceptCts = CancellationTokenSource.CreateLinkedTokenSource(session.Cts.Token);
                acceptDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _wfdAcceptCts = acceptCts;
                _wfdAcceptDone = acceptDone;
            }

            WiFiDirectDevice? device = null;
            BeginWfdRadioFocus();
            try
            {
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT request from {name} for {session.PeerName}, accepting ({(listenMode ? "GO negotiation, intent 15" : "autonomous group owner")}, paired={info.Pairing.IsPaired})");
                device = await AcceptWiFiDirectDeviceAsync(info, listenMode, acceptCts.Token).ConfigureAwait(false);
                if (device == null)
                {
                    return;
                }

                bool attached;
                lock (_sessionGate)
                {
                    attached = ReferenceEquals(_session, session) && session.WfdUpgradePending && session.WfdDevice == null;
                    if (attached)
                    {
                        session.WfdDevice = device;
                    }
                }

                if (!attached)
                {
                    return;
                }

                device.ConnectionStatusChanged += OnWiFiDirectDeviceStatusChanged;
                IPAddress? remote = GetWiFiDirectRemoteAddress(device);
                ReportDiagnostic($"[ OK ] WIFI-DIRECT link up {session.PeerName} {(remote != null ? remote.ToString() : "-")}, waiting for control channel");
                device = null;
            }
            catch (OperationCanceledException)
            {
                // セッション終了、または新しい WFD_LISTEN_REQ / WFD_REQ による取り消し (CancelWiFiDirectAcceptAsync)。
                if (!session.Cts.IsCancellationRequested)
                {
                    ReportDiagnostic($"[ INFO ] WIFI-DIRECT accept of {name} cancelled (a new request restarts the listener)");
                }
            }
            finally
            {
                EndWfdRadioFocus();
                // セッションへ引き渡さなかったリンクは解放する (仮想アダプタのリソースを残さない)。
                DisposeWiFiDirectDevice(device);
                lock (_wfdGate)
                {
                    if (ReferenceEquals(_wfdAcceptCts, acceptCts))
                    {
                        _wfdAcceptCts = null;
                        _wfdAcceptDone = null;
                    }
                }

                acceptCts.Dispose();
                acceptDone.TrySetResult();
            }
        }
    }

    /// <summary>Wi-Fi Direct の要求元の名前 (Name、空なら System.ItemNameDisplay)。取得できなければ空文字列。</summary>
    private static string GetWiFiDirectDeviceName(DeviceInformation info)
    {
        try
        {
            if (!string.IsNullOrEmpty(info.Name))
            {
                return info.Name;
            }

            return info.Properties.TryGetValue(ItemNameDisplayProperty, out object? value) && value is string display ? display : "";
        }
        catch (COMException)
        {
            return "";
        }
    }

    /// <summary>
    /// 要求元の Wi-Fi Direct 名が、RFCOMM で接続中の相手の PC 名、または同じ Public Bluetooth アドレスで BLE に見えている PC 名と一致するか
    /// (NamesMatch: 大文字小文字無視。NetBIOS 名 15 文字 / BLE 名 12 バイトの切り詰めを前方一致で同一視する)。
    /// </summary>
    private bool IsExpectedWiFiDirectRequester(Session session, string requestName)
    {
        string name = P2PWireProtocol.SanitizeWiFiDirectName(requestName);
        if (name.Length == 0)
        {
            // V-08: 名前で照合できない要求は相手と一致しない扱いにする。
            return false;
        }

        if (P2PWireProtocol.NamesMatch(name, session.PeerName))
        {
            return true;
        }

        ulong address;
        lock (_sessionGate)
        {
            address = session.PeerBluetoothAddress;
        }

        if (address == 0)
        {
            return false;
        }

        lock (_peerGate)
        {
            PeerInfo? peer = FindPeerByBluetoothAddress(address);
            return peer != null && peer.MachineName.Length > 0 && P2PWireProtocol.NamesMatch(name, peer.MachineName);
        }
    }

    /// <summary>受付期間が過ぎても Wi-Fi Direct へ切り替わらなかった場合、受付を止めてリンクを解放する (RFCOMM のまま継続)。</summary>
    private async Task ExpireWiFiDirectUpgradeWindowAsync(Session session, int generation)
    {
        try
        {
            await Task.Delay(WfdUpgradeWindow, session.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        WiFiDirectDevice? device = null;
        bool expired = false;
        lock (_sessionGate)
        {
            if (ReferenceEquals(_session, session) &&
                session.WfdUpgradePending &&
                session.WfdUpgradeGeneration == generation &&
                session.Link != P2PLinkKind.WiFiDirect)
            {
                session.WfdUpgradePending = false;
                device = session.WfdDevice;
                session.WfdDevice = null;
                session.MarkDataPathSwitchEnded();
                expired = true;
            }
        }

        if (!expired)
        {
            return;
        }

        DisposeWiFiDirectDevice(device);
        StopWiFiDirectListening();
        ReleaseWfdPowerHold(session, "upgrade window expired");
        session.SignalPathChange();
        ReportDiagnostic($"[ INFO ] WIFI-DIRECT upgrade window expired ({session.PeerName} did not join), staying on BLUETOOTH RFCOMM");
        if (IsBluetoothConnected(session))
        {
            SetDataPath($"BLUETOOTH RFCOMM (Wi-Fi Direct: {session.PeerName} did not join within {WfdUpgradeWindow.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s; see the peer's PATH line)");
        }
    }

    // ==================================================================
    // 共通: ペアリング / 接続 / 切断
    // ==================================================================

    /// <summary>
    /// 要求側: 未ペアリングならペアリングし (プッシュボタン確認は自動承諾)、WiFiDirectDevice を得る。失敗 / 時間切れは null。
    /// 接続パラメーター (intent / 手順) はペアリングにだけ渡し、ペアリング後の FromIdAsync には渡さない。
    /// ペアリング完了後に同じパラメーターで FromIdAsync を呼ぶと Wi-Fi Direct スタックが 2 回目のペアリング / グループ形成を始めてしまい、
    /// 0x8007001F (ERROR_GEN_FAILURE) になる (2026-10-23 の実機ログ)。Microsoft のサンプルと同じく、ペアリング後は ID だけで接続する。
    /// 自律 GroupOwner (Legacy AP、autonomousGroupOwner = true) の相手は GO Negotiation に応答しないため、Invitation で参加する。
    /// 時間切れ / 取り消しの時は、WinRT の操作 (PairAsync / FromIdAsync) を Cancel() してドライバに未完了の接続操作を残さない。
    /// </summary>
    private async Task<WiFiDirectDevice?> ConnectWiFiDirectDeviceAsync(DeviceInformation info, short groupOwnerIntent, bool autonomousGroupOwner, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(WfdConnectTimeout);
        // 失敗した段階 (PAIR = ペアリング / CONNECT = FromIdAsync) をログに出す。
        string step = "PAIR";
        try
        {
            if (!info.Pairing.IsPaired)
            {
                WiFiDirectConnectionParameters parameters = CreateWiFiDirectParameters(
                    groupOwnerIntent,
                    autonomousGroupOwner ? WiFiDirectPairingProcedure.Invitation : WiFiDirectPairingProcedure.GroupOwnerNegotiation);
                if (!await PairWiFiDirectAsync(info, parameters, linked.Token).ConfigureAwait(false))
                {
                    return null;
                }
            }

            step = "CONNECT";
            WiFiDirectDevice? device;
            try
            {
                device = await AwaitWinRtOperationAsync(WiFiDirectDevice.FromIdAsync(info.Id), linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsWfdTransientFailure(ex))
            {
                // ペアリング直後は相手側のグループ / 仮想アダプタの準備が終わっておらず 0x8007001F / ERROR_TIMEOUT / 0x80070288 / E_FAIL になることがあるため、1 回だけ待って再試行する。
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT CONNECT {info.Name} failed ({DescribeException(ex)}), retrying once in {WfdConnectRetryDelay.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s");
                await Task.Delay(WfdConnectRetryDelay, linked.Token).ConfigureAwait(false);
                device = await AwaitWinRtOperationAsync(WiFiDirectDevice.FromIdAsync(info.Id), linked.Token).ConfigureAwait(false);
            }

            if (device == null)
            {
                ReportDiagnostic($"[ WARN ] WIFI-DIRECT connect {info.Name}: device unavailable, staying on BLUETOOTH RFCOMM");
            }

            return device;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT {step} {info.Name}: timeout, staying on BLUETOOTH RFCOMM");
            return null;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT {step} {info.Name} failed ({DescribeException(ex)}), staying on BLUETOOTH RFCOMM");
            return null;
        }
    }

    /// <summary>
    /// 承認側: ConnectionRequested で届いた要求を受け入れる。失敗 / 時間切れは null。
    /// 承認側は Listen (GO Negotiation) / 自律 GroupOwner のどちらでも PairAsync を呼ばない。着信した相手の PairingRequested に
    /// 自動承諾のハンドラを登録した状態で FromIdAsync (ID のみ) を呼び、要求側のペアリングとグループ形成を受け入れる。
    /// 着信を受けた側が自分からも PairAsync を呼ぶと能動 / 受動のペアリングが衝突し、約 50 ms で Failed になる
    /// (2026-10-27 の 2 台の実機ログの突き合わせ: 承認側の PAIR が Failed、要求側は 0x80045701 / 時間切れ。ユーザー指示で廃止)。
    /// listenMode (Listen = GO Negotiation で受付中) なら、FromIdAsync に GroupOwnerIntent 15 / GroupOwnerNegotiation の接続パラメーターを渡し、
    /// 仕様書 5.3 のとおり承認側が GroupOwner になる意思 15 で受け入れる (要求側は intent 0)。自律 GroupOwner では既に親機のため ID だけで受け入れる。
    /// 時間切れ / 取り消しの時は、WinRT の操作 (FromIdAsync) を Cancel() してドライバに未完了の接続操作を残さない。
    /// 受け入れが最終的に失敗した時 (取り消しを除く) に半端なペアリングが残っていれば消す (次回の試行で 0x80045701 等にならないように)。
    /// </summary>
    private async Task<WiFiDirectDevice?> AcceptWiFiDirectDeviceAsync(DeviceInformation info, bool listenMode, CancellationToken token)
    {
        WiFiDirectDevice? device = await AcceptWiFiDirectDeviceCoreAsync(info, listenMode, token).ConfigureAwait(false);
        if (device == null && !token.IsCancellationRequested && IsWiFiDirectPaired(info))
        {
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT ACCEPT {info.Name} failed with a pairing left behind, removing it before the next attempt");
            await UnpairWiFiDirectQuietlyAsync(info).ConfigureAwait(false);
        }

        return device;
    }

    /// <summary>Wi-Fi Direct の相手がペアリング済みか。取得できなければ false。</summary>
    private static bool IsWiFiDirectPaired(DeviceInformation info)
    {
        try
        {
            return info.Pairing.IsPaired;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>承認側の受け入れの本体 (AcceptWiFiDirectDeviceAsync から呼ぶ)。失敗 / 時間切れは null、取り消しは OperationCanceledException。</summary>
    private async Task<WiFiDirectDevice?> AcceptWiFiDirectDeviceCoreAsync(DeviceInformation info, bool listenMode, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(WfdConnectTimeout);
        DeviceInformationCustomPairing? custom = null;
        try
        {
            try
            {
                custom = info.Pairing.Custom;
                custom.PairingRequested += OnWiFiDirectPairingRequested;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                // カスタムペアリングを取得できない環境: ハンドラなしで受け入れる (要求側のペアリングで確認は済んでいる)。
                custom = null;
            }

            WiFiDirectDevice? device;
            try
            {
                device = await FromIdForAcceptAsync(info, listenMode, linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsWfdTransientFailure(ex))
            {
                // グループ形成の途中で 0x8007001F / ERROR_TIMEOUT / 0x80070288 / E_FAIL になることがあるため、1 回だけ待って再試行する。
                ReportDiagnostic($"[ INFO ] WIFI-DIRECT ACCEPT {info.Name} failed ({DescribeException(ex)}), retrying once in {WfdConnectRetryDelay.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s");
                await Task.Delay(WfdConnectRetryDelay, linked.Token).ConfigureAwait(false);
                device = await FromIdForAcceptAsync(info, listenMode, linked.Token).ConfigureAwait(false);
            }

            if (device == null)
            {
                ReportDiagnostic($"[ WARN ] WIFI-DIRECT accept {info.Name}: device unavailable, staying on BLUETOOTH RFCOMM");
            }

            return device;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT ACCEPT {info.Name}: timeout, staying on BLUETOOTH RFCOMM");
            return null;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT ACCEPT {info.Name} failed ({DescribeException(ex)}), staying on BLUETOOTH RFCOMM");
            return null;
        }
        finally
        {
            if (custom != null)
            {
                custom.PairingRequested -= OnWiFiDirectPairingRequested;
            }
        }
    }

    /// <summary>承認側の FromIdAsync 1 回。Listen なら GroupOwnerIntent 15 / GroupOwnerNegotiation のパラメーターを渡す。</summary>
    private static Task<WiFiDirectDevice> FromIdForAcceptAsync(DeviceInformation info, bool listenMode, CancellationToken token)
    {
        IAsyncOperation<WiFiDirectDevice> operation = listenMode
            ? WiFiDirectDevice.FromIdAsync(info.Id, CreateWiFiDirectParameters(GroupOwnerIntentOwner, WiFiDirectPairingProcedure.GroupOwnerNegotiation))
            : WiFiDirectDevice.FromIdAsync(info.Id);
        return AwaitWinRtOperationAsync(operation, token);
    }

    /// <summary>
    /// WinRT の非同期操作を待つ。時間切れ / 取り消しで待つのをやめる時は、操作そのものを Cancel() して
    /// Wi-Fi Direct の接続 / ペアリングの未完了の操作をドライバに残さない (次のセッションとの競合を防ぐ)。
    /// 取り消しと同時に完了していた結果が IDisposable (WiFiDirectDevice) なら解放する。
    /// </summary>
    private static async Task<T> AwaitWinRtOperationAsync<T>(IAsyncOperation<T> operation, CancellationToken token)
    {
        try
        {
            return await operation.AsTask(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CancelWinRtOperation(operation);
            throw;
        }
    }

    /// <summary>未完了の WinRT 操作を Cancel() する。既に完了していて結果が IDisposable なら解放する。失敗は無視する (後片付けのため)。</summary>
    private static void CancelWinRtOperation<T>(IAsyncOperation<T> operation)
    {
        try
        {
            switch (operation.Status)
            {
                case AsyncStatus.Started:
                    operation.Cancel();
                    break;
                case AsyncStatus.Completed:
                    if (operation.GetResults() is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }

                    break;
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
        {
            // 既に終わっている / 取り消し済み。
        }
    }

    /// <summary>失敗した接続のペアリング情報を消す (別の手順でやり直す前に古いペアリングを残さない)。失敗は無視する。</summary>
    private async Task UnpairWiFiDirectQuietlyAsync(DeviceInformation info)
    {
        try
        {
            DeviceUnpairingResult result = await info.Pairing.UnpairAsync().AsTask().ConfigureAwait(false);
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT unpaired {info.Name} ({result.Status})");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT unpair {info.Name} skipped ({DescribeException(ex)})");
        }
    }

    private async Task<bool> PairWiFiDirectAsync(DeviceInformation info, WiFiDirectConnectionParameters parameters, CancellationToken token)
    {
        DeviceInformationCustomPairing custom = info.Pairing.Custom;
        custom.PairingRequested += OnWiFiDirectPairingRequested;
        try
        {
            DevicePairingResult result = await AwaitWinRtOperationAsync(
                custom.PairAsync(WfdPairingKinds, DevicePairingProtectionLevel.Default, parameters),
                token).ConfigureAwait(false);
            if (result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
            {
                return true;
            }

            ReportDiagnostic($"[ WARN ] WIFI-DIRECT pairing {info.Name}: {result.Status}, staying on BLUETOOTH RFCOMM");
            return false;
        }
        finally
        {
            custom.PairingRequested -= OnWiFiDirectPairingRequested;
        }
    }

    /// <summary>
    /// Wi-Fi Direct のペアリングの確認 (V-08)。アプリ層で承認済み (RFCOMM で LINKED 済みの相手からの Out-of-Band 要求) の時だけ応じる。
    /// - ConfirmOnly (プッシュボタン): 今のセッションが Wi-Fi Direct への昇格中 (昇格トークンを持つ) の時だけ承諾する。
    /// - ProvidePin: 今回の昇格トークンから導出した PIN (両端で同じ値になる) を返す。トークンが無ければ拒否する。
    /// - DisplayPin ほか: OS が作った PIN を相手へ伝える手段が無く、確認なしの承諾になるため拒否する。
    /// 拒否するとペアリングは失敗し、Bluetooth RFCOMM のまま続ける (呼び出し側のフォールバック)。
    /// </summary>
    private void OnWiFiDirectPairingRequested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
    {
        try
        {
            string? upgradeToken = CurrentWiFiDirectUpgradeToken();
            switch (args.PairingKind)
            {
                case DevicePairingKinds.ConfirmOnly when upgradeToken != null:
                    args.Accept();
                    break;
                case DevicePairingKinds.ProvidePin when upgradeToken != null:
                    args.Accept(DeriveWiFiDirectPin(upgradeToken));
                    break;
                default:
                    ReportDiagnostic($"[ WARN ] WIFI-DIRECT pairing rejected ({args.PairingKind}, upgrade token {(upgradeToken != null ? "present" : "missing")})");
                    break;
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT pairing response failed: {ex.Message}");
        }
    }

    /// <summary>今回の Wi-Fi Direct への昇格のトークン (承認側 = 受け取った WFD_REQ のトークン、要求側 = 自分が送ったトークン)。無ければ null。</summary>
    private string? CurrentWiFiDirectUpgradeToken()
    {
        lock (_sessionGate)
        {
            Session? session = _session;
            if (session == null)
            {
                return null;
            }

            return session.WfdUpgradePending ? session.IncomingUpgradeToken : session.OutgoingUpgradeToken;
        }
    }

    /// <summary>昇格トークンから 8 桁の WPS PIN (7 桁 + チェックサム) を導出する (両端で同じ値になる)。</summary>
    internal static string DeriveWiFiDirectPin(string upgradeToken)
    {
        byte[] key = Encoding.ASCII.GetBytes(upgradeToken.ToUpperInvariant());
        byte[]? mac = null;
        try
        {
            mac = HMACSHA256.HashData(key, s_wfdPinLabel);
            uint value = ((uint)mac[0] << 24) | ((uint)mac[1] << 16) | ((uint)mac[2] << 8) | mac[3];
            uint pin7 = value % 10_000_000u;
            uint pin = pin7 * 10u + WpsPinChecksum(pin7);
            return pin.ToString("D8", CultureInfo.InvariantCulture);
        }
        finally
        {
            // D-01: 鍵 (トークンの写し) と HMAC の生の値を消す。
            CryptographicOperations.ZeroMemory(key);
            if (mac != null)
            {
                CryptographicOperations.ZeroMemory(mac);
            }
        }
    }

    /// <summary>WPS の PIN のチェックサム (7 桁の値から 8 桁目を求める)。</summary>
    private static uint WpsPinChecksum(uint pin7)
    {
        uint accum = 0;
        uint value = pin7;
        while (value != 0)
        {
            accum += 3u * (value % 10u);
            value /= 10u;
            accum += value % 10u;
            value /= 10u;
        }

        return (10u - accum % 10u) % 10u;
    }

    private static WiFiDirectConnectionParameters CreateWiFiDirectParameters(short groupOwnerIntent, WiFiDirectPairingProcedure procedure)
    {
        var parameters = new WiFiDirectConnectionParameters
        {
            GroupOwnerIntent = groupOwnerIntent,
            PreferredPairingProcedure = procedure,
        };
        parameters.PreferenceOrderedConfigurationMethods.Add(WiFiDirectConfigurationMethod.PushButton);
        return parameters;
    }

    /// <summary>リンクの相手側 IPv4 (GetConnectionEndpointPairs の RemoteHostName)。</summary>
    private static IPAddress? GetWiFiDirectRemoteAddress(WiFiDirectDevice device)
    {
        try
        {
            IReadOnlyList<EndpointPair> pairs = device.GetConnectionEndpointPairs();
            for (int i = 0; i < pairs.Count; i++)
            {
                HostName? host = pairs[i].RemoteHostName;
                if (host != null &&
                    host.Type == HostNameType.Ipv4 &&
                    IPAddress.TryParse(host.CanonicalName, out IPAddress? address))
                {
                    return address;
                }
            }
        }
        catch (COMException)
        {
            // リンクが既に消失している。
        }

        return null;
    }

    /// <summary>Windows の Wi-Fi Direct GroupOwner が使うゲートウェイ (wifi_direct_subnet のネットワーク + 1)。</summary>
    private IPAddress? GetWiFiDirectGatewayAddress()
    {
        if (_wifiDirectMask == 0 || _wifiDirectMask >= 0xFFFFFFFEu)
        {
            return null;
        }

        return FromUInt32(_wifiDirectNetwork + 1);
    }

    private void OnWiFiDirectDeviceStatusChanged(WiFiDirectDevice sender, object args)
    {
        WiFiDirectConnectionStatus status;
        try
        {
            status = sender.ConnectionStatus;
        }
        catch (COMException)
        {
            status = WiFiDirectConnectionStatus.Disconnected;
        }

        if (status != WiFiDirectConnectionStatus.Disconnected)
        {
            return;
        }

        Session? session;
        lock (_sessionGate)
        {
            session = _session;
            if (session == null || !ReferenceEquals(session.WfdDevice, sender))
            {
                session = null;
            }
        }

        if (session == null)
        {
            return;
        }

        // 切断の診断: TCP のエラーではなく Windows の Wi-Fi Direct のリンクが切れた (WiFiDirectDevice.ConnectionStatusChanged) ことを、
        // その時点の制御チャネルの継続時間 / 無通信の時間とあわせて残す (制御チャネルの切断ログは、この後に閉じた分は出さない)。
        P2PControlChannel? currentControl = session.Control;
        if (session.Link == P2PLinkKind.WiFiDirect && currentControl != null)
        {
            ReportDiagnostic(DescribeControlChannelLoss(session, currentControl,
                "Windows reported the Wi-Fi Direct link as Disconnected (WiFiDirectDevice.ConnectionStatusChanged; radio link lost before any TCP error)"));
        }

        if (!TryFallBackToBluetooth(session, null, "link lost"))
        {
            // 昇格前 (受付中) のリンク消失: リンクだけを解放して RFCOMM のまま継続する。
            WiFiDirectDevice? device = null;
            lock (_sessionGate)
            {
                if (ReferenceEquals(session.WfdDevice, sender) && session.Link != P2PLinkKind.WiFiDirect)
                {
                    device = session.WfdDevice;
                    session.WfdDevice = null;
                }
            }

            DisposeWiFiDirectDevice(device);
        }
    }

    /// <summary>
    /// LAN TCP / Wi-Fi Direct 経路のセッションを Bluetooth RFCOMM 経路へ戻す (リンク消失 / 制御チャネル切断時)。
    /// expectedControl を指定した場合は、その制御チャネルが現在のものである時だけ戻す。Public Bluetooth アドレスが不明なら戻せない (false)。
    /// </summary>
    private bool TryFallBackToBluetooth(Session session, P2PControlChannel? expectedControl, string reason, bool idleTeardown = false)
    {
        P2PControlChannel? control;
        TcpListener? dataListener;
        WiFiDirectDevice? device;
        string peerName;
        P2PLinkKind previous;
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session) ||
                State != P2PConnectionState.Connected ||
                session.Link is not (P2PLinkKind.Lan or P2PLinkKind.WiFiDirect) ||
                session.PeerBluetoothAddress == 0 ||
                (expectedControl != null && !ReferenceEquals(session.Control, expectedControl)))
            {
                return false;
            }

            previous = session.Link;
            control = session.Control;
            session.Control = null;
            dataListener = session.DataListener;
            session.DataListener = null;
            device = session.WfdDevice;
            session.WfdDevice = null;
            session.WfdUpgradePending = false;
            session.PeerAddress = null;
            session.Link = P2PLinkKind.Bluetooth;
            session.MarkDataPathSwitchEnded();
            peerName = session.PeerName;
            DisposeWfdIdleTimerLocked(session);
        }

        control?.Dispose();
        dataListener?.Stop();
        DisposeWiFiDirectDevice(device);
        StopWiFiDirectListening();
        ReleaseWfdPowerHold(session, "fell back to BLUETOOTH RFCOMM");
        session.SignalPathChange();
        if (idleTeardown)
        {
            // 計画どおりの破棄: Wi-Fi アダプタを省電力状態へ戻し、次の大きな転送 / HotSync の時に再度昇格する。
            ReportDiagnostic($"[ INFO ] DATA PATH {FormatLink(previous)} released ({reason}, {peerName}); back to BLUETOOTH RFCOMM, re-upgraded on demand");
            SetDataPath($"BLUETOOTH RFCOMM ({FormatLink(previous)} released: {reason}; used again on demand)");
        }
        else
        {
            ReportDiagnostic($"[ WARN ] DATA PATH {FormatLink(previous)} {reason} ({peerName}), falling back to BLUETOOTH RFCOMM");
            SetDataPath($"BLUETOOTH RFCOMM (fell back: {FormatLink(previous)} {reason})");
        }

        // 経路表示 ([ LAN ] / [ WFD ] -> [ BT ]) を更新する。
        OnStateChanged(P2PConnectionState.Connected, peerName);
        return true;
    }

    // ==================================================================
    // オンデマンドの Wi-Fi Direct: 転送後のアイドル ティアダウン
    // ==================================================================

    /// <summary>TCP 経路 (LAN / Wi-Fi Direct) の転送 / HotSync 照合を始める。転送中は Wi-Fi Direct を破棄しない。</summary>
    private void BeginTcpTransfer(Session session)
    {
        session.BeginDataTransfer();
        lock (_sessionGate)
        {
            // 転送中はアイドルの計時を止める (終わった時に数え直す)。Wi-Fi の省電力の解除の無転送の時間切れも止める。
            session.WfdIdleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            session.WfdPowerHoldTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    /// <summary>
    /// TCP 経路の転送 / 照合が終わった。Wi-Fi Direct 経路で残りが 0 件になったら、アイドルの計時を始める。
    /// Wi-Fi の省電力の解除 (WfdPowerHold) を保っていれば、無転送の時間切れを掛け直す (小さな転送 = HotSync の settings.json 等の後も、
    /// 次の大きな転送まで WfdPowerHoldIdleLimit だけ保つ。大きな転送の終わりでは ReleaseWfdPowerHoldAfterTransfer が解放する)。
    /// </summary>
    private void EndTcpTransfer(Session session)
    {
        if (session.EndDataTransfer() == 0)
        {
            ArmWfdIdleTeardown(session);
            ArmWfdPowerHoldExpiry(session);
        }
    }

    /// <summary>
    /// TransferRadioFocusMinBytes (1 MiB) 以上の送受信の終わりに呼ぶ: 確立の前から保っている Wi-Fi の省電力の解除を解放する
    /// (「転送完了後に元の設定へ戻す」。転送ごとのスコープは別に数えているため、同時に別の転送が続いていればその転送の終わりまで最大のまま)。
    /// </summary>
    private void ReleaseWfdPowerHoldAfterTransfer(Session session, long size)
    {
        if (size >= TransferRadioFocusMinBytes)
        {
            ReleaseWfdPowerHold(session, "first transfer finished");
        }
    }

    /// <summary>
    /// Wi-Fi Direct 経路でアイドルになった時から wifi_direct_idle_teardown_seconds 後に 1 回だけ発火するタイマーを掛ける (掛け直しは延長)。
    /// Wi-Fi Direct 以外の経路 / 転送中 / 無効設定では何もしない。周期タイマーではない。
    /// </summary>
    private void ArmWfdIdleTeardown(Session session)
    {
        if (_wfdIdleTeardown <= TimeSpan.Zero)
        {
            return;
        }

        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session) ||
                State != P2PConnectionState.Connected ||
                session.Link != P2PLinkKind.WiFiDirect ||
                session.IsDataTransferActive)
            {
                return;
            }

            // THROW DECK に装填中 (WarmupWiFiDirectForDeck) は、投げる前に切れないよう期限まで延ばす。
            TimeSpan due = _wfdIdleTeardown;
            TimeSpan hold = TimeSpan.FromTicks(session.WfdHoldUntilTicks - DateTime.UtcNow.Ticks);
            if (hold > due)
            {
                due = hold;
            }

            session.WfdIdleTimer ??= new Timer(OnWfdIdleTimer, session, Timeout.Infinite, Timeout.Infinite);
            session.WfdIdleTimer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>アイドル ティアダウンのタイマーを破棄する。_sessionGate を保持した状態で呼ぶこと。</summary>
    private static void DisposeWfdIdleTimerLocked(Session session)
    {
        Timer? timer = session.WfdIdleTimer;
        session.WfdIdleTimer = null;
        timer?.Dispose();
    }

    /// <summary>
    /// アイドルが続いた: Wi-Fi Direct のリンクを破棄して Bluetooth RFCOMM へ戻す (セッションは閉じない)。
    /// 制御チャネルを閉じると相手側も同じく RFCOMM へ戻る。次の大きな転送 / HotSync で再び昇格する。
    /// </summary>
    private void OnWfdIdleTimer(object? state)
    {
        if (state is not Session session || _disposed)
        {
            return;
        }

        try
        {
            lock (_sessionGate)
            {
                if (!ReferenceEquals(_session, session) ||
                    session.Link != P2PLinkKind.WiFiDirect ||
                    session.IsDataTransferActive ||
                    session.IsUpgradeInProgress)
                {
                    return;
                }
            }

            TryFallBackToBluetooth(session, null, FormatDuration(_wfdIdleTeardown) + " idle", idleTeardown: true);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or COMException)
        {
            ReportDiagnostic($"[ WARN ] WIFI-DIRECT idle teardown failed: {ex.Message}");
        }
    }

    /// <summary>制御チャネルが Wi-Fi Direct から RFCOMM への切り戻しで既に外されているか (このチャネルの切断でセッションを閉じない)。</summary>
    private bool IsDetachedByFallBack(Session session, P2PControlChannel channel)
    {
        lock (_sessionGate)
        {
            return ReferenceEquals(_session, session) &&
                   State == P2PConnectionState.Connected &&
                   session.Link == P2PLinkKind.Bluetooth &&
                   !ReferenceEquals(session.Control, channel);
        }
    }

    /// <summary>WiFiDirectDevice を解放する (イベント購読も外す)。仮想アダプタのリソースを次回の接続へ持ち越さないため必ず呼ぶ。</summary>
    private void DisposeWiFiDirectDevice(WiFiDirectDevice? device)
    {
        if (device == null)
        {
            return;
        }

        // D-02: 購読の解除で例外が出ても Dispose と解放時刻の記録を必ず行う (仮想アダプタの状態を次の接続へ持ち越さない)。
        try
        {
            device.ConnectionStatusChanged -= OnWiFiDirectDeviceStatusChanged;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
        {
            ReportDiagnostic($"[ INFO ] WIFI-DIRECT device detach skipped ({DescribeException(ex)})");
        }
        finally
        {
            try
            {
                device.Dispose();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
            {
                // リンクが既に消失している。
            }
            finally
            {
                // 次の探索を OS の片付けが終わるまで待たせる (WaitForWiFiDirectReleaseSettleAsync)。
                MarkWiFiDirectReleased();
            }
        }
    }

    /// <summary>
    /// Wi-Fi Direct のセッション (リンク / Publisher / 失敗した接続の手順) を解放した時刻を記録する。
    /// 次の Wi-Fi Direct セッションを始める前に WaitForWiFiDirectReleaseSettleAsync で Windows の片付けを待たせる。
    /// </summary>
    private void MarkWiFiDirectReleased()
    {
        Interlocked.Exchange(ref _wfdReleasedAt, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// 直前に Wi-Fi Direct のセッションを解放していれば、WfdReleaseSettle が過ぎるまで待つ。呼ぶ場所:
    /// 要求側が WFD_LISTEN_REQ / WFD_REQ を送る前 (1 回目、および GO Negotiation の失敗後に 2 回目の手順へ進む前)、
    /// 承認側が Publisher を起動する前 (StartWiFiDirectListeningAsync)。
    /// 1 回の Task.Delay で待つだけで、ポーリングはしない。解放していない / 十分に時間が経っていれば待たない。
    /// </summary>
    private async Task WaitForWiFiDirectReleaseSettleAsync(CancellationToken token)
    {
        long released = Interlocked.Read(ref _wfdReleasedAt);
        if (released == 0)
        {
            return;
        }

        TimeSpan remaining = WfdReleaseSettle - Stopwatch.GetElapsedTime(released);
        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        ReportDiagnostic($"[ INFO ] WIFI-DIRECT previous link released {Stopwatch.GetElapsedTime(released).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s ago, waiting {remaining.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s for Windows to clean up the virtual adapter");
        await Task.Delay(remaining, token).ConfigureAwait(false);
    }

    // ==================================================================
    // 大きなファイルの送信: Bluetooth で長くかかるファイルは Wi-Fi Direct へ切り替えてから送る
    // ==================================================================

    /// <summary>
    /// 送信前に呼ぶ。Bluetooth RFCOMM 経路で接続中に、サイズが wifi_direct_min_file_bytes (既定 1 MiB) 以上、
    /// または Bluetooth での所要時間の見込み (サイズ / 実測速度) が wifi_direct_large_transfer_seconds 以上のファイルを送る場合、
    /// 送る前に Wi-Fi Direct へ切り替える:
    /// 1. 切り替えが進行中 (自分の昇格処理 / 相手からの昇格要求の受付中 / 制御チャネルの確立待ち) なら完了を待つ
    /// 2. まだ Bluetooth のままなら、その場で Wi-Fi Direct への昇格を試す (役割に関係なく送信側から要求する)
    /// 戻り値は中止の通知 (ログ / ステータス欄の文言)。null なら今の経路で送ってよい。切り替えられなかった場合:
    /// - blockBluetoothFallback が true (ファイル / フォルダの送信) で、サイズが WfdAbortFallbackMinBytes (25 MiB) 以上かつ
    ///   Bluetooth での見込みが WfdAbortFallbackMinEstimate (10 分) 以上なら中止の通知を返し、Bluetooth RFCOMM では送らずに中止する
    ///   (2026-10-27 ユーザー指示: 2.91 GB を RFCOMM で送り始め、約 17 時間の見込みのまま 1 時間半後に 0x80072745 で破綻してバッテリーを大きく消費した)。
    /// - それ以外 (wifi_direct_min_file_bytes 以上でも Bluetooth で現実的な時間で送れるファイル / HotSync / wifi_direct_enabled = false) は
    ///   理由を記録して null (Bluetooth RFCOMM へフォールバックして送る)。wifi_direct_min_file_bytes は昇格を試す閾値で、中止の基準ではない
    ///   (2026-10-29 の実機ログ: route always (1 B) で 347.9 KB / 見込み 8 秒のファイルまで中止されていた)。
    /// </summary>
    private async Task<string?> PrepareRouteForLargeTransferAsync(string wireName, long size, CancellationToken token, bool force = false, bool blockBluetoothFallback = false)
    {
        Session? session = GetConnectedSession();
        if (session == null || session.Link != P2PLinkKind.Bluetooth || (size <= 0 && !force))
        {
            return null;
        }

        double rate = BluetoothRateEstimate;
        TimeSpan estimate = TimeSpan.FromSeconds(Math.Max(0, size) / rate);
        bool bySize = _wfdMinFileBytes > 0 && size >= _wfdMinFileBytes;
        bool byTime = _wfdLargeTransferThreshold > TimeSpan.Zero && estimate >= _wfdLargeTransferThreshold;
        // 高速モードのファイル / フォルダは、大きさの条件に当たらなくても Wi-Fi Direct へ切り替えてから送る。
        bool fastFile = blockBluetoothFallback && IsFastRouteMode;
        if (!bySize && !byTime && !force && !fastFile)
        {
            return null;
        }

        // Wi-Fi Direct に切り替えられなければ送らないファイル (Bluetooth RFCOMM へのフォールバックを禁止する)。
        // Bluetooth では現実的な時間で送れない巨大ファイルだけに限る (昇格を試す閾値 wifi_direct_min_file_bytes とは別)。
        // 高速モード (安定 / 超高速ターボ) ではファイル / フォルダを大きさに関係なく Wi-Fi Direct / LAN でしか送らない
        // (2026-11-02 ユーザー指示: 常時高速のはずが黙って Bluetooth RFCOMM で送り始め 1 MB/s に落ちていた)。
        bool fastMode = IsFastRouteMode;
        bool requireWiFiDirect = blockBluetoothFallback && (fastMode || IsTooLargeForBluetooth(size, estimate));
        string detail = force && !bySize && !byTime
            ? "HotSync needs LAN / Wi-Fi Direct"
            : fastFile && !bySize && !byTime
                ? $"{FormatBytes(size)} in {(IsTurboMode ? "Turbo" : "Stable")} mode (Wi-Fi Direct only)"
            : bySize
                ? $"{FormatBytes(size)} >= {FormatBytes(_wfdMinFileBytes)} (Bluetooth estimate {FormatDuration(estimate)} at {FormatBytes((long)rate)}/s)"
                : $"Bluetooth estimate {FormatDuration(estimate)} for {FormatBytes(size)} at {FormatBytes((long)rate)}/s >= {FormatDuration(_wfdLargeTransferThreshold)}";
        if (!_wifiDirectEnabled)
        {
            // 利用者が設定で Wi-Fi Direct を切っている: 昇格を試していないため失敗ではなく、従来どおり Bluetooth で送る。
            ReportDiagnostic($"[ WARN ] ROUTE {wireName}: {detail}, but Wi-Fi Direct is disabled (wifi_direct_enabled = false); sending via BLUETOOTH RFCOMM");
            return null;
        }

        if (!IsWiFiDirectAvailable)
        {
            if (requireWiFiDirect)
            {
                return AbortLargeTransferOnBluetooth(wireName, detail, "Wi-Fi Direct is unavailable on this PC", false);
            }

            ReportDiagnostic($"[ WARN ] ROUTE {wireName}: {detail}, but Wi-Fi Direct is unavailable on this PC; sending via BLUETOOTH RFCOMM");
            return null;
        }

        ReportDiagnostic($"[ INFO ] ROUTE {wireName}: {detail}, switching to WIFI-DIRECT before sending");
        LargeTransferSwitching?.Invoke("BT EST " + FormatDuration(estimate));
        try
        {
            // 1. 進行中の切り替えを待つ (初回の自動昇格や、相手からの昇格要求の受付中)。
            bool wasSwitching = IsDataPathSwitching(session);
            await WaitForDataPathSettledAsync(session, WfdLargeTransferWait, token).ConfigureAwait(false);
            if (!IsBluetoothConnected(session))
            {
                return FinishLargeTransferRoute(session, wireName, detail, null, requireWiFiDirect);
            }

            // 待っていた切り替えが終わってから UpgradeRetryCooldown 以上たっている (装填時の事前昇格が早めに失敗していた等) なら、
            // 結果に従わず下の 2. で昇格し直す。
            if (wasSwitching && !fastMode && !session.CanRetryUpgrade(UpgradeRetryCooldown))
            {
                // 待っていた切り替え (別のファイル / HotSync の昇格や相手からの要求) が Bluetooth のまま終わった: その結果に従い、
                // すぐに新しい昇格を始めない。続けて始めると相手の受付手順 (自律 GroupOwner / Listen) を切り替え直して
                // 進行中の探索を壊し、Bluetooth の送信とも重なる (2026-10-27 の実機ログ: 動画と HotSync の昇格が連続)。
                return FinishLargeTransferRoute(session, wireName, detail, "the data path switch in progress ended on Bluetooth" +
                    (session.LastWiFiDirectFailure is { Length: > 0 } failure ? ": " + failure : ""), requireWiFiDirect);
            }

            // 2. Bluetooth のまま: その場で昇格を試す。別の切り替えが始まっていればそれを待つ。
            if (!session.TryBeginUpgrade())
            {
                await WaitForDataPathSettledAsync(session, WfdLargeTransferWait, token).ConfigureAwait(false);
                return FinishLargeTransferRoute(session, wireName, detail, "another data path switch did not finish in time", requireWiFiDirect);
            }

            var report = new DataPathReport();
            NotifyUpgradeStarted();
            try
            {
                // LAN TCP (同じルーター) が使えるなら Wi-Fi Direct より先に試す (TryReupgradeToLanAsync)。
                if (!await TryReupgradeToLanAsync(session, report).ConfigureAwait(false) &&
                    !await TryUpgradeToWiFiDirectAsync(session, report).ConfigureAwait(false))
                {
                    // EndUpgrade で起こされる待機中の送信が、失敗の理由を参照できるようにする。
                    session.LastWiFiDirectFailure = report.WiFiDirect;
                    session.LastWiFiDirectPeerFirewallBlocked = report.PeerFirewallBlocked;
                }
            }
            finally
            {
                session.EndUpgrade();
                NotifyUpgradeEnded();
            }

            // 相手も同時に昇格を始めていて、こちらの要求が断られた場合は、相手側の昇格 (こちらは受付側) の完了を待つ。
            await WaitForDataPathSettledAsync(session, WfdLargeTransferWait, token).ConfigureAwait(false);
            if (IsBluetoothConnected(session))
            {
                string summary = $"BLUETOOTH RFCOMM (Wi-Fi Direct for {wireName}: {report.WiFiDirect})";
                ReportDiagnostic("[ INFO ] DATA PATH " + summary);
                SetDataPath(summary);
            }

            return FinishLargeTransferRoute(session, wireName, detail, report.WiFiDirect, requireWiFiDirect, report.PeerFirewallBlocked);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 送信の取り消し: 呼び出し側で通常の取り消しとして扱う (中止の通知は出さない)。
            return null;
        }
        finally
        {
            LargeTransferSwitching?.Invoke(null);
        }
    }

    /// <summary>
    /// 大きなファイルの経路の決定結果を記録し、中止の通知を返す (null なら送ってよい)。Bluetooth のままで requireWiFiDirect なら中止。
    /// セッションが閉じた場合は null (送信処理側で「未接続」として扱う)。peerFirewallBlocked なら相手のファイアウォールを案内する文言にする。
    /// </summary>
    private string? FinishLargeTransferRoute(Session session, string wireName, string detail, string? reason, bool requireWiFiDirect, bool peerFirewallBlocked = false)
    {
        if (!IsSessionConnected(session))
        {
            return null;
        }

        P2PLinkKind link = session.Link;
        if (link != P2PLinkKind.Bluetooth)
        {
            ReportDiagnostic($"[ OK ] ROUTE {wireName}: data path is {FormatLink(link)}, sending large file over it");
            return null;
        }

        if (requireWiFiDirect)
        {
            return AbortLargeTransferOnBluetooth(wireName, detail, reason ?? "not available", peerFirewallBlocked);
        }

        ReportDiagnostic($"[ WARN ] ROUTE {wireName}: could not switch to WIFI-DIRECT ({reason ?? "not available"}), falling back to BLUETOOTH RFCOMM");
        return null;
    }

    /// <summary>
    /// 大きなファイルを Bluetooth RFCOMM では送らずに中止したことを記録し、中止の通知を返す。理由の詳細は INFO 行に残す。
    /// 相手のファイアウォールが原因と分かっている場合は、Wi-Fi の確認ではなくファイアウォールの許可を案内する。
    /// </summary>
    private string AbortLargeTransferOnBluetooth(string wireName, string detail, string reason, bool peerFirewallBlocked)
    {
        ReportDiagnostic($"[ INFO ] ROUTE {wireName}: {detail}; could not switch to WIFI-DIRECT ({reason}), not falling back to BLUETOOTH RFCOMM");
        string message = peerFirewallBlocked
            ? "[ WARN ] ROUTE " + wireName + LargeTransferFirewallSuffix
            : IsFastRouteMode
                ? "[ WARN ] ROUTE " + wireName + ": Wi-Fi Direct を確立できなかったため送信しませんでした (" +
                  (IsTurboMode ? "超高速ターボ" : "安定モード") + " では Bluetooth で送りません。相手の Wi-Fi が ON か確認して、もう一度送ってください)"
                : LargeTransferAbortedMessage(wireName);
        ReportDiagnostic(message);
        return message;
    }

    /// <summary>大きなファイルの送信を中止した時のログ / ステータス欄の文言。</summary>
    private static string LargeTransferAbortedMessage(string wireName)
    {
        return "[ WARN ] ROUTE " + wireName + LargeTransferAbortedSuffix;
    }

    /// <summary>
    /// Bluetooth では現実的な時間で送れない巨大ファイルを Wi-Fi Direct / LAN でしか送らないか (転送途中で高速経路が切れた時に RFCOMM で送り直さない)。
    /// 基準は送信前の中止と同じ (IsTooLargeForBluetooth: 25 MiB 以上かつ Bluetooth の見込み 10 分以上)。
    /// wifi_direct_enabled = false の時は Wi-Fi Direct を使わない設定のため対象外 (Bluetooth RFCOMM で送る)。
    /// </summary>
    private bool RequiresFastPath(long size)
    {
        return _wifiDirectEnabled && IsTooLargeForBluetooth(size, TimeSpan.FromSeconds(Math.Max(0, size) / BluetoothRateEstimate));
    }

    /// <summary>
    /// Bluetooth RFCOMM へのフォールバックを禁止する巨大ファイルか: サイズが WfdAbortFallbackMinBytes (25 MiB) 以上、
    /// かつ Bluetooth での見込み (estimate) が WfdAbortFallbackMinEstimate (10 分) 以上。
    /// </summary>
    private static bool IsTooLargeForBluetooth(long size, TimeSpan estimate)
    {
        return size >= WfdAbortFallbackMinBytes && estimate >= WfdAbortFallbackMinEstimate;
    }

    /// <summary>
    /// データ経路の切り替えが進行中の間、完了 (または timeout) まで待つ。待ち合わせはイベント (Session.WhenPathChanges) で行い、ポーリングしない。
    /// 進行中とみなす状態: 自分の昇格処理の実行中 / 相手からの昇格要求の受付中 (WfdUpgradePending / LanUpgradePending) /
    /// 経路は切り替わったが制御チャネルの確立 (PeerAddress の設定) がまだ。
    /// </summary>
    private async Task WaitForDataPathSettledAsync(Session session, TimeSpan timeout, CancellationToken token)
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            // 状態を確認する前に待ち合わせを取得する (確認と待機の間の変化を取りこぼさない)。
            Task changed = session.WhenPathChanges();
            if (!IsDataPathSwitching(session))
            {
                return;
            }

            long remainingTicks = deadline - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
            {
                return;
            }

            try
            {
                await changed.WaitAsync(TimeSpan.FromSeconds((double)remainingTicks / Stopwatch.Frequency), token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// データ経路の切り替えが進行中か: 自分の昇格処理の実行中 / 相手からの昇格要求の受付中 (WfdUpgradePending / LanUpgradePending) /
    /// 経路は切り替わったが制御チャネルの確立 (PeerAddress の設定) がまだ。セッションが接続中でなければ false。
    /// </summary>
    private bool IsDataPathSwitching(Session session)
    {
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, session) || State != P2PConnectionState.Connected)
            {
                return false;
            }

            return session.IsUpgradeInProgress ||
                   session.WfdUpgradePending ||
                   session.LanUpgradePending ||
                   (session.Link != P2PLinkKind.Bluetooth && session.PeerAddress == null);
        }
    }

    /// <summary>所要時間の見込みに使う Bluetooth RFCOMM の転送速度 (バイト / 秒)。</summary>
    private double BluetoothRateEstimate
    {
        get
        {
            lock (_bluetoothRateGate)
            {
                return _bluetoothRate;
            }
        }
    }

    /// <summary>
    /// RFCOMM の本体転送 (送信 / 受信) の実測値で転送速度の見込みを更新する。
    /// 短すぎる転送 (256KB 未満 / 0.5 秒未満) は誤差が大きいため使わない。実測値が出た後は直近 2 回の平均に近づける (指数移動平均)。
    /// </summary>
    private void RecordBluetoothThroughput(long bytes, TimeSpan elapsed)
    {
        if (bytes < MinRateSampleBytes || elapsed < MinRateSampleTime)
        {
            return;
        }

        double measured = Math.Max(MinBluetoothRate, bytes / elapsed.TotalSeconds);
        double updated;
        lock (_bluetoothRateGate)
        {
            updated = _bluetoothRateMeasured ? (_bluetoothRate + measured) / 2.0 : measured;
            _bluetoothRate = updated;
            _bluetoothRateMeasured = true;
        }

        ReportDiagnostic($"[ INFO ] BLUETOOTH RFCOMM throughput {FormatBytes((long)measured)}/s measured ({FormatBytes(bytes)} in {elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s), estimate now {FormatBytes((long)updated)}/s");
    }

    /// <summary>ログ用の所要時間 ("4 min 05 s" / "42 s")。</summary>
    private static string FormatDuration(TimeSpan duration)
    {
        long totalSeconds = (long)Math.Ceiling(duration.TotalSeconds);
        if (totalSeconds < 60)
        {
            return totalSeconds.ToString(CultureInfo.InvariantCulture) + " s";
        }

        return (totalSeconds / 60).ToString(CultureInfo.InvariantCulture) + " min " + (totalSeconds % 60).ToString("00", CultureInfo.InvariantCulture) + " s";
    }
}
