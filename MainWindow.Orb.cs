using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// デスクトップ常駐の 1 等星のフローティングオーブ (UiMode.FloatingOrb、本体は直径 78 px の正円、ウィンドウも 78 x 78 の正円)。
/// - ピン留め OFF のカプセル / リングが自動で格納される時の形として選べる (ui.idle_form = "orb")。右クリック メニューからも直接切り替えられる。
/// - 光の等級: 待機中 (マウスが離れている) は 2 等星 = 短く淡い光条と小さなコア (深夜 23:00 - 05:00 はさらに控えめ)。
///   マウスが重なる / ドラッグ / 送受信中 / 充電・変換完了のキラリの間は 1 等星 = 8 方向の二重の光条 + 恒星ハロー + 強いコロナ。
///   違いは星 (OrbStarHost) の明るさと大きさだけで表し、OrbRoot の不透明度は常に 1.0 (2026-11-09 UI 刷新)。
///   AllowsTransparency は使わない (CLAUDE.md 4章)。透過できないウィンドウで子要素の Opacity を下げると、デスクトップではなく
///   ウィンドウ背景の黒が混ざってオーブ全体が濁るため、不透明度のフェードはしない。
///   ウィンドウは本体と同じ 78 x 78 の正円 (CreateEllipticRgn) だけに抜く。以前は円の外へ十字のひし形 (CreatePolygonRgn) を突き出していたが、
///   先端の透明へ消える部分にウィンドウ背景の黒が出て、白い背景の上で黒い針 / 突起に見えたため、光条はすべて円の内側で描く。
/// - 本体のガラス・コア・光条・コロナは常に選んだテーマの色 (未接続・未装填で PC バイタル連動のバッテリー低下なら赤色巨星)。
///   状態はテーマ色を消さずに外周リングと底面の液面・衛星ドットで表す: ファイル装填中 / ドロップの受け入れ中 = Electric Cyan (#00E5FF、
///   リングを太く)、近接 PC と接続中 = Cyber Lime (#84CC16)、未接続・未装填 = テーマのアクセント色。
///   普段は文字を出さず星だけ。送受信中の % とオート変換中の ... だけを純白 + 微小な影で出す。PC バイタル連動は MainWindow.OrbVitals.cs。
/// - 重なり順はアプリ全体の ui.z_order_mode (MainWindow.Modes.cs の ApplyWindowZOrder) に従う。
/// - 左ドラッグで移動 (DragMove)。放した位置を最も近いモニターの作業領域に収め、マグネットが有効なら端から OrbMagnetDistance 以内で端へ吸着させ、
///   settings.json (ui.orb_x / ui.orb_y) に保存する。クリックで MiniCapsule (接続中で未送信の装填があればそのまま送信)、ダブルクリックで Full
///   (クリックはダブルクリックの間隔だけ待ってから判定する)。
/// - ファイルのドロップは MiniCapsule と同じく装填し、接続中ならそのまま送信する。
/// - フェードは Freeze 済みのアニメーションを使い回す。
/// - 本体の CapsuleLiquidHost が炭酸の気泡 (送受信中) と衛星ドット (発見済みの PC) を、OrbStarHost がコア・光条・コロナを描く。
///   送受信中だけ 15 FPS で気泡・外周のパルス・衛星のパルス・光条の呼吸を描き、進捗の % を出す。待機中は 0 FPS。
/// - 承認の要求 / 受信カードが来たら MiniCapsule へ展開する (MainWindow.xaml.cs / MainWindow.Received.cs)。
/// </summary>
public partial class MainWindow
{
    /// <summary>オーブ本体 (円) の直径 (DIP)。ui.orb_size_preset (Small 44 / Medium 56 / Large 72) に従う。位置 (ui.orb_x / ui.orb_y) はこの本体の左上。</summary>
    private double OrbSize => OrbSizePresets.GetDiameter(_settings.Ui.OrbSizePreset);
    /// <summary>オーブのウィンドウの大きさ (DIP)。本体と同じ (光条は円の内側で完結させ、円の外へは何も出さない)。</summary>
    private double OrbWindowSize => OrbSize;
    /// <summary>ウィンドウの左上から本体の左上までの距離 (DIP)。ウィンドウ = 本体のため 0。</summary>
    private const double OrbInset = 0;
    /// <summary>ドラッグを放した位置が作業領域の端からこの距離 (DIP) 以内なら端へ吸着させる。</summary>
    private const double OrbMagnetDistance = 24;
    /// <summary>端へ吸着した時 / 既定の位置で、作業領域の端から空ける余白 (DIP)。</summary>
    private const double OrbEdgeMargin = 6;
    /// <summary>
    /// オーブの名前 (1.3.6 からはオーブ内に描かない。普段は文字なしの星だけにし、送受信中の % / 変換中の ... だけを出す)。
    /// </summary>
    private const string OrbSymbol = "M14";
    /// <summary>オーブ内に何も出さない時の表示 (文字の TextBlock ごと Collapsed にする)。</summary>
    private const string OrbNoSymbol = "";
    /// <summary>オート変換の実行中に中央へ出す表示。</summary>
    private const string OrbBusySymbol = "...";
    /// <summary>
    /// 外周リングの太さ (通常 / ファイル装填中)。リングは円の最外周 (Margin 0) まで覆い、楕円の領域の階段状の境界に
    /// 暗いガラスが出て白い背景の上で黒いギザギザに見えるのを防ぐ。
    /// </summary>
    private const double OrbRingThickness = 2.5;
    private const double OrbRingLoadedThickness = 3.0;
    private static readonly Thickness s_orbRingThickness = new(OrbRingThickness);
    private static readonly Thickness s_orbRingLoadedThickness = new(OrbRingLoadedThickness);

    // 左ボタンを押した時のカーソルとウィンドウの物理座標 (実ピクセル)。押下・ドラッグ中のみ有効。
    private bool _orbPressed;
    private IntPtr _orbDragHwnd;
    private int _orbPressCursorX;
    private int _orbPressCursorY;
    private int _orbDragOriginX;
    private int _orbDragOriginY;
    private int _orbLastMovedX;
    private int _orbLastMovedY;
    // クリックとダブルクリックを分けるワンショット タイマー (1 回目のクリックの後、ダブルクリックの間隔だけ動かす)。
    private DispatcherTimer? _orbClickTimer;
    private bool _orbHover;
    private bool _orbDragOver;
    private bool _orbDragging;
    private bool _orbLiquidShown;
    private string _orbShownSymbol = OrbNoSymbol;

    /// <summary>自動格納の行き先: ui.idle_form が "orb" ならフローティングオーブ、それ以外は画面の端へ完全に隠す。</summary>
    private UiMode IdleRetractMode => UiIdleForms.IsOrb(_settings.Ui.IdleForm) ? UiMode.FloatingOrb : UiMode.TopEdgeSensor;

    /// <summary>
    /// 起動時 (InitializeComponent の後) に 1 回: 送受信中のオーブの波の 1 フレームごとに 1 等星の光条を呼吸させ、
    /// 「下にする」の時は他のアプリへ移った瞬間に背面へ下げる (MainWindow.Modes.cs の OnDeactivatedSendToBottom)。
    /// </summary>
    private void InitializeOrbSupport()
    {
        OrbLiquid.FrameRendered += OrbStar.RenderBreath;
        Deactivated += OnDeactivatedSendToBottom;
    }

    // ==================================================================
    // 大きさ / 位置 / 円の領域
    // ==================================================================

    /// <summary>
    /// オーブのウィンドウの大きさと位置を決め、正円の領域を掛ける。本体の位置は記録した位置 (無ければカプセルのモニターの右端寄り) を
    /// 最も近いモニターの作業領域に収めたもの (本体は画面の外へ消えない)。
    /// </summary>
    private void ApplyOrbGeometry()
    {
        double size = OrbSize;
        ApplyOrbSizeElements(size);

        Point body = ResolveOrbPosition();
        double left = body.X - OrbInset;
        double top = body.Y - OrbInset;
        if (Width != size)
        {
            Width = size;
        }

        if (Height != size)
        {
            Height = size;
        }

        if (Left != left)
        {
            Left = left;
        }

        if (Top != top)
        {
            Top = top;
        }

        ApplyOrbRegion();
    }

    /// <summary>オーブ本体のビジュアル要素 (OrbBody / OrbRing / OrbSymbolText) のサイズを現在のプリセット直径へ合わせる。</summary>
    private void ApplyOrbSizeElements(double size)
    {
        if (OrbBody.Width != size)
        {
            OrbBody.Width = size;
        }

        if (OrbBody.Height != size)
        {
            OrbBody.Height = size;
        }

        double radius = size / 2.0;
        if (OrbRing.CornerRadius.TopLeft != radius)
        {
            OrbRing.CornerRadius = new CornerRadius(radius);
        }

        double scale = size / OrbStarHost.BodyDiameter;
        OrbSymbolText.FontSize = Math.Round(11.0 * scale, 1);
        OrbSymbolText.Margin = new Thickness(0, Math.Round(24.0 * scale), 0, 0);
    }

    /// <summary>オーブのサイズプリセットを切り替えて即座に反映・保存する (待機中は 0 FPS を維持)。</summary>
    private void ApplyOrbSizePreset(string preset, bool save)
    {
        string next = OrbSizePresets.Normalize(preset);
        string previous = OrbSizePresets.Normalize(_settings.Ui.OrbSizePreset);
        if (string.Equals(previous, next, StringComparison.Ordinal))
        {
            return;
        }

        _settings.Ui.OrbSizePreset = next;
        ApplyOrbSizeElements(OrbSize);
        if (_uiMode == UiMode.FloatingOrb)
        {
            ApplyOrbGeometry();
            // レイアウト確定後に物理ピクセル単位の正円リージョンを再適用する。
            ScheduleWindowSizeReapply();
            UpdateOrbVisuals();
        }

        if (save)
        {
            SaveUiPreference("orb size " + next, () =>
            {
                _settings.Ui.OrbSizePreset = previous;
                ApplyOrbSizeElements(OrbSize);
                if (_uiMode == UiMode.FloatingOrb)
                {
                    ApplyOrbGeometry();
                    ScheduleWindowSizeReapply();
                    UpdateOrbVisuals();
                }

                UpdateSettingsAppearanceSection();
            });
        }
    }

    private Point ResolveOrbPosition()
    {
        if (_settings.Ui.OrbX is double x && _settings.Ui.OrbY is double y && double.IsFinite(x) && double.IsFinite(y))
        {
            var stored = new Point(x, y);
            Rect storedWork = GetWorkAreaAt(new Point(stored.X + (OrbSize / 2.0), stored.Y + (OrbSize / 2.0)));
            return ClampOrbToWorkArea(stored, storedWork);
        }

        Rect work = GetCapsuleWorkArea();
        return new Point(work.Right - OrbSize - OrbEdgeMargin, work.Top + (work.Height * 0.25));
    }

    private Point ClampOrbToWorkArea(Point position, Rect work)
    {
        double size = OrbSize;
        double left = Math.Max(work.Left, Math.Min(position.X, work.Right - size));
        double top = Math.Max(work.Top, Math.Min(position.Y, work.Bottom - size));
        return new Point(left, top);
    }

    /// <summary>
    /// ウィンドウを OrbBody の実際の描画領域と一致する正円だけに抜く (実ピクセルで作る。成功後の領域はシステムが所有する)。
    /// TryGetVisualDeviceRect でクライアント描画位置を実測して合わせるため、DPI 倍率やレイアウトの端数による
    /// 見た目と当たり判定のズレが生じない。
    /// </summary>
    private void ApplyOrbRegion()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        // モード切替直後やサイズ変更直後でも、レイアウト確定後の OrbBody の位置とサイズを実測して
        // ウィンドウ背景色 (BrushBackground) の露出やリージョンのズレを防ぐ。
        UpdateLayout();
        UpdateLayout();
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        int left;
        int top;
        int right;
        int bottom;
        if (TryGetPixelBounds(OrbBody, dpi, out NativeMethods.RECT visualRect))
        {
            // 見た目の OrbBody と中心・大きさを物理ピクセルで完全一致させる (正方形に揃えて正円を保つ)。
            int width = visualRect.Right - visualRect.Left;
            int height = visualRect.Bottom - visualRect.Top;
            int diameter = Math.Min(width, height);
            left = visualRect.Left + ((width - diameter) / 2);
            top = visualRect.Top + ((height - diameter) / 2);
            right = left + diameter;
            bottom = top + diameter;
        }
        else
        {
            int sizeX = (int)Math.Round(OrbWindowSize * dpi.DpiScaleX);
            int sizeY = (int)Math.Round(OrbWindowSize * dpi.DpiScaleY);
            int diameter = Math.Min(sizeX, sizeY);
            left = 0;
            top = 0;
            right = diameter;
            bottom = diameter;
        }

        if (right <= left || bottom <= top)
        {
            return;
        }

        IntPtr region = NativeMethods.CreateEllipticRgn(left, top, right, bottom);
        if (region == IntPtr.Zero)
        {
            return;
        }

        if (NativeMethods.SetWindowRgn(hwnd, region, true) == 0)
        {
            NativeMethods.DeleteObject(region);
            return;
        }

        // 他のモードへ移る時に ClearCapsuleRegion で外す (カプセルのピル形と同じ印を使う)。
        _capsuleRegionApplied = true;
    }

    // ==================================================================
    // ドラッグ移動 / クリック / ダブルクリック
    // ==================================================================

    private void Orb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_uiMode != UiMode.FloatingOrb)
        {
            return;
        }

        e.Handled = true;
        if (e.ClickCount >= 2)
        {
            // ダブルクリック: 待っていた 1 回目のクリック (カプセルへの展開) を取り消して Full へ。
            _orbClickTimer?.Stop();
            _orbPressed = false;
            _orbDragging = false;
            OrbRoot.ReleaseMouseCapture();
            SetUiMode(UiMode.Full);
            Activate();
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero ||
            !NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect))
        {
            return;
        }

        // EcoQoS や MouseEnter の再描画直後など、押下からハンドラ実行までわずかに遅延した場合でも
        // 押した瞬間の座標を基準にするため、現在座標 (GetCursorPos) ではなく GetMessagePos() を使う。
        uint msgPos = NativeMethods.GetMessagePos();
        int pressX = unchecked((short)(msgPos & 0xFFFF));
        int pressY = unchecked((short)((msgPos >> 16) & 0xFFFF));

        _orbDragHwnd = hwnd;
        _orbPressCursorX = pressX;
        _orbPressCursorY = pressY;
        _orbDragOriginX = rect.Left;
        _orbDragOriginY = rect.Top;
        _orbLastMovedX = rect.Left;
        _orbLastMovedY = rect.Top;
        _orbPressed = true;
        OrbRoot.CaptureMouse();
    }

    private void Orb_MouseMove(object sender, MouseEventArgs e)
    {
        if (_uiMode != UiMode.FloatingOrb)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_orbDragging)
            {
                FinishOrbDrag();
            }
            else if (_orbPressed)
            {
                _orbPressed = false;
                OrbRoot.ReleaseMouseCapture();
            }

            return;
        }

        if (!_orbPressed && !_orbDragging)
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
        {
            return;
        }

        int dx = cursor.X - _orbPressCursorX;
        int dy = cursor.Y - _orbPressCursorY;
        if (_orbPressed)
        {
            // クリックの手ブレと区別する最小限のしきい値 (3 物理ピクセル以上動いた瞬間に即座に追従開始)。
            if (Math.Abs(dx) < 3 && Math.Abs(dy) < 3)
            {
                return;
            }

            _orbPressed = false;
            _orbDragging = true;
            _orbClickTimer?.Stop();
        }

        int targetX = _orbDragOriginX + dx;
        int targetY = _orbDragOriginY + dy;
        if (targetX == _orbLastMovedX && targetY == _orbLastMovedY)
        {
            return;
        }

        _orbLastMovedX = targetX;
        _orbLastMovedY = targetY;
        // DragMove() のモーダルループ突入ラグを避け、物理座標で直接カーソルに 1:1 追従させる。
        NativeMethods.SetWindowPos(
            _orbDragHwnd,
            IntPtr.Zero,
            targetX,
            targetY,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private void Orb_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_orbDragging)
        {
            e.Handled = true;
            FinishOrbDrag();
            return;
        }

        if (!_orbPressed)
        {
            return;
        }

        _orbPressed = false;
        OrbRoot.ReleaseMouseCapture();
        e.Handled = true;
        if (_uiMode != UiMode.FloatingOrb)
        {
            return;
        }

        // 1 回目のクリック: ダブルクリック判定の待ち時間を最大 220ms に抑え、シングルクリック展開時の体感ラグをなくす。
        if (_orbClickTimer == null)
        {
            _orbClickTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(Math.Clamp(NativeMethods.GetDoubleClickTime(), 180u, 220u)),
            };
            _orbClickTimer.Tick += OnOrbClickTimerTick;
        }

        _orbClickTimer.Stop();
        _orbClickTimer.Start();
    }

    private void Orb_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_orbDragging)
        {
            FinishOrbDrag();
        }
        else
        {
            _orbPressed = false;
        }
    }

    private void FinishOrbDrag()
    {
        _orbDragging = false;
        _orbPressed = false;
        if (OrbRoot.IsMouseCaptured)
        {
            OrbRoot.ReleaseMouseCapture();
        }

        if (_uiMode == UiMode.FloatingOrb)
        {
            OnOrbDragFinished();
        }

        UpdateOrbVisuals();
    }

    /// <summary>
    /// 1 回のクリックが確定した: 接続中で、まだ送っていない装填 (ドロップ / 履歴からの再装填 / オート変換など) があればそのまま送信する
    /// (オーブのまま、炭酸の進捗を出す)。それ以外はカプセルへ展開する。
    /// </summary>
    private async void OnOrbClickTimerTick(object? sender, EventArgs e)
    {
        _orbClickTimer?.Stop();
        if (_uiMode != UiMode.FloatingOrb)
        {
            return;
        }

        // ホイールで直近の履歴を出している間のクリックは、その件の再装填。
        if (TryReloadFromRecentToast())
        {
            return;
        }

        if (_p2p.State == P2PConnectionState.Connected && _deckItems != null && !_throwDone && !_throwSending && !_receiving)
        {
            await ThrowDeckAsync("ORB CLICK");
            return;
        }

        SetUiMode(UiMode.MiniCapsule);
        Activate();
    }

    /// <summary>
    /// ドラッグを放した: 最も近いモニターの作業領域に収め、マグネットが有効なら端から OrbMagnetDistance 以内の辺へ吸着させて、
    /// settings.json (ui.orb_x / ui.orb_y) に保存する (次回もこの位置に出す)。
    /// </summary>
    private void OnOrbDragFinished()
    {
        var position = new Point(Left + OrbInset, Top + OrbInset);
        Rect work = GetWorkAreaAt(new Point(position.X + (OrbSize / 2.0), position.Y + (OrbSize / 2.0)));
        Point placed = ClampOrbToWorkArea(position, work);
        bool snapped = false;
        if (_settings.Ui.OrbEdgeMagnet)
        {
            if (placed.X - work.Left <= OrbMagnetDistance)
            {
                placed.X = work.Left + OrbEdgeMargin;
                snapped = true;
            }
            else if (work.Right - (placed.X + OrbSize) <= OrbMagnetDistance)
            {
                placed.X = work.Right - OrbSize - OrbEdgeMargin;
                snapped = true;
            }

            if (placed.Y - work.Top <= OrbMagnetDistance)
            {
                placed.Y = work.Top + OrbEdgeMargin;
                snapped = true;
            }
            else if (work.Bottom - (placed.Y + OrbSize) <= OrbMagnetDistance)
            {
                placed.Y = work.Bottom - OrbSize - OrbEdgeMargin;
                snapped = true;
            }
        }

        double? previousX = _settings.Ui.OrbX;
        double? previousY = _settings.Ui.OrbY;
        _settings.Ui.OrbX = Math.Round(placed.X, 1);
        _settings.Ui.OrbY = Math.Round(placed.Y, 1);
        ApplyOrbGeometry();
        ScheduleWindowSizeReapply();
        ApplyWindowZOrder();
        SaveUiPreference(
            "orb moved (" + placed.X.ToString("0", CultureInfo.InvariantCulture) + ", " +
            placed.Y.ToString("0", CultureInfo.InvariantCulture) + (snapped ? ", edge magnet" : "") + ")",
            () =>
            {
                _settings.Ui.OrbX = previousX;
                _settings.Ui.OrbY = previousY;
            });
    }

    // ==================================================================
    // ホバーのフェード / 見た目
    // ==================================================================

    private void Orb_MouseEnter(object sender, MouseEventArgs e)
    {
        _orbHover = true;
        UpdateOrbVisuals();
    }

    private void Orb_MouseLeave(object sender, MouseEventArgs e)
    {
        _orbHover = false;
        UpdateOrbVisuals();
    }

    /// <summary>
    /// オーブの見た目を状態に合わせる (状態が変わった時だけ呼ぶ): 本体はテーマの色 (バッテリー低下の待機中は赤色巨星)、
    /// 外周リングは選んだテーマの色を維持しつつ、接続中はテーマの接続色 (EdgeLinked)、装填中 (状態連動 ON 時) はシアン、
    /// 接続要求中はアンバーで状態を表す。接続完了時に固定の緑 (LinkedSignal) でテーマ色を上書きしない。
    /// </summary>
    private void UpdateOrbVisuals()
    {
        P2PConnectionState state = _p2p.State;
        bool connected = state == P2PConnectionState.Connected;
        bool loaded = _orbDragOver || DeckItemCount > 0;
        bool stateColors = _settings.Ui.OrbStateColorSync;

        (CapsuleThemePalette themePalette, CapsuleThemePalette? signal, bool usePendingRing) = ResolveOrbPalettes(
            _capsuleTheme,
            state,
            loaded,
            stateColors,
            IsOrbRedGiant);

        OrbLiquid.SetPalette(themePalette);
        OrbLiquid.SetSignalPalette(signal);
        OrbStar.SetPalette(themePalette);
        OrbBody.Background = themePalette.GlassFill;
        Brush ring = signal != null
            ? signal.Accent
            : usePendingRing
                ? (Brush)FindResource("BrushLinkPending")
                : connected ? themePalette.EdgeLinked : themePalette.Accent;
        if (!ReferenceEquals(OrbRing.BorderBrush, ring))
        {
            OrbRing.BorderBrush = ring;
        }

        Thickness ringThickness = loaded ? s_orbRingLoadedThickness : s_orbRingThickness;
        if (OrbRing.BorderThickness != ringThickness)
        {
            OrbRing.BorderThickness = ringThickness;
        }

        // 周りを回る衛星ドット: 発見済みの PC の数 (接続中ならその相手も含めて 1 つ以上)。先頭は接続中ならアクセント色。
        OrbLiquid.SetSatellites(Math.Max(_peers.Count, connected ? 1 : 0), connected);

        // 光の等級: マウスが重なる / ドラッグ / ドロップの受け入れ / 送受信中 / キラリの間は 1 等星、それ以外は待機中の星。
        // (アクティブかどうかは見ない: クリック後にマウスを離せば、他のウィンドウを触らなくても待機中の星へ戻る。)
        bool first = _orbHover || _orbDragging || _orbDragOver || _orbLiquidShown || _orbTwinkling;
        StarMagnitude magnitude = first ? StarMagnitude.First : StarMagnitude.Second;
        OrbStar.SetMagnitude(magnitude);

        // 深夜 (PC バイタル連動が ON の時だけ。時刻は状態が変わった時に見る) は待機中の星の光条とコアを控えめにする。
        // オーブ全体の不透明度は下げない (透過できないウィンドウでは背景の黒が混ざって濁るため)。
        // PC 負荷オーラの計測は、オーブを表示している間だけ動かす。
        UpdateCpuAuraSampling();
        OrbStar.SetNightDim(!first && IsOrbNightDim);

        ApplyUiAccent();
    }

    /// <summary>
    /// オーブのテーマパレットと状態シグナルパレットを決定する。
    /// 接続中 (Connected) であっても固定の緑 (LinkedSignal) でテーマ色を上書きせず、選んだテーマ色を維持する。
    /// </summary>
    internal static (CapsuleThemePalette ThemePalette, CapsuleThemePalette? Signal, bool UsePendingRing) ResolveOrbPalettes(
        CapsuleTheme theme,
        P2PConnectionState state,
        bool loaded,
        bool stateColorSync,
        bool isRedGiant)
    {
        bool connected = state == P2PConnectionState.Connected;
        CapsuleThemePalette themePalette = isRedGiant && !connected && !loaded
            ? CapsuleThemePalette.RedGiantSignal
            : CapsuleThemePalette.Get(theme);
        CapsuleThemePalette? signal = stateColorSync && loaded
            ? CapsuleThemePalette.LoadedSignal
            : null;
        bool usePendingRing = stateColorSync &&
                              signal == null &&
                              state is P2PConnectionState.Requesting or P2PConnectionState.WaitingApproval or P2PConnectionState.Connecting;
        return (themePalette, signal, usePendingRing);
    }

    /// <summary>
    /// 送受信の状態 / 進捗が変わった時 (UpdateCapsuleProgress) に呼ぶ。オーブ表示中に送受信していれば波 (15 FPS) と外周のパルスを動かし、
    /// 中央に % を出す。それ以外は止めて静止画 (待機 = ガラス / 装填中 = 底面の液面ライン) とシンボルへ戻す。
    /// </summary>
    private void UpdateOrbLiquid(bool active, double fraction)
    {
        bool show = active && _uiMode == UiMode.FloatingOrb && IsVisible && WindowState != WindowState.Minimized;
        OrbLiquid.SetRestState(DeckItemCount > 0 ? LiquidRestState.Loaded : LiquidRestState.Idle);
        // 普段 (待機 / 接続中 / 装填中) は文字を出さない。送受信中は %、オート変換中は ... だけ。
        string symbol = _autoActionRunning ? OrbBusySymbol : OrbNoSymbol;
        if (show)
        {
            if (!_orbLiquidShown)
            {
                _orbLiquidShown = true;
                OrbLiquid.Start(ResolveLiquidDirection(), fraction);
            }
            else
            {
                OrbLiquid.SetProgress(fraction);
            }

            symbol = ((int)(Math.Clamp(double.IsFinite(fraction) ? fraction : 0.0, 0.0, 1.0) * 100)).ToString(CultureInfo.InvariantCulture) + "%";
        }
        else if (_orbLiquidShown)
        {
            _orbLiquidShown = false;
            OrbLiquid.Stop();
            // 光条の呼吸を止めて、今の等級の待機中の絵に戻す (0 FPS)。
            OrbStar.RenderIdle();
        }

        SetOrbSymbol(symbol);
        if (_uiMode == UiMode.FloatingOrb)
        {
            UpdateOrbVisuals();
        }
    }

    /// <summary>
    /// 中央の表示 (送受信中の % / 変換中の ...) を変わった時だけ差し替える。空文字なら TextBlock ごと Collapsed にして文字を完全に消す。
    /// </summary>
    private void SetOrbSymbol(string symbol)
    {
        if (string.Equals(symbol, _orbShownSymbol, StringComparison.Ordinal))
        {
            return;
        }

        _orbShownSymbol = symbol;
        OrbSymbolText.Text = symbol;
        Visibility visibility = symbol.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (OrbSymbolText.Visibility != visibility)
        {
            OrbSymbolText.Visibility = visibility;
        }
    }

    /// <summary>
    /// オート変換の開始 / 終了 (MainWindow.AutoAction.cs): 送受信の % を出していなければ中央を「...」/ 文字なしにし、
    /// 成功で終わったらオーブ表示中は 1 等星の光条を 1 回キラッと瞬かせる。
    /// </summary>
    private void OnAutoActionBusyChanged(bool succeeded)
    {
        if (!_orbLiquidShown)
        {
            SetOrbSymbol(_autoActionRunning ? OrbBusySymbol : OrbNoSymbol);
        }

        if (!_autoActionRunning && succeeded && _uiMode == UiMode.FloatingOrb)
        {
            StartOrbTwinkle("auto action done");
        }
    }

    // ==================================================================
    // ファイルのドロップ
    // ==================================================================

    private void Orb_DragEnter(object sender, DragEventArgs e)
    {
        if (!IsRichDropSupported(e.Data))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        if (!_orbDragOver)
        {
            _orbDragOver = true;
            UpdateOrbVisuals();
        }
    }

    private void Orb_DragLeave(object sender, DragEventArgs e)
    {
        if (_orbDragOver)
        {
            _orbDragOver = false;
            UpdateOrbVisuals();
        }
    }

    /// <summary>
    /// オーブへのドロップ: 装填し (オーブはすぐ装填中のシアンになる)、接続中 (またはブロードキャスト モード) ならそのまま送信する。
    /// 未接続ならオーブのまま待つ (カメラは起こさない。起こすと手の操作に備えてカプセルへ展開してしまうため)。
    /// </summary>
    private async void Orb_Drop(object sender, DragEventArgs e)
    {
        if (_orbDragOver)
        {
            _orbDragOver = false;
            UpdateOrbVisuals();
        }

        // Shift を押しながらのドロップはオート変換 (ドロップが終わってから変換のメニューを出す)。
        if (TryBeginAutoActionDrop(e))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths)
        {
            e.Handled = true;
            TryHandleNonFileDrop(e);
            return;
        }

        e.Handled = true;
        if (!LoadDeckItems(paths, "ORB DROP"))
        {
            return;
        }

        if (_p2p.State == P2PConnectionState.Connected || _broadcastMode)
        {
            await ThrowDeckAsync("ORB DROP");
        }
    }

    /// <summary>終了時: クリック判定のワンショット タイマーを止め、イベントを外す。</summary>
    private void DisposeOrbSupport()
    {
        OrbLiquid.FrameRendered -= OrbStar.RenderBreath;
        Deactivated -= OnDeactivatedSendToBottom;
        if (_orbClickTimer != null)
        {
            _orbClickTimer.Stop();
            _orbClickTimer.Tick -= OnOrbClickTimerTick;
            _orbClickTimer = null;
        }

        OrbLiquid.Stop();
    }
}
