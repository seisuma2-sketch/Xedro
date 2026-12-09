using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// 「接続 -> ファイル装填 -> 転送」の 3 段階で Wi-Fi Direct への昇格を先回りして済ませる (仕様書 5.3 / 9.5)。
/// - Stage 1 (接続完了): 要求側は RFCOMM の確立から ConnectSettleDelay 置いてから昇格を始め (相手側の Bluetooth の後処理と重ねない)、
///   常時高速モードで Wi-Fi Direct に失敗した場合は AutoUpgradeRetryDelay 後に 1 回だけ再試行する。承認側も常時高速モードで
///   GroupOwnerSelfUpgradeDelay の間に相手から昇格要求が来なければ自分から昇格する (どちらからでも昇格できるようにする)。
/// - Stage 2 (装填): WarmupWiFiDirectForDeck を THROW DECK の装填時に呼ぶ。Bluetooth のままなら送信を待たずに裏で昇格を始め、
///   既に Wi-Fi Direct ならアイドル ティアダウンを DeckHoldDuration まで延ばして、投げる前にリンクが切れないようにする。
/// - Stage 3 (送信): PrepareRouteForLargeTransferAsync は進行中の昇格 (Stage 2 を含む) の完了を待ってその結果に乗る。
///   直前の昇格が Bluetooth のまま終わっていても、終わってから UpgradeRetryCooldown 以上たっていれば昇格し直す。
/// 待ち合わせはすべて Task.Delay (一度だけ) とイベントで行い、ポーリングしない。
/// </summary>
public sealed partial class P2PNetworkEngine
{
    /// <summary>RFCOMM の確立から昇格を始めるまでの整定時間 (相手側の Bluetooth セッション確立の後処理と衝突させない)。</summary>
    private static readonly TimeSpan ConnectSettleDelay = TimeSpan.FromMilliseconds(400);
    /// <summary>接続直後の Wi-Fi Direct への昇格が失敗した時、1 回だけ再試行するまでの待ち時間。</summary>
    private static readonly TimeSpan AutoUpgradeRetryDelay = TimeSpan.FromSeconds(3);
    /// <summary>承認側 (GroupOwner) が、相手からの昇格要求を待ってから自分で昇格を始めるまでの時間 (常時高速モードのみ)。</summary>
    private static readonly TimeSpan GroupOwnerSelfUpgradeDelay = TimeSpan.FromSeconds(4);
    /// <summary>Bluetooth のまま終わった昇格から、送信前の再昇格を許すまでの時間。</summary>
    private static readonly TimeSpan UpgradeRetryCooldown = TimeSpan.FromSeconds(5);
    /// <summary>装填してから投げるまでの間、Wi-Fi Direct のアイドル ティアダウンを延ばしておく時間。</summary>
    private static readonly TimeSpan DeckHoldDuration = TimeSpan.FromSeconds(120);

    // Wi-Fi Direct への昇格を実行中の件数 (接続直後 / 再試行 / 承認側 / 装填時 / 送信前)。UI の「WFD 昇格中...」の表示に使う。
    private int _upgradingCount;
    // 直近で通知した IsLinkStabilizing の状態 (0 = false / 1 = true)。状態が変わった時だけイベントを発火する。
    private int _lastLinkStabilizing;

    /// <summary>Wi-Fi Direct への昇格の実行中かどうかが変わった (true = 始まった / false = 終わった)。スレッドプールから届く。</summary>
    public event Action<bool>? DataPathUpgradingChanged;

    /// <summary>接続直後の高速経路昇格・安定化待ちの状態が変わった (true = 昇格待機中で送信不可 / false = 送信可能または未接続)。スレッドプールから届く。</summary>
    public event Action<bool>? LinkStabilizingChanged;

    /// <summary>Wi-Fi Direct への昇格を実行中か (接続チップの「WFD 昇格中...」用)。</summary>
    public bool IsDataPathUpgrading => Volatile.Read(ref _upgradingCount) > 0;

    /// <summary>
    /// 接続済みだが Wi-Fi Direct / LAN への昇格および安定化が進行中のため、ファイル送信を待つべき状態か。
    /// 高速経路が確立するか、初回昇格フェーズが完了 (または切断) すると false になる。
    /// </summary>
    public bool IsLinkStabilizing
    {
        get
        {
            lock (_sessionGate)
            {
                Session? session = _session;
                if (session == null || State != P2PConnectionState.Connected)
                {
                    return false;
                }

                if (session.Link is P2PLinkKind.WiFiDirect or P2PLinkKind.Lan)
                {
                    return false;
                }

                return Volatile.Read(ref _upgradingCount) > 0 ||
                       session.WfdUpgradePending ||
                       session.LanUpgradePending ||
                       !session.InitialUpgradeSettled;
            }
        }
    }

    /// <summary>接続直後に高速経路 (Wi-Fi Direct / LAN) への自動昇格を待つべき設定か。</summary>
    private bool ShouldWaitForInitialUpgrade()
    {
        bool autoWfd = _wifiDirectEnabled && _wfdIdleTeardown <= TimeSpan.Zero && IsWiFiDirectAvailable;
        return autoWfd || CanUseLanUpgrade;
    }

    /// <summary>このセッションの初回昇格フェーズが完了したことを記録し、安定化待ち状態を更新する。</summary>
    private void MarkInitialUpgradeSettled(Session session)
    {
        lock (_sessionGate)
        {
            if (ReferenceEquals(_session, session) && _session.SessionId == session.SessionId)
            {
                session.InitialUpgradeSettled = true;
            }
        }

        RefreshLinkStabilizingState();
    }

    /// <summary>IsLinkStabilizing の現在値を評価し、前回通知から変化があれば LinkStabilizingChanged を発火する。</summary>
    private void RefreshLinkStabilizingState()
    {
        int current = IsLinkStabilizing ? 1 : 0;
        if (Interlocked.Exchange(ref _lastLinkStabilizing, current) != current)
        {
            LinkStabilizingChanged?.Invoke(current != 0);
        }
    }

    private void NotifyUpgradeStarted()
    {
        if (Interlocked.Increment(ref _upgradingCount) == 1)
        {
            DataPathUpgradingChanged?.Invoke(true);
        }

        RefreshLinkStabilizingState();
    }

    private void NotifyUpgradeEnded()
    {
        int remaining = Interlocked.Decrement(ref _upgradingCount);
        if (remaining < 0)
        {
            Interlocked.Exchange(ref _upgradingCount, 0);
            remaining = 0;
        }

        if (remaining == 0)
        {
            DataPathUpgradingChanged?.Invoke(false);
        }

        RefreshLinkStabilizingState();
    }

    /// <summary>
    /// Stage 1 (要求側): 整定時間を置いてから LAN / Wi-Fi Direct への昇格を始め、常時高速モードで Wi-Fi Direct に失敗した時は 1 回だけ再試行する。
    /// </summary>
    private async Task AutoUpgradeAfterConnectAsync(Session session)
    {
        CancellationToken token = session.Cts.Token;
        try
        {
            await Task.Delay(ConnectSettleDelay, token).ConfigureAwait(false);
            if (!IsBluetoothConnected(session))
            {
                return;
            }

            await UpgradeDataPathAsync(session).ConfigureAwait(false);
            if (!ShouldRetryConnectUpgrade(session))
            {
                return;
            }

            ReportDiagnostic($"[ INFO ] DATA PATH Wi-Fi Direct failed right after connecting ({session.LastWiFiDirectFailure}), retrying once in {FormatDuration(AutoUpgradeRetryDelay)}");
            await Task.Delay(AutoUpgradeRetryDelay, token).ConfigureAwait(false);
            if (!ShouldRetryConnectUpgrade(session))
            {
                return;
            }

            await RunWiFiDirectUpgradeAsync(session, "retry after connect").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // セッション終了。
        }
        finally
        {
            MarkInitialUpgradeSettled(session);
        }
    }

    /// <summary>接続直後の昇格を再試行するべきか: 常時高速モードで、まだ Bluetooth のまま、切り替えが進行中でなく、一時的な失敗だった。</summary>
    private bool ShouldRetryConnectUpgrade(Session session)
    {
        return _wifiDirectEnabled &&
               _wfdIdleTeardown <= TimeSpan.Zero &&
               IsWiFiDirectAvailable &&
               session.LastWiFiDirectFailure != null &&
               !session.LastWiFiDirectPeerFirewallBlocked &&
               IsBluetoothConnected(session) &&
               !IsDataPathSwitching(session);
    }

    /// <summary>
    /// Stage 1 (承認側): 常時高速モードで、GroupOwnerSelfUpgradeDelay の間に相手から Wi-Fi Direct の昇格要求が 1 度も来ず、
    /// まだ Bluetooth のままなら、自分から昇格を始める。
    /// </summary>
    private async Task GroupOwnerSelfUpgradeAsync(Session session)
    {
        if (!_wifiDirectEnabled || _wfdIdleTeardown > TimeSpan.Zero)
        {
            MarkInitialUpgradeSettled(session);
            return;
        }

        try
        {
            await Task.Delay(GroupOwnerSelfUpgradeDelay, session.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            MarkInitialUpgradeSettled(session);
            return;
        }

        bool requestSeen;
        lock (_sessionGate)
        {
            requestSeen = session.WfdUpgradeGeneration > 0;
        }

        if (requestSeen || !IsWiFiDirectAvailable || !IsBluetoothConnected(session) || IsDataPathSwitching(session))
        {
            MarkInitialUpgradeSettled(session);
            return;
        }

        try
        {
            ReportDiagnostic($"[ INFO ] DATA PATH no Wi-Fi Direct request from {session.PeerName} within {FormatDuration(GroupOwnerSelfUpgradeDelay)}, upgrading from this side");
            await RunWiFiDirectUpgradeAsync(session, "group owner self upgrade").ConfigureAwait(false);
        }
        finally
        {
            MarkInitialUpgradeSettled(session);
        }
    }

    /// <summary>
    /// Stage 2: THROW DECK に装填した時に呼ぶ (UI スレッドから。待たない)。estimatedBytes は装填した項目の合計サイズ (未計測なら 0)。
    /// - Wi-Fi Direct で接続中: アイドル ティアダウンを DeckHoldDuration まで延ばす。
    /// - Bluetooth で接続中: 送信前の昇格の条件 (wifi_direct_min_file_bytes / Bluetooth での見込み時間) に当たれば、裏で昇格を始める。
    /// </summary>
    public void WarmupWiFiDirectForDeck(long estimatedBytes)
    {
        Session? session = GetConnectedSession();
        if (session == null || !_wifiDirectEnabled)
        {
            return;
        }

        P2PLinkKind link;
        lock (_sessionGate)
        {
            session.WfdHoldUntilTicks = DateTime.UtcNow.Add(DeckHoldDuration).Ticks;
            link = session.Link;
        }

        if (link == P2PLinkKind.WiFiDirect)
        {
            ArmWfdIdleTeardown(session);
            if (_wfdIdleTeardown > TimeSpan.Zero)
            {
                ReportDiagnostic($"[ INFO ] ROUTE deck loaded, keeping WIFI-DIRECT for {FormatDuration(DeckHoldDuration)}");
            }

            return;
        }

        if (link != P2PLinkKind.Bluetooth || !IsWiFiDirectAvailable || estimatedBytes <= 0 || !WantsWiFiDirectFor(estimatedBytes))
        {
            return;
        }

        if (IsDataPathSwitching(session))
        {
            ReportDiagnostic("[ INFO ] ROUTE deck loaded, a data path switch is already in progress");
            return;
        }

        if (!session.CanRetryUpgrade(UpgradeRetryCooldown))
        {
            ReportDiagnostic($"[ INFO ] ROUTE deck loaded, the last Wi-Fi Direct attempt ended less than {FormatDuration(UpgradeRetryCooldown)} ago; upgrading when sending");
            return;
        }

        ReportDiagnostic($"[ INFO ] ROUTE deck loaded ({FormatBytes(estimatedBytes)}), pre-upgrading to WIFI-DIRECT before the throw");
        Observe(DeckPreUpgradeAsync(session));
    }

    /// <summary>
    /// 装填時の事前昇格。接続した直後の装填 (先に装填してから接続した等) では、接続直後の昇格 (整定時間の後に始まる) と
    /// 取り合わないよう、整定時間より少し長く置いてから、まだ誰も切り替えを始めていない時だけ昇格する。
    /// </summary>
    private async Task DeckPreUpgradeAsync(Session session)
    {
        try
        {
            await Task.Delay(ConnectSettleDelay + ConnectSettleDelay, session.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!IsBluetoothConnected(session) || IsDataPathSwitching(session))
        {
            return;
        }

        await RunWiFiDirectUpgradeAsync(session, "deck pre-upgrade").ConfigureAwait(false);
    }

    /// <summary>wifi_direct_min_file_bytes (0 以下は「サイズの条件を使わない」)。</summary>
    private static long ResolveWfdMinFileBytes(NetworkSettings settings)
    {
        return settings.WifiDirectMinFileBytes > 0 ? settings.WifiDirectMinFileBytes : 0;
    }

    /// <summary>wifi_direct_idle_teardown_seconds (0 以下 / 不正値は常時維持 = TimeSpan.Zero。正の値は 5 秒以上)。</summary>
    private static TimeSpan ResolveWfdIdleTeardown(NetworkSettings settings)
    {
        return double.IsFinite(settings.WifiDirectIdleTeardownSeconds) && settings.WifiDirectIdleTeardownSeconds > 0
            ? TimeSpan.FromSeconds(Math.Max(5.0, settings.WifiDirectIdleTeardownSeconds))
            : TimeSpan.Zero;
    }

    /// <summary>
    /// 設定画面の [ 保存 ] で通信経路のモード (wifi_direct_enabled / wifi_direct_min_file_bytes / wifi_direct_idle_teardown_seconds /
    /// allow_lan_path / transfer_speed_mode) を再起動なしで反映する (UI スレッドから呼ぶ。待たない)。
    /// - allow_lan_path を切り替えた場合、UDP 50057 探索を裏で開始 / 停止する。LAN 接続中に OFF にした場合は Bluetooth へ切り戻し、
    ///   高速モードなら Wi-Fi Direct へ再昇格する。ON にした場合は Bluetooth 接続中なら LAN 優先で昇格を試す。
    /// - 接続中のデータ待ち受けソケット (DataListener) の送受信バッファも最新の転送速度モード (Stable10M / Turbo20M) に更新する。
    /// </summary>
    public void ApplyRouteSettings(NetworkSettings settings)
    {
        bool enabled = settings.WifiDirectEnabled;
        bool wasEnabled = _wifiDirectEnabled;
        bool allowLan = settings.AllowLanPath;
        bool wasLan = _allowLanPath;
        bool wasLanUpgrade = CanUseLanUpgrade;
        _wifiDirectEnabled = enabled;
        _allowLanPath = allowLan;
        _smartLanProbeEnabled = settings.SmartLanProbeEnabled;
        _lanProbeTimeout = ResolveLanProbeTimeout(settings);
        _wfdMinFileBytes = ResolveWfdMinFileBytes(settings);
        _wfdIdleTeardown = ResolveWfdIdleTeardown(settings);
        if (enabled != wasEnabled)
        {
            // 起動時に設定で無効だった場合の -1 (非対応扱い) を解き、実際の可否は次の Publisher の起動 / 接続で判断する。
            Volatile.Write(ref _wfdSupport, enabled ? 1 : -1);
        }

        if (_started && !_disposed && allowLan != wasLan)
        {
            // StopUdpDiscovery は待機を伴うため、UI スレッドを止めずに _discoveryPauseGate で排他して切り替える。
            Observe(Task.Run(() =>
            {
                lock (_discoveryPauseGate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (_allowLanPath)
                    {
                        if (!_discoveryPaused && _discoverySocket == null)
                        {
                            StartUdpDiscovery();
                        }
                    }
                    else
                    {
                        StopUdpDiscovery();
                        // UDP 探索を止めたため、既存ピアのタイムアウト消去用タイマーを再装填する。
                        ArmPruneTimer();
                    }
                }
            }));
        }

        string lanText = allowLan ? " + LAN preferred (WFD fallback)" : " (Wi-Fi Direct primary)";
        string mode = !enabled
            ? "bluetooth-only" + (allowLan ? " + LAN" : "")
            : _wfdIdleTeardown > TimeSpan.Zero
                ? $"power-save (>= {FormatBytes(_wfdMinFileBytes)}, released after {FormatDuration(_wfdIdleTeardown)} idle)" + lanText
                : (TransferSpeedModes.IsTurbo(settings.TransferSpeedMode) ? "turbo" : "stable") + lanText;
        ReportDiagnostic("[ OK ] ROUTE mode applied: " + mode);

        Session? session = GetConnectedSession();
        if (session == null)
        {
            return;
        }

        // 接続中のデータ待ち受けソケットの送受信バッファも最新モード (Stable 4MB / Turbo 8MB) へ追従させる。
        TcpListener? listener = session.DataListener;
        if (listener != null)
        {
            try
            {
                int bufferSize = CurrentSocketBufferSize;
                listener.Server.ReceiveBufferSize = bufferSize;
                listener.Server.SendBufferSize = bufferSize;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // 既に閉じている場合は無視する。
            }
        }

        P2PLinkKind link;
        lock (_sessionGate)
        {
            link = session.Link;
            if (link == P2PLinkKind.WiFiDirect && enabled && _wfdIdleTeardown <= TimeSpan.Zero)
            {
                // 常時維持へ: 掛かっているアイドル ティアダウンを止める。
                session.WfdIdleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        if (CanUseLanUpgrade && !wasLanUpgrade)
        {
            session.LanPathRuledOut = false;
        }

        if (link == P2PLinkKind.Lan)
        {
            if (!CanUseLanUpgrade)
            {
                TryFallBackToBluetooth(session, null, "LAN path disabled in settings");
                if (IsFastRouteMode && IsWiFiDirectAvailable && !IsDataPathSwitching(session))
                {
                    Observe(RunWiFiDirectUpgradeAsync(session, "LAN path disabled"));
                }
            }

            return;
        }

        if (link == P2PLinkKind.WiFiDirect)
        {
            if (!enabled)
            {
                TryFallBackToBluetooth(session, null, "Wi-Fi Direct disabled in settings");
            }
            else if (_wfdIdleTeardown > TimeSpan.Zero)
            {
                ArmWfdIdleTeardown(session);
            }

            return;
        }

        if (link == P2PLinkKind.Bluetooth && !IsDataPathSwitching(session) &&
            ((IsFastRouteMode && IsWiFiDirectAvailable) || (allowLan && !wasLan)))
        {
            Observe(RunWiFiDirectUpgradeAsync(session, allowLan && !wasLan ? "LAN path enabled" : "route mode changed"));
        }
    }

    /// <summary>送信前に Wi-Fi Direct へ昇格する条件 (PrepareRouteForLargeTransferAsync と同じ: サイズ または Bluetooth での見込み時間)。</summary>
    private bool WantsWiFiDirectFor(long size)
    {
        TimeSpan estimate = TimeSpan.FromSeconds(Math.Max(0, size) / BluetoothRateEstimate);
        bool bySize = _wfdMinFileBytes > 0 && size >= _wfdMinFileBytes;
        bool byTime = _wfdLargeTransferThreshold > TimeSpan.Zero && estimate >= _wfdLargeTransferThreshold;
        return bySize || byTime;
    }

    /// <summary>
    /// Wi-Fi Direct への昇格を 1 回試す (別の切り替えが進行中なら何もしない)。Bluetooth のまま終わった場合は理由を記録し、PATH 行を更新する。
    /// 昇格できたら true。
    /// </summary>
    private async Task<bool> RunWiFiDirectUpgradeAsync(Session session, string reason)
    {
        if (!session.TryBeginUpgrade())
        {
            return false;
        }

        NotifyUpgradeStarted();
        var report = new DataPathReport();
        bool upgraded = false;
        try
        {
            // LAN TCP (同じルーター) が使えるなら Wi-Fi Direct より先に試す (TryReupgradeToLanAsync)。
            upgraded = await TryReupgradeToLanAsync(session, report).ConfigureAwait(false) ||
                       await TryUpgradeToWiFiDirectAsync(session, report).ConfigureAwait(false);
            if (!upgraded)
            {
                session.LastWiFiDirectFailure = report.WiFiDirect;
                session.LastWiFiDirectPeerFirewallBlocked = report.PeerFirewallBlocked;
            }
        }
        catch (OperationCanceledException)
        {
            // セッション終了 / 相手の要求を受けて承認側に回った。
        }
        finally
        {
            session.EndUpgrade();
            NotifyUpgradeEnded();
        }

        if (!upgraded && !report.YieldedToPeer && IsBluetoothConnected(session))
        {
            string summary = $"BLUETOOTH RFCOMM (Wi-Fi Direct {reason}: {report.WiFiDirect})";
            ReportDiagnostic("[ INFO ] DATA PATH " + summary);
            SetDataPath(summary);
        }

        return upgraded;
    }
}
