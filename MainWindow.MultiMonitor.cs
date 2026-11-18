using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// 格納 (TopEdgeSensor) と拡張モニター対応 (仕様書 3.10、2026-10-26 ユーザー指示)。
/// - 既定は完全自動隠蔽: 格納中はウィンドウを隠して画面に何も残さず、<see cref="EdgeRevealHook"/> (格納中だけ登録する
///   低レベル マウス フック) で各モニターの上端 (下側配置は作業領域の下端) に触れたことを検出して、そのモニターに展開する。
///   クリックは一切吸収しないため、最大化したブラウザのタブ操作を妨害しない。
/// - フックを登録できない環境だけ、従来の極小バー: メインウィンドウのセンサーが無い各モニターの上端中央 (カプセルが下側配置なら
///   作業領域の下端中央) に <see cref="EdgeSensorWindow"/> を置く。表示中は置かない (他のモニターの上端をふさがない)。
/// - どのモニターのセンサーにマウスが入っても、そのモニターへカプセル / リングを復帰させ、次からはそのモニターに出す
///   (カプセルのスナップ先は保ったまま、モニターだけを移して ui_state.json に記憶する)。
/// - センサーの辺の外側に別のモニターが接している (上下に並べた配置) 場合は、ポインタが端で止まらず横切るだけになり
///   誤って復帰しやすいため、そのモニターにはセンサーを置かない。
/// - モニターの接続・切断 / 解像度 / タスクバーの移動 (WM_DISPLAYCHANGE / WM_SETTINGCHANGE) の時だけ置き直す。
/// 周期的なカーソル位置の確認は行わない (CLAUDE.md 3)。マウス フックは格納中だけ動かし、領域の出入りだけを UI へ知らせる。
/// </summary>
public partial class MainWindow
{
    // 拡張モニター用のセンサー (使い回す。格納の解除で Hide、終了時に Close)。
    private readonly List<EdgeSensorWindow> _edgeSensors = new();
    private Action<EdgeSensorWindow>? _edgeSensorEnteredHandler;
    private Action? _displayLayoutAction;
    private bool _displayLayoutPending;
    // WM_DISPLAYCHANGE を受け取ってから、格納中の表示をまだ展開していない (置き直しの時に一度展開する)。
    private bool _displayRevealPending;
    private DispatcherTimer? _displaySettleTimer;
    private bool _displayHookInstalled;
    // ThreeRingHud を出すモニターの作業領域 (DIP)。null なら主モニター。拡張モニターのセンサーから復帰した時に更新する。
    private Rect? _hudWorkArea;

    /// <summary>記憶した Full の左上からモニターを判定する点までのずらし量 (DIP。タイトルバーの内側)。</summary>
    private const double FullProbeOffset = 20;
    /// <summary>下端 (タスクバーの上) の検出領域で展開するまでに最低限とどまる時間 (通過しただけで展開しないため)。</summary>
    private const int BottomRevealMinDelayMs = 300;
    /// <summary>WM_DISPLAYCHANGE の後、モニター構成と DPI が落ち着くのを待ってもう一度置き直すまでの時間。</summary>
    private static readonly TimeSpan DisplaySettleDelay = TimeSpan.FromMilliseconds(500);

    // EnumDisplayMonitors のコールバックの書き込み先 (UI スレッド上で同期的に呼ばれる)。
    [ThreadStatic]
    private static List<IntPtr>? t_enumMonitors;

    // ==================================================================
    // 完全自動隠蔽 (Auto-Hide): 格納中は画面に何も残さず、上端 (下側配置は下端) に触れたら展開する
    // ==================================================================

    private EdgeRevealHook? _edgeRevealHook;
    private DispatcherTimer? _edgeRevealTimer;
    private IntPtr _edgeRevealMonitor;
    // 格納中にウィンドウを隠しているか (低レベル マウス フックで上端を見張っている)。
    private bool _autoHidden;
    private bool _autoHideFailureLogged;

    /// <summary>
    /// 格納 (TopEdgeSensor) に入る時に呼ぶ。フックを登録できたらウィンドウを隠して true (画面に何も残さない)。
    /// 登録できなければ false (呼び出し側は従来の極小バーを出す)。
    /// </summary>
    private bool TryBeginAutoHide()
    {
        _edgeRevealHook ??= CreateEdgeRevealHook();
        if (!_edgeRevealHook.Start(BuildEdgeRevealRequest()))
        {
            if (!_autoHideFailureLogged)
            {
                _autoHideFailureLogged = true;
                AppendEvent("[ WARN ] AUTO HIDE unavailable (mouse hook could not be registered); using the edge bar");
            }

            return false;
        }

        _autoHidden = true;
        HideSecondaryEdgeSensors();
        EdgeRoot.Visibility = Visibility.Collapsed;
        Hide();
        return true;
    }

    /// <summary>格納から戻る (SetUiMode の最後): フックを外し、フォーカスを奪わずにウィンドウを表示する。</summary>
    private void EndAutoHide()
    {
        _edgeRevealTimer?.Stop();
        _edgeRevealMonitor = IntPtr.Zero;
        if (!_autoHidden)
        {
            return;
        }

        _autoHidden = false;
        _edgeRevealHook?.Stop();
        ShowWithoutActivation();
    }

    /// <summary>格納のまま表示方式だけ従来の極小バーへ切り替える (自動隠蔽を続けられなくなった時)。</summary>
    private void SetUiModeEdgeFallback()
    {
        Rect bounds = GetEdgeBounds();
        EdgeRoot.Visibility = Visibility.Visible;
        Width = bounds.Width;
        Height = bounds.Height;
        Left = bounds.Left;
        Top = bounds.Top;
        ShowSecondaryEdgeSensors(bounds);
    }

    private void DisposeAutoHide()
    {
        _edgeRevealTimer?.Stop();
        if (_edgeRevealHook != null)
        {
            _edgeRevealHook.ZoneChanged -= OnEdgeRevealZoneChanged;
            _edgeRevealHook.Dispose();
            _edgeRevealHook = null;
        }

        _autoHidden = false;
    }

    private EdgeRevealHook CreateEdgeRevealHook()
    {
        var hook = new EdgeRevealHook(Dispatcher);
        hook.ZoneChanged += OnEdgeRevealZoneChanged;
        return hook;
    }

    /// <summary>
    /// 検出する位置: 直前がカプセルなら、カプセルの中心の真上 (既定の上端中央スナップなら画面上部中央)、
    /// 下側配置なら作業領域の下端。直前がリングなら上端中央。幅は ui.edge_reveal_width。
    /// </summary>
    private EdgeRevealHook.Request BuildEdgeRevealRequest()
    {
        double width = double.IsFinite(_settings.Ui.EdgeRevealWidth) && _settings.Ui.EdgeRevealWidth > 0 ? _settings.Ui.EdgeRevealWidth : EdgeWidth;
        if (_lastCompactMode != UiMode.MiniCapsule)
        {
            return new EdgeRevealHook.Request(false, 0.5, width);
        }

        Rect work = GetCapsuleWorkArea();
        Point bar = ResolveCapsuleBarPosition(work, _capsuleWidth);
        double fraction = work.Width > 0 ? (bar.X + (_capsuleWidth / 2.0) - work.Left) / work.Width : 0.5;
        return new EdgeRevealHook.Request(IsCapsuleOnBottomSide(work, bar), fraction, width);
    }

    /// <summary>
    /// ポインタが検出領域に入った / 出た。上端は ui.edge_reveal_delay_ms (既定 0 = 即座) 後に、下端は通過するだけで触れるため
    /// 最低 300 ミリ秒とどまった時に展開する。待っている間に出たら取り消す (ワンショット タイマー)。
    /// </summary>
    private void OnEdgeRevealZoneChanged(IntPtr monitor, bool bottom)
    {
        if (!_autoHidden || _uiMode != UiMode.TopEdgeSensor)
        {
            return;
        }

        if (monitor == IntPtr.Zero)
        {
            _edgeRevealTimer?.Stop();
            _edgeRevealMonitor = IntPtr.Zero;
            return;
        }

        int delay = Math.Max(0, _settings.Ui.EdgeRevealDelayMs);
        if (bottom)
        {
            delay = Math.Max(BottomRevealMinDelayMs, delay);
        }

        if (delay == 0)
        {
            RevealOnMonitor(monitor);
            return;
        }

        _edgeRevealMonitor = monitor;
        if (_edgeRevealTimer == null)
        {
            _edgeRevealTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
            _edgeRevealTimer.Tick += OnEdgeRevealTimerTick;
        }

        _edgeRevealTimer.Stop();
        _edgeRevealTimer.Interval = TimeSpan.FromMilliseconds(delay);
        _edgeRevealTimer.Start();
    }

    private void OnEdgeRevealTimerTick(object? sender, EventArgs e)
    {
        _edgeRevealTimer?.Stop();
        IntPtr monitor = _edgeRevealMonitor;
        _edgeRevealMonitor = IntPtr.Zero;
        if (monitor != IntPtr.Zero && _autoHidden && _uiMode == UiMode.TopEdgeSensor)
        {
            RevealOnMonitor(monitor);
        }
    }

    /// <summary>触れたモニターへ直前のモード (カプセル / リング) を移して展開する。</summary>
    private void RevealOnMonitor(IntPtr monitor)
    {
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            MoveModesToMonitor(PixelRectToDip(info.rcWork, VisualTreeHelper.GetDpi(this)));
        }

        _retractTimer?.Stop();
        SetUiMode(_lastCompactMode);
        // 別の仮想デスクトップに切り替えた後の上端タッチでも、確実に今のデスクトップで展開する。
        EnsureOnCurrentVirtualDesktop();
    }

    /// <summary>ThreeRingHud を出すモニターの作業領域。記憶したモニターが外された場合は最も近いモニターの作業領域。</summary>
    private Rect GetHudWorkArea()
    {
        if (_hudWorkArea is not Rect work)
        {
            return SystemParameters.WorkArea;
        }

        return GetWorkAreaAt(new Point(work.Left + (work.Width / 2.0), work.Top + (work.Height / 2.0)));
    }

    /// <summary>
    /// メインウィンドウのセンサー (mainBounds) があるモニター以外の各モニターに、同じ側 (上端 / 下端) のセンサーを置く。
    /// 余ったセンサーは隠す。
    /// </summary>
    private void ShowSecondaryEdgeSensors(Rect mainBounds)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        Rect mainWork = GetWorkAreaAt(new Point(mainBounds.Left + (mainBounds.Width / 2.0), mainBounds.Top + (mainBounds.Height / 2.0)));
        // メインのセンサーが作業領域の下端にあれば、他のモニターでも下端に置く (カプセルの下側配置)。
        bool bottom = mainBounds.Top + (mainBounds.Height / 2.0) > mainWork.Top + (mainWork.Height / 2.0);
        IntPtr home = NativeMethods.MonitorFromPoint(ToPixel(new Point(mainBounds.Left + (mainBounds.Width / 2.0), mainBounds.Top + (mainBounds.Height / 2.0)), dpi), NativeMethods.MONITOR_DEFAULTTONEAREST);

        List<IntPtr> monitors = EnumerateMonitors();
        Brush status = EdgeStatusBar.Background;
        int used = 0;
        for (int i = 0; i < monitors.Count; i++)
        {
            IntPtr monitor = monitors[i];
            if (monitor == home)
            {
                continue;
            }

            var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                continue;
            }

            Rect work = PixelRectToDip(info.rcWork, dpi);
            // メインのセンサー (GetEdgeBounds) と同じく、復帰するカプセルの中心の真上に置く (既定の上端中央なら画面上部中央)。
            // 直前がリングなら上端中央。
            double centerX = _lastCompactMode == UiMode.MiniCapsule
                ? ResolveCapsuleBarOnMonitor(work).X + (_capsuleWidth / 2.0)
                : work.Left + (work.Width / 2.0);
            var bounds = new Rect(
                Math.Max(work.Left, Math.Min(centerX - (EdgeWidth / 2.0), work.Right - EdgeWidth)),
                bottom ? work.Bottom - EdgeHeight : work.Top,
                EdgeWidth,
                EdgeHeight);
            if (HasNeighborBeyondEdge(info.rcMonitor, bottom, (int)Math.Round((bounds.Left + (EdgeWidth / 2.0)) * dpi.DpiScaleX)))
            {
                continue;
            }

            EdgeSensorWindow sensor;
            if (used < _edgeSensors.Count)
            {
                sensor = _edgeSensors[used];
            }
            else
            {
                sensor = new EdgeSensorWindow();
                _edgeSensorEnteredHandler ??= OnSecondaryEdgeSensorEntered;
                sensor.Entered += _edgeSensorEnteredHandler;
                _edgeSensors.Add(sensor);
            }

            used++;
            sensor.Place(work, bounds, status);
        }

        for (int i = used; i < _edgeSensors.Count; i++)
        {
            if (_edgeSensors[i].IsVisible)
            {
                _edgeSensors[i].Hide();
            }
        }
    }

    private void HideSecondaryEdgeSensors()
    {
        for (int i = 0; i < _edgeSensors.Count; i++)
        {
            if (_edgeSensors[i].IsVisible)
            {
                _edgeSensors[i].Hide();
            }
        }
    }

    /// <summary>格納中のセンサーの状態バーをメインのエッジバーと同じ色にする (状態が変わった時だけ呼ばれる)。</summary>
    private void SyncSecondaryEdgeSensorStatus()
    {
        Brush status = EdgeStatusBar.Background;
        for (int i = 0; i < _edgeSensors.Count; i++)
        {
            if (_edgeSensors[i].IsVisible)
            {
                _edgeSensors[i].SetStatusBrush(status);
            }
        }
    }

    /// <summary>終了時: センサーのイベントを外して閉じる。</summary>
    private void CloseSecondaryEdgeSensors()
    {
        for (int i = 0; i < _edgeSensors.Count; i++)
        {
            EdgeSensorWindow sensor = _edgeSensors[i];
            if (_edgeSensorEnteredHandler != null)
            {
                sensor.Entered -= _edgeSensorEnteredHandler;
            }

            sensor.Close();
        }

        _edgeSensors.Clear();
    }

    /// <summary>
    /// 拡張モニターのセンサーにマウスが入った: カプセル / リングをそのモニターへ移して直前のモードで復帰する。
    /// カプセルはスナップ先 (上端中央など) を保ったまま、自由配置なら作業領域内の相対位置を保ったまま移す。
    /// </summary>
    private void OnSecondaryEdgeSensorEntered(EdgeSensorWindow sensor)
    {
        if (_uiMode != UiMode.TopEdgeSensor || !sensor.IsVisible)
        {
            return;
        }

        MoveModesToMonitor(sensor.WorkArea);
        _retractTimer?.Stop();
        SetUiMode(_lastCompactMode);
        EnsureOnCurrentVirtualDesktop();
    }

    /// <summary>
    /// Full / ThreeRingHud / MiniCapsule を出すモニターをまとめて work のモニターへ移す (SetUiMode のモード切り替えと、
    /// 拡張モニターのセンサーからの復帰で呼ぶ)。リングは上端中央、Full は作業領域内の相対位置を保ち、
    /// カプセルはスナップ先を保ったまま移す。カプセルが別のモニターから移った時だけ ui_state.json に記憶する。
    /// </summary>
    private void MoveModesToMonitor(Rect work)
    {
        _hudWorkArea = work;

        if (_hasFullPosition)
        {
            // 記憶した Full の位置はタイトルバーの左上付近で、どのモニターにあるかを判定する (復帰時に作業領域内へ戻すため常に画面内)。
            Rect fullWork = GetWorkAreaAt(new Point(_fullPosition.X + FullProbeOffset, _fullPosition.Y + FullProbeOffset));
            if (fullWork != work)
            {
                _fullPosition = new Point(work.Left + (_fullPosition.X - fullWork.Left), work.Top + (_fullPosition.Y - fullWork.Top));
            }
        }

        if (GetCapsuleWorkArea() == work)
        {
            return;
        }

        Point bar = ResolveCapsuleBarOnMonitor(work);
        _uiState.CapsuleLeft = bar.X;
        _uiState.CapsuleTop = bar.Y;
        _uiState.HasCapsulePosition = true;
        if (!_uiState.TrySave(out string? error))
        {
            AppendEvent("[ WARN ] CAPSULE POSITION not saved: " + error);
        }

        AppendEvent("[ INFO ] CAPSULE -> monitor at " + ((int)work.Left).ToString(CultureInfo.InvariantCulture) + "," + ((int)work.Top).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>このウィンドウが今あるモニター (最も重なりの大きいモニター) の作業領域 (DIP)。ハンドルが無ければ null。</summary>
    private Rect? GetWindowMonitorWorkArea()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return null;
        }

        return PixelRectToDip(info.rcWork, VisualTreeHelper.GetDpi(this));
    }

    /// <summary>
    /// カプセルを別のモニター (work) へ移した時のピル部分の左上 (DIP)。スナップ先はそのまま使い、
    /// 自由配置なら今のモニターの作業領域内での相対位置を保つ。
    /// </summary>
    private Point ResolveCapsuleBarOnMonitor(Rect work)
    {
        Rect oldWork = GetCapsuleWorkArea();
        Point oldBar = ResolveCapsuleBarPosition(oldWork, _capsuleWidth);
        Point bar = _uiState.CapsuleAnchor == CapsuleAnchor.Free
            ? new Point(work.Left + (oldBar.X - oldWork.Left), work.Top + (oldBar.Y - oldWork.Top))
            : ResolveAnchorPosition(_uiState.CapsuleAnchor, work, _capsuleWidth, oldBar);
        return ClampBarToWorkArea(bar, work, _capsuleWidth);
    }

    /// <summary>モニター構成 / 作業領域の変更通知を受け取る (OnSourceInitialized で 1 回だけ登録する)。</summary>
    private void InstallDisplayChangeHook()
    {
        if (_displayHookInstalled)
        {
            return;
        }

        HwndSource? source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        if (source == null)
        {
            return;
        }

        source.AddHook(DisplayChangeWndProc);
        _displayHookInstalled = true;
    }

    /// <summary>
    /// WM_DISPLAYCHANGE (モニターの接続・切断 / 複製・拡張・単一画面の切り替え / 解像度) と WM_SETTINGCHANGE (SPI_SETWORKAREA。
    /// タスクバーの移動等) を受け取ったら、どの表示モードでも置き直す (2026-10-28 変更: 以前は格納中だけで、Full / カプセル / リングの表示中に
    /// 複製と拡張を切り替えると画面外や古い領域 (SetWindowRgn) のまま消えていた)。
    /// 通知は続けて何通も届くため Background 優先度でまとめて 1 回置き直し、WM_DISPLAYCHANGE の時は GPU ドライバのモニター再構成と
    /// DPI が落ち着く 500 ミリ秒後にもワンショット タイマーで 1 回だけ置き直す (常時動くタイマーは使わない)。
    /// </summary>
    private IntPtr DisplayChangeWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        bool displayChanged = msg == NativeMethods.WM_DISPLAYCHANGE;
        bool layoutChanged = displayChanged ||
                             (msg == NativeMethods.WM_SETTINGCHANGE && wParam.ToInt64() == NativeMethods.SPI_SETWORKAREA);
        if (!layoutChanged)
        {
            return IntPtr.Zero;
        }

        if (displayChanged)
        {
            // 格納中にディスプレイ構成が変わると見失うため、置き直しの時に直前のコンパクト表示を一度展開する。
            _displayRevealPending = true;
            if (_displaySettleTimer == null)
            {
                _displaySettleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = DisplaySettleDelay };
                _displaySettleTimer.Tick += OnDisplaySettleTimerTick;
            }

            _displaySettleTimer.Stop();
            _displaySettleTimer.Start();
        }

        if (!_displayLayoutPending)
        {
            _displayLayoutPending = true;
            _displayLayoutAction ??= RunDisplayLayout;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, _displayLayoutAction);
        }

        return IntPtr.Zero;
    }

    private void RunDisplayLayout()
    {
        _displayLayoutPending = false;
        RelayoutForDisplayChange();
    }

    /// <summary>モニター構成が落ち着いた後 (WM_DISPLAYCHANGE から 500 ミリ秒) の 1 回だけの置き直し。</summary>
    private void OnDisplaySettleTimerTick(object? sender, EventArgs e)
    {
        _displaySettleTimer?.Stop();
        RelayoutForDisplayChange();
        _displayRevealPending = false;
    }

    /// <summary>
    /// 新しいモニター構成に合わせて今の表示モードを置き直す。
    /// - Full: 今あるモニター (無くなっていれば最も近いモニター) の作業領域に収まるよう縮め、はみ出していれば内側へ戻す (最大化中は OS に任せる)
    /// - MiniCapsule: 幅・位置 (スナップ先) を作業領域から決め直し、レイアウト反映後にピル形状の領域 (SetWindowRgn) を作り直す
    /// - ThreeRingHud: HUD のモニターの上端中央へ置き直す
    /// - TopEdgeSensor: 完全自動隠蔽中にディスプレイ構成が変わった時は、直前のコンパクト表示を新しい画面の上端に一度展開し、
    ///   その後は通常の自動格納 (EvaluateAutoRetract) に任せる。作業領域だけが変わった時は検出領域 / センサーを置き直す
    /// </summary>
    private void RelayoutForDisplayChange()
    {
        switch (_uiMode)
        {
            case UiMode.Full:
                if (WindowState == WindowState.Normal)
                {
                    FitFullSizeToWorkArea(GetWindowMonitorWorkArea() ?? SystemParameters.WorkArea);
                    KeepFullWindowInsideWorkArea();
                }

                break;
            case UiMode.MiniCapsule:
                _capsuleWidth = Math.Clamp(Math.Ceiling(MeasureCapsuleRequiredWidth()), CapsuleMinWidth, CapsuleMaxWidth);
                ApplyCapsuleGeometry();
                ApplyCapsuleRegion();
                // 座標の反映後のレイアウトでもう一度サイズと領域を合わせる (表示倍率が変わった時の実ピクセルのずれを直す)。
                ScheduleWindowSizeReapply();
                break;
            case UiMode.FloatingOrb:
                // モニターが外れた / 作業領域が変わった: 最も近いモニターの作業領域へ収め直し、円の領域を作り直す。
                ApplyOrbGeometry();
                ScheduleWindowSizeReapply();
                break;
            case UiMode.ThreeRingHud:
                Rect hud = TopCenterBounds(HudWidth, HudHeight, GetHudWorkArea());
                Width = hud.Width;
                Height = hud.Height;
                Left = hud.Left;
                Top = hud.Top;
                break;
            case UiMode.TopEdgeSensor:
                if (_autoHidden && _displayRevealPending)
                {
                    _displayRevealPending = false;
                    AppendEvent("[ INFO ] DISPLAY CHANGED -> showing the compact view");
                    _retractTimer?.Stop();
                    SetUiMode(_lastCompactMode);
                    return;
                }

                RelayoutEdgeSensors();
                break;
        }

        ApplyWindowZOrder();
    }

    /// <summary>終了時: ディスプレイ変更のワンショット タイマーを止める。</summary>
    private void DisposeDisplayChangeSupport()
    {
        if (_displaySettleTimer != null)
        {
            _displaySettleTimer.Stop();
            _displaySettleTimer.Tick -= OnDisplaySettleTimerTick;
            _displaySettleTimer = null;
        }
    }

    /// <summary>格納中にモニター構成 / 作業領域が変わった: メインのセンサーと拡張モニターのセンサーを置き直す。</summary>
    private void RelayoutEdgeSensors()
    {
        if (_uiMode != UiMode.TopEdgeSensor)
        {
            return;
        }

        if (_autoHidden)
        {
            // 完全自動隠蔽中: 新しいモニター構成で検出領域を作り直す (フックを登録し直す)。
            if (!_edgeRevealHook!.Start(BuildEdgeRevealRequest()))
            {
                AppendEvent("[ WARN ] AUTO HIDE could not be re-armed after the display change; showing the edge bar");
                EndAutoHide();
                SetUiModeEdgeFallback();
            }

            return;
        }

        Rect bounds = GetEdgeBounds();
        Width = bounds.Width;
        Height = bounds.Height;
        Left = bounds.Left;
        Top = bounds.Top;
        ShowSecondaryEdgeSensors(bounds);
    }

    /// <summary>センサーの辺 (上端 / 下端) のすぐ外側の、センサー中央の位置に別のモニターがあるか。</summary>
    private static bool HasNeighborBeyondEdge(NativeMethods.RECT monitorRect, bool bottom, int centerX)
    {
        var probe = new NativeMethods.POINT
        {
            X = centerX,
            // RECT の Bottom は範囲に含まれないため、下側はその座標自体が外側になる。
            Y = bottom ? monitorRect.Bottom : monitorRect.Top - 1,
        };
        return NativeMethods.MonitorFromPoint(probe, NativeMethods.MONITOR_DEFAULTTONULL) != IntPtr.Zero;
    }

    private static NativeMethods.POINT ToPixel(Point point, DpiScale dpi)
    {
        return new NativeMethods.POINT
        {
            X = (int)Math.Round(point.X * dpi.DpiScaleX),
            Y = (int)Math.Round(point.Y * dpi.DpiScaleY),
        };
    }

    /// <summary>実ピクセルの矩形を、このウィンドウの表示倍率で DIP に換算する (GetWorkAreaAt と同じ座標系)。</summary>
    private static Rect PixelRectToDip(NativeMethods.RECT rect, DpiScale dpi)
    {
        return new Rect(
            rect.Left / dpi.DpiScaleX,
            rect.Top / dpi.DpiScaleY,
            Math.Max(1.0, (rect.Right - rect.Left) / dpi.DpiScaleX),
            Math.Max(1.0, (rect.Bottom - rect.Top) / dpi.DpiScaleY));
    }

    private static unsafe List<IntPtr> EnumerateMonitors()
    {
        var monitors = new List<IntPtr>(4);
        t_enumMonitors = monitors;
        try
        {
            NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, &EnumMonitorCallback, IntPtr.Zero);
        }
        finally
        {
            t_enumMonitors = null;
        }

        return monitors;
    }

    [UnmanagedCallersOnly]
    private static unsafe int EnumMonitorCallback(IntPtr monitor, IntPtr hdc, NativeMethods.RECT* rect, IntPtr data)
    {
        try
        {
            t_enumMonitors?.Add(monitor);
            return 1;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ FAIL ] EnumDisplayMonitors callback: {ex.Message}");
            return 0;
        }
    }
}
