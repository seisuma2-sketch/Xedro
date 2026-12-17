using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>MiniCapsule の拡張パネル (ピルの下、下側配置では上に 1 つだけ出す)。</summary>
internal enum CapsulePanel
{
    None,
    /// <summary>クイックピア接続リスト。</summary>
    Peers,
    /// <summary>受信カード (サムネイル + [ 開く ] [ フォルダ ])。</summary>
    Received,
    /// <summary>拡大ドロップゾーン (ファイルをドラッグしている間だけ)。</summary>
    Drop,
}

/// <summary>4 段階の省電力 UI モード (仕様書 3.10 / 7.1)。</summary>
public enum UiMode
{
    /// <summary>THROW DECK 1240 x 780。</summary>
    Full,
    /// <summary>3 連サークルゲージ HUD 330 x 175。</summary>
    ThreeRingHud,
    /// <summary>1 行ピル型バー 430 - 470 x 44 (スナップ配置。既定は画面上部中央)。</summary>
    MiniCapsule,
    /// <summary>画面最上部 (カプセルが下端スナップの時は最下部) の極小バー 320 x 8。</summary>
    TopEdgeSensor,
    /// <summary>デスクトップ常駐の正円のフローティングオーブ 50 x 50 (MainWindow.Orb.cs)。</summary>
    FloatingOrb,
}

/// <summary>
/// UI モード遷移と自動エッジ格納 (仕様書 7.1)。
/// - Full -&gt; MiniCapsule: [ _ ] / Full -&gt; ThreeRingHud: 右クリック / [ リング ] / Copilot キー
/// - MiniCapsule / ThreeRingHud -&gt; Full: ダブルクリック / [展開]、相互切替: [リング] / [カプセル化]
/// - MiniCapsule / ThreeRingHud でピン留め OFF かつカメラスリープ中なら、マウス離脱から 3.5 秒で TopEdgeSensor へ格納
/// - TopEdgeSensor にマウスが入った瞬間 (0 秒) に直前のモードへ復帰
/// - Full の [ 全画面 ] / タイトルバーのダブルクリックで最大化と元のサイズを切り替え、ThreeRingHud の [全画面] は Full を最大化して開く
/// - Full の基準サイズが作業領域より大きい画面 (低解像度 / 高い表示倍率 / 縦横比の違うモニター) では作業領域に収まる大きさに縮める
/// - MiniCapsule はドラッグ移動の後に作業領域の上端 / 下端 (タスクバー上部) の左・中央・右へスナップし、位置を ui_state.json に記憶する
/// - MiniCapsule の幅は接続先の PC 名に合わせて 430 - 470 px で伸縮し、接続チップでクイックピア接続リストを開くとウィンドウの高さを伸ばす
/// 格納タイマーはマウス離脱時だけ動くワンショットで、表示中に周期処理は行わない。サイズ変更と領域 (SetWindowRgn) の掛け直しは、
/// 状態が変わった時だけ行う。
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan AutoRetractDelay = TimeSpan.FromSeconds(3.5);

    private const double FullMinWidth = 960;
    private const double FullMinHeight = 600;
    private const double HudWidth = 368;
    private const double HudHeight = 206;
    /// <summary>MiniCapsule の基準幅と、接続先の PC 名が長い時に広げる上限 (それでも収まらなければ末尾省略 + ツールチップ)。</summary>
    // 右端のボタン列にオーブ表示ボタン (28 + 余白) を足したため、チップが欠けないよう 30 DIP 広げる (2026-11-09。旧 400 - 440)。
    private const double CapsuleMinWidth = 430;
    private const double CapsuleMaxWidth = 470;
    private const double CapsuleHeight = 56;
    /// <summary>カプセルの拡張パネル (クイックピア接続リスト / 受信カード / ドロップゾーン) の角丸半径 (XAML の CornerRadius と同じ値)。</summary>
    private const double CapsulePeerPanelCornerRadius = 10;
    /// <summary>スナップ先との距離 (DIP) がこれ以下ならスナップする。</summary>
    private const double CapsuleSnapDistance = 64;
    /// <summary>左右のスナップ先で画面端から空ける余白 (DIP)。上端は従来どおり端に接する。</summary>
    private const double CapsuleSideMargin = 8;
    /// <summary>下端 (タスクバー上部) のスナップ先で作業領域の下端から空ける余白 (DIP)。</summary>
    private const double CapsuleBottomMargin = 6;
    /// <summary>ドラッグしても位置がほぼ変わらない (クリックだけ) とみなす移動量 (DIP)。</summary>
    private const double CapsuleDragThreshold = 2;
    private const double EdgeWidth = 320;
    private const double EdgeHeight = 8;
    /// <summary>Full / ThreeRingHud の外枠 (OuterBorder) の太さ (DIP)。アプリの境界が背景に埋もれないよう 2 px にする。</summary>
    private const double FrameThickness = 2;
    /// <summary>Full (THROW DECK) の基準サイズ (仕様書 3.10)。復帰時は常にこの定数値を直接代入する。</summary>
    private const double FullWidth = 1240;
    private const double FullHeight = 780;

    private static readonly CapsuleAnchor[] s_snapAnchors =
    {
        CapsuleAnchor.TopCenter,
        CapsuleAnchor.BottomCenter,
        CapsuleAnchor.MiddleLeft,
        CapsuleAnchor.MiddleRight,
    };

    /// <summary>リストを開いている間、接続チップの矢印を上向きにする (Frozen)。</summary>
    private static readonly Transform s_flipVertical = CreateFlipVertical();

    private const string RetractTimerId = "modes.retract";
    private UiMode _uiMode = UiMode.Full;
    private UiMode _lastCompactMode = UiMode.MiniCapsule;
    private UiMode _modeBeforeHud = UiMode.Full;
    // Full 時はサイズを記憶せず位置 (Left / Top) だけを記憶する。
    private Point _fullPosition;
    private bool _hasFullPosition;
    private bool _pinned;
    private Action? _reapplyWindowSizeAction;
    // MiniCapsule のピル形状の領域を掛けているか (ApplyCapsuleRegion / ClearCapsuleRegion)。
    private bool _capsuleRegionApplied;
    // MiniCapsule の大きさが決めた値から外れた時の、続けての掛け直しの回数 (OnRenderSizeChanged)。
    private int _capsuleSizeFixAttempts;
    // ドラッグ中のファイルがカプセルの上にあるか (ドロップゾーン表示)。
    private bool _capsuleDragOver;
    // ドラッグが始まる前に出していた拡張パネル (ドラッグが終わったら受信カードだけ戻す)。
    private CapsulePanel _panelBeforeDrag;
    // MiniCapsule の現在の幅 (430 - 470) とウィンドウ全体の高さ (44 + 開いているクイックピア接続リスト)。
    private double _capsuleWidth = CapsuleMinWidth;
    private double _capsuleWindowHeight = CapsuleHeight;
    // カプセルの拡張パネル (ピルの下、下側配置では上) に今出しているもの。1 つだけを出す。
    private CapsulePanel _capsulePanel;
    // クイックピア接続リストをピルの上に置いているか (下端スナップ / 画面の下半分の自由配置)。
    private bool _capsuleListAbove;
    private bool _capsuleRowsArranged;
    // カプセルの位置 (スナップ先 + 座標)。起動時に ui_state.json から読み、ドラッグ移動の後だけ書き込む。
    private readonly UiState _uiState = UiState.Load();

    // カプセルのファイルチップに出す転送速度 (進捗通知の時だけ計算する)。
    private long _xferRateStartTimestamp;
    private long _xferRateBaseBytes;
    private long _xferRateLastBytes;
    private string? _xferRateFileName;
    private bool _xferRateOutgoing;
    private string _xferRateText = "";
    private string _xferEtaText = "";
    private string _xferEtaClockText = "";

    public UiMode CurrentUiMode => _uiMode;

    private void StopRetractTimer() => TickScheduler.Cancel(RetractTimerId);

    /// <summary>表示モードを切り替える。サイズ・位置・最前面・ウィンドウ枠をモードに合わせて変更する。</summary>
    private void SetUiMode(UiMode mode)
    {
        if (mode == _uiMode)
        {
            return;
        }

        // 切り替え後のモードは、ウィンドウが今あるモニターに出す (拡張モニターで Full からカプセル / リングにした時など)。
        // 格納中からの復帰は、触れたモニター (RevealOnMonitor / OnSecondaryEdgeSensorEntered で決定済み) に出すため除く。
        Rect? currentWork = _uiMode != UiMode.TopEdgeSensor ? GetWindowMonitorWorkArea() : null;

        // サイズは常に明示値で管理する (内容に合わせた自動拡大を許さない)。
        SizeToContent = SizeToContent.Manual;
        if (WindowState != WindowState.Normal)
        {
            WindowState = WindowState.Normal;
        }

        if (_uiMode == UiMode.Full)
        {
            _fullPosition = new Point(Left, Top);
            _hasFullPosition = true;
        }

        StopRetractTimer();
        if (mode != UiMode.FloatingOrb)
        {
            // オーブを離れる: ホバー / 押下 / ドラッグ / ドロップの受け入れの状態を残さない (次にオーブへ戻った時に 1 等星のまま固まらないように)。
            if (_orbPressed || _orbDragging)
            {
                _orbPressed = false;
                _orbDragging = false;
                OrbRoot.ReleaseMouseCapture();
            }

            TickScheduler.Cancel(OrbClickTimerId);
            StopOrbTwinkle();
            _orbHover = false;
            _orbDragOver = false;
        }

        if (mode == UiMode.ThreeRingHud && _uiMode != UiMode.ThreeRingHud)
        {
            _modeBeforeHud = _uiMode == UiMode.TopEdgeSensor ? _lastCompactMode : _uiMode;
        }

        _uiMode = mode;
        if (mode is UiMode.MiniCapsule or UiMode.ThreeRingHud)
        {
            _lastCompactMode = mode;
        }

        if (currentWork is Rect followWork)
        {
            MoveModesToMonitor(followWork);
        }

        FullRoot.Visibility = mode == UiMode.Full ? Visibility.Visible : Visibility.Collapsed;
        HudRoot.Visibility = mode == UiMode.ThreeRingHud ? Visibility.Visible : Visibility.Collapsed;
        CapsuleRoot.Visibility = mode == UiMode.MiniCapsule ? Visibility.Visible : Visibility.Collapsed;
        EdgeRoot.Visibility = mode == UiMode.TopEdgeSensor ? Visibility.Visible : Visibility.Collapsed;
        OrbRoot.Visibility = mode == UiMode.FloatingOrb ? Visibility.Visible : Visibility.Collapsed;
        // MiniCapsule / オーブは内側 (ピル / 円) で縁取るため、四角い外枠を出さない。
        OuterBorder.BorderThickness = mode is UiMode.TopEdgeSensor or UiMode.MiniCapsule or UiMode.FloatingOrb ? new Thickness(0) : new Thickness(FrameThickness);
        if (mode != UiMode.TopEdgeSensor)
        {
            // 拡張モニターのセンサーは格納中だけ置く (表示中は他のモニターの上端をふさがない)。
            HideSecondaryEdgeSensors();
        }
        // 拡張パネル (クイックピア接続リスト / 受信カード) はモードを変えるたびに閉じる (次に開くまでウィンドウを伸ばさない)。
        SetCapsulePanel(CapsulePanel.None, applyGeometry: false);
        CloseReceivedCard(applyGeometry: false);
        if (mode is not (UiMode.MiniCapsule or UiMode.FloatingOrb))
        {
            ClearCapsuleRegion();
        }

        if (mode == UiMode.Full)
        {
            // 通常ウィンドウ (スナップ・リサイズ可) に戻す。枠スタイルを先に確定させてからサイズを代入する。
            Topmost = false;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            System.Windows.Shell.WindowChrome? fullChrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
            if (fullChrome != null)
            {
                fullChrome.ResizeBorderThickness = new Thickness(4);
            }
            MinWidth = FullMinWidth;
            MinHeight = FullMinHeight;
            Rect fullArea = currentWork ?? SystemParameters.WorkArea;
            (double fullWidth, double fullHeight) = FitFullSizeToWorkArea(fullArea);
            Point position = _hasFullPosition ? _fullPosition : CenteredBounds(fullWidth, fullHeight, fullArea).TopLeft;
            Width = fullWidth;
            Height = fullHeight;
            // 下端 / 右端が作業領域からはみ出すと承認バー等が画面外に隠れるため、記憶位置も作業領域内に戻す。
            Left = Math.Max(fullArea.Left, Math.Min(position.X, fullArea.Right - fullWidth));
            Top = Math.Max(fullArea.Top, Math.Min(position.Y, fullArea.Bottom - fullHeight));
            SetCornerPreference(NativeMethods.DWMWCP_DEFAULT);
            ApplyColorlessWindowTransparency(_capsuleTheme == CapsuleTheme.ColorlessGlass, _settings.Ui.UiTheme);
            ScheduleWindowSizeReapply();
        }
        else
        {
            // キャプション / サイズ枠を外して最小トラッキングサイズの制約を受けないようにする。
            // 重なり順は下の ApplyWindowZOrder だけで決める (一旦 Topmost = true にしてから戻すと、最前面のレイヤーに居座るため)。
            MinWidth = 0;
            MinHeight = 0;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None;
            // コンパクト / オーブ時はリサイズ枠の当たり判定 (ResizeBorderThickness) を 0 にして端のズレ・誤反応を防ぐ。
            System.Windows.Shell.WindowChrome? compactChrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
            if (compactChrome != null)
            {
                compactChrome.ResizeBorderThickness = new Thickness(0);
            }
            if (mode == UiMode.MiniCapsule)
            {
                // 表示内容 (相手の PC 名など) に合わせた幅で、記憶したスナップ先へ置く。
                _capsuleWidth = Math.Clamp(Math.Ceiling(MeasureCapsuleRequiredWidth()), CapsuleMinWidth, CapsuleMaxWidth);
                ApplyCapsuleGeometry();
            }
            else if (mode == UiMode.FloatingOrb)
            {
                // 記録した位置 (無ければカプセルのモニターの右端寄り) に直径 78 px の正円 (+ 十字の光条) で置く。
                ApplyOrbGeometry();
            }
            else
            {
                Rect bounds = mode == UiMode.ThreeRingHud ? TopCenterBounds(HudWidth, HudHeight, GetHudWorkArea()) : GetEdgeBounds();
                Width = bounds.Width;
                Height = bounds.Height;
                Left = bounds.Left;
                Top = bounds.Top;
                if (mode == UiMode.TopEdgeSensor && !TryBeginAutoHide())
                {
                    // 低レベル マウス フックを使えない時だけ、従来の 320 x 8 の極小バー (各モニター) で待つ。
                    ShowSecondaryEdgeSensors(bounds);
                }
            }

            // MiniCapsule の角はウィンドウ領域 (ApplyCapsuleRegion) で抜くため、DWM の角丸とは重ねない。
            SetCornerPreference(mode is UiMode.TopEdgeSensor or UiMode.MiniCapsule or UiMode.FloatingOrb ? NativeMethods.DWMWCP_DONOTROUND : NativeMethods.DWMWCP_ROUNDSMALL);
            ApplyColorlessWindowTransparency(_capsuleTheme == CapsuleTheme.ColorlessGlass, _settings.Ui.UiTheme);
            ScheduleWindowSizeReapply();
        }

        // コンパクト表示はどの仮想デスクトップにも出す (WS_EX_TOOLWINDOW)。Full はタスクバーに出る通常のウィンドウへ戻す。
        ApplyVirtualDesktopPinStyle(mode != UiMode.Full);
        // 重なり順 (ui.z_order_mode: 上にする = 最前面 / 下にする = 他のアプリを触ると背面へ)。
        ApplyWindowZOrder();
        // 次回起動時 (PC シャットダウン後を含む) に前回終了時の形を引き継げるよう記録する。
        SaveLastExitMode();
        // PC 負荷オーラの計測はオーブの間だけ。オーブを離れたら直近の履歴の表示も消す。
        UpdateCpuAuraSampling();
        if (mode != UiMode.FloatingOrb)
        {
            HideRecentToast();
        }

        if (mode != UiMode.TopEdgeSensor)
        {
            // 完全自動隠蔽から戻る: 位置とサイズを決めた後で、前面のアプリからフォーカスを奪わずに表示する。
            EndAutoHide();
            // ShowWithoutActivation の後に最前面 Z オーダーを確実に再適用する。
            ApplyWindowZOrder();
        }

        UpdatePowerPolling();
        UpdateAppPowerState();
        RefreshCompactViews();
        if (mode == UiMode.FloatingOrb)
        {
            UpdateOrbVisuals();
        }

        EvaluateAutoRetract();
    }

    /// <summary>
    /// WindowStyle を None と SingleBorderWindow の間で切り替えると、WPF は非クライアント枠の再計算で
    /// クライアント領域を保ったままウィンドウを広げることがある。スタイル変更が反映された後
    /// (Loaded 優先度) に、現在モードのサイズをもう一度代入して膨張を打ち消す。
    /// MiniCapsule では幅 / 高さ / 位置の変更後の領域 (SetWindowRgn) の掛け直しもここで行う。
    /// </summary>
    private void ScheduleWindowSizeReapply()
    {
        _reapplyWindowSizeAction ??= ReapplyWindowSize;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, _reapplyWindowSizeAction);
    }

    private void ReapplyWindowSize()
    {
        SizeToContent = SizeToContent.Manual;
        if (WindowState != WindowState.Normal)
        {
            return;
        }

        if (_uiMode == UiMode.MiniCapsule)
        {
            // サイズと位置を確定させてから (レイアウト反映後に) ピル形状 + リストの領域を掛ける。
            ApplyCapsuleGeometry();
            ApplyCapsuleRegion();
            return;
        }

        if (_uiMode == UiMode.FloatingOrb)
        {
            // 大きさ / 位置を戻してから円の領域を掛け直す。
            ApplyOrbGeometry();
            ApplyWindowZOrder();
            return;
        }

        (double width, double height) = _uiMode switch
        {
            UiMode.Full => FitFullSizeToWorkArea(GetWindowMonitorWorkArea() ?? SystemParameters.WorkArea),
            UiMode.ThreeRingHud => (HudWidth, HudHeight),
            _ => (EdgeWidth, EdgeHeight),
        };

        if (Width != width)
        {
            Width = width;
        }

        if (Height != height)
        {
            Height = height;
        }

        ApplyWindowZOrder();
    }

    /// <summary>MiniCapsule のサイズ / 位置を変え、レイアウト反映後に領域を掛け直す (状態が変わった時だけ呼ぶ)。</summary>
    private void UpdateCapsuleGeometry()
    {
        if (_uiMode != UiMode.MiniCapsule)
        {
            return;
        }

        ApplyCapsuleGeometry();
        ScheduleWindowSizeReapply();
    }

    /// <summary>
    /// MiniCapsule のウィンドウの幅・高さ・位置を決める。ピル部分は記憶したスナップ先 (または自由配置の座標) に固定し、
    /// クイックピア接続リストを開いている時は、上側配置ならピルの下へ、下端スナップ (タスクバー上部) ならピルの上へ高さを伸ばす。
    /// </summary>
    private void ApplyCapsuleGeometry()
    {
        Rect work = GetCapsuleWorkArea();
        Point bar = ResolveCapsuleBarPosition(work, _capsuleWidth);
        bool listAbove = IsCapsuleOnBottomSide(work, bar);
        ArrangeCapsuleRows(listAbove);

        double panelHeight = _capsulePanel != CapsulePanel.None ? MeasureCapsuleExtensionHeight(_capsuleWidth) : 0.0;
        double height = CapsuleHeight + panelHeight;
        double top = listAbove ? bar.Y - panelHeight : bar.Y;
        _capsuleWindowHeight = height;
        if (Width != _capsuleWidth)
        {
            Width = _capsuleWidth;
        }

        if (Height != height)
        {
            Height = height;
        }

        if (Left != bar.X)
        {
            Left = bar.X;
        }

        if (Top != top)
        {
            Top = top;
        }

        if (_capsulePanel == CapsulePanel.None)
        {
            // パネルを開いていない時はピル単独。レイアウトの反映 (ApplyCapsuleRegion) を待たずに、決めたサイズからピル形の領域を
            // すぐ掛け、切り替え直後の 1 フレームでも四角いウィンドウ (ピルの下の黒い矩形) が見えないようにする。
            ApplyCapsulePillRegionFromSize(_capsuleWidth, CapsuleHeight);
        }
    }

    /// <summary>
    /// ウィンドウ左上を基準に、幅 x 高さ (DIP) のピル (角丸の半径 = 高さの半分) の領域を掛ける。
    /// レイアウト前 (CapsuleBorder がまだ配置されていない) でも使える、サイズだけから作る領域。
    /// </summary>
    private void ApplyCapsulePillRegionFromSize(double width, double height)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        int right = (int)Math.Round(width * dpi.DpiScaleX);
        int bottom = (int)Math.Round(height * dpi.DpiScaleY);
        if (right <= 0 || bottom <= 0)
        {
            return;
        }

        IntPtr region = NativeMethods.CreateRoundRectRgn(0, 0, right + 1, bottom + 1, bottom, bottom);
        if (region == IntPtr.Zero)
        {
            return;
        }

        if (NativeMethods.SetWindowRgn(hwnd, region, true) == 0)
        {
            NativeMethods.DeleteObject(region);
            return;
        }

        _capsuleRegionApplied = true;
    }

    /// <summary>
    /// MiniCapsule のウィンドウが決めた大きさ (幅 x 44 px、パネルを開いている時はその分の高さ) から外れた時
    /// (枠スタイルの切り替えで WPF がクライアント領域を保ったまま広げた等) は、大きさと領域を掛け直す。
    /// 縮められない状態で掛け直しを繰り返さないよう、続けての掛け直しは 3 回まで (大きさが合えば数え直す)。
    /// </summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_uiMode is not (UiMode.MiniCapsule or UiMode.FloatingOrb) || WindowState != WindowState.Normal)
        {
            _capsuleSizeFixAttempts = 0;
            return;
        }

        // オーブは 72 x 72 (円 + 光条) から外れたら同じく掛け直す (四角いウィンドウのまま見せない)。
        double expectedWidth = _uiMode == UiMode.FloatingOrb ? OrbWindowSize : _capsuleWidth;
        double expectedHeight = _uiMode == UiMode.FloatingOrb ? OrbWindowSize : _capsuleWindowHeight;
        bool mismatch = Math.Abs(sizeInfo.NewSize.Height - expectedHeight) > 0.5 ||
                        Math.Abs(sizeInfo.NewSize.Width - expectedWidth) > 0.5;
        if (!mismatch)
        {
            _capsuleSizeFixAttempts = 0;
            return;
        }

        if (_capsuleSizeFixAttempts >= 3)
        {
            return;
        }

        _capsuleSizeFixAttempts++;
        ScheduleWindowSizeReapply();
    }

    /// <summary>リストの位置 (ピルの上 / 下) に合わせて行の並びと余白を入れ替える。</summary>
    private void ArrangeCapsuleRows(bool listAbove)
    {
        if (_capsuleRowsArranged && _capsuleListAbove == listAbove)
        {
            return;
        }

        _capsuleRowsArranged = true;
        _capsuleListAbove = listAbove;
        System.Windows.Controls.Grid.SetRow(CapsuleBorder, listAbove ? 1 : 0);
        System.Windows.Controls.Grid.SetRow(CapsuleExtensionHost, listAbove ? 0 : 1);
        CapsuleRowFirst.Height = listAbove ? GridLength.Auto : new GridLength(CapsuleHeight);
        CapsuleRowSecond.Height = listAbove ? new GridLength(CapsuleHeight) : GridLength.Auto;
        CapsuleExtensionHost.Margin = listAbove ? new Thickness(10, 0, 10, 4) : new Thickness(10, 4, 10, 0);
    }

    /// <summary>拡張パネル (クイックピア接続リスト / 受信カード / ドロップゾーン) の高さ (上下の余白を含む)。開いている時だけ呼ぶ。</summary>
    private double MeasureCapsuleExtensionHeight(double width)
    {
        CapsuleExtensionHost.Measure(new Size(width, double.PositiveInfinity));
        return Math.Ceiling(CapsuleExtensionHost.DesiredSize.Height);
    }

    /// <summary>
    /// カプセルの表示内容が欠けずに収まる幅 (DIP)。各チップを幅の制約なしで測った合計に、左右の余白と縁を足す。承認待ちの間は上限の幅。
    /// 状態が変わった時だけ呼ぶ (チップの文字は UpdateCapsule が書き換えた後)。
    /// </summary>
    private double MeasureCapsuleRequiredWidth()
    {
        if (_shownApproval != null && !_capsuleDragOver)
        {
            // ミニ承認の表示中: 長い PC 名 / ファイル名でも [ 承認 ] [ 拒否 ] がピルの右端で見切れないよう、上限の幅まで広げる
            // (文言は CapsuleApprovalText の末尾省略 + ツールチップで全文を出す)。承認が終われば状態チップの幅へ戻す。
            return CapsuleMaxWidth;
        }

        var unbounded = new Size(double.PositiveInfinity, CapsuleHeight);
        // 縁はドラッグ中に 2 px になるため、幅が揺れないよう常に 2 px 分を見込む。
        double required = CapsuleStatusRow.Margin.Left + CapsuleStatusRow.Margin.Right + 4.0;
        required += MeasureDesiredWidth(CapsuleLinkChip, unbounded);
        if (CapsuleHandChip.Visibility == Visibility.Visible)
        {
            required += MeasureDesiredWidth(CapsuleHandChip, unbounded);
        }

        required += MeasureDesiredWidth(CapsuleDeckChip, unbounded);
        required += MeasureDesiredWidth(CapsulePowerChip, unbounded);
        required += MeasureDesiredWidth(CapsuleButtons, unbounded);
        return required;
    }

    private static double MeasureDesiredWidth(UIElement element, Size available)
    {
        element.Measure(available);
        return element.DesiredSize.Width;
    }

    /// <summary>
    /// スマート幅: 必要な幅へ 430 - 470 の範囲で合わせる。送受信中 (進捗の文字が 1% ごとに変わる) は広げる方向だけ反映し、
    /// 幅が細かく揺れないようにする (転送が終わった時に縮める)。
    /// </summary>
    private void UpdateCapsuleWidth()
    {
        if (_uiMode != UiMode.MiniCapsule || _capsuleDragOver)
        {
            // ドラッグ中は拡大ドロップゾーンの最大幅を保つ (終わった時に合わせ直す)。
            return;
        }

        double target = Math.Clamp(Math.Ceiling(MeasureCapsuleRequiredWidth()), CapsuleMinWidth, CapsuleMaxWidth);
        bool allowShrink = !_throwSending && !_receiving;
        if (target > _capsuleWidth || (allowShrink && target < _capsuleWidth))
        {
            _capsuleWidth = target;
            UpdateCapsuleGeometry();
        }
    }

    /// <summary>
    /// MiniCapsule のウィンドウを、ピル (角丸の半径 = 高さの半分) と、開いている時はクイックピア接続リスト (角丸 10) の
    /// 和集合の領域で切り抜く。AllowsTransparency を使わずに形を抜くため、レイアウト上の位置を実ピクセルへ換算して
    /// CreateRoundRectRgn + CombineRgn で作り SetWindowRgn に渡す (成功後はシステムが所有)。
    /// </summary>
    private void ApplyCapsuleRegion()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        UpdateLayout();
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        if (!TryGetPixelBounds(CapsuleBorder, dpi, out NativeMethods.RECT bar))
        {
            // ピルがまだ配置されていない: 領域なし (四角いウィンドウ) のままにせず、サイズから作るピル形で切り抜いておく
            // (パネルは次の掛け直しで足す)。
            ApplyCapsulePillRegionFromSize(_capsuleWidth, CapsuleHeight);
            return;
        }

        int barHeight = bar.Bottom - bar.Top;
        IntPtr region = NativeMethods.CreateRoundRectRgn(bar.Left, bar.Top, bar.Right + 1, bar.Bottom + 1, barHeight, barHeight);
        if (region == IntPtr.Zero)
        {
            return;
        }

        if (_capsulePanel != CapsulePanel.None && TryGetPixelBounds(CapsuleExtensionHost, dpi, out NativeMethods.RECT panel))
        {
            int diameter = (int)Math.Round(CapsulePeerPanelCornerRadius * 2.0 * dpi.DpiScaleX);
            IntPtr panelRegion = NativeMethods.CreateRoundRectRgn(panel.Left, panel.Top, panel.Right + 1, panel.Bottom + 1, diameter, diameter);
            if (panelRegion != IntPtr.Zero)
            {
                if (NativeMethods.CombineRgn(region, region, panelRegion, NativeMethods.RGN_OR) == NativeMethods.RGN_ERROR)
                {
                    AppendEvent("[ WARN ] CAPSULE REGION combine failed");
                }

                NativeMethods.DeleteObject(panelRegion);
            }
        }

        if (NativeMethods.SetWindowRgn(hwnd, region, true) == 0)
        {
            NativeMethods.DeleteObject(region);
            return;
        }

        _capsuleRegionApplied = true;
    }

    /// <summary>要素のレイアウト上の矩形 (ウィンドウ左上基準の DIP) を実ピクセルへ換算する。非表示 / 未配置なら false。</summary>
    private bool TryGetPixelBounds(FrameworkElement element, DpiScale dpi, out NativeMethods.RECT rect)
    {
        rect = default;
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return false;
        }

        Rect bounds;
        try
        {
            bounds = element.TransformToAncestor(this).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            // まだビジュアルツリーにつながっていない。
            return false;
        }

        rect.Left = (int)Math.Round(bounds.Left * dpi.DpiScaleX);
        rect.Top = (int)Math.Round(bounds.Top * dpi.DpiScaleY);
        rect.Right = (int)Math.Round(bounds.Right * dpi.DpiScaleX);
        rect.Bottom = (int)Math.Round(bounds.Bottom * dpi.DpiScaleY);
        return rect.Right > rect.Left && rect.Bottom > rect.Top;
    }

    /// <summary>MiniCapsule 以外では領域を外して通常の矩形ウィンドウに戻す。</summary>
    private void ClearCapsuleRegion()
    {
        if (!_capsuleRegionApplied)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowRgn(hwnd, IntPtr.Zero, true);
        }

        _capsuleRegionApplied = false;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_uiMode is UiMode.MiniCapsule or UiMode.FloatingOrb)
        {
            // 表示倍率の違うモニターへ移ると実ピクセルサイズが変わるため、サイズ反映後に領域を作り直す。
            ScheduleWindowSizeReapply();
            if (_uiMode == UiMode.FloatingOrb)
            {
                UpdateOrbVisuals();
            }
        }
    }

    // ==================================================================
    // MiniCapsule: スナップ配置と位置の記憶
    // ==================================================================

    /// <summary>カプセルを置くモニターの作業領域 (DIP)。記憶した位置が無ければ主モニターの作業領域。</summary>
    private Rect GetCapsuleWorkArea()
    {
        if (!_uiState.HasCapsulePosition)
        {
            return SystemParameters.WorkArea;
        }

        return GetWorkAreaAt(new Point(_uiState.CapsuleLeft + (_capsuleWidth / 2.0), _uiState.CapsuleTop + (CapsuleHeight / 2.0)));
    }

    /// <summary>
    /// 指定した点 (DIP) に最も近いモニターの作業領域 (タスクバーを除く) を DIP で返す。
    /// MonitorFromPoint + GetMonitorInfo の実ピクセルを、このウィンドウの表示倍率で DIP に換算する。取得できなければ主モニターの作業領域。
    /// </summary>
    private Rect GetWorkAreaAt(Point point)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        IntPtr monitor = NativeMethods.MonitorFromPoint(ToPixel(point, dpi), NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return SystemParameters.WorkArea;
        }

        return PixelRectToDip(info.rcWork, dpi);
    }

    /// <summary>
    /// 現在の表示モード (オーブ / カプセル / Full) を ui_state.json に保存する。
    /// TopEdgeSensor (自動格納中) や ThreeRingHud の場合は直前のコンパクトモードを引き継ぐ。
    /// </summary>
    private void SaveLastExitMode()
    {
        UiMode modeToSave = _uiMode switch
        {
            UiMode.FloatingOrb => UiMode.FloatingOrb,
            UiMode.MiniCapsule => UiMode.MiniCapsule,
            UiMode.Full => UiMode.Full,
            _ => _lastCompactMode == UiMode.FloatingOrb ? UiMode.FloatingOrb : UiMode.MiniCapsule,
        };

        if (_uiState.HasLastExitMode && _uiState.LastExitMode == modeToSave)
        {
            return;
        }

        _uiState.LastExitMode = modeToSave;
        _uiState.HasLastExitMode = true;
        _uiState.TrySave(out _);
    }

    /// <summary>記憶したスナップ先から、ピル部分の左上 (DIP) を求める。作業領域の外へははみ出さない。</summary>
    private Point ResolveCapsuleBarPosition(Rect work, double width)
    {
        CapsuleAnchor normalized = NormalizeCapsuleAnchor(_uiState.CapsuleAnchor);
        Point position = ResolveAnchorPosition(normalized, work, width);
        return ClampBarToWorkArea(position, work, width);
    }

    /// <summary>旧バージョンで保存された自由配置や四隅アンカーを、中央上 / 中央下 / 中央左 / 中央右の 4 つへ正規化する。</summary>
    private static CapsuleAnchor NormalizeCapsuleAnchor(CapsuleAnchor anchor) => anchor switch
    {
        CapsuleAnchor.TopCenter => CapsuleAnchor.TopCenter,
        CapsuleAnchor.BottomCenter => CapsuleAnchor.BottomCenter,
        CapsuleAnchor.MiddleLeft => CapsuleAnchor.MiddleLeft,
        CapsuleAnchor.MiddleRight => CapsuleAnchor.MiddleRight,
        CapsuleAnchor.BottomLeft or CapsuleAnchor.BottomRight => CapsuleAnchor.BottomCenter,
        _ => CapsuleAnchor.TopCenter,
    };

    private static Point ResolveAnchorPosition(CapsuleAnchor anchor, Rect work, double width)
    {
        double centerLeft = work.Left + ((work.Width - width) / 2.0);
        double centerTop = work.Top + ((work.Height - CapsuleHeight) / 2.0);
        double bottomTop = work.Bottom - CapsuleHeight - CapsuleBottomMargin;
        return anchor switch
        {
            CapsuleAnchor.BottomCenter => new Point(centerLeft, bottomTop),
            CapsuleAnchor.MiddleLeft => new Point(work.Left + CapsuleSideMargin, centerTop),
            CapsuleAnchor.MiddleRight => new Point(work.Right - width - CapsuleSideMargin, centerTop),
            _ => new Point(centerLeft, work.Top),
        };
    }

    private static Point ClampBarToWorkArea(Point position, Rect work, double width)
    {
        double left = Math.Max(work.Left, Math.Min(position.X, work.Right - width));
        double top = Math.Max(work.Top, Math.Min(position.Y, work.Bottom - CapsuleHeight));
        return new Point(left, top);
    }

    /// <summary>カプセルが画面の下側にあるか (中央下スナップ)。リストは上へ開く。</summary>
    private bool IsCapsuleOnBottomSide(Rect work, Point bar)
    {
        return NormalizeCapsuleAnchor(_uiState.CapsuleAnchor) == CapsuleAnchor.BottomCenter;
    }

    /// <summary>
    /// ドラッグ移動が終わった時: 中央上 / 中央下 / 中央左 / 中央右の 4 つのスナップ先のうち、
    /// 最も近い位置へ必ず吸着し、ui_state.json に記憶する (次回起動時もこの位置に出す)。
    /// </summary>
    private void OnCapsuleDragFinished(Point barBeforeDrag)
    {
        double panelHeight = _capsuleWindowHeight - CapsuleHeight;
        var bar = new Point(Left, _capsuleListAbove ? Top + panelHeight : Top);
        if (Math.Abs(bar.X - barBeforeDrag.X) < CapsuleDragThreshold && Math.Abs(bar.Y - barBeforeDrag.Y) < CapsuleDragThreshold)
        {
            return;
        }

        Rect work = GetWorkAreaAt(new Point(bar.X + (_capsuleWidth / 2.0), bar.Y + (CapsuleHeight / 2.0)));
        CapsuleAnchor anchor = CapsuleAnchor.TopCenter;
        Point snapped = ResolveAnchorPosition(anchor, work, _capsuleWidth);
        double best = double.MaxValue;
        for (int i = 0; i < s_snapAnchors.Length; i++)
        {
            Point candidate = ResolveAnchorPosition(s_snapAnchors[i], work, _capsuleWidth);
            double distance = (candidate - bar).Length;
            if (distance < best)
            {
                best = distance;
                anchor = s_snapAnchors[i];
                snapped = candidate;
            }
        }

        _uiState.CapsuleAnchor = anchor;
        _uiState.CapsuleLeft = snapped.X;
        _uiState.CapsuleTop = snapped.Y;
        _uiState.HasCapsulePosition = true;
        UpdateCapsuleGeometry();
        if (_uiState.TrySave(out string? error))
        {
            AppendEvent("[ OK ] CAPSULE SNAP " + FormatCapsuleAnchor(anchor));
        }
        else
        {
            AppendEvent("[ WARN ] CAPSULE POSITION not saved: " + error);
        }
    }

    private static string FormatCapsuleAnchor(CapsuleAnchor anchor) => anchor switch
    {
        CapsuleAnchor.BottomCenter => "BOTTOM-CENTER",
        CapsuleAnchor.MiddleLeft => "MIDDLE-LEFT",
        CapsuleAnchor.MiddleRight => "MIDDLE-RIGHT",
        _ => "TOP-CENTER",
    };

    /// <summary>
    /// TopEdgeSensor の位置: 直前がカプセルなら、カプセルの中心の真上 (下端スナップ / 画面の下半分ならタスクバーのすぐ上の下端) に置き、
    /// ホバーで元の位置へ戻せるようにする。直前が ThreeRingHud なら HUD を出しているモニター (既定は主モニター) の上端中央。
    /// </summary>
    private Rect GetEdgeBounds()
    {
        if (_lastCompactMode != UiMode.MiniCapsule)
        {
            return TopCenterBounds(EdgeWidth, EdgeHeight, GetHudWorkArea());
        }

        Rect work = GetCapsuleWorkArea();
        Point bar = ResolveCapsuleBarPosition(work, _capsuleWidth);
        double centerX = bar.X + (_capsuleWidth / 2.0);
        double left = Math.Max(work.Left, Math.Min(centerX - (EdgeWidth / 2.0), work.Right - EdgeWidth));
        double top = IsCapsuleOnBottomSide(work, bar) ? work.Bottom - EdgeHeight : work.Top;
        return new Rect(left, top, EdgeWidth, EdgeHeight);
    }

    private static Rect TopCenterBounds(double width, double height, Rect workArea)
    {
        return new Rect(workArea.Left + ((workArea.Width - width) / 2.0), workArea.Top, width, height);
    }

    /// <summary>
    /// Full の大きさ: 基準サイズ (1240 x 780) を、表示するモニターの作業領域 (タスクバーを除く画面) に収まるよう縮めた値。
    /// 作業領域が最小サイズより小さい場合でも作業領域を超えない (最小サイズも合わせて下げる)。
    /// </summary>
    private (double Width, double Height) FitFullSizeToWorkArea(Rect workArea)
    {
        double width = Math.Min(FullWidth, workArea.Width);
        double height = Math.Min(FullHeight, workArea.Height);
        if (_uiMode == UiMode.Full)
        {
            MinWidth = Math.Min(FullMinWidth, width);
            MinHeight = Math.Min(FullMinHeight, height);
        }

        return (width, height);
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullMaximized();
    }

    private void ToFullScreenButton_Click(object sender, RoutedEventArgs e)
    {
        SetUiMode(UiMode.Full);
        WindowState = WindowState.Maximized;
    }

    /// <summary>Full 表示の最大化と元のサイズを切り替える (コンパクト表示中は何もしない)。</summary>
    private void ToggleFullMaximized()
    {
        if (_uiMode != UiMode.Full)
        {
            return;
        }

        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    /// <summary>
    /// 最大化状態に合わせて枠とボタン表記を更新する。WindowChrome (CaptionHeight 0) のウィンドウは最大化すると
    /// サイズ枠の分だけ画面の外へはみ出し、上下左右の端 (タイトルバーのボタンや承認バー) が見切れるため、その分だけ内側へ寄せる。
    /// </summary>
    private void UpdateMaximizedChrome()
    {
        bool maximized = WindowState == WindowState.Maximized;
        OuterBorder.Margin = maximized ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        MaximizeButton.Content = maximized ? "元のサイズ" : "最大化";
    }

    private static Rect CenteredBounds(double width, double height, Rect workArea)
    {
        return new Rect(
            workArea.Left + Math.Max(0.0, (workArea.Width - width) / 2.0),
            workArea.Top + Math.Max(0.0, (workArea.Height - height) / 2.0),
            width,
            height);
    }

    /// <summary>
    /// 既定のキャプションボタン (最小化 / 最大化 / 閉じる) がタイトルバー右上に重なって描かれるのを防ぐ。
    /// WindowChrome (CaptionHeight 0, GlassFrameThickness 0) のウィンドウでも WS_SYSMENU が残っていると、
    /// アクティブ化や WindowStyle の切り替え (Full と他モードの往復) の非クライアント描画で DefWindowProc が
    /// クライアント領域の上にクラシックなボタンを描いてしまう。WS_SYSMENU を外し、WPF がスタイルを
    /// 作り直すたびに WM_STYLECHANGING で外し直す (最小化 / 最大化 / スナップは WS_MINIMIZEBOX / WS_MAXIMIZEBOX /
    /// WS_THICKFRAME で動き続け、アプリ内の [ _ ] [ 全画面 ] ボタンで操作する)。OnSourceInitialized で 1 回だけ登録する。
    /// </summary>
    private void InstallCaptionButtonSuppression()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        HwndSource? source = HwndSource.FromHwnd(hwnd);
        if (source == null)
        {
            return;
        }

        source.AddHook(CaptionButtonWndProc);
        long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
        if ((style & NativeMethods.WS_SYSMENU) != 0)
        {
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE, new IntPtr(style & ~NativeMethods.WS_SYSMENU));
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
        }
    }

    private unsafe IntPtr CaptionButtonWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_STYLECHANGING && wParam.ToInt64() == NativeMethods.GWL_STYLE && lParam != IntPtr.Zero)
        {
            NativeMethods.STYLESTRUCT* styles = (NativeMethods.STYLESTRUCT*)lParam;
            styles->StyleNew &= ~(uint)NativeMethods.WS_SYSMENU;
        }
        else if (msg == NativeMethods.WM_STYLECHANGING && wParam.ToInt64() == NativeMethods.GWL_EXSTYLE && lParam != IntPtr.Zero)
        {
            // WindowStyle の切り替えで WPF が拡張スタイルを作り直しても、コンパクト表示の WS_EX_TOOLWINDOW (全仮想デスクトップ表示) と
            // Full の WS_EX_APPWINDOW (タスクバー表示) を外さない。
            NativeMethods.STYLESTRUCT* styles = (NativeMethods.STYLESTRUCT*)lParam;
            styles->StyleNew = (uint)ComputeDesktopPinExStyle(styles->StyleNew);
        }

        return IntPtr.Zero;
    }

    private void SetCornerPreference(int preference)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
        }
    }

    /// <summary>ui.z_order_mode が「上にする」(Topmost) か。</summary>
    private bool IsTopmostZOrder => !ZOrderModes.IsNormal(_settings.Ui.ZOrderMode);

    /// <summary>
    /// ウィンドウの重なり順を合わせる (モードを変えた時 / 承認の表示が変わった時 / 設定を変えた時):
    /// - Full: 通常のウィンドウ (最前面にしない)。TopEdgeSensor: 画面の端の検出のため常に最前面。
    /// - MiniCapsule / ThreeRingHud / FloatingOrb: 「上にする」なら最前面、「下にする」なら最前面にせず、他のアプリを触ると背面へ回る
    ///   (クリックすれば前面に出てアクティブになる)。
    /// - 承認の要求を表示している間は、どの設定でもコンパクト表示を一時的に最前面にする (背面で承認待ちが期限切れにならないように)。
    /// </summary>
    private void ApplyWindowZOrder()
    {
        bool topmost = _uiMode switch
        {
            UiMode.Full => false,
            UiMode.TopEdgeSensor => true,
            _ => IsTopmostZOrder || _shownApproval != null,
        };
        if (Topmost != topmost)
        {
            Topmost = topmost;
        }

        if (topmost && IsVisible && !_autoHidden)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                // WPF の Topmost が既に true のままでも、他の最前面ウィンドウや DWM 操作、
                // Hide -> Show 等で Win32 の最前面 Z オーダーから落ちることがあるため、明示的に HWND_TOPMOST を再適用する。
                NativeMethods.SetWindowPos(
                    hwnd,
                    NativeMethods.HWND_TOPMOST,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
        }
    }

    /// <summary>
    /// 他のアプリへ移った (Deactivated): 「下にする」で、最前面が要らないコンパクト表示 (TopEdgeSensor 以外、承認の要求なし) なら
    /// 背面 (HWND_BOTTOM) へ下げる。移動 / サイズ / アクティブは変えない。「上にする」/ Full / 承認待ちの間は何もしない。
    /// </summary>
    private void OnDeactivatedSendToBottom(object? sender, EventArgs e)
    {
        if (IsTopmostZOrder || _uiMode is UiMode.Full or UiMode.TopEdgeSensor || _shownApproval != null)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        if (!NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE))
        {
            AppendEvent("[ WARN ] Z-ORDER send to bottom failed (" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")");
        }
    }

    /// <summary>Copilot キー: ThreeRingHud をトグルする。</summary>
    private void ToggleHud()
    {
        SetUiMode(_uiMode == UiMode.ThreeRingHud ? _modeBeforeHud : UiMode.ThreeRingHud);
        // Full へ戻す時に別の仮想デスクトップに置き去りなら、Activate (デスクトップごと切り替わる) の前に現在のデスクトップへ移す。
        EnsureOnCurrentVirtualDesktop();
        Activate();
    }

    /// <summary>
    /// 格納条件: ピン留め OFF、カメラスリープ中 (起床中は操作の可能性がある)、承認待ちなし、受信カードを出していない、
    /// 送受信中でない (ファイルの送受信中は絶対に格納 / オーブ化しない)、
    /// ホットキーで呼び出した直後 (他のウィンドウへ移るかマウスが入るまで) でない。
    /// </summary>
    private bool CanAutoRetract()
    {
        return !_pinned &&
               !_throwSending &&
               !_receiving &&
               !_uiHotkeyRevealHold &&
               _uiMode is UiMode.MiniCapsule or UiMode.ThreeRingHud &&
               _vision.State != VisionEngineState.Awake &&
               _shownApproval == null &&
               !_receivedCardOpen &&
               !_capsuleDragOver &&
               !_deckPickerOpen;
    }

    /// <summary>マウスがウィンドウ外にあり格納条件を満たす時だけ 3.5 秒のワンショットタイマーを動かす。</summary>
    private void EvaluateAutoRetract()
    {
        if (CanAutoRetract() && !IsMouseOver)
        {
            TickScheduler.Schedule(RetractTimerId, AutoRetractDelay, () => OnRetractTimerTick(null, EventArgs.Empty), repeating: false, pauseOnSuspend: true);
        }
        else
        {
            StopRetractTimer();
        }
    }

    private void OnRetractTimerTick(object? sender, EventArgs e)
    {
        StopRetractTimer();
        if (CanAutoRetract() && !IsMouseOver)
        {
            // ui.idle_form = "orb" ならフローティングオーブ、それ以外は画面の端へ完全に隠す。
            SetUiMode(IdleRetractMode);
        }
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        StopRetractTimer();
        // マウスが一度入ったら、ホットキーで出した表示も通常どおりマウス離脱後に自動格納する。
        _uiHotkeyRevealHold = false;
        if (_uiMode == UiMode.TopEdgeSensor)
        {
            // ホバーした瞬間に直前のモードへ復帰する。
            SetUiMode(_lastCompactMode);
        }
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        EvaluateAutoRetract();
    }

    private void CompactRoot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            SetUiMode(UiMode.Full);
            e.Handled = true;
            return;
        }

        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        bool capsule = _uiMode == UiMode.MiniCapsule;
        var barBeforeDrag = new Point(Left, _capsuleListAbove ? Top + (_capsuleWindowHeight - CapsuleHeight) : Top);
        // DragMove はマウスボタンを離すまで戻らない (モーダルな移動ループ)。戻った後にスナップと位置の記憶を行う。
        DragMove();
        if (capsule && _uiMode == UiMode.MiniCapsule)
        {
            OnCapsuleDragFinished(barBeforeDrag);
        }
    }

    private void FullRoot_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        SetUiMode(UiMode.ThreeRingHud);
        e.Handled = true;
    }

    private void ToFullButton_Click(object sender, RoutedEventArgs e)
    {
        SetUiMode(UiMode.Full);
    }

    private void ToHudButton_Click(object sender, RoutedEventArgs e)
    {
        SetUiMode(UiMode.ThreeRingHud);
    }

    private void ToCapsuleButton_Click(object sender, RoutedEventArgs e)
    {
        SetUiMode(UiMode.MiniCapsule);
    }

    /// <summary>Full のタイトルバー / 3連リングのヘッダー / カプセルの右端の「オーブ」: デスクトップ常駐のフローティングオーブにする。</summary>
    private void ToOrbButton_Click(object sender, RoutedEventArgs e)
    {
        SetUiMode(UiMode.FloatingOrb);
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        SetPinned(!_pinned);
    }

    /// <summary>ピン留めを切り替える (カプセル / リングのピン ボタンと右クリック メニューの両方から)。</summary>
    private void SetPinned(bool pinned)
    {
        _pinned = pinned;
        // ピン: ON の間はアイコンを不透明にし、ソフトティント塗り + 1px アクセント枠で点灯させる (カプセルとリングで同じ表現)。
        Brush background = _pinned ? (Brush)FindResource("BrushCapsulePinOn") : (Brush)FindResource("BrushTransparent");
        Brush border = _pinned ? (Brush)FindResource("BrushCapsulePinBorder") : (Brush)FindResource("BrushTransparent");
        double opacity = _pinned ? 1.0 : 0.45;
        string tip = _pinned
            ? "最前面ピン留め: ON (自動で上端へ格納しない。押すと OFF)"
            : "最前面ピン留め: OFF (マウスが離れて 3.5 秒で上端へ格納。押すと ON)";
        CapsulePinIcon.Opacity = opacity;
        CapsulePinButton.Background = background;
        CapsulePinButton.BorderBrush = border;
        CapsulePinButton.ToolTip = tip;
        HudPinIcon.Opacity = opacity;
        HudPinButton.Background = background;
        HudPinButton.BorderBrush = border;
        HudPinButton.ToolTip = tip;
        EvaluateAutoRetract();
    }

    // ==================================================================
    // MiniCapsule: クイックピア接続リスト
    // ==================================================================

    /// <summary>接続チップ: Full に戻らずに、発見済みの PC の一覧をカプセルの直下 (下端スナップ時は直上) に開閉する。</summary>
    private void CapsuleLinkChip_Click(object sender, RoutedEventArgs e)
    {
        SetCapsulePeerListOpen(_capsulePanel != CapsulePanel.Peers, applyGeometry: true);
        e.Handled = true;
    }

    /// <summary>
    /// クイックピア接続リストを開閉する。開いている間だけウィンドウの高さを伸ばし (UpdateCapsuleGeometry)、
    /// 領域を掛け直す。承認待ちの表示中は開かない。閉じる時は、リスト以外のパネル (受信カード等) を出していれば何もしない。
    /// </summary>
    private void SetCapsulePeerListOpen(bool open, bool applyGeometry)
    {
        if (open && _shownApproval != null)
        {
            open = false;
        }

        if (open)
        {
            SetCapsulePanel(CapsulePanel.Peers, applyGeometry);
        }
        else if (_capsulePanel == CapsulePanel.Peers)
        {
            SetCapsulePanel(CapsulePanel.None, applyGeometry);
        }
    }

    /// <summary>
    /// カプセルの拡張パネルを切り替える (1 つだけを出す)。開いている間だけウィンドウの高さを伸ばし、領域を掛け直す。
    /// MiniCapsule 以外では何も出さない。
    /// </summary>
    private void SetCapsulePanel(CapsulePanel panel, bool applyGeometry)
    {
        if (panel != CapsulePanel.None && _uiMode != UiMode.MiniCapsule)
        {
            panel = CapsulePanel.None;
        }

        if (_capsulePanel == panel)
        {
            return;
        }

        _capsulePanel = panel;
        CapsuleExtensionHost.Visibility = panel != CapsulePanel.None ? Visibility.Visible : Visibility.Collapsed;
        CapsulePeerPanel.Visibility = panel == CapsulePanel.Peers ? Visibility.Visible : Visibility.Collapsed;
        CapsuleReceivedPanel.Visibility = panel == CapsulePanel.Received ? Visibility.Visible : Visibility.Collapsed;
        CapsuleDropPanel.Visibility = panel == CapsulePanel.Drop ? Visibility.Visible : Visibility.Collapsed;
        CapsuleLinkChevron.RenderTransformOrigin = new Point(0.5, 0.5);
        CapsuleLinkChevron.RenderTransform = panel == CapsulePanel.Peers ? s_flipVertical : Transform.Identity;
        UpdateCapsulePeerPanel();
        if (applyGeometry)
        {
            UpdateCapsuleGeometry();
        }
    }

    /// <summary>リストの補助表示 (見つからない時の文言 / 切断ボタン) を更新し、開いていれば高さを合わせる。</summary>
    private void UpdateCapsulePeerPanel()
    {
        CapsuleNoPeerText.Visibility = _peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CapsulePeerDisconnectButton.Visibility = _p2p.State != P2PConnectionState.Idle || IsBroadcastRunning ? Visibility.Visible : Visibility.Collapsed;
        if (_capsulePanel == CapsulePanel.Peers)
        {
            UpdateCapsuleGeometry();
        }
    }

    private static Transform CreateFlipVertical()
    {
        var transform = new ScaleTransform(1.0, -1.0);
        transform.Freeze();
        return transform;
    }

    // ==================================================================
    // Compact views (HUD rings / capsule / edge): 状態が変わった時だけ更新する
    // ==================================================================

    private void RefreshCompactViews()
    {
        UpdateHudLink();
        UpdateHudCamera();
        UpdateHudThrow();
        UpdateCapsule();
    }

    /// <summary>
    /// 通信リング: 未接続 = 消灯 (ダークグレー)、要求中 / 承認待ち / 接続中 = アンバー (状態ごとに 1/3・1/2・3/4 の角度)、
    /// 接続完了 = ネオンライム全周 + 外周グロー。中央は接続アイコン + 相手の PC 名 (未接続時は「未接続」)。
    /// </summary>
    private void UpdateHudLink()
    {
        P2PConnectionState state = _p2p.State;
        (double value, string status) = state switch
        {
            P2PConnectionState.Requesting => (0.33, "接続要求中"),
            P2PConnectionState.WaitingApproval => (0.5, "承認待ち"),
            P2PConnectionState.Connecting => (0.75, "接続中"),
            P2PConnectionState.Connected => (1.0, "接続完了"),
            _ => (0.0, _peers.Count > 0 ? "周辺PC " + _peers.Count.ToString(CultureInfo.InvariantCulture) + "台" : "PC未接続"),
        };

        bool linked = state == P2PConnectionState.Connected;
        bool pending = state is P2PConnectionState.Requesting or P2PConnectionState.WaitingApproval or P2PConnectionState.Connecting;
        Brush brush = linked
            ? (Brush)FindResource("BrushLinked")
            : pending ? (Brush)FindResource("BrushLinkPending") : (Brush)FindResource("BrushTextDim");
        RingHost.SetRing(RingGaugeHost.LinkRing, value, linked, pending, glow: linked);
        // ブロードキャスト モード: 待機中は対象の台数、一括送信中は「何台目: 相手」を出す。
        HudLinkText.Text = FormatBroadcastShort() ?? status;
        HudLinkText.Foreground = state == P2PConnectionState.Idle && _peers.Count > 0 ? (Brush)FindResource("BrushText") : brush;

        string? peer = _p2p.SessionPeerName;
        string center = state == P2PConnectionState.Idle ? "未接続" : string.IsNullOrEmpty(peer) ? status : peer;
        RingHost.SetCenter(RingGaugeHost.LinkRing, center, brush, linked ? 1.0 : pending ? 0.85 : 0.4);
        UpdateHudHint();
    }

    /// <summary>
    /// 手認識リング: スリープ / 待機 = グレー (消灯)、カメラ稼働中で手なし = ベースリングだけ暗いライム、
    /// 手がカメラに認識された瞬間 = ネオンライム全周 + 外周グロー。エラー = アンバー全周。
    /// 中央はカメラアイコン + 「認識中」/「待機」。手の有無が変わったフレームでだけ呼ばれる。
    /// </summary>
    private void UpdateHudCamera()
    {
        Brush dim = (Brush)FindResource("BrushTextDim");
        switch (_vision.State)
        {
            case VisionEngineState.Awake:
                if (_shownHand)
                {
                    Brush linked = (Brush)FindResource("BrushLinked");
                    RingHost.SetRing(RingGaugeHost.CameraRing, 1.0, true, false, glow: true, baseLit: true);
                    RingHost.SetCenter(RingGaugeHost.CameraRing, "認識中", linked, 1.0);
                }
                else
                {
                    RingHost.SetRing(RingGaugeHost.CameraRing, 0.0, false, false, baseLit: true);
                    RingHost.SetCenter(RingGaugeHost.CameraRing, "待機", (Brush)FindResource("BrushText"), 0.75);
                }

                HudCamText.Text = _shownFps > 0
                    ? "カメラ良好(" + _shownFps.ToString(CultureInfo.InvariantCulture) + "fps)"
                    : "起動中";
                HudCamText.Foreground = _shownHand ? (Brush)FindResource("BrushLinked") : (Brush)FindResource("BrushAccentBright");
                break;
            case VisionEngineState.Error:
                Brush warn = (Brush)FindResource("BrushLinkPending");
                RingHost.SetRing(RingGaugeHost.CameraRing, 1.0, false, true);
                RingHost.SetCenter(RingGaugeHost.CameraRing, "エラー", warn, 0.85);
                HudCamText.Text = "エラー";
                HudCamText.Foreground = warn;
                break;
            case VisionEngineState.Starting:
                RingHost.SetRing(RingGaugeHost.CameraRing, 0.0, false, false);
                RingHost.SetCenter(RingGaugeHost.CameraRing, "待機", dim, 0.4);
                HudCamText.Text = "起動中";
                HudCamText.Foreground = (Brush)FindResource("BrushText");
                break;
            default:
                RingHost.SetRing(RingGaugeHost.CameraRing, 0.0, false, false);
                RingHost.SetCenter(RingGaugeHost.CameraRing, "待機", dim, 0.4);
                HudCamText.Text = "待機中";
                HudCamText.Foreground = dim;
                break;
        }

        UpdateHudHint();
    }

    /// <summary>リング下部の 1 行ヒント: 状態に応じて次にできる操作を案内する (文言が変わった時だけ書き換える)。</summary>
    private void UpdateHudHint()
    {
        P2PConnectionState state = _p2p.State;
        bool connected = state == P2PConnectionState.Connected;
        bool loaded = _deckPath != null;
        string hint;
        string? quality = _vision.State == VisionEngineState.Awake ? FormatQualityMessage(_vision.Quality) : null;
        if (quality != null)
        {
            // 認識しにくい理由は操作の案内より優先して出す (理由が消えたら通常の案内に戻る)。
            hint = quality;
        }
        else if (_charging)
        {
            hint = "ヒント: 握ったまま手を前へ押し出すと相手PCへ送信されます";
        }
        else if (_throwSending || _receiving)
        {
            hint = "ヒント: 転送中です。完了するとファイルのリングが全周点灯します";
        }
        else if (_vision.State == VisionEngineState.Error)
        {
            hint = "ヒント: カメラを確認してください (詳細は展開画面の VISION 欄)";
        }
        else if (state is P2PConnectionState.Requesting or P2PConnectionState.WaitingApproval or P2PConnectionState.Connecting)
        {
            hint = "ヒント: 相手PCで [ 承認 ] が押されると接続が完了します";
        }
        else if (connected && loaded)
        {
            hint = AppEdition.IsGestureEdition
                ? "ヒント: 手を前へ押し出すと相手PCへ送信されます"
                : "ヒント: 装填済みです。ダブルクリックで展開して「今すぐ送信」できます";
        }
        else if (connected)
        {
            hint = "ヒント: ファイルをドラッグ&ドロップして装填できます";
        }
        else if (loaded)
        {
            hint = "ヒント: 相手PCと接続すると、装填したファイルを送信できます";
        }
        else if (_peers.Count > 0)
        {
            hint = "ヒント: カプセルの接続チップから周辺PCへワンクリックで接続できます";
        }
        else
        {
            hint = "ヒント: 相手PCでも Xedro を起動すると自動で見つかります";
        }

        if (!string.Equals(HudHintText.Text, hint, StringComparison.Ordinal))
        {
            HudHintText.Text = hint;
            HudHintText.ToolTip = hint;
            HudHintText.Foreground = quality != null ? (Brush)FindResource("BrushLinkPending") : (Brush)FindResource("BrushTextDim");
        }
    }

    private void UpdateCapsule()
    {
        P2PConnectionState state = _p2p.State;
        bool connected = state == P2PConnectionState.Connected;
        bool pending = state is P2PConnectionState.Requesting or P2PConnectionState.WaitingApproval or P2PConnectionState.Connecting;
        bool awake = _vision.State == VisionEngineState.Awake;
        // マット・サーフェス上で視認性が落ちないよう、待機時の減光文字は #949DA8 を使用する。
        Brush dimBrush = (Brush)FindResource("BrushCapsuleTextDim");

        // 接続チップ: 未接続 = 減光、要求中 / 承認待ち / 接続中 = アンバー、接続完了 = ネオンライム + 相手の PC 名。
        Brush linkBrush = connected
            ? (Brush)FindResource("BrushLinked")
            : pending ? (Brush)FindResource("BrushLinkPending") : (Brush)FindResource("BrushAccentDim");
        string? peer = _p2p.SessionPeerName;
        CapsuleLinkText.Text = state switch
        {
            P2PConnectionState.Connected => peer ?? "接続完了",
            P2PConnectionState.Requesting => "接続要求中",
            P2PConnectionState.WaitingApproval => "承認待ち",
            P2PConnectionState.Connecting => "接続中",
            _ => _peers.Count > 0 ? "未接続 (" + _peers.Count.ToString(CultureInfo.InvariantCulture) + "台)" : "未接続",
        };
        CapsuleLinkText.Foreground = connected || pending ? linkBrush : dimBrush;
        CapsuleLinkIcon.Opacity = connected ? 1.0 : pending ? 0.85 : 0.72;
        // 長い PC 名は末尾が省略されるため、ツールチップでは常にフルネームを出す。
        CapsuleLinkChip.ToolTip = state switch
        {
            P2PConnectionState.Connected => "接続先: " + (peer ?? "-") + "  (押すと周辺の PC 一覧 / 切断)",
            P2PConnectionState.Requesting => "接続要求中: " + (peer ?? "-") + "  (相手の承認を待っています)",
            P2PConnectionState.WaitingApproval => "承認待ち: " + (peer ?? "-"),
            P2PConnectionState.Connecting => "接続中: " + (peer ?? "-"),
            _ => _peers.Count > 0
                ? "未接続  -  周辺に " + _peers.Count.ToString(CultureInfo.InvariantCulture) + " 台の PC があります。押すと一覧から接続できます"
                : "未接続  -  押すと周辺の PC を一覧表示して接続できます",
        };
        if (connected && (_p2p.IsDataPathUpgrading || _p2p.IsLinkStabilizing))
        {
            // 接続中に Wi-Fi Direct へ昇格している間 (接続直後 / 装填時の事前昇格 / 送信前): 高速リンクの準備中であることを出す。
            CapsuleLinkText.Text = "WFD 昇格中...";
            CapsuleLinkText.Foreground = ThemePalette.EdgeFast;
            CapsuleLinkChip.ToolTip = "接続先: " + (peer ?? "-") + "  (Wi-Fi Direct の高速リンクを準備しています。終わるまでは Bluetooth で通信します)";
        }

        if (FormatBroadcastShort() is string broadcast)
        {
            // ブロードキャスト モード: 待機中は対象の台数、一括送信中は「何台目: 相手」(一覧から送信対象を選ぶ)。
            CapsuleLinkText.Text = broadcast;
            CapsuleLinkText.Foreground = IsBroadcastRunning ? linkBrush : (Brush)FindResource("BrushAccentBright");
            CapsuleLinkIcon.Opacity = 1.0;
            CapsuleLinkChip.ToolTip = IsBroadcastRunning
                ? "一括送信中: " + _broadcastIndex.ToString(CultureInfo.InvariantCulture) + "/" + _broadcastTotal.ToString(CultureInfo.InvariantCulture) + " 台目 " + (_broadcastPeer ?? "-") + "  ([ 切断 ] で残りを取り消し)"
                : "ブロードキャスト待機  -  押すと一覧で送信対象を選べます (未選択なら発見済みすべてへ送信)";
        }

        // 手認識チップ: スリープ = 待機中 (減光)、起動中、稼働中 = FPS、手を認識 = 認識中 (ネオンライム)、エラー = アンバー。
        VisionEngineState vision = _vision.State;
        CapsuleCamText.Text = vision switch
        {
            VisionEngineState.Awake when _shownHand => "認識中",
            VisionEngineState.Awake when _shownFps > 0 => _shownFps.ToString(CultureInfo.InvariantCulture) + "fps",
            VisionEngineState.Awake or VisionEngineState.Starting => "起動中",
            VisionEngineState.Error => "エラー",
            _ => "待機中",
        };
        CapsuleCamText.Foreground = awake
            ? _shownHand ? (Brush)FindResource("BrushLinked") : (Brush)FindResource("BrushAccentBright")
            : vision == VisionEngineState.Error ? (Brush)FindResource("BrushLinkPending") : dimBrush;
        CapsuleCamIcon.Opacity = awake ? 1.0 : 0.72;
        CapsuleHandChip.ToolTip = vision switch
        {
            VisionEngineState.Awake when _shownHand => "手認識: 手を認識しています (握って前へ押し出すと送信)",
            VisionEngineState.Awake => "手認識: カメラ稼働中 (" + Math.Max(0, _shownFps).ToString(CultureInfo.InvariantCulture) + " fps)。カメラに手をかざしてください",
            VisionEngineState.Starting => "手認識: カメラを起動しています",
            VisionEngineState.Error => "手認識: エラー (詳細は展開画面の VISION 欄)",
            _ => "手認識: カメラは休止中 (ファイルの装填や画面クリックで起動します)",
        };
        string? qualityChip = awake ? FormatQualityChip(_vision.Quality) : null;
        if (qualityChip != null)
        {
            // 認識しにくい理由 (暗すぎる / 遠い / 不安定) を FPS の代わりにアンバーで出し、ツールチップで全文を出す。
            CapsuleCamText.Text = qualityChip;
            CapsuleCamText.Foreground = (Brush)FindResource("BrushLinkPending");
            CapsuleHandChip.ToolTip = "手認識: " + FormatQualityMessage(_vision.Quality);
        }

        // ミニ承認: 承認待ちの要求がある間は、状態チップの代わりに承認の行を出す (クイックピア接続リストは閉じる)。
        if (_shownApproval != null)
        {
            SetCapsulePeerListOpen(false, applyGeometry: true);
        }

        UpdateCapsuleRows();
        UpdateCapsuleProgress();

        EdgeStatusBar.Background = connected || pending
            ? linkBrush
            : awake ? (Brush)FindResource("BrushAccent") : (Brush)FindResource("BrushAccentDim");
        SyncSecondaryEdgeSensorStatus();
    }

    /// <summary>
    /// カプセルの中身の切り替え: ファイルをドラッグ中 = ドロップゾーン (ネオンライムの縁と背景)、承認待ち = ミニ承認、それ以外 = 状態チップ。
    /// </summary>
    private void UpdateCapsuleRows()
    {
        bool dropping = _capsuleDragOver;
        bool approving = !dropping && _shownApproval != null;
        // 送受信中のリキッド HUD は、ドロップゾーンと承認より下の優先度。隠れる間は UpdateCapsuleLiquid が波を止める (_liquidShown = false)。
        bool transferring = !dropping && !approving && _liquidShown;
        CapsuleDropRow.Visibility = dropping ? Visibility.Visible : Visibility.Collapsed;
        CapsuleApprovalRow.Visibility = approving ? Visibility.Visible : Visibility.Collapsed;
        CapsuleTransferRow.Visibility = transferring ? Visibility.Visible : Visibility.Collapsed;
        CapsuleStatusRow.Visibility = !dropping && !approving && !transferring ? Visibility.Visible : Visibility.Collapsed;
        // ドロップゾーンの間だけリキッド背景を隠してドロップ用の背景を内側枠へ敷く。最外周 CapsuleBorder の #0B0D10 は維持する。
        CapsuleInnerBorder.Background = dropping ? (Brush)FindResource("BrushDropSurface") : (Brush)FindResource("BrushTransparent");
        CapsuleLiquid.Visibility = dropping ? Visibility.Hidden : Visibility.Visible;
        CapsuleLiquid.SetRestState(DeckItemCount > 0 ? LiquidRestState.Loaded : LiquidRestState.Idle);
        UpdateCapsuleFrame();
    }

    /// <summary>
    /// カプセルの内側縁 (最外周 1px の #0B0D10 の内側): ファイルをドラッグ中 = ネオンライム (1.5 px)、承認待ち = アンバー (1.5 px)、
    /// それ以外は接続状態の色 (未接続 = ニュートラル枠 #323842、要求中 / 承認待ち / 接続中 = アンバー、
    /// 接続完了 = Bluetooth はテーマ接続色 / LAN・Wi-Fi Direct の高速経路はシアン) の 1 px。
    /// </summary>
    private void UpdateCapsuleFrame()
    {
        // 画面全体のアクセント (ui.sync_ui_with_orb_color) を、オーブ / カプセルの今の色に合わせる (色が変わった時だけ差し替える)。
        ApplyUiAccent();
        if (_capsuleDragOver)
        {
            CapsuleInnerBorder.BorderBrush = (Brush)FindResource("BrushLinked");
            CapsuleInnerBorder.BorderThickness = new Thickness(1.5);
            return;
        }

        if (_shownApproval != null)
        {
            CapsuleInnerBorder.BorderBrush = (Brush)FindResource("BrushLinkPending");
            CapsuleInnerBorder.BorderThickness = new Thickness(1.5);
            return;
        }

        CapsuleInnerBorder.BorderBrush = _p2p.State switch
        {
            P2PConnectionState.Connected => _p2p.Link is P2PLinkKind.WiFiDirect or P2PLinkKind.Lan
                ? ThemePalette.EdgeFast
                : ThemePalette.EdgeLinked,
            P2PConnectionState.Requesting or P2PConnectionState.WaitingApproval or P2PConnectionState.Connecting => (Brush)FindResource("BrushLinkPending"),
            _ => (Brush)FindResource("BrushCapsuleEdgeIdle"),
        };
        CapsuleInnerBorder.BorderThickness = new Thickness(1);
        if (_uiMode == UiMode.FloatingOrb)
        {
            UpdateOrbVisuals();
        }
    }

    /// <summary>
    /// 送受信の表示: 送信中 (_throwSending) / 受信中 (_receiving) の間は、状態チップの代わりにリキッド HUD
    /// (MainWindow.CapsuleLiquid.cs。波は最大 15 FPS、送受信中だけ) を出し、ファイルチップも「送信 45% (12MB/s)」に切り替える。
    /// 進捗通知 (1% 刻み) と状態変化の時だけ呼ばれる。
    /// </summary>
    private void UpdateCapsuleProgress()
    {
        bool active = _throwSending || _receiving;
        double fraction = _throwSending ? _throwProgress : _receiveProgress;
        double scale = double.IsFinite(fraction) ? Math.Clamp(fraction, 0.0, 1.0) : 0.0;
        UpdateCapsuleLiquid(active, scale);
        UpdateOrbLiquid(active, scale);

        int deckCount = DeckItemCount;
        if (active)
        {
            string percent = ((int)(scale * 100)).ToString(CultureInfo.InvariantCulture);
            string rateAndEta = _xferRateText.Length > 0
                ? (_xferEtaText.Length > 0 ? " (" + _xferRateText + "・" + _xferEtaText + ")" : " (" + _xferRateText + ")")
                : (_xferEtaText.Length > 0 ? " (" + _xferEtaText + ")" : "");
            CapsuleDeckText.Text = (_throwSending ? "送信 " : "受信 ") + percent + "%" + rateAndEta;
            CapsuleDeckText.Foreground = (Brush)FindResource("BrushLinked");
            CapsuleDeckIcon.Opacity = 1.0;
            string tipExtra = _xferRateText.Length > 0 ? "  " + _xferRateText : "";
            if (_xferEtaText.Length > 0)
            {
                tipExtra += "  " + _xferEtaText + (_xferEtaClockText.Length > 0 ? " (" + _xferEtaClockText + ")" : "");
            }

            CapsuleDeckChip.ToolTip = (_throwSending ? "送信中: " : "受信中: ") + percent + "%" + tipExtra;
            CapsuleDeckChip.ClearValue(System.Windows.Controls.Border.BackgroundProperty);
            CapsuleDeckChip.ClearValue(System.Windows.Controls.Border.BorderBrushProperty);
        }
        else
        {
            // 装填中は「発射準備完了」として装填チップをエメラルドで縁取る (未装填はチップの既定の見た目)。
            if (deckCount > 0)
            {
                CapsuleDeckChip.Background = ThemePalette.DeckLoaded;
                CapsuleDeckChip.BorderBrush = ThemePalette.EdgeLinked;
            }
            else
            {
                CapsuleDeckChip.ClearValue(System.Windows.Controls.Border.BackgroundProperty);
                CapsuleDeckChip.ClearValue(System.Windows.Controls.Border.BorderBrushProperty);
            }

            // 装填チップ: THROW DECK に装填中の項目数 (未装填は「0件」を減光)。
            CapsuleDeckText.Text = deckCount.ToString(CultureInfo.InvariantCulture) + "件";
            CapsuleDeckText.Foreground = deckCount > 0 ? (Brush)FindResource("BrushCapsuleTextPrimary") : (Brush)FindResource("BrushCapsuleTextDim");
            CapsuleDeckIcon.Opacity = deckCount > 0 ? 1.0 : 0.72;
            CapsuleDeckChip.ToolTip = deckCount > 0
                ? AppEdition.IsGestureEdition
                    ? "ファイル: " + deckCount.ToString(CultureInfo.InvariantCulture) + " 件を装填中 (接続中なら手を握って前へ押し出すと送信。クリックで選び直し)"
                    : "ファイル: " + deckCount.ToString(CultureInfo.InvariantCulture) + " 件を装填中 (ダブルクリックで展開して「今すぐ送信」できます。クリックで選び直し)"
                : "ファイル: 未装填 (クリックでファイルを選択。カプセルへのドラッグ&ドロップでも装填できます)";
        }

        UpdateCapsuleWidth();
    }

    /// <summary>
    /// 進捗通知ごとに転送速度 (開始からの平均) を求める。ファイル名・方向が変わった時、または進捗が戻った時は計測をやり直す。
    /// </summary>
    private void TrackTransferRate(TransferProgress progress)
    {
        bool restart = _xferRateFileName == null ||
                       progress.Outgoing != _xferRateOutgoing ||
                       progress.Transferred < _xferRateLastBytes ||
                       !string.Equals(progress.FileName, _xferRateFileName, StringComparison.Ordinal);
        if (restart)
        {
            _xferRateStartTimestamp = Stopwatch.GetTimestamp();
            _xferRateBaseBytes = progress.Transferred;
            _xferRateFileName = progress.FileName;
            _xferRateOutgoing = progress.Outgoing;
        }

        _xferRateLastBytes = progress.Transferred;
        double seconds = Stopwatch.GetElapsedTime(_xferRateStartTimestamp).TotalSeconds;
        long bytes = progress.Transferred - _xferRateBaseBytes;
        _xferBytesPerSecond = seconds >= 0.25 && bytes > 0 ? bytes / seconds : 0.0;
        _xferRateText = _xferBytesPerSecond > 0.0 ? FormatRate(_xferBytesPerSecond) : "";
        long remaining = Math.Max(0, progress.Total - progress.Transferred);
        if (seconds >= 0.5 && _xferBytesPerSecond > 0.0 && remaining > 0)
        {
            double etaSeconds = remaining / _xferBytesPerSecond;
            _xferEtaText = FormatEtaRemaining(etaSeconds);
            DateTime etaTime = DateTime.Now.AddSeconds(Math.Min(etaSeconds, 86400.0 * 7));
            _xferEtaClockText = etaTime.ToString("HH:mm", CultureInfo.InvariantCulture) + " 頃完了";
        }
        else
        {
            _xferEtaText = "";
            _xferEtaClockText = "";
        }

        // カプセルのリキッド HUD に出す転送量 / 全体 / 経路。
        _xferTransferred = progress.Transferred;
        _xferTotal = progress.Total;
        _xferRoute = progress.Route;
        if (progress.Transferred >= progress.Total)
        {
            // 完了: 次の転送は新しく計測する。
            _xferRateFileName = null;
            _xferEtaText = "";
            _xferEtaClockText = "";
        }
    }

    /// <summary>残り予想時間を日本語の短い表記へ整形する (例: 残り 15秒 / 残り 2分10秒 / 残り 1時間05分)。</summary>
    internal static string FormatEtaRemaining(double remainingSeconds)
    {
        if (double.IsNaN(remainingSeconds) || double.IsInfinity(remainingSeconds) || remainingSeconds < 0.0)
        {
            return "";
        }

        if (remainingSeconds < 1.0)
        {
            return "まもなく完了";
        }

        long totalSec = (long)Math.Ceiling(remainingSeconds);
        if (totalSec < 60)
        {
            return "残り " + totalSec.ToString(CultureInfo.InvariantCulture) + "秒";
        }

        long totalMin = totalSec / 60;
        long sec = totalSec % 60;
        if (totalMin < 60)
        {
            return "残り " + totalMin.ToString(CultureInfo.InvariantCulture) + "分" + sec.ToString("00", CultureInfo.InvariantCulture) + "秒";
        }

        long hours = totalMin / 60;
        long min = totalMin % 60;
        return "残り " + hours.ToString(CultureInfo.InvariantCulture) + "時間" + min.ToString("00", CultureInfo.InvariantCulture) + "分";
    }

    private static string FormatRate(double bytesPerSecond)
    {
        const double Kib = 1024.0;
        const double Mib = 1024.0 * 1024.0;
        if (bytesPerSecond >= Mib)
        {
            double mib = bytesPerSecond / Mib;
            return mib.ToString(mib < 10.0 ? "0.0" : "0", CultureInfo.InvariantCulture) + "MB/s";
        }

        return Math.Max(1.0, bytesPerSecond / Kib).ToString("0", CultureInfo.InvariantCulture) + "KB/s";
    }

    // ==================================================================
    // MiniCapsule: ドロップゾーン
    // ==================================================================

    private void Capsule_DragEnter(object sender, DragEventArgs e)
    {
        if (_capsuleDragOver || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        // ドラッグがカプセルに入った瞬間に「ここにファイルをドロップして装填」へ切り替え、縁と背景をネオンライムで発光させる。
        // 小さなピルへ狙って放さなくてよいよう、幅を最大にしてピルの下 (下側配置では上) に大きなドロップゾーンを広げる。
        _capsuleDragOver = true;
        _panelBeforeDrag = _capsulePanel;
        string? peer = _p2p.SessionPeerName;
        CapsuleDropDetailText.Text = _p2p.State == P2PConnectionState.Connected
            ? "接続中: 放すとそのまま " + (peer ?? "相手") + " へ送信します"
            : AppEdition.IsGestureEdition
                ? "未接続: 装填しておき、接続後に手を押し出すと送信します"
                : "未接続: 装填しておき、接続後に送信できます";
        if (_uiMode == UiMode.MiniCapsule)
        {
            _capsuleWidth = CapsuleMaxWidth;
            SetCapsulePanel(CapsulePanel.Drop, applyGeometry: true);
        }

        UpdateCapsuleRows();
    }

    /// <summary>ドラッグが終わった (離脱 / ドロップ): ドロップゾーンを閉じ、ドラッグ前のパネルと幅に戻す。</summary>
    private void EndCapsuleDrag()
    {
        _capsuleDragOver = false;
        if (_capsulePanel == CapsulePanel.Drop)
        {
            CapsulePanel restore = _panelBeforeDrag == CapsulePanel.Received && _receivedCardOpen ? CapsulePanel.Received : CapsulePanel.None;
            SetCapsulePanel(restore, applyGeometry: true);
        }

        _panelBeforeDrag = CapsulePanel.None;
        UpdateCapsuleRows();
        UpdateCapsuleWidth();
    }

    /// <summary>
    /// ドラッグがカプセルから離れた時に元の表示へ戻す。DragLeave は子要素の間を移動しただけでも届くため、
    /// ポインタがまだカプセルの内側 (1 px 内側) にある時は戻さない。
    /// </summary>
    private void Capsule_DragLeave(object sender, DragEventArgs e)
    {
        if (!_capsuleDragOver)
        {
            return;
        }

        Point position = e.GetPosition(CapsuleRoot);
        if (position.X > 1 && position.Y > 1 &&
            position.X < CapsuleRoot.ActualWidth - 1 && position.Y < CapsuleRoot.ActualHeight - 1)
        {
            return;
        }

        EndCapsuleDrag();
    }

    /// <summary>
    /// カプセルへのドロップ: 元の表示へ戻して装填し、接続中ならそのまま相手へ送信する (未接続なら送信側のカメラを起こして THROW に備える)。
    /// </summary>
    private async void Capsule_Drop(object sender, DragEventArgs e)
    {
        bool dragging = _capsuleDragOver;
        if (dragging)
        {
            EndCapsuleDrag();
        }

        // Shift を押しながらのドロップはオート変換 (ドロップが終わってから変換のメニューを出す)。
        if (TryBeginAutoActionDrop(e))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths)
        {
            return;
        }

        e.Handled = true;
        if (!LoadDeckItems(paths, "CAPSULE DROP"))
        {
            return;
        }

        // ブロードキャスト モードでは未接続でも、選んだ相手へ順番に接続して送る。
        if (_p2p.State == P2PConnectionState.Connected || _broadcastMode)
        {
            await ThrowDeckAsync("CAPSULE DROP");
        }
        else
        {
            RequestAutoWake("DECK");
        }
    }
}
