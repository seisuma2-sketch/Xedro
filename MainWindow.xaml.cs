using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace _1210M14R10;

public partial class MainWindow : Window
{
    private const int EventLogCapacity = 8;
    private static readonly TimeSpan PowerSampleInterval = TimeSpan.FromSeconds(5);

    private readonly AppSettings _settings;
    private readonly PowerMonitor _powerMonitor;
    private readonly SystemHookWatcher _hookWatcher = new();
    private readonly P2PNetworkEngine _p2p;
    private readonly VisionEngineHost _vision;
    private readonly TimeSpan _autoWakeDuration;
    private readonly List<PeerInfo> _peers = new();
    // ピア一覧の表示行 (接続状態に応じたボタン表記と発光色を持つ)。状態が変わった行だけ差し替える。
    private readonly ObservableCollection<PeerRow> _peerRows = new();
    private readonly Queue<string> _eventLines = new(EventLogCapacity);
    private readonly StringBuilder _eventBuilder = new(512);
    // D-04: EVENTS 欄の表示の更新は、続けて届いたイベントをまとめて 1 回だけ行う (UI スレッドが空いた時に Background 優先度で反映)。
    private bool _eventLogFlushPosted;
    private Action? _flushEventLogAction;
    private readonly Queue<P2PApprovalRequest> _approvalQueue = new();
    private P2PApprovalRequest? _shownApproval;
    /// <summary>承認バーが見切れる時に上へずらす量 (KeepApprovalPanelVisible)。</summary>
    private TranslateTransform? _approvalShift;
    /// <summary>見切れた承認バーを上へずらす時、見える範囲 (ステータス欄 / モニターの作業領域) の下端から空ける余白。</summary>
    private const double ApprovalOverflowMargin = 8.0;
    /// <summary>
    /// 上端まで上げても承認バーが収まらないため詳細 (ファイル名 / サイズ等) を畳んだ時の、畳む前の詳細の高さ (畳んでいなければ 0)。
    /// 収まる余裕が戻った時だけ再表示する (畳む / 戻すを繰り返さない)。
    /// </summary>
    private double _approvalDetailFoldedHeight;
    private bool _servicesStarted;

    public MainWindow()
    {
        InitializeComponent();
        _settings = App.Settings;
        _powerMonitor = new PowerMonitor(_settings.Power);
        _powerMonitor.SetActiveFps(_settings.Vision.ActiveFps);
        _p2p = new P2PNetworkEngine(_settings.Network);
        _vision = new VisionEngineHost(_settings);
        _autoWakeDuration = TimeSpan.FromSeconds(_settings.Vision.AutoWakeSeconds > 0 ? _settings.Vision.AutoWakeSeconds : 12.0);
        PeerList.ItemsSource = _peerRows;
        // MiniCapsule のクイックピア接続リストも同じ表示行を使う (接続状態に応じたボタン表記と発光色)。
        CapsulePeerList.ItemsSource = _peerRows;
        EngineText.Text = "エンジン [ WAIT ]";
        CameraText.Text = "停止中";
        VersionText.Text = $"{_settings.Application.Name}  v{AppVersion.Current}  [{AppEdition.DisplayName}]";
        ApplyEditionUiLayout();
        ApplyTitleBarButtonsVisibility();
        InitializeTitleBarButtonReordering();
        // カプセル / オーブ / リキッド波形のカラーテーマ (ui.capsule_theme) を適用する。
        InitializeCapsuleTheme();
        // 送受信中のオーブの 1 等星の呼吸と、ゴースト表示の光量 (アクティブ化の変化) をつなぐ。
        InitializeOrbSupport();
        // オーブの PC バイタル連動: 今の電源の状態を 1 回だけ読む (以後は電源の通知の時だけ)。
        InitializeOrbVitals();
        // オート変換の古い出力 (24 時間より前) を裏で片付ける。
        PurgeAutoActionOutputs();
        RadarStatusText.Text = RadarSleepText;
        LinkText.Text = "状態: " + FormatState(_p2p.State);
        TransferText.Text = TransferIdleText;
        BtText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "BT", "Bluetooth");
        TcpText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "TCP", "通信ポート");
        UdpText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "UDP", "LAN探索");
        BleText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "BLE", "近接探索");
        NicText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "NIC", "ネットワーク");
        StatusBarText.Text = "[ WAIT ] Initializing";
        FpsText.Text = "--";
        FpsTargetText.Text = FormatFpsTarget();
        UpdateDeckStatus();

        PrepareStartupLaunch();
        if (Application.Current != null)
        {
            Application.Current.SessionEnding += OnSessionEnding;
        }
        IsVisibleChanged += (_, _) => OnWindowVisibilityChanged();
        StateChanged += (_, _) => OnWindowVisibilityChanged();
        StateChanged += (_, _) => UpdateMaximizedChrome();
        // ホットキー (ui.toggle_hotkey) で出したコンパクト表示は、他のウィンドウへ移るまで自動格納しない。
        Deactivated += (_, _) => ReleaseUiHotkeyRevealHold();
        // ウィンドウを動かして下端が画面外 / タスクバーの裏へ出た時も、承認待ちなら [ 承認 ] [ 拒否 ] を見える位置へ上げ直す。
        LocationChanged += (_, _) =>
        {
            if (ApprovalPanel.Visibility == Visibility.Visible)
            {
                KeepApprovalPanelVisible();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        InstallDisplayChangeHook();
        // 元の拡張スタイルを、WM_STYLECHANGING で拡張スタイルを書き換えるフック (CaptionButtonWndProc) より先に記憶する。
        InstallVirtualDesktopSupport();
        InstallTrayIcon();
        InstallCaptionButtonSuppression();
        StartServices();
        InstallPowerNotifications();
        InstallClipboardHotkey();
        InstallHandoffHotkey();
        InstallUiToggleHotkey();
        InitializeTransferHistory();
        InitializeDropShelf();
        InitializeSharedBox();
        StartWindowsIntegration();
        // 右クリック メニュー (Win32 のポップアップ) を Windows のダーク テーマで描かせる。
        ApplyDarkMenuTheme();
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        // PC のシャットダウン / ログオフ時に、現在の形 (オーブ / カプセル等) を確実に保存する。
        SaveLastExitMode();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (Application.Current != null)
        {
            Application.Current.SessionEnding -= OnSessionEnding;
        }

        SaveLastExitMode();
        _vision.FrameReceived -= OnVisionFrame;
        _vision.GestureTriggered -= OnVisionGesture;
        _vision.StateChanged -= OnVisionStateChanged;
        _vision.QualityChanged -= OnVisionQualityChanged;
        _vision.Diagnostic -= AppendEvent;
        _vision.Dispose();
        _powerMonitor.SampleTaken -= OnPowerSampleTaken;
        _powerMonitor.Dispose();
        StopClipboardApplyRetry();
        DismissLinkStabilizingWindow();
        RemovePowerNotifications();
        RemoveClipboardHotkey();
        DisposeHandoff();
        RemoveUiToggleHotkey();
        DisposeTransferHistory();
        DisposeDropShelf();
        DisposeSharedBox();
        DisposeEdgeWarp();
        StopWindowsIntegration();
        DisposeBroadcast();
        DisposeAutoHide();
        DisposeDisplayChangeSupport();
        DisposeOrbSupport();
        DisposeOrbVitals();
        DisposeCpuAura();
        DisposeRecentStack();
        DisposeScreenshotWatch();
        DisposeVirtualDesktopSupport();
        CloseSecondaryEdgeSensors();
        _hookWatcher.Dispose();
        _p2p.Dispose();
        // 終了処理の最後に依頼する (Update.exe はこのプロセスの終了を待ってから適用する)。
        FinishUpdateOnExit();
        RemoveTrayIcon();
        base.OnClosed(e);
    }

    private void StartServices()
    {
        if (_servicesStarted)
        {
            return;
        }

        _servicesStarted = true;
        ShowEcoQosStatus(App.EcoQosStatus);
        if (App.PowerOverlayRestoreMessage != null)
        {
            AppendEvent(App.PowerOverlayRestoreMessage);
        }

        _hookWatcher.PhotoOpened += OnPhotoOpened;
        // クリップボードはオンデマンド送信だけ: 常時同期 (FeatureFlags.EnableClipboardAutoSync) をしない間はコピーの通知を購読しない。
        if (FeatureFlags.EnableClipboardAutoSync)
        {
            _hookWatcher.ClipboardChanged += OnClipboardChanged;
        }

        _hookWatcher.CopilotKeyPressed += OnCopilotKeyPressed;
        _hookWatcher.VirtualDesktopSwitched += OnVirtualDesktopSwitched;
        _hookWatcher.ForegroundChanged += OnForegroundWindowChanged;
        _hookWatcher.AlternateHudKeysEnabled = _settings.Hook.AlternateHudKeysEnabled;
        _hookWatcher.PhotoAutoLoadEnabled = _settings.Hook.PhotoAutoLoadEnabled;
        _hookWatcher.PhotoDwell = double.IsFinite(_settings.Hook.PhotoDwellSeconds) && _settings.Hook.PhotoDwellSeconds > 0
            ? TimeSpan.FromSeconds(_settings.Hook.PhotoDwellSeconds)
            : TimeSpan.Zero;
        // スクショ即装填: ON の間だけコピーの通知を受ける (Start の前に購読と監視の要否を決める)。
        InitializeScreenshotWatch();
        _hookWatcher.Start();
        UpdateHookStatusText();
        _p2p.ClipboardShareEnabled = IsClipboardShareEnabled;
        _hookWatcher.ClipboardShareEnabled = IsClipboardShareEnabled;
        ApplyClipboardShareAvailability();

        _p2p.PreferredNicChanged += nic => Dispatcher.InvokeAsync(() => ShowNic(nic));
        _p2p.BleStatusChanged += status => Dispatcher.InvokeAsync(() => UpdateBleStatusText(status));
        _p2p.PeerUpdated += peer => Dispatcher.InvokeAsync(() => UpsertPeer(peer));
        _p2p.PeerLost += peer => Dispatcher.InvokeAsync(() => RemovePeer(peer));
        _p2p.DiagnosticMessage += message => Dispatcher.InvokeAsync(() => AppendEvent(message));
        _p2p.ConnectionStateChanged += (state, peer) => Dispatcher.InvokeAsync(() => OnLinkStateChanged(state, peer));
        _p2p.ApprovalRequested += request => Dispatcher.InvokeAsync(() => EnqueueApproval(request));
        _p2p.PairingVerificationCode += (peer, code) => Dispatcher.InvokeAsync(() => ShowPairingVerificationCode(peer, code));
        _p2p.FileReceived += args => Dispatcher.InvokeAsync(() => OnP2PFileReceived(args));
        _p2p.TransferProgressChanged += progress => Dispatcher.InvokeAsync(() => ShowTransfer(progress));
        _p2p.ClipboardReceived += data => Dispatcher.InvokeAsync(() => ApplyRemoteClipboard(data));
        _p2p.HandoffReceived += data => Dispatcher.InvokeAsync(() => OnP2PHandoffReceived(data));

        _p2p.HotSyncCompared += differences => Dispatcher.InvokeAsync(() => OnHotSyncCompared(differences));
        _p2p.HotSyncApplied += fileName => Dispatcher.InvokeAsync(() => OnHotSyncApplied(fileName));
        _p2p.BluetoothStatusChanged += status => Dispatcher.InvokeAsync(() => UpdateBtStatusText(status));
        _p2p.DataPathChanged += path => Dispatcher.InvokeAsync(() => ShowDataPath(path));
        // Wi-Fi Direct への昇格の開始 / 終了: カプセルの接続チップに「WFD 昇格中...」を出す / 戻す (状態が変わった時だけ)。
        _p2p.DataPathUpgradingChanged += _ => Dispatcher.InvokeAsync(UpdateCapsule);
        _p2p.LinkStabilizingChanged += _ => Dispatcher.InvokeAsync(SyncLinkStabilizingUi);
        _p2p.PeerSwitchingChanged += (_, _) => Dispatcher.InvokeAsync(SyncLinkStabilizingUi);
        _p2p.TransferFinished += result => Dispatcher.InvokeAsync(() => OnTransferFinished(result));
        _p2p.LargeTransferSwitching += detail => Dispatcher.InvokeAsync(() =>
        {
            _routeSwitchDetail = detail;
            UpdateDeckStatus();
        });
        _p2p.LocalFirewallBlocking += (message, requested) => Dispatcher.InvokeAsync(() => ShowLocalFirewallWarning(message, requested));
        // 受信ファイルの保存先 (receive.save_directory) を受信の待ち受けより先に決める。写真フォルダも先に作っておく。
        ApplyReceiveDirectorySetting();
        ApplyPhotoDirectorySetting();
        // ブロードキャスト送信モードなら、エンジンの開始 (最初の発見での自動リンク) より前に自動リンクを止める。
        InitializeBroadcastMode();
        _p2p.Start();
        UpdateBleStatusText(_p2p.BleStatus);
        UpdateBtStatusText(_p2p.BluetoothStatus);
        ShowDataPath(_p2p.DataPathStatus);
        UpdateUdpTcpStatusText();

        _vision.FrameReceived += OnVisionFrame;
        _vision.GestureTriggered += OnVisionGesture;
        _vision.StateChanged += OnVisionStateChanged;
        _vision.QualityChanged += OnVisionQualityChanged;
        _vision.Diagnostic += AppendEvent;
        if (AppEdition.ShouldStartVision(AppEdition.Current, _settings.Vision.Enabled))
        {
            _vision.Start();
            InitializeGestureMode();
        }
        else
        {
            ApplyVisionDisabledVisuals();
            AppendEvent(AppEdition.IsGestureEdition
                ? "[ INFO ] VISION disabled (settings.vision.enabled = false) - Python not started"
                : "[ INFO ] Standard Edition - camera and gesture engine disabled");
        }

        UpdateEdgeWarpHookState();
        SyncLinkStabilizingUi();

        _powerMonitor.SampleTaken += OnPowerSampleTaken;
        UpdateAppPowerState();
        ApplyPowerSample(_powerMonitor.Sample());
        UpdatePowerPolling();
        _powerMonitor.StartLogging();
        if (_powerMonitor.IsLogging)
        {
            AppendEvent("[ OK ] POWER LOG " + Path.GetFileName(_powerMonitor.LogPath));
        }

        UpdatePeerPlaceholder();
        RefreshCompactViews();
        if (_broadcastMode)
        {
            RefreshBroadcastVisuals();
        }

        AppendEvent("[ OK ] SYSTEM ONLINE (" + AppEdition.DisplayName + ")");
        StatusBarText.Text = AppEdition.IsGestureEdition
            ? "[ OK ] Standby  -  event driven, camera released"
            : "[ OK ] Standby  -  event driven";
        StartUpdateCheck();
    }

    // ==================================================================
    // 詳細表示言語 (送信デッキ / イベント / システム稼働ステータス)
    // ==================================================================

    private LocalNic? _lastPreferredNic;
    private string _lastBleStatus = string.Empty;
    private string _lastBtStatus = string.Empty;

    private string DetailLanguageMode => DetailDisplayLanguages.Normalize(_settings.Ui.DetailDisplayLanguage);

    private void UpdateHookStatusText()
    {
        HookText.Text = DetailLanguageFormatter.FormatHook(
            DetailLanguageMode,
            _hookWatcher.IsForegroundHookActive,
            FeatureFlags.EnableClipboardAutoSync,
            _hookWatcher.IsClipboardListenerActive,
            _hookWatcher.IsKeyboardHookActive);
    }

    private void UpdateBleStatusText(string status)
    {
        _lastBleStatus = status ?? string.Empty;
        BleText.Text = DetailLanguageFormatter.FormatBle(DetailLanguageMode, _lastBleStatus);
    }

    private void UpdateBtStatusText(string status)
    {
        _lastBtStatus = status ?? string.Empty;
        BtText.Text = DetailLanguageFormatter.FormatBt(DetailLanguageMode, _lastBtStatus);
    }

    private void UpdateUdpTcpStatusText()
    {
        UdpText.Text = DetailLanguageFormatter.FormatUdp(
            DetailLanguageMode,
            _p2p.IsLanPathAllowed,
            _p2p.IsUdpDiscoveryActive,
            P2PNetworkEngine.DiscoveryPort);
        TcpText.Text = DetailLanguageFormatter.FormatTcp(
            DetailLanguageMode,
            _p2p.IsControlListenerActive,
            _p2p.ControlPort,
            _p2p.DataPort);
    }

    /// <summary>表示言語設定の変更時に、送信デッキ・イベントログ・システム稼働ステータスを一括で再描画する。</summary>
    private void RefreshDetailLanguageUi()
    {
        ShowEcoQosStatus(App.EcoQosStatus);
        if (_servicesStarted)
        {
            UpdateHookStatusText();
            ShowNic(_lastPreferredNic);
            UpdateBleStatusText(_lastBleStatus);
            UpdateBtStatusText(_lastBtStatus);
            UpdateUdpTcpStatusText();
        }
        else
        {
            BtText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "BT", "Bluetooth");
            TcpText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "TCP", "通信ポート");
            UdpText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "UDP", "LAN探索");
            BleText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "BLE", "近接探索");
            NicText.Text = DetailLanguageFormatter.FormatStatusWait(DetailLanguageMode, "NIC", "ネットワーク");
        }

        UpdateDeckStatus();
        FlushEventLog();
    }

    // ==================================================================
    // EcoQoS / Power
    // ==================================================================

    private void ShowEcoQosStatus(EcoQosResult status)
    {
        EcoQosText.Text = DetailLanguageFormatter.FormatEcoQos(DetailLanguageMode, status);
        AffinityText.Text = DetailLanguageFormatter.FormatAffinity(DetailLanguageMode, status);
    }

    private void UpdatePowerPolling()
    {
        if (!_servicesStarted)
        {
            return;
        }

        // 画面に計器が表示されている間だけ計測する。最小化 / 非表示 / TopEdgeSensor 中 / 画面 OFF 中はタイマーを完全停止する。
        if (IsVisible && WindowState != WindowState.Minimized && _uiMode is not (UiMode.TopEdgeSensor or UiMode.FloatingOrb) && !_displayOff)
        {
            _powerMonitor.Start(PowerSampleInterval);
        }
        else
        {
            _powerMonitor.Stop();
        }
    }

    private void OnPowerSampleTaken(PowerSample sample)
    {
        Dispatcher.InvokeAsync(() => ApplyPowerSample(sample));
    }

    private void ApplyPowerSample(PowerSample sample)
    {
        // ビジョンと電力のミニブロック: ラベル + 大きな数値。細かい値 (mWh / 充放電 / CPU) は下の等幅の詳細行に出す。
        PowerSourceText.Text = sample.AcOnline ? "[ AC ] 電源につないでいます" : "[ BAT ] バッテリー駆動";

        if (sample.BatteryPresent)
        {
            BatteryText.Text = sample.BatteryPercent >= 0
                ? sample.BatteryPercent.ToString("0", CultureInfo.InvariantCulture) + " %"
                : "- %";
            DischargeText.Text = sample.RateKnown
                ? $"RATE {sample.RateMilliwatts / 1000.0,7:+0.000;-0.000;0.000} W" + (sample.Charging ? "  CHARGING" : sample.Discharging ? "  DISCHARGING" : "") +
                  $"  {sample.RemainingCapacityMWh} / {sample.MaxCapacityMWh} mWh"
                : $"RATE -- W  {sample.RemainingCapacityMWh} / {sample.MaxCapacityMWh} mWh";
        }
        else
        {
            BatteryText.Text = "なし";
            DischargeText.Text = "RATE -- W  (バッテリーなし)";
        }

        CpuText.Text = sample.EngineCpuKnown
            ? $"CPU  {sample.ProcessCpuPercent,6:0.00} % C#  {sample.EngineCpuPercent,6:0.00} % PY"
            : $"CPU  {sample.ProcessCpuPercent,6:0.00} % C#      -- % PY";
        AppPowerMetricText.Text = sample.EstimatedAppWatts.ToString("0.000", CultureInfo.InvariantCulture) + " W";
        AppPowerText.Text = FormatAppPowerState(sample.AppState);
        CapsulePowerText.Text = sample.EstimatedAppWatts.ToString("0.00", CultureInfo.InvariantCulture) + "W";
        EnforceGestureModeBatteryGuard(sample);
    }

    private void OnWindowVisibilityChanged()
    {
        if (!_autoHidden && WindowState == WindowState.Minimized && _uiMode is UiMode.FloatingOrb or UiMode.MiniCapsule or UiMode.ThreeRingHud)
        {
            // コンパクト表示中はタスクバーに出ないため、Win+D 等で最小化された場合も消えたままにならないよう戻す。
            WindowState = WindowState.Normal;
            ApplyWindowZOrder();
        }

        UpdatePowerPolling();
        UpdateAppPowerState();
    }

    /// <summary>
    /// 電力推定の動作状態を決める: カメラ稼働 = ACTIVE、カメラ休止中は表示モード
    /// (FULL / THREE_RING_HUD / MINI_CAPSULE / EDGE_SENSOR)、最小化 / 非表示 = SLEEP。
    /// </summary>
    private void UpdateAppPowerState()
    {
        AppPowerState state;
        if (_vision.State == VisionEngineState.Awake)
        {
            state = AppPowerState.Active;
        }
        else if ((!IsVisible && !_autoHidden) || WindowState == WindowState.Minimized)
        {
            state = AppPowerState.Sleep;
        }
        else
        {
            state = _uiMode switch
            {
                UiMode.ThreeRingHud => AppPowerState.ThreeRingHud,
                UiMode.MiniCapsule => AppPowerState.MiniCapsule,
                UiMode.TopEdgeSensor or UiMode.FloatingOrb => AppPowerState.EdgeSensor,
                _ => AppPowerState.Full,
            };
        }

        _powerMonitor.SetAppState(state, state == AppPowerState.Active && _shownFps > 0 ? _shownFps : 0.0);
    }

    private static string FormatAppPowerState(AppPowerState state) => state switch
    {
        AppPowerState.Active => "カメラ認識中",
        AppPowerState.Full => "フル表示",
        AppPowerState.ThreeRingHud => AppEdition.IsGestureEdition ? "3連リング表示" : "リングHUD表示",
        AppPowerState.MiniCapsule => "ミニカプセル表示",
        AppPowerState.EdgeSensor => "格納中 / オーブ",
        _ => "スリープ",
    };

    /// <summary>レーダーの右上: カメラ休止中 / 探索中の表示。</summary>
    private const string RadarSleepText = "○ 手なし  /  カメラ休止中";
    private const string RadarSearchingText = "○ 手なし  /  手を探しています";
    /// <summary>接続・ピアのブロックの転送の行 (待機中)。</summary>
    private const string TransferIdleText = "転送: ○ 待機中";

    /// <summary>認識の速さのミニブロックの補足 (目標の FPS)。</summary>
    private string FormatFpsTarget() => "目標 " + _settings.Vision.ActiveFps.ToString("0.0", CultureInfo.InvariantCulture) + " fps";

    // ==================================================================
    // Network
    // ==================================================================

    /// <summary>物理 LAN (Wi-Fi / Ethernet) の IPv4 を主表示し、Wi-Fi Direct が有効なら併記する。</summary>
    private void ShowNic(LocalNic? preferred)
    {
        _lastPreferredNic = preferred;
        NicText.Text = DetailLanguageFormatter.FormatNic(DetailLanguageMode, _p2p.LanNic, preferred, FormatNicKind);
    }

    private void UpsertPeer(PeerInfo peer)
    {
        for (int i = 0; i < _peers.Count; i++)
        {
            if (string.Equals(_peers[i].MachineName, peer.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                _peers[i] = peer;
                RefreshPeerRows();
                return;
            }
        }

        _peers.Add(peer);
        UpdatePeerPlaceholder();
        UpdateHudLink();
        RefreshPeerRows();
        UpdateCapsule();
        AppendEvent($"[ OK ] PEER FOUND {peer.MachineName}");
    }

    private void RemovePeer(PeerInfo peer)
    {
        for (int i = 0; i < _peers.Count; i++)
        {
            if (string.Equals(_peers[i].MachineName, peer.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                _peers.RemoveAt(i);
                UpdatePeerPlaceholder();
                UpdateHudLink();
                RefreshPeerRows();
                UpdateCapsule();
                AppendEvent($"[ INFO ] PEER LOST {peer.MachineName}");
                return;
            }
        }
    }

    /// <summary>
    /// ピア一覧の表示行を接続状態に合わせて作り直す。ボタン表記は 接続 / 要求中... / 承認待ち / 接続中... / 接続済 (角括弧なし)、
    /// 発光色は未接続 = 通常、要求中 / 承認待ち = アンバー、接続完了 = ネオンライム。内容が変わった行だけ差し替える。
    /// </summary>
    private void RefreshPeerRows()
    {
        P2PConnectionState state = _p2p.State;
        string? sessionPeer = _p2p.SessionPeerName;
        Brush normal = (Brush)FindResource("BrushText");
        Brush pending = (Brush)FindResource("BrushLinkPending");
        Brush linked = (Brush)FindResource("BrushLinked");
        for (int i = 0; i < _peers.Count; i++)
        {
            PeerInfo peer = _peers[i];
            bool isSessionPeer = sessionPeer != null && P2PNetworkEngine.IsSamePeerName(sessionPeer, peer.MachineName);
            bool showSessionState = isSessionPeer && state != P2PConnectionState.Idle;
            string text;
            Brush brush;
            string rowKey;
            bool enabled;
            if (_broadcastMode && !showSessionState)
            {
                // ブロードキャスト モード: 行のボタンは送信対象の選択 (一括送信の実行中は変えられない)。
                bool selected = _broadcastTargets.Contains(peer.MachineName);
                (text, brush) = selected ? ("● 送信対象", linked) : ("○ 対象外", normal);
                rowKey = selected ? "BrushLinked" : "BrushText";
                enabled = !IsBroadcastRunning;
            }
            else
            {
                (text, brush) = !isSessionPeer
                    ? ("接続", normal)
                    : state switch
                    {
                        P2PConnectionState.Requesting => ("要求中...", pending),
                        P2PConnectionState.WaitingApproval => ("承認待ち", pending),
                        P2PConnectionState.Connecting => ("接続中...", pending),
                        P2PConnectionState.Connected => ("接続済", linked),
                        _ => ("接続", normal),
                    };
                rowKey = ReferenceEquals(brush, linked) ? "BrushLinked" : ReferenceEquals(brush, pending) ? "BrushLinkPending" : "BrushText";

                // 別の相手と処理中の間は他のピアへの要求ボタンを無効にする。
                enabled = !_broadcastMode && (state == P2PConnectionState.Idle || isSessionPeer);
            }

            var row = new PeerRow(peer, text, enabled, brush, rowKey);
            if (i < _peerRows.Count)
            {
                if (!_peerRows[i].SameAs(row))
                {
                    _peerRows[i] = row;
                }
            }
            else
            {
                _peerRows.Add(row);
            }
        }

        while (_peerRows.Count > _peers.Count)
        {
            _peerRows.RemoveAt(_peerRows.Count - 1);
        }

        // クイックピア接続リストを開いていれば、行数に合わせてカプセルの高さと領域を合わせる。
        UpdateCapsulePeerPanel();
    }

    /// <summary>
    /// 接続状態に応じた発光表示: ウィンドウ外枠、NETWORK の大見出し、ミニカプセルのドット、エッジバー、3 連リングの LINK。
    /// 未接続 = 減光 (外枠は緑 #4D7C0F)、要求中 / 承認待ち / 接続処理中 = アンバー (#F59E0B)、接続完了 = ネオンライム (#A3E635)。
    /// </summary>
    private void ApplyLinkVisuals(P2PConnectionState state, string? peer)
    {
        string peerText = string.IsNullOrEmpty(peer) ? "" : "  " + peer;
        (string banner, string brushKey) = state switch
        {
            P2PConnectionState.Requesting => ("● 接続要求中" + peerText, "BrushLinkPending"),
            P2PConnectionState.WaitingApproval => ("● 承認待ち" + peerText, "BrushLinkPending"),
            P2PConnectionState.Connecting => ("● 接続中..." + peerText, "BrushLinkPending"),
            P2PConnectionState.Connected => ("● 接続完了 (LINKED)" + peerText, "BrushLinked"),
            _ => ("○ 未接続", "BrushTextDim"),
        };
        if (FormatBroadcastBanner() is string broadcastBanner)
        {
            // ブロードキャスト モード: 待機中は対象の台数、一括送信中は「何台目: 相手」を大見出しに出す。
            banner = broadcastBanner;
            brushKey = GetBroadcastBannerKey(state);
        }

        Brush brush = (Brush)FindResource(brushKey);
        LinkBannerText.Text = banner;
        // Full 画面の文字は UI テーマ (FullRoot のリソース) に合わせるため、リソース参照にする。
        LinkBannerText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        LinkText.SetResourceReference(TextBlock.ForegroundProperty, state == P2PConnectionState.Idle ? "BrushText" : brushKey);
        if (state == P2PConnectionState.Idle)
        {
            // 未接続の外枠はアクセント (ui.sync_ui_with_orb_color の時はテーマ色) に追従させるため、リソース参照にする。
            OuterBorder.SetResourceReference(Border.BorderBrushProperty, "BrushFrame");
        }
        else
        {
            OuterBorder.BorderBrush = brush;
        }
    }

    private void UpdatePeerPlaceholder()
    {
        NoPeerText.Visibility = _peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCapsulePeerPanel();
    }

    private static string FormatNicKind(NicKind kind) => kind switch
    {
        NicKind.WiFiDirect => "WIFI-DIRECT",
        NicKind.Wireless => "WIFI",
        NicKind.Ethernet => "ETHERNET",
        _ => "OTHER",
    };

    private static string FormatState(P2PConnectionState state) => state switch
    {
        P2PConnectionState.Idle => "○ 待機中",
        P2PConnectionState.Requesting => "● 接続を要求中",
        P2PConnectionState.WaitingApproval => "● 承認待ち",
        P2PConnectionState.Connecting => "● 接続処理中",
        P2PConnectionState.Connected => "● 接続済み",
        _ => "○ 不明",
    };

    // ==================================================================
    // P2P link / approval / transfer
    // ==================================================================

    private void OnLinkStateChanged(P2PConnectionState state, string? peer)
    {
        UpdateEdgeWarpHookState();
        SyncLinkStabilizingUi();
        // 接続中は経路 (LAN / BT) を併記する。
        string route = state == P2PConnectionState.Connected
            ? _p2p.Link switch
            {
                P2PLinkKind.Lan => "  [ LAN ]",
                P2PLinkKind.Bluetooth => "  [ BT ]",
                P2PLinkKind.WiFiDirect => "  [ WFD ]",
                _ => "",
            }
            : "";
        LinkText.Text = peer == null
            ? "状態: " + FormatState(state) + route
            : "状態: " + FormatState(state) + "  " + peer + route;

        bool connected = state == P2PConnectionState.Connected;
        // [ FILE ] / [ FOLDER ] は未接続でも THROW DECK への装填に使えるため常に有効。
        HotSyncButton.IsEnabled = connected;
        // 一括送信の実行中は、相手と相手の間 (未接続の間) も [ 切断 ] で残りを取り消せるようにする。
        DisconnectButton.IsEnabled = state != P2PConnectionState.Idle || IsBroadcastRunning;

        // 常時同期をする構成 (FeatureFlags.EnableClipboardAutoSync) の時だけ、接続中にコピーの本体を取得する。
        // オンデマンド送信は押した時に CaptureClipboardNow で読むため、ここでは取得しない。
        _hookWatcher.CaptureClipboardContent = connected && FeatureFlags.EnableClipboardAutoSync;
        ClipboardShareButton.IsEnabled = connected;
        HudClipboardButton.IsEnabled = connected;
        if (state == P2PConnectionState.Idle)
        {
            TransferText.Text = TransferIdleText;
            _receiving = false;
            UpdateHudThrow();
        }

        ApplyLinkVisuals(state, peer);
        RefreshPeerRows();
        if (connected)
        {
            // 接続が完了したらクイックピア接続リストを閉じてカプセルを元の高さへ戻す。
            SetCapsulePeerListOpen(false, applyGeometry: true);
            if (_deckPath != null)
            {
                // 先に装填してから接続した: 接続直後の昇格に加えて、装填中のサイズで事前昇格の条件を判断する。
                _p2p.WarmupWiFiDirectForDeck(_deckEstimatedBytes);
            }
        }

        UpdateHudLink();
        UpdateHudThrow();
        UpdateCapsule();
        UpdateDeckStatus();
    }

    private async void PeerLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name })
        {
            return;
        }

        string? currentPeer = _p2p.SessionPeerName;
        bool showsSessionState = _p2p.State != P2PConnectionState.Idle && currentPeer != null && P2PNetworkEngine.IsSamePeerName(currentPeer, name);
        if (_broadcastMode && !showsSessionState)
        {
            // ブロードキャスト モード: 接続はせず、送信対象の選択だけを切り替える。
            ToggleBroadcastTarget(name);
            return;
        }

        // 既に別の相手へ切り替え中の連打を防止する。
        if (_p2p.IsPeerSwitching)
        {
            StatusBarText.Text = "[ WAIT ] 接続先を切り替えています。完了までお待ちください";
            return;
        }

        // 既にこの相手と要求中 / 接続中ならボタンは状態表示のみ。
        string? sessionPeer = _p2p.SessionPeerName;
        if (_p2p.State != P2PConnectionState.Idle && sessionPeer != null && P2PNetworkEngine.IsSamePeerName(sessionPeer, name))
        {
            return;
        }

        PeerInfo? peer = null;
        for (int i = 0; i < _peers.Count; i++)
        {
            if (string.Equals(_peers[i].MachineName, name, StringComparison.OrdinalIgnoreCase))
            {
                peer = _peers[i];
                break;
            }
        }

        if (peer == null)
        {
            return;
        }

        try
        {
            await _p2p.SwitchOrConnectAsync(peer);
        }
        catch (ObjectDisposedException)
        {
            // ウィンドウ終了中。
        }
    }

    /// <summary>ファイルを選んで THROW DECK に装填する (複数選択は送信時に ZIP へまとめる)。接続中ならそのまま送信する。</summary>
    private async void SendFileButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Xedro - LOAD FILES",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await LoadDeckFromPickerAsync(dialog.FileNames, "FILE");
    }

    /// <summary>フォルダを選んで THROW DECK に装填する (送信時に ZIP 化)。接続中ならそのまま送信する。</summary>
    private async void SendFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Xedro - LOAD FOLDER",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await LoadDeckFromPickerAsync(new[] { dialog.FolderName }, "FOLDER");
    }

    /// <summary>
    /// ダイアログで選んだ項目を装填する。接続中は即座に送信し (ジェスチャー不要のためカメラは起こさない)、
    /// 未接続なら送信側 PC のカメラを起こして接続後の THROW に備える。
    /// </summary>
    private async Task LoadDeckFromPickerAsync(string[] paths, string source)
    {
        if (!LoadDeckItems(paths, source))
        {
            return;
        }

        // ブロードキャスト モードでは未接続でも、選んだ相手へ順番に接続して送る。
        if (_p2p.State == P2PConnectionState.Connected || _broadcastMode)
        {
            await ThrowDeckAsync(source);
        }
        else
        {
            RequestAutoWake("DECK");
        }
    }

    private bool _hotSyncButtonBusy;
    private bool _disconnectButtonBusy;

    private async void HotSyncButton_Click(object sender, RoutedEventArgs e)
    {
        if (_hotSyncButtonBusy) return;
        _hotSyncButtonBusy = true;
        try
        {
            await _p2p.CheckHotSyncAsync();
        }
        catch (Exception ex)
        {
            AppendEvent("[ WARN ] HOTSYNC check failed: " + ex.Message);
        }
        finally
        {
            _hotSyncButtonBusy = false;
        }
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_disconnectButtonBusy) return;
        _disconnectButtonBusy = true;
        try
        {
            // 一括送信の実行中なら、残りの相手への送信も取り消す。
            CancelBroadcast();
            await _p2p.DisconnectAsync();
        }
        catch (Exception ex)
        {
            AppendEvent("[ WARN ] DISCONNECT failed: " + ex.Message);
        }
        finally
        {
            _disconnectButtonBusy = false;
        }
    }

    private void ShowPairingVerificationCode(string peerName, string sasCode)
    {
        StatusBarText.Text = "[ WAIT ] 接続確認コード: [ " + sasCode + " ]  (" + peerName + " の画面と同じ番号であることを確認してください)";
        LinkText.Text = "LINK    [ WAIT ] " + peerName + " 確認コード: " + sasCode;
    }

    private void EnqueueApproval(P2PApprovalRequest request)
    {
        if (request.IsCompleted)
        {
            return;
        }

        _approvalQueue.Enqueue(request);
        _ = WatchApprovalAsync(request);
        if (_shownApproval == null)
        {
            ShowNextApproval();
        }
    }

    /// <summary>承認要求が期限切れ / 相手の取り消しで完了したら表示を閉じる (UI スレッドで再開)。</summary>
    private async Task WatchApprovalAsync(P2PApprovalRequest request)
    {
        await request.Completion;
        if (ReferenceEquals(_shownApproval, request))
        {
            _shownApproval = null;
            ShowNextApproval();
            EvaluateAutoRetract();
        }
    }

    private void ShowNextApproval()
    {
        while (_approvalQueue.Count > 0)
        {
            P2PApprovalRequest request = _approvalQueue.Dequeue();
            if (request.IsCompleted)
            {
                continue;
            }

            _shownApproval = request;
            switch (request.Kind)
            {
                case P2PApprovalKind.Connection:
                    ApprovalTitleText.Text = request.PeerName + " から接続要求が来ています";
                    if (!string.IsNullOrEmpty(request.VerificationCode))
                    {
                        ApprovalDetailText.Text = "確認コード: [ " + request.VerificationCode + " ]  両方の PC に同じ 6 桁の番号が表示されていることを確認してから承認してください。";
                        CapsuleApprovalText.Text = request.PeerName + " から接続要求  [" + request.VerificationCode + "]";
                    }
                    else
                    {
                        ApprovalDetailText.Text = "承認すると、この PC と相手の PC を Bluetooth で接続します (データは LAN / Wi-Fi Direct が使えれば自動で切り替え)。";
                        CapsuleApprovalText.Text = request.PeerName + " から接続要求";
                    }
                    break;
                case P2PApprovalKind.File:
                    ApprovalTitleText.Text = request.PeerName + " からファイルが届いています";
                    ApprovalDetailText.Text = request.FileName + "  (" + P2PNetworkEngine.FormatBytes(request.FileSize) + ")  -> " + ReceivedFolderLabel;
                    CapsuleApprovalText.Text = request.PeerName + " から受信要求  " + request.FileName + " (" + P2PNetworkEngine.FormatBytes(request.FileSize) + ")";
                    break;
                case P2PApprovalKind.HotSync:
                    ApprovalTitleText.Text = request.PeerName + " から設定の同期 (HotSync)";
                    ApprovalDetailText.Text = request.FileName + " を相手の新しい版で上書きします (.bak を残します)。";
                    CapsuleApprovalText.Text = request.PeerName + " から HotSync  " + request.FileName;
                    break;
            }

            CapsuleApprovalRow.ToolTip = ApprovalTitleText.Text + Environment.NewLine + ApprovalDetailText.Text;
            // 前の要求で畳んだ詳細は、新しい要求ではいったん表示に戻してから見切れを判定し直す。
            UnfoldApprovalDetail();
            // 受信フォトビューアーは承認バーの上に重なるため、承認を優先して閉じる。
            CloseReceivedPhoto();
            ApprovalPanel.Visibility = Visibility.Visible;
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            // ミニ承認: MiniCapsule 表示中 (上端に格納中で直前がカプセルの場合を含む) は、Full へ展開せずカプセルの中で承認させる。
            // それ以外 (ThreeRingHud / Full) は承認 UI のある Full へ展開する。Full 側の承認バーも同じ要求で埋めておく。
            // オーブ表示中の要求も、承認の期限切れで拒否されないよう即座にカプセルへ展開して承認させる。
            bool inCapsule = _uiMode is UiMode.MiniCapsule or UiMode.FloatingOrb ||
                             (_uiMode == UiMode.TopEdgeSensor && _lastCompactMode == UiMode.MiniCapsule);
            if (inCapsule)
            {
                SetUiMode(UiMode.MiniCapsule);
                // 「下にする」設定で背面に隠れていても、承認を表示している間は最前面に出す (期限切れの拒否を防ぐ)。
                ApplyWindowZOrder();
                EnsureOnCurrentVirtualDesktop();
                UpdateCapsule();
                EvaluateAutoRetract();
            }
            else
            {
                SetUiMode(UiMode.Full);
                // 既に Full の場合 SetUiMode は位置を直さないため、下端がモニターの作業領域 (タスクバーの上) からはみ出していれば戻す。
                KeepFullWindowInsideWorkArea();
                // 別の仮想デスクトップに置き去りのまま Activate すると OS がそのデスクトップへ切り替えてしまうため、先に現在のデスクトップへ移す。
                EnsureOnCurrentVirtualDesktop();
                Activate();
            }

            // 表示した後のレイアウトで見切れを判定する (高さの足りない画面では見える位置まで上げる)。
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(KeepApprovalPanelVisible));
            AppendEvent("[ WAIT ] APPROVAL " + request.Kind.ToString().ToUpperInvariant() + " " + request.PeerName + (inCapsule ? " (capsule)" : ""));
            return;
        }

        _shownApproval = null;
        ApprovalPanel.Visibility = Visibility.Collapsed;
        // 承認を出していた間だけの最前面を、設定の重なり順へ戻す。
        ApplyWindowZOrder();
        // ずらし量とスクロール領域の末尾の余白を戻す。
        KeepApprovalPanelVisible();
        UpdateCapsule();
    }

    private void ApprovalLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        KeepApprovalPanelVisible();
    }

    /// <summary>
    /// 承認バー (右カラム全体をレイアウト スロットとする下端オーバーレイ) を、実際に見える範囲に収める。
    /// 見える範囲の下端は次の小さい方 (どちらもステータス欄の上端からの DIP):
    /// - ステータス欄の高さ (承認バーの下端はここに揃う)
    /// - ウィンドウがあるモニターの作業領域 (タスクバーを除く) の下端。実ピクセル同士 (PointToScreen と rcWork) で比べてから、このウィンドウの表示倍率で DIP に戻す
    /// ウィンドウの下側が作業領域より下にはみ出している時だけ、はみ出した分 + 余白だけ上へずらす (RenderTransform)。
    /// 承認バーの本来の高さ (文章を切り取らない高さ) が見える範囲に入らない時は、詳細の行 (ファイル名 / サイズ等) を畳んでタイトルと
    /// [ 承認 ] [ 拒否 ] を優先する (畳んだ詳細は承認バーの ToolTip とカプセルの ToolTip に残る)。[ 承認 ] [ 拒否 ] の行は DockPanel の
    /// 下端に先に確保しているため、畳む前でも押し出されない。
    /// あわせて、承認バーで隠れた分だけスクロール領域の末尾に余白を足し、隠れた PEERS 等もスクロールで承認バーの上へ出せるようにする。
    /// 承認バー / ステータス欄の大きさが変わった時、ウィンドウを動かした時、承認バーを出した / 閉じた時だけ呼ばれる (周期処理はしない)。
    /// </summary>
    private void KeepApprovalPanelVisible()
    {
        _approvalShift ??= new TranslateTransform();
        if (!ReferenceEquals(ApprovalPanel.RenderTransform, _approvalShift))
        {
            ApprovalPanel.RenderTransform = _approvalShift;
        }

        double shift = 0.0;
        double spacer = 0.0;
        if (ApprovalPanel.Visibility == Visibility.Visible && ApprovalPanel.IsLoaded && StatusGrid.ActualHeight > 0)
        {
            double gridHeight = StatusGrid.ActualHeight;
            double visibleBottom = Math.Min(gridHeight, GetWorkAreaBottomInStatusGrid());
            double height = ApprovalPanel.ActualHeight;
            // 下端揃えのため、レイアウト上の上端はステータス欄の高さから承認バーの高さを引いた位置。
            double top = Math.Max(0.0, gridHeight - height);
            double margin = 0.0;
            if (visibleBottom < gridHeight)
            {
                margin = ApprovalOverflowMargin;
                shift = -Math.Min(top, gridHeight - visibleBottom + margin);
            }

            // 本来の高さが見える範囲 (上の余白を除く) に入らない: 詳細を畳む (次のレイアウトの SizeChanged で計算し直す)。
            // 畳んでいる時は、畳んだ高さを戻しても収まる余裕ができた時だけ再表示する。
            double room = visibleBottom - margin - ApprovalPanel.Margin.Top;
            double natural = MeasureApprovalNaturalHeight();
            if (_approvalDetailFoldedHeight <= 0.0 && natural > room && ApprovalDetailText.Visibility == Visibility.Visible)
            {
                FoldApprovalDetail();
            }
            else if (_approvalDetailFoldedHeight > 0.0 && natural + _approvalDetailFoldedHeight <= room)
            {
                UnfoldApprovalDetail();
            }

            spacer = height + ApprovalPanel.Margin.Top;
        }

        if (_approvalShift.Y != shift)
        {
            _approvalShift.Y = shift;
        }

        if (StatusBottomSpacer.Height != spacer)
        {
            StatusBottomSpacer.Height = spacer;
        }
    }

    /// <summary>
    /// 承認バーの本来の高さ (文章を切り取らずに全部出した時)。文章の StackPanel の子は高さの制約なしで測られるため、
    /// 承認バー自体が右カラムの高さに切り詰められていても、子の DesiredSize の合計が本来の高さになる (畳んだ詳細は 0)。
    /// </summary>
    private double MeasureApprovalNaturalHeight()
    {
        Thickness padding = ApprovalPanel.Padding;
        Thickness border = ApprovalPanel.BorderThickness;
        double height = padding.Top + padding.Bottom + border.Top + border.Bottom + ApprovalButtonRow.DesiredSize.Height;
        UIElementCollection children = ApprovalTextStack.Children;
        for (int i = 0; i < children.Count; i++)
        {
            height += children[i].DesiredSize.Height;
        }

        return height;
    }

    /// <summary>
    /// このウィンドウがあるモニターの作業領域の下端を、ステータス欄の上端からの距離 (DIP) で返す。
    /// 取得できない場合 (ウィンドウ未表示 / API 失敗) は制限なし (PositiveInfinity)。
    /// </summary>
    private double GetWorkAreaBottomInStatusGrid()
    {
        if (PresentationSource.FromVisual(StatusGrid) == null)
        {
            return double.PositiveInfinity;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return double.PositiveInfinity;
        }

        IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return double.PositiveInfinity;
        }

        // PointToScreen は実ピクセル (表示倍率を含む) を返すため、rcWork (実ピクセル) と同じ単位で差を取る。
        double originY = StatusGrid.PointToScreen(new Point(0, 0)).Y;
        double scaleY = VisualTreeHelper.GetDpi(this).DpiScaleY;
        return scaleY > 0.0 ? (info.rcWork.Bottom - originY) / scaleY : double.PositiveInfinity;
    }

    /// <summary>承認バーの詳細を畳み、全文を承認バーの ToolTip に移す。</summary>
    private void FoldApprovalDetail()
    {
        _approvalDetailFoldedHeight = ApprovalDetailText.ActualHeight + ApprovalDetailText.Margin.Top + ApprovalDetailText.Margin.Bottom;
        ApprovalDetailText.Visibility = Visibility.Collapsed;
        ApprovalPanel.ToolTip = ApprovalTitleText.Text + Environment.NewLine + ApprovalDetailText.Text;
    }

    /// <summary>畳んだ承認バーの詳細を表示に戻す。</summary>
    private void UnfoldApprovalDetail()
    {
        _approvalDetailFoldedHeight = 0.0;
        ApprovalDetailText.Visibility = Visibility.Visible;
        ApprovalPanel.ToolTip = null;
    }

    /// <summary>
    /// Full (元のサイズ) のウィンドウの下端 / 右端が、今あるモニターの作業領域からはみ出していれば作業領域の内側へ戻す
    /// (承認要求が届いた時に、[ 承認 ] [ 拒否 ] がタスクバーの裏や画面外に隠れないように)。高さが作業領域より大きければ縮める。
    /// 最大化中 / Full 以外のモードでは何もしない。
    /// </summary>
    private void KeepFullWindowInsideWorkArea()
    {
        if (_uiMode != UiMode.Full || WindowState != WindowState.Normal || GetWindowMonitorWorkArea() is not Rect work)
        {
            return;
        }

        if (Height > work.Height)
        {
            MinHeight = Math.Min(MinHeight, work.Height);
            Height = work.Height;
        }

        if (Width > work.Width)
        {
            MinWidth = Math.Min(MinWidth, work.Width);
            Width = work.Width;
        }

        double left = Math.Max(work.Left, Math.Min(Left, work.Right - Width));
        double top = Math.Max(work.Top, Math.Min(Top, work.Bottom - Height));
        if (left != Left)
        {
            Left = left;
        }

        if (top != Top)
        {
            Top = top;
        }
    }

    private void ApproveButton_Click(object sender, RoutedEventArgs e)
    {
        _shownApproval?.Accept();
    }

    private void DenyButton_Click(object sender, RoutedEventArgs e)
    {
        _shownApproval?.Reject();
    }

    private void ShowTransfer(TransferProgress progress)
    {
        // カプセルのファイルチップに出す転送速度 (1% 刻みの進捗通知の時だけ計算)。
        TrackTransferRate(progress);
        string direction = progress.Outgoing ? "SEND" : "RECV";
        // 経路と転送速度モード (WFD (Stable) / WFD (Turbo) / BT (Bluetooth)) を明示する。
        string route = _p2p.DescribeRouteMode(progress.Route);
        bool done = progress.Transferred >= progress.Total;
        string etaSegment = !done && _xferEtaText.Length > 0 ? "  " + _xferEtaText : "";
        TransferText.Text = done
            ? $"転送: [ OK ] {direction} via {route}  {progress.FileName}  {P2PNetworkEngine.FormatBytes(progress.Total)}"
            : $"転送: ● {direction} via {route}  {progress.Transferred * 100 / progress.Total,3} %  {P2PNetworkEngine.FormatBytes(progress.Transferred)} / {P2PNetworkEngine.FormatBytes(progress.Total)}{etaSegment}  {progress.FileName}";
        if (!progress.Outgoing)
        {
            // 受信進捗も ThreeRingHud の THROW リングに表示する。
            _receiving = !done;
            _receiveProgress = progress.Total > 0 ? (double)progress.Transferred / progress.Total : 1.0;
            UpdateHudThrow();
        }

        UpdateThrowProgress(progress);
        UpdateStandardLiveTransfer(progress);
    }

    private async void OnP2PFileReceived(FileReceivedEventArgs received)
    {
        // 相手の PC から届いた新しい版 (-full.nupkg) は更新として受け入れる (受信カードは出さない。MainWindow.PeerUpdate.cs)。
        if (TryHandleReceivedUpdatePackage(received))
        {
            return;
        }

        // 写真・画像は (受信が終わって保存された後に) ピクチャ等の写真フォルダへ移す。移せなければ元の保存先のまま (MainWindow.PhotoSort.cs)。
        FileReceivedEventArgs args = await SortReceivedPhotoAsync(received).ConfigureAwait(true);
        RecordHistoryFileReceive(args);
        StatusBarText.Text = "[ OK ] Received " + Path.GetFileName(args.FilePath) + " via " + RouteLabel(args.Route) + "  -> " + ReceivedFolderLabelFor(args.FilePath);

        // 仕様書 3.9 片側カメラ起動の原則: エンジンは常に wakeCamera: false を渡す。
        if (args.WakeCamera)
        {
            RequestAutoWake("P2P");
        }

        // カプセル / リング / 格納中は Full へ展開せず、その場の受信カード (サムネイル + [ 開く ] [ フォルダ ]) で知らせる (仕様書 5.6)。
        bool compact = _uiMode is UiMode.MiniCapsule or UiMode.ThreeRingHud or UiMode.TopEdgeSensor or UiMode.FloatingOrb;
        if (compact && WindowState != WindowState.Minimized)
        {
            if (IsReceivedPhoto(args.FilePath))
            {
                // 受け取った写真はそのまま投げ返せるよう THROW DECK にも装填する (Full の受信フォトビューアーと同じ)。
                LoadDeck(args.FilePath, "RECEIVED");
            }

            ShowCompactReceived(args);
            return;
        }

        // Full 表示中: 画像はその場で大きく表示し、それ以外 (一般ファイル / ZIP) は受信完了カードを出す。
        // どちらも前面へ出すが、カメラは起こさない。
        if (IsReceivedPhoto(args.FilePath))
        {
            ShowReceivedPhoto(args);
        }
        else
        {
            ShowFileReceivedCard(args);
        }
    }

    // ==================================================================
    // 経路の表示 (どの経路で送受信したか)
    // ==================================================================

    /// <summary>経路の短い表示名 (LAN / WFD / BT)。</summary>
    private static string RouteLabel(P2PLinkKind route) => route switch
    {
        P2PLinkKind.Lan => "LAN",
        P2PLinkKind.WiFiDirect => "WFD",
        P2PLinkKind.Bluetooth => "BT",
        P2PLinkKind.SharedBox => "BOX",
        _ => "-",
    };

    /// <summary>NETWORK の PATH 行: 現在のデータ経路と、LAN / Wi-Fi Direct を使えなかった理由 (全文はツールチップ)。</summary>
    private void ShowDataPath(string path)
    {
        bool idle = path == "-";
        PathText.Text = (idle ? "経路: ○ " : "経路: ● ") + path;
        PathText.ToolTip = idle ? null : path;
        // 経路が変わった (Bluetooth <-> Wi-Fi Direct / LAN): カプセルの縁の色 (エメラルド / シアン) を合わせる。
        UpdateCapsuleFrame();
        SyncLinkStabilizingUi();
    }

    private void SyncLinkStabilizingUi()
    {
        if (_p2p.IsPeerSwitching)
        {
            if (_linkStabilizingWindow == null)
            {
                _linkStabilizingWindow = new LinkStabilizingWindow();
            }

            _linkStabilizingWindow.ShowForSwitching(_p2p.SwitchingTargetPeer ?? "接続先 PC");
        }
        else if (_p2p.State == P2PConnectionState.Connected && _p2p.IsLinkStabilizing)
        {
            if (_linkStabilizingWindow == null)
            {
                _linkStabilizingWindow = new LinkStabilizingWindow();
            }

            _linkStabilizingWindow.ShowForPeer(_p2p.SessionPeerName ?? "接続先 PC");
        }
        else
        {
            DismissLinkStabilizingWindow();
        }

        UpdateDeckStatus();
        UpdateCapsule();
        UpdateHudThrow();
    }

    private void DismissLinkStabilizingWindow()
    {
        if (_linkStabilizingWindow != null)
        {
            _linkStabilizingWindow.Dismiss();
            _linkStabilizingWindow = null;
        }
    }

    /// <summary>送信 1 件の結果を THROW DECK とステータスバーに出す (経路・サイズ・所要時間)。</summary>
    private void OnTransferFinished(TransferResult result)
    {
        string seconds = result.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        string route = RouteLabel(result.Route);
        _lastSendRoute = route;
        RecordHistoryFileSend(_deckItems, _p2p.SessionPeerName ?? "-", result.Bytes, route, result.Success);
        // 相手のファイアウォールが原因と分かった中止は、Wi-Fi の確認ではなく相手側での許可を案内する。
        bool firewall = result.Detail != null && result.Detail.Contains("ファイアウォール", StringComparison.Ordinal);
        _lastSendSummary = result.Success
            ? $"{P2PNetworkEngine.FormatBytes(result.Bytes)} / {seconds} s"
            : result.Detail != null
                ? firewall ? "相手のファイアウォールで中止 / 相手側で許可" : "Wi-Fi Direct に接続できず中止 / 相手の Wi-Fi を確認"
                : "see EVENTS";
        // 大きなファイルを Bluetooth で送らずに中止した場合などは、理由の文言をそのままステータス欄に出す (ToolTip にも全文)。
        StatusBarText.Text = result.Success
            ? $"[ OK ] Sent {result.FileName} via {P2PNetworkEngine.DescribeRoute(result.Route)}  ({P2PNetworkEngine.FormatBytes(result.Bytes)}, {seconds} s)"
            : result.Detail ?? $"[ FAIL ] Not sent {result.FileName} via {P2PNetworkEngine.DescribeRoute(result.Route)}  (see EVENTS)";
        StatusBarText.ToolTip = firewall ? result.Detail + "\n相手 PC で: " + P2PNetworkEngine.FirewallFixSteps : result.Detail;
        if (result.Detail != null)
        {
            TransferText.Text = "転送: [ WARN ] " + result.FileName + (firewall ? " 中止 (相手のファイアウォール)" : " 中止 (" + DescribeFailureShort(result.FailureKind) + ")");
            // 理由と対処をセットにした角丸の診断カードを右カラムに出す (再試行のボタン付き)。
            ShowSendFailureDiagnostic(result, firewall);
        }
        UpdateDeckStatus();
    }

    /// <summary>
    /// この PC のファイアウォールが 1210M14R10 の受信をブロックしている (Wi-Fi Direct で受け取れない) ことをステータス欄で案内する
    /// (全文と手順は ToolTip)。相手からの Wi-Fi Direct の要求中なら、コンパクト表示 / 最小化中でも前面に出して知らせる。
    /// </summary>
    private void ShowLocalFirewallWarning(string message, bool requested)
    {
        StatusBarText.Text = "[ WARN ] ファイアウォールでパブリック通信がブロックされています  -  「今すぐ許可する」を押してください (詳細は ToolTip)";
        StatusBarText.ToolTip = message;
        CapsuleFirewallFixButton.Visibility = Visibility.Visible;
        ShowNetworkDiagnostic(
            "ファイアウォールが受信をブロックしています",
            "この PC の Windows ファイアウォールが、パブリック ネットワークでの Xedro の受信を許可していません。Wi-Fi Direct の接続は Windows ではパブリック ネットワークとして扱われるため、このままでは Wi-Fi Direct でファイルを受け取れません。",
            "下の「今すぐファイアウォールを許可する」ボタンを押してください (管理者の確認が出ます)。",
            showFirewallButton: true,
            showBluetoothButton: false);
        if (requested)
        {
            TransferText.Text = "転送: [ WARN ] ファイアウォールで受信不可  「今すぐ許可する」を押してください";
            BringToFrontForReceive();
        }
    }

    // ==================================================================
    // 受信完了カード / 保存先の表示
    // ==================================================================

    private string? _fileCardPath;
    private LinkStabilizingWindow? _linkStabilizingWindow;

    private void ShowFileReceivedCard(FileReceivedEventArgs args)
    {
        _fileCardPath = args.FilePath;
        FileCardNameText.Text = Path.GetFileName(args.FilePath);
        FileCardInfoText.Text = P2PNetworkEngine.FormatBytes(args.Size) + "  FROM " + args.PeerName + "  VIA " + RouteLabel(args.Route) + "  -> " + ReceivedFolderLabelFor(args.FilePath);
        bool isZip = IsZipFile(args.FilePath);
        FileCardExtractButton.Visibility = isZip ? Visibility.Visible : Visibility.Collapsed;
        FileCardOpenButton.Style = (Style)FindResource(isZip ? "ChromeButton" : "PrimaryButton");
        // フォトビューアーは本体全面を覆うため、カードを見せるために閉じる。
        CloseReceivedPhoto();
        FileReceivedCard.Visibility = Visibility.Visible;
        BringToFrontForReceive();
        AppendEvent("[ OK ] FILE CARD " + FileCardNameText.Text + " <- " + args.PeerName);
    }

    private void CloseFileReceivedCard()
    {
        FileReceivedCard.Visibility = Visibility.Collapsed;
        _fileCardPath = null;
    }

    private void FileCardShowButton_Click(object sender, RoutedEventArgs e)
    {
        string? path = _fileCardPath;
        CloseFileReceivedCard();
        if (path != null)
        {
            ShowInFolder(path);
        }
    }

    private void FileCardCloseButton_Click(object sender, RoutedEventArgs e)
    {
        CloseFileReceivedCard();
    }

    /// <summary>カード上のクリックが下のレーダー (クリックでカメラ起床) へ伝わらないようにする (受信側ではカメラを起こさない)。</summary>
    private void FileReceivedCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void PhotoViewerShowButton_Click(object sender, RoutedEventArgs e)
    {
        string path = PhotoViewerPathText.Text;
        CloseReceivedPhoto();
        if (path.Length > 0)
        {
            ShowInFolder(path);
        }
    }

    /// <summary>
    /// ファイルの位置を標準のフォルダ表示 (エクスプローラーのウィンドウ) で選択状態にして開く。
    /// SHOpenFolderAndSelectItems (シェル API) で動作中のシェルへ依頼し、アプリから外部プロセスは起動しない (CLAUDE.md 5)。
    /// ファイルが既に無い場合は received_files フォルダを開く。
    /// </summary>
    private void ShowInFolder(string path)
    {
        string target = (File.Exists(path) || Directory.Exists(path)) ? path : _p2p.ReceivedDirectory;
        IntPtr pidl = NativeMethods.ILCreateFromPathW(target);
        if (pidl == IntPtr.Zero)
        {
            AppendEvent("[ WARN ] SHOW IN FOLDER failed: " + target);
            return;
        }

        try
        {
            int hr = NativeMethods.SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
            AppendEvent(hr >= 0
                ? "[ OK ] SHOW IN FOLDER " + Path.GetFileName(target)
                : "[ WARN ] SHOW IN FOLDER failed: 0x" + hr.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            NativeMethods.ILFree(pidl);
        }
    }

    /// <summary>照合結果のうちローカルが新しいファイルを相手へ送る (相手側で承認が必要)。</summary>
    private async void OnHotSyncCompared(HotSyncDifference[] differences)
    {
        for (int i = 0; i < differences.Length; i++)
        {
            HotSyncDifference difference = differences[i];
            if (difference.Direction == HotSyncDirection.Same)
            {
                continue;
            }

            AppendEvent("[ INFO ] HOTSYNC " + difference.FileName + " " + FormatHotSyncDirection(difference.Direction));
        }

        for (int i = 0; i < differences.Length; i++)
        {
            if (differences[i].Direction is HotSyncDirection.LocalNewer or HotSyncDirection.LocalOnly &&
                !await _p2p.PushHotSyncFileAsync(differences[i].FileName))
            {
                break;
            }
        }
    }

    /// <summary>
    /// HotSync で対象ファイルが上書きされた (仕様書 5.5 手順 4)。
    /// Python エンジンは vision_engine.py / settings.json を起動時に読むため、どちらの場合もエンジンを再起動する。
    /// C# 側の設定値 (ポート番号等) は起動時に読み込むため、settings.json はアプリ再起動で全体に反映される。
    /// </summary>
    private async void OnHotSyncApplied(string fileName)
    {
        if (!AppEdition.ShouldStartVision(AppEdition.Current, _settings.Vision.Enabled))
        {
            AppendEvent("[ OK ] HOTSYNC " + fileName + " merged (safe items only; vision disabled)");
            StatusBarText.Text = string.Equals(fileName, "settings.json", StringComparison.OrdinalIgnoreCase)
                ? "[ WARN ] settings.json の安全な項目 (操作感 / 転送モード。テーマと画面の設定は除く) を HotSync で取り込みました - 反映するには Xedro を再起動してください"
                : "[ OK ] " + fileName + " updated by HotSync";
            return;
        }

        AppendEvent("[ OK ] HOTSYNC " + fileName + " merged (safe items only), restarting vision engine");
        try
        {
            await _vision.RestartAsync("HOTSYNC");
        }
        catch (ObjectDisposedException)
        {
            // ウィンドウ終了中。
            return;
        }

        StatusBarText.Text = string.Equals(fileName, "settings.json", StringComparison.OrdinalIgnoreCase)
            ? "[ WARN ] settings.json の安全な項目 (操作感 / 転送モード。テーマと画面の設定は除く) を HotSync で取り込みました - 反映するには Xedro を再起動してください"
            : "[ OK ] " + fileName + " updated by HotSync - vision engine restarted";
    }

    private static string FormatHotSyncDirection(HotSyncDirection direction) => direction switch
    {
        HotSyncDirection.LocalNewer => "LOCAL NEWER -> PUSH",
        HotSyncDirection.RemoteNewer => "REMOTE NEWER <- PEER PUSHES",
        HotSyncDirection.LocalOnly => "LOCAL ONLY -> PUSH",
        HotSyncDirection.RemoteOnly => "REMOTE ONLY",
        HotSyncDirection.Conflict => "CONFLICT (SAME TIME) SKIPPED",
        _ => "SAME",
    };

    // ==================================================================
    // System hooks
    // ==================================================================

    private void OnPhotoOpened(string path)
    {
        AppendEvent($"[ OK ] PHOTO {Path.GetFileName(path)}");
        // 仕様書 6.1: THROW DECK に写真を装填してカメラを起こす。
        LoadDeck(path, "PHOTO");
        RequestAutoWake("PHOTO");
    }

    private void OnClipboardChanged(ClipboardSnapshot snapshot)
    {
        // 常時同期はしない (オンデマンド送信のみ): 監視は登録していないが、万一通知が来ても記録・装填・カメラ起動・送信をすべて行わない。
        if (!FeatureFlags.EnableClipboardAutoSync)
        {
            return;
        }

        // SystemHookWatcher はリモート適用分を通知しないため、ここに来るのはローカル操作のみ (片側カメラ起動の原則)。
        // 1 回のコピーで WM_CLIPBOARDUPDATE が 2 回届くアプリの 2 回目は、記録・カメラ起動・送信をすべて省く。
        if (IsDuplicateLocalClipboard(snapshot))
        {
            return;
        }

        // 相手から届いて適用待ち (BUSY) の内容より、この PC での新しいコピーを優先する。
        DropPendingRemoteClipboard();
        AppendEvent($"[ INFO ] CLIPBOARD {snapshot.Kind.ToString().ToUpperInvariant()}");

        // エクスプローラーでファイル / フォルダをコピー (Ctrl + C, CF_HDROP) したら、そのまま THROW DECK に装填する。
        // リモートから適用した CF_HDROP は SystemHookWatcher の _isUpdatingFromRemote ガードで通知されない。
        if (snapshot.Kind == ClipboardContentKind.FileDrop && snapshot.FilePaths is { Length: > 0 } copied)
        {
            LoadDeckItems(copied, "COPY");
        }

        RequestAutoWake("CLIPBOARD");

        if (_p2p.State != P2PConnectionState.Connected)
        {
            return;
        }

        switch (snapshot.Kind)
        {
            case ClipboardContentKind.Text when snapshot.Text != null:
                _ = _p2p.SendClipboardTextAsync(snapshot.Text);
                break;
            case ClipboardContentKind.Image when snapshot.PngBytes != null:
                _ = _p2p.SendClipboardImageAsync(snapshot.PngBytes);
                break;
        }
    }

    /// <summary>
    /// Standard Edition (カメラなし軽量版) では、カメラ・ハンドジェスチャー関連の UI 要素をすべて非表示にし、
    /// 左カラムの送信デッキとイベントログを全面に広げてすっきりとしたレイアウトに整える。
    /// </summary>
    private void ApplyEditionUiLayout()
    {
        if (AppEdition.IsGestureEdition)
        {
            ApplyGestureFullViewMode(_settings.Ui.GestureFullViewMode, save: false);
            return;
        }

        RadarPanel.Visibility = Visibility.Collapsed;
        StandardWorkspacePanel.Visibility = Visibility.Visible;
        RadarRowDef.Height = new GridLength(1, GridUnitType.Star);
        RadarSpacerRowDef.Height = new GridLength(14);
        DeckEventsRowDef.Height = new GridLength(230);
        InitializeStandardWorkspace();

        SettingsGestureFullViewSection.Visibility = Visibility.Collapsed;
        SettingsCatBtnGesture.Visibility = Visibility.Collapsed;

        VisionPowerSectionTag.Text = "POWER";
        VisionPowerSectionTitle.Text = "電力";
        CameraMetricCard.Visibility = Visibility.Collapsed;
        FpsMetricCard.Visibility = Visibility.Collapsed;

        SettingsVisionEnabledCard.Visibility = Visibility.Collapsed;
        SettingsCameraCard.Visibility = Visibility.Collapsed;
        SettingsSensitivityCard.Visibility = Visibility.Collapsed;
        HelpGestureHintText.Visibility = Visibility.Collapsed;

        CapsuleHandChip.Visibility = Visibility.Collapsed;
        HudCamColumn.Visibility = Visibility.Collapsed;
        HudCamColDef.Width = new GridLength(0);

        SettingsTitleButton.ToolTip = "基本設定 (外観・カラーテーマ / 保存先フォルダ / 通信経路 / スタートアップ / 「送る」メニュー / 更新の確認)";
        ToHudTitleButton.Content = "リングHUD";
        ToHudTitleButton.ToolTip = "2連リング HUD に切り替える (右クリック / Copilot キーでも切り替え)";
        CapsuleToHudButton.ToolTip = "リング表示 (通信 / ファイルの 2 連リング)";
        SettingsSaveButton.ToolTip = "保存先 / 通信経路 / 代替 HUD キーなどを settings.json へ保存して反映する";
        SettingsAltKeysOn.ToolTip = "Right Ctrl / F12 でもリング HUD を開閉する (そのキーは他のアプリに届かなくなります)";
        SettingsAltKeysOff.ToolTip = "Copilot キーだけでリング HUD を開閉する (既定)";
        SettingsAltKeysNoteText.Text = "Copilot キーが無い PC で、Right Ctrl / F12 でもリング HUD を開閉します (ON の間、そのキーは他のアプリに届きません)。";
        SettingsUiThemeLight.ToolTip = "白基調の明るい下地 (ui.ui_theme = Light。リングHUD / カプセル / オーブは暗いまま)";
        SettingsSyncUiOn.ToolTip = "Full / リングHUD / 設定画面の枠線・見出し・選択中のボタンをテーマ (オーブ) の色に合わせる (ui.sync_ui_with_orb_color = true)";
        HelpCompactModeText.Text = "- 右上の「カプセル」「オーブ」「リングHUD」を押すと、作業の邪魔にならないコンパクト表示になります。";
    }

    private void RadarPanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        RequestAutoWake("CLICK");
        e.Handled = true;
    }

    private void RequestAutoWake(string trigger)
    {
        if (!AppEdition.ShouldStartVision(AppEdition.Current, _settings.Vision.Enabled))
        {
            return;
        }

        if (_displayOff)
        {
            // 画面 OFF / スリープ中はカメラを起こさない (仕様書 3.11)。
            AppendEvent("[ INFO ] AUTO WAKE skipped (" + trigger + ", display off)");
            return;
        }

        _vision.RequestAutoWake(_autoWakeDuration);
        AppendEvent($"[ OK ] AUTO WAKE {_autoWakeDuration.TotalSeconds:0}s ({trigger})");
    }

    /// <summary>ジェスチャー機能 OFF (Python 未起動) 時の表示を反映する。</summary>
    private void ApplyVisionDisabledVisuals()
    {
        EngineText.Text = "エンジン [ INFO ] OFF (未使用)";
        CameraText.Text = "OFF";
        CameraText.ToolTip = "設定画面の「空間ジェスチャー機能」で有効化できます";
        RadarHost.ClearHand();
        _shownGesture = VisionGesture.Unknown;
        _shownFps = -1;
        _shownHand = false;
        FpsText.Text = "--";
        RadarStatusText.Text = "○ ジェスチャー機能 OFF (設定で有効化できます)";
    }

    // ==================================================================
    // Vision engine
    // ==================================================================

    private VisionGesture _shownGesture = VisionGesture.Unknown;
    private int _shownFps = -1;
    private bool _shownHand;

    private static readonly string[] s_gestureNames =
    {
        "NONE", "POINT", "OPEN_PALM", "PINCH", "MIDDLE_PINCH", "RIGHT_CLICK_POSE", "FIST", "GRAB_FIST",
        "THROW_CHARGE", "THROW_RELEASE", "SWIPE_LEFT", "SWIPE_RIGHT", "PUSH", "UNKNOWN",
    };

    private void OnVisionFrame(VisionFrame frame)
    {
        ProcessMediaScrollFrame(frame);
        bool charging = frame.Hand && (frame.IsThrowCharge || frame.Gesture == VisionGesture.ThrowCharge);
        if (frame.Hand)
        {
            // Full 表示中だけ描画する (コンパクト表示中は不可視のレーダーを描かない)。
            if (_uiMode == UiMode.Full)
            {
                RadarHost.UpdateLandmarks(frame.Landmarks, charging);
            }
        }
        else
        {
            RadarHost.ClearHand();
        }

        UpdateThrowCharge(charging);
        // カプセルのリキッド HUD 用: 溜め始めから放すまでの手の横移動 (値型のフィールドを書くだけ)。
        TrackThrowDirection(frame, charging);

        // テキストは状態が変わった時だけ更新する (毎フレームの文字列生成を避ける)。
        int fps = (int)MathF.Round(frame.Fps);
        if (frame.Hand == _shownHand && frame.Gesture == _shownGesture && fps == _shownFps)
        {
            return;
        }

        bool fpsChanged = fps != _shownFps;
        bool handChanged = frame.Hand != _shownHand;
        _shownHand = frame.Hand;
        _shownGesture = frame.Gesture;
        _shownFps = fps;
        if (fpsChanged)
        {
            UpdateAppPowerState();
            FpsText.Text = fps.ToString(CultureInfo.InvariantCulture) + " fps";
        }

        if (fpsChanged || handChanged)
        {
            // 手がカメラに認識された瞬間 (または外れた瞬間) に手認識リングとカプセルのチップを切り替える。
            UpdateHudCamera();
            UpdateCapsule();
        }

        RadarStatusText.Text = frame.Hand
            ? $"● {s_gestureNames[(int)frame.Gesture]}  {fps,2} FPS"
            : RadarSearchingText;
    }

    private void OnVisionGesture(VisionGesture gesture)
    {
        AppendEvent($"[ OK ] GESTURE {s_gestureNames[(int)gesture]}");
        if (TryHandleSpatialModeGesture(gesture))
        {
            return;
        }

        switch (gesture)
        {
            case VisionGesture.SwipeLeft:
                SystemHookWatcher.SendVirtualDesktopSwitch(toRight: false);
                // 送出したキーは注入フラグ付きでキーボードフックの切替検知に乗らないため、ここで追従を予約する。
                OnVirtualDesktopSwitched(-1);
                break;
            case VisionGesture.SwipeRight:
                SystemHookWatcher.SendVirtualDesktopSwitch(toRight: true);
                OnVirtualDesktopSwitched(1);
                break;
            case VisionGesture.ThrowRelease:
                // 投げた向き (右 / 左 / 前方) をこの直後の送信のリキッド HUD に使う。
                CaptureThrowDirection();
                _ = ThrowDeckAsync("GESTURE");
                break;
        }
    }

    /// <summary>
    /// 認識しにくい理由が変わった (エンジンからの変化通知だけで呼ばれる。周期処理なし)。
    /// Full のレーダー右上、ThreeRingHud の 1 行ヒント、カプセルの手認識チップに理由を出す。
    /// </summary>
    private void OnVisionQualityChanged(VisionQuality quality)
    {
        string? message = FormatQualityMessage(quality);
        // レーダー上部の警告バッジは [ WARN ] を付けない短い日本語 (ログには [ WARN ] 付きで残す)。
        string? badge = FormatQualityBadge(quality);
        RadarQualityText.Text = badge ?? "";
        RadarQualityBadge.Visibility = badge != null ? Visibility.Visible : Visibility.Collapsed;
        if (message != null)
        {
            AppendEvent(message);
        }

        UpdateHudHint();
        UpdateCapsule();
    }

    /// <summary>認識しにくい理由の表示文 (理由が無ければ null)。</summary>
    private static string? FormatQualityMessage(VisionQuality quality) => quality switch
    {
        VisionQuality.Dark => "[ WARN ] 照明が暗すぎます",
        VisionQuality.Far => "[ WARN ] 手をカメラに近づけてください",
        VisionQuality.LowConfidence => "[ WARN ] 認識が不安定です (逆光を避けてください)",
        _ => null,
    };

    /// <summary>レーダー上部の角丸の警告バッジに出す理由 (理由が無ければ null)。</summary>
    private static string? FormatQualityBadge(VisionQuality quality) => quality switch
    {
        VisionQuality.Dark => "照明が暗すぎます",
        VisionQuality.Far => "手を近づけてください",
        VisionQuality.LowConfidence => "逆光で認識が不安定です",
        _ => null,
    };

    /// <summary>カプセルの手認識チップに出す短い理由 (理由が無ければ null)。</summary>
    private static string? FormatQualityChip(VisionQuality quality) => quality switch
    {
        VisionQuality.Dark => "暗すぎ",
        VisionQuality.Far => "近づけて",
        VisionQuality.LowConfidence => "不安定",
        _ => null,
    };

    private void OnVisionStateChanged(VisionEngineState state, string? reason)
    {
        string suffix = string.IsNullOrEmpty(reason) ? "" : "  " + reason;
        // Python エンジンの CPU 使用率計測対象を追従させる (再起動ごとにプロセス ID が変わる)。
        _powerMonitor.SetEngineProcess(state is VisionEngineState.Stopped or VisionEngineState.Error ? null : _vision.EngineProcessId);
        UpdateAppPowerState();
        switch (state)
        {
            case VisionEngineState.Starting:
                EngineText.Text = "エンジン [ WAIT ] 起動中";
                CameraText.Text = "停止中";
                break;
            case VisionEngineState.Sleeping:
                EngineText.Text = _vision.EngineEcoQos.PriorityApplied && _vision.EngineEcoQos.ThrottlingApplied
                    ? "エンジン [ OK ] 省電力 (EcoQoS)"
                    : "エンジン [ WARN ] EcoQoS 未適用";
                CameraText.Text = "休止中";
                CameraText.ToolTip = string.IsNullOrEmpty(reason) ? null : reason;
                RadarHost.ClearHand();
                _shownGesture = VisionGesture.Unknown;
                RadarStatusText.Text = RadarSleepText;
                break;
            case VisionEngineState.Awake:
                CameraText.Text = "稼働中";
                CameraText.ToolTip = null;
                RadarStatusText.Text = RadarSearchingText;
                break;
            case VisionEngineState.Error:
                EngineText.Text = "エンジン [ FAIL ]" + suffix;
                CameraText.Text = "停止中";
                AppendEvent("[ FAIL ] VISION" + suffix);
                break;
            case VisionEngineState.Stopped:
                if (string.Equals(reason, "DISABLED", StringComparison.Ordinal))
                {
                    ApplyVisionDisabledVisuals();
                }
                else
                {
                    EngineText.Text = "エンジン [ WAIT ] 停止" + suffix;
                    CameraText.Text = "停止中";
                    RadarHost.ClearHand();
                }
                break;
        }

        if (state != VisionEngineState.Awake)
        {
            _shownFps = -1;
            _shownHand = false;
            FpsText.Text = "--";
            UpdateThrowCharge(false);
        }
        else if (_uiMode is UiMode.TopEdgeSensor or UiMode.FloatingOrb)
        {
            // カメラ起床 (ジェスチャー操作の可能性) 中は格納 / オーブを解除して直前のモードへ戻す。
            SetUiMode(_lastCompactMode);
        }

        UpdateHudCamera();
        UpdateCapsule();
        EvaluateAutoRetract();
    }

    private void ShelfButton_Click(object sender, RoutedEventArgs e)
    {
        OpenDropShelfWindow();
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        OpenHistoryWindow();
    }

    private void OnCopilotKeyPressed()
    {
        AppendEvent("[ OK ] COPILOT KEY CAPTURED");
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        ToggleHud();
    }

    private void OnVirtualDesktopSwitched(int direction)
    {
        AppendEvent(direction < 0 ? "[ INFO ] DESKTOP <- LEFT" : "[ INFO ] DESKTOP -> RIGHT");
        // 切り替え先のデスクトップへメインウィンドウを追従させる (コンパクト表示は全デスクトップに出ているため Full 等が対象)。
        ScheduleVirtualDesktopFollow(afterSwitch: true);
    }

    private void AppendEvent(string message)
    {
        if (_eventLines.Count == EventLogCapacity)
        {
            _eventLines.Dequeue();
        }

        DateTime now = DateTime.Now;
        AppEventLog.Write(now, message);
        _eventLines.Enqueue($"{now:HH:mm:ss}  {message}");
        // D-04: 1 件ごとに全行の文字列を作り直して描画させない。最初の 1 件で反映を予約し、反映までに届いた分はまとめて出す
        // (タイマーは使わない。予約は UI スレッドが入力 / 描画を終えた後の Background 優先度で 1 回だけ実行される)。
        if (_eventLogFlushPosted)
        {
            return;
        }

        _eventLogFlushPosted = true;
        _flushEventLogAction ??= FlushEventLog;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, _flushEventLogAction);
    }

    /// <summary>D-04: 予約された EVENTS 欄の反映 (まとめて 1 回だけ文字列を作り直す)。</summary>
    private void FlushEventLog()
    {
        _eventLogFlushPosted = false;
        _eventBuilder.Clear();
        string lang = DetailLanguageMode;
        foreach (string line in _eventLines)
        {
            if (_eventBuilder.Length > 0)
            {
                _eventBuilder.Append('\n');
            }

            _eventBuilder.Append(DetailLanguageFormatter.FormatEventLine(line, lang));
        }

        EventLogText.Text = _eventBuilder.ToString();
    }

    // ==================================================================
    // Window chrome
    // ==================================================================

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_dragCandidateButton != null || _isDraggingTitleBarButton)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleFullMaximized();
            e.Handled = true;
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed && WindowState == WindowState.Normal)
        {
            DragMove();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
