using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>リキッドが満ちていく向き (送信の投げた方向に合わせる。カプセルだけが使う)。</summary>
public enum LiquidDirection
{
    /// <summary>前方への PUSH / ボタンでの送信 / 受信: 下から上へ液面が上がる。</summary>
    Up,
    /// <summary>右へ投げた送信: 左から右へ押し寄せる。</summary>
    Right,
    /// <summary>左へ投げた送信: 右から左へ押し寄せる。</summary>
    Left,
}

/// <summary>送受信していない間の静止画 (どちらもタイマーは止めたまま、0 FPS)。</summary>
public enum LiquidRestState
{
    /// <summary>未接続 / 待機中: ガラスだけ。</summary>
    Idle,
    /// <summary>THROW DECK に装填中: 底面に静かな液面ライン (充填率 12% の静止画)。</summary>
    Loaded,
}

/// <summary>
/// MiniCapsule / フローティングオーブの背景レイヤー。全状態で同じガラスの下地を描き、その上に状態ごとの液体を重ねる:
/// - カプセル (OrbStyle = false): マットなガラス (縦のソフトグラデーション + 内側の控えめな縁。艶は描かない)。
///   送受信中は単色の 2 重のサイン波が投げた向き (上 / 右 / 左) へ満ちる。
/// - オーブ (OrbStyle = true): 放射状のマットなガラス (光沢は描かない)。送受信中は進捗まで満ちる薄い液の中を炭酸の気泡 (16 個、直径 1.5 - 3.5 px)
///   がシュワシュワと立ち昇り、水面で輪になって弾ける。外周のリングと接続中の衛星ドットもパルスする。
/// - 待機 / 装填中は状態が変わった時とサイズが変わった時だけ 1 回描く静止画 (タイマー停止、0 FPS)。
///   送受信中だけ DispatcherTimer (1/15 秒) を動かし、前回の描画から 66.6 ms 未満なら描かない (最大 15 FPS)。
///   CompositionTarget.Rendering は購読している間 WPF の描画ループをモニターのリフレッシュレートで回し続けるため使わない。
/// - 単一の DrawingVisual + Frozen Brush / Pen (CapsuleThemePalette) + 再利用 StreamGeometry / 固定長の配列によるゼロアロケーション描画
///   (CLAUDE.md 4章)。毎フレームの経路 (OnTick -> RenderFrame) では参照型の new / LINQ / 文字列 / ボクシング / クロージャ / コレクション操作をしない。
/// - Stop で即座にタイマーを止めて静止画へ戻す。進捗の通知が StallTimeout 届かない時も自ら止まり、CPU を使い続けない。
/// </summary>
public sealed class CapsuleLiquidHost : FrameworkElement
{
    /// <summary>オーブの周りに描く衛星ドット (発見済みの PC) の上限。</summary>
    public const int MaxSatellites = 6;

    private const double FrameIntervalMs = 1000.0 / 15.0;
    private const int HorizontalSamples = 41;
    private const int VerticalSamples = 13;
    private const int MaxSamples = HorizontalSamples;
    private const int BubbleCount = 24;
    private const double BubblePopSeconds = 0.35;
    // 装填中の静止した液面の高さ (高さに対する割合) と、静止波形の位相。
    private const double LoadedFill = 0.12;
    private const double LoadedPhase = 0.6;
    // 伴星 (衛星ドット): 純白の中心核 / 光彩リング / 外側のにじみ / 十字フレアの片側の長さ。軌道は外周から SatelliteOrbitInset 内側。
    private const double SatelliteRadius = 2.1;
    private const double SatelliteHaloRadius = 4.4;
    private const double SatelliteGlowRadius = 6.5;
    private const double SatelliteFlareLength = 4.5;
    private const double SatelliteOrbitInset = 8.0;
    // 進捗の通知が途絶えたまま (受信の失敗などで終了の通知が来ない) 動かし続けない上限。
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(45);

    // 衛星ドットの方向 (真上から時計回りに 60 度ずつ)。起動時に 1 回だけ計算する。
    private static readonly double[] s_satelliteCos = CreateSatelliteAxis(cos: true);
    private static readonly double[] s_satelliteSin = CreateSatelliteAxis(cos: false);
    // ミニカプセル (OrbStyle = false) 専用のガラス表現ブラシ / ペン (起動時に 1 回だけ生成して Freeze)。
    private static readonly LinearGradientBrush s_capsuleGlassGloss = CreateCapsuleGlassGloss();
    private static readonly LinearGradientBrush s_capsuleGlassSheen = CreateCapsuleGlassSheen();
    private static readonly Pen s_capsuleTopInsetHighlight = CreateCapsuleTopInsetHighlight();

    private readonly VisualCollection _children;
    private readonly DrawingVisual _visual = new();
    private readonly StreamGeometry _backGeometry = new();
    private readonly StreamGeometry _frontGeometry = new();
    private readonly StreamGeometry _crestGeometry = new();
    private readonly RectangleGeometry _clip = new();
    private readonly Point[] _backPoints = new Point[MaxSamples];
    private readonly Point[] _frontPoints = new Point[MaxSamples];
    private readonly DispatcherTimer _timer;
    // オーブの状態シグナル (null = テーマの色のまま)。
    private CapsuleThemePalette? _signal;

    // 炭酸の気泡 (固定長の配列を上書きするだけ)。位置 / 上昇の速さ (DIP/秒) / 半径、水面で弾けた輪の位置と経過秒 (負 = 弾けていない)。
    private readonly double[] _bubbleX = new double[BubbleCount];
    private readonly double[] _bubbleY = new double[BubbleCount];
    private readonly double[] _bubbleSpeed = new double[BubbleCount];
    private readonly double[] _bubbleRadius = new double[BubbleCount];
    private readonly double[] _popX = new double[BubbleCount];
    private readonly double[] _popY = new double[BubbleCount];
    private readonly double[] _popAge = new double[BubbleCount];
    private uint _fizzSeed = 0x1210u;

    private CapsuleThemePalette _palette = CapsuleThemePalette.Get(CapsuleTheme.XenonPlasma);
    private LiquidRestState _rest = LiquidRestState.Idle;
    private LiquidDirection _direction;
    private double _targetFill;
    private double _shownFill;
    private double _phase;
    private long _lastFrameTimestamp;
    private long _lastProgressTimestamp;
    private int _satelliteCount;
    private bool _satelliteLinked;

    public CapsuleLiquidHost()
    {
        _children = new VisualCollection(this) { _visual };
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(FrameIntervalMs),
        };
        _timer.Tick += OnTick;
        // 非表示の間に色 / 状態が変わっても、表示された時に今の色で必ず描き直す。
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            if (ActualWidth > 1.0 && ActualHeight > 1.0)
            {
                RedrawNow();
            }
            else
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RedrawNow));
            }
        }
    }

    /// <summary>オーブの描き方 (放射状のガラス / 炭酸の気泡 / 外周のパルス / 衛星ドット) にするか。XAML で設定する。</summary>
    public bool OrbStyle { get; set; }

    /// <summary>送受信中で、動かしているか (Stop / 停滞による自動停止がまだ)。</summary>
    public bool IsRunning => _timer.IsEnabled;

    /// <summary>送受信中の 1 フレームを描いた後に呼ぶ (引数は位相)。オーブの 1 等星 (OrbStarHost) を同じ 15 FPS で呼吸させるために使う。</summary>
    public event Action<double>? FrameRendered;

    protected override int VisualChildrenCount => _children.Count;

    protected override Visual GetVisualChild(int index) => _children[index];

    /// <summary>カラーテーマを切り替える (キャッシュ済みの色一式の参照を差し替えるだけ)。</summary>
    public void SetTheme(CapsuleTheme theme)
    {
        SetPalette(CapsuleThemePalette.Get(theme));
    }

    /// <summary>
    /// 色一式を差し替える (テーマ、またはオーブの状態シグナル LinkedSignal / LoadedSignal)。送受信中は次のフレームから、
    /// それ以外は今の静止画をその場で 1 回描き直す。
    /// </summary>
    public void SetPalette(CapsuleThemePalette palette)
    {
        if (ReferenceEquals(palette, _palette))
        {
            return;
        }

        _palette = palette;
        RedrawNow();
    }

    /// <summary>
    /// オーブの状態シグナルの色一式 (装填中 = LoadedSignal / 接続中 = LinkedSignal、null = テーマのまま)。
    /// ガラスはテーマ (SetPalette) のまま、底面の液面・炭酸・外周のパルス・衛星ドットだけをこの色で描く。
    /// </summary>
    public void SetSignalPalette(CapsuleThemePalette? signal)
    {
        if (ReferenceEquals(signal, _signal))
        {
            return;
        }

        _signal = signal;
        RedrawNow();
    }

    /// <summary>送受信していない間の静止画を切り替える (変わった時だけ 1 回描く。送受信中は終わった後の静止画として覚えるだけ)。</summary>
    public void SetRestState(LiquidRestState state)
    {
        if (_rest == state)
        {
            return;
        }

        _rest = state;
        if (!_timer.IsEnabled && _shownFill <= 0.0)
        {
            RenderRest();
        }
    }

    /// <summary>
    /// オーブの周りの衛星ドット (発見済みの PC の数、最大 MaxSatellites) と、接続中の相手がいるか (先頭のドットをアクセント色で点ける)。
    /// 変わった時だけ静止画を描き直す。接続中のドットのパルスは送受信中だけ (待機中は 0 FPS のまま点灯)。
    /// </summary>
    public void SetSatellites(int count, bool linked)
    {
        int clamped = Math.Clamp(count, 0, MaxSatellites);
        if (clamped == _satelliteCount && linked == _satelliteLinked)
        {
            return;
        }

        _satelliteCount = clamped;
        _satelliteLinked = linked;
        if (!_timer.IsEnabled && _shownFill <= 0.0)
        {
            RenderRest();
        }
    }

    /// <summary>送受信の開始: 向きを決めて液面を 0 から始め、タイマーを動かす (動作中なら進捗だけ更新)。</summary>
    public void Start(LiquidDirection direction, double fraction)
    {
        if (!_timer.IsEnabled)
        {
            _direction = direction;
            _shownFill = 0.0;
            _phase = 0.0;
            _lastFrameTimestamp = 0;
            ResetBubbles();
            _timer.Start();
        }

        SetProgress(fraction);
    }

    /// <summary>進捗 (0.0 - 1.0) を更新する。1% 刻みの進捗通知の時だけ呼ばれる。停滞で止まっていた場合は動かし直す。</summary>
    public void SetProgress(double fraction)
    {
        _targetFill = double.IsFinite(fraction) ? Math.Clamp(fraction, 0.0, 1.0) : 0.0;
        _lastProgressTimestamp = Stopwatch.GetTimestamp();
        if (!_timer.IsEnabled && _shownFill > 0.0)
        {
            _timer.Start();
        }
    }

    /// <summary>送受信の終了 / 取り消し: タイマーを即座に止め、静止画 (待機 / 装填中) へ戻す (0 FPS)。</summary>
    public void Stop()
    {
        _timer.Stop();
        _targetFill = 0.0;
        _shownFill = 0.0;
        RenderRest();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        // 内側の角丸 (半径 = 高さの半分。正方形ならオーブの正円) で切り抜く。サイズが変わった時だけ作り直し、今の状態で描き直す。
        double width = sizeInfo.NewSize.Width;
        double height = sizeInfo.NewSize.Height;
        _clip.Rect = new Rect(0, 0, Math.Max(0.0, width), Math.Max(0.0, height));
        _clip.RadiusX = height / 2.0;
        _clip.RadiusY = height / 2.0;
        ResetBubbles();
        RedrawNow();
    }

    private void RedrawNow()
    {
        if (_timer.IsEnabled || _shownFill > 0.0)
        {
            RenderFrame(_shownFill, _direction, _phase, rest: false);
        }
        else
        {
            RenderRest();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastFrameTimestamp != 0 && Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalMilliseconds < FrameIntervalMs - 0.5)
        {
            // 15 FPS の上限: タイマーが早く来た時は描かない。
            return;
        }

        if (Stopwatch.GetElapsedTime(_lastProgressTimestamp, now) > StallTimeout)
        {
            // 進捗が届かない (終了の通知が来ないまま失敗した等): 最後の絵のまま止め、次の進捗通知で動かし直す。
            _timer.Stop();
            return;
        }

        double elapsedSeconds = _lastFrameTimestamp == 0 ? FrameIntervalMs / 1000.0 : Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalSeconds;
        _lastFrameTimestamp = now;
        // 液面は目標へなめらかに追いつき (1% 刻みの段差を見せない)、うねりは一定の速さで流れる。
        _shownFill += (_targetFill - _shownFill) * Math.Min(1.0, elapsedSeconds * 4.0);
        _phase += elapsedSeconds * 3.2;
        if (_phase > Math.PI * 200.0)
        {
            _phase -= Math.PI * 200.0;
        }

        if (OrbStyle)
        {
            AdvanceBubbles(Math.Min(elapsedSeconds, 0.25));
        }

        RenderFrame(_shownFill, _direction, _phase, rest: false);
        FrameRendered?.Invoke(_phase);
    }

    /// <summary>送受信していない間の静止画を 1 回だけ描く (待機 = ガラスのみ / 装填中 = 底面の液面ライン)。</summary>
    private void RenderRest()
    {
        if (_rest == LiquidRestState.Loaded)
        {
            RenderFrame(LoadedFill, LiquidDirection.Up, LoadedPhase, rest: true);
        }
        else
        {
            RenderFrame(0.0, LiquidDirection.Up, 0.0, rest: true);
        }
    }

    /// <summary>ガラスの下地 + 液体 (fill が 0 なら無し) + 内側の控えめな縁 (+ オーブはパルス / 衛星) を描く。</summary>
    private void RenderFrame(double fillValue, LiquidDirection direction, double phase, bool rest)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 1.0 || height <= 1.0)
        {
            return;
        }

        if (_clip.Rect.Width <= 1.0 || _clip.Rect.Height <= 1.0)
        {
            _clip.Rect = new Rect(0, 0, width, height);
            _clip.RadiusX = height / 2.0;
            _clip.RadiusY = height / 2.0;
        }

        using DrawingContext dc = _visual.RenderOpen();

        CapsuleThemePalette palette = _palette;
        CapsuleThemePalette signal = _signal ?? palette;
        Rect bounds = _clip.Rect;
        double radius = height / 2.0;
        double fill = Math.Clamp(fillValue, 0.0, 1.0);
        // 空 / 満杯の付近ではうねりを小さくし、端から液がはみ出して見えないようにする。
        double swell = Math.Min(1.0, Math.Min(fill, 1.0 - fill) * 10.0);
        dc.PushClip(_clip);
        if (OrbStyle)
        {
            // ディープ・コスモスの背景 + バイカラーの星雲のヴェール + 衛星の軌道リング (天体アストロラーベの一部)。
            dc.DrawRectangle(palette.GlassRadial, null, bounds);
            dc.DrawRectangle(palette.NebulaBrush, null, bounds);
            double orbitRadius = Math.Max(0.0, (Math.Min(width, height) / 2.0) - SatelliteOrbitInset);
            dc.DrawEllipse(null, palette.OrbitRingPen, new Point(width / 2.0, height / 2.0), orbitRadius, orbitRadius);
            if (fill > 0.0005)
            {
                RenderFizz(dc, signal, width, height, fill, swell, phase, bubbles: !rest);
            }
        }
        else
        {
            // テーマカラーに連動したリキッドグラス背景: 深いガラス下地 -> 左右のオーロラ屈折グロー -> 底面コースティクス集光。
            dc.DrawRectangle(palette.CapsuleGradientSurface, null, bounds);
            // 左側 (副色バイオレット寄り) と右側 (テーマ色アクセント寄り) の楕円グローを下端付近で重ね、波打つような屈折の揺らぎを作る。
            dc.DrawEllipse(palette.CapsuleLiquidAuraLeft, null, new Point(width * 0.24, height * 1.02), width * 0.42, height * 0.62);
            dc.DrawEllipse(palette.CapsuleLiquidAuraRight, null, new Point(width * 0.78, height * 0.98), width * 0.44, height * 0.66);
            dc.DrawRectangle(palette.CapsuleBottomGlow, null, bounds);
            if (fill > 0.0005)
            {
                if (direction == LiquidDirection.Up)
                {
                    RenderRising(dc, palette, width, height, fill, swell, phase, rest);
                }
                else
                {
                    RenderSideways(dc, palette, width, height, fill, swell, phase, direction == LiquidDirection.Right);
                }
            }

            // ガラス表面の艶 (上半分のスペキュラー光沢 + 斜めに走るリフレクション)。
            double glossHeight = height * 0.46;
            dc.DrawRoundedRectangle(s_capsuleGlassGloss, null, new Rect(1.5, 1.0, Math.Max(0.0, width - 3.0), glossHeight), radius - 1.5, radius - 1.5);
            dc.DrawRectangle(s_capsuleGlassSheen, null, bounds);

            // 底面エッジに沿って光が集中するリキッド・コースティクスライン (両端の丸みの内側)。
            double bottomEdgeY = Math.Max(1.0, height - 1.0);
            double bottomEdgeInset = Math.Min(radius * 0.72, width * 0.18);
            dc.DrawLine(palette.CapsuleLiquidBottomRimPen, new Point(bottomEdgeInset, bottomEdgeY), new Point(Math.Max(bottomEdgeInset, width - bottomEdgeInset), bottomEdgeY));
        }

        // カプセルは上端のみ環境光を受ける 1px インセットハイライト、オーブは従来の控えめな全周縁を描く。
        if (OrbStyle)
        {
            dc.DrawRoundedRectangle(null, palette.InnerHighlight, new Rect(1.0, 1.0, Math.Max(0.0, width - 2.0), Math.Max(0.0, height - 2.0)), radius - 1.0, radius - 1.0);
        }
        else
        {
            // リキッドグラス: 外周の純白スペキュラーベベル + 1px 内側のクロマティック屈折リムの 2 重縁を描く。
            double insetRadius = Math.Max(0.0, radius - 0.5);
            dc.DrawRoundedRectangle(null, s_capsuleTopInsetHighlight, new Rect(0.5, 0.5, Math.Max(0.0, width - 1.0), Math.Max(0.0, height - 1.0)), insetRadius, insetRadius);
            double innerRimRadius = Math.Max(0.0, radius - 2.0);
            dc.DrawRoundedRectangle(null, palette.CapsuleInnerRimPen, new Rect(2.0, 2.0, Math.Max(0.0, width - 4.0), Math.Max(0.0, height - 4.0)), innerRimRadius, innerRimRadius);
        }
        if (OrbStyle)
        {
            if (_timer.IsEnabled)
            {
                // 送受信中のオーブ: 外周のリングを位相に合わせて淡い -> 濃い -> 淡いと脈打たせる (キャッシュ済みの Pen を選ぶだけ)。
                double pulse = (Math.Sin(phase * 1.6) + 1.0) * 0.5;
                Pen ring = signal.PulsePens[Math.Clamp((int)(pulse * CapsuleThemePalette.PulseLevels), 0, CapsuleThemePalette.PulseLevels - 1)];
                double ringRadius = Math.Max(0.0, (Math.Min(width, height) / 2.0) - 2.0);
                dc.DrawEllipse(null, ring, new Point(width / 2.0, height / 2.0), ringRadius, ringRadius);
            }

            if (_satelliteCount > 0)
            {
                RenderSatellites(dc, signal, width, height, phase);
            }
        }

        dc.Pop();
    }

    // ==================================================================
    // オーブ: 炭酸の気泡
    // ==================================================================

    /// <summary>
    /// 進捗まで満ちる薄い液 (水面はゆるくうねる) と、その中を立ち昇る気泡、水面で弾ける輪を描く。
    /// bubbles = false (装填中の静止画) なら液面だけ。
    /// </summary>
    private void RenderFizz(DrawingContext dc, CapsuleThemePalette palette, double width, double height, double fill, double swell, double phase, bool bubbles)
    {
        double surface = height * (1.0 - fill);
        double amplitude = 1.2 * swell;
        double step = width / (HorizontalSamples - 1);
        double k = Math.PI * 2.0 / (width * 0.9);
        for (int i = 0; i < HorizontalSamples; i++)
        {
            double x = step * i;
            _frontPoints[i] = new Point(x, surface + (amplitude * Math.Sin((k * x) - phase)));
        }

        FillRising(_frontGeometry, _frontPoints, width, height);
        dc.DrawGeometry(palette.FizzLiquid, null, _frontGeometry);
        StrokeCrest(_frontPoints, HorizontalSamples);
        dc.DrawGeometry(null, palette.FizzSurface, _crestGeometry);
        if (!bubbles)
        {
            return;
        }

        for (int i = 0; i < BubbleCount; i++)
        {
            if (_bubbleY[i] > surface)
            {
                var center = new Point(_bubbleX[i], _bubbleY[i]);
                double r = _bubbleRadius[i];
                dc.DrawEllipse(palette.BubbleFill, palette.BubbleRim, center, r, r);
            }

            double age = _popAge[i];
            if (age >= 0.0 && age < BubblePopSeconds)
            {
                // 水面で弾けた泡: 半径が広がりながら消える輪 (同じ Pen で半径だけを変える)。
                double grow = 1.5 + (age / BubblePopSeconds * 3.0);
                dc.DrawEllipse(null, palette.BubblePop, new Point(_popX[i], _popY[i]), grow, grow * 0.6);
            }
        }
    }

    /// <summary>気泡を最初の配置にする (サイズが変わった時 / 送受信の開始時)。液の底付近から高さをずらして並べる。</summary>
    private void ResetBubbles()
    {
        double width = Math.Max(1.0, ActualWidth);
        double height = Math.Max(1.0, ActualHeight);
        for (int i = 0; i < BubbleCount; i++)
        {
            SpawnBubble(i, width, height);
            _bubbleY[i] = height - (height * 0.9 * i / BubbleCount);
            _popAge[i] = -1.0;
        }
    }

    /// <summary>
    /// 1 フレーム分の気泡の上昇: 水面 (進捗の液面) に届いた泡は輪にして弾けさせ、液の底から新しく出し直す。
    /// 配列を上書きするだけで割り当てはしない (乱数は自前の xorshift)。
    /// </summary>
    private void AdvanceBubbles(double seconds)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 1.0 || height <= 1.0)
        {
            return;
        }

        double surface = height * (1.0 - Math.Clamp(_shownFill, 0.0, 1.0));
        for (int i = 0; i < BubbleCount; i++)
        {
            if (_popAge[i] >= 0.0)
            {
                _popAge[i] += seconds;
            }

            _bubbleY[i] -= _bubbleSpeed[i] * seconds;
            // 横へのわずかな揺れ (泡ごとに位相をずらす)。
            _bubbleX[i] += Math.Sin((_phase * 2.0) + i) * 0.15;
            if (_bubbleY[i] <= surface + _bubbleRadius[i])
            {
                _popX[i] = _bubbleX[i];
                _popY[i] = surface;
                _popAge[i] = 0.0;
                SpawnBubble(i, width, height);
            }
        }
    }

    /// <summary>i 番目の泡を液の底付近へ出し直す (横位置 / 速さ / 半径 1.2 - 3.0 = 直径 2.4 - 6.0 px をばらつかせる)。</summary>
    private void SpawnBubble(int i, double width, double height)
    {
        double spread = width * 0.62;
        _bubbleX[i] = ((width - spread) / 2.0) + (NextUnit() * spread);
        _bubbleY[i] = height - 2.0 - (NextUnit() * 4.0);
        _bubbleSpeed[i] = 9.0 + (NextUnit() * 14.0);
        _bubbleRadius[i] = 1.2 + (NextUnit() * 1.8);
    }

    /// <summary>0 以上 1 未満の擬似乱数 (xorshift32。割り当てなし)。</summary>
    private double NextUnit()
    {
        uint x = _fizzSeed;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _fizzSeed = x;
        return (x & 0xFFFFFFu) / (double)0x1000000;
    }

    // ==================================================================
    // オーブ: 衛星ドット
    // ==================================================================

    /// <summary>
    /// 衛星ドット = 主星の周りを巡る伴星: 外周の少し内側の軌道を真上から時計回りに並べる。外側のにじみ + 柔らかな光彩リング +
    /// 純白 (接続中の相手はアクセント色) の中心核 + 極細の十字フレア。送受信中は接続中の相手のにじみを位相でパルスさせる
    /// (エフェクトは使わず、Frozen の Brush / Pen を選ぶだけ。Point は値型のため割り当てはしない)。
    /// </summary>
    private void RenderSatellites(DrawingContext dc, CapsuleThemePalette palette, double width, double height, double phase)
    {
        double orbit = Math.Max(0.0, (Math.Min(width, height) / 2.0) - SatelliteOrbitInset);
        double cx = width / 2.0;
        double cy = height / 2.0;
        for (int i = 0; i < _satelliteCount; i++)
        {
            var center = new Point(cx + (orbit * s_satelliteCos[i]), cy + (orbit * s_satelliteSin[i]));
            bool linked = i == 0 && _satelliteLinked;
            Brush glow;
            if (linked)
            {
                int level = _timer.IsEnabled
                    ? Math.Clamp((int)((Math.Sin(phase * 2.2) + 1.0) * 0.5 * CapsuleThemePalette.PulseLevels), 0, CapsuleThemePalette.PulseLevels - 1)
                    : CapsuleThemePalette.PulseLevels - 1;
                glow = palette.SatelliteLinkedGlow[level];
            }
            else
            {
                glow = palette.SatelliteIdleGlow;
            }

            dc.DrawEllipse(glow, null, center, SatelliteGlowRadius, SatelliteGlowRadius);
            dc.DrawEllipse(null, palette.SatelliteHaloPen, center, SatelliteHaloRadius, SatelliteHaloRadius);
            Pen flare = linked ? palette.SatelliteLinkedFlarePen : palette.SatelliteFlarePen;
            dc.DrawLine(flare, new Point(center.X - SatelliteFlareLength, center.Y), new Point(center.X + SatelliteFlareLength, center.Y));
            dc.DrawLine(flare, new Point(center.X, center.Y - SatelliteFlareLength), new Point(center.X, center.Y + SatelliteFlareLength));
            dc.DrawEllipse(linked ? palette.SatelliteLinked : palette.SatelliteIdle, null, center, SatelliteRadius, SatelliteRadius);
        }
    }

    private static double[] CreateSatelliteAxis(bool cos)
    {
        var values = new double[MaxSatellites];
        for (int i = 0; i < MaxSatellites; i++)
        {
            double angle = (-Math.PI / 2.0) + (Math.PI * 2.0 * i / MaxSatellites);
            values[i] = cos ? Math.Cos(angle) : Math.Sin(angle);
        }

        return values;
    }

    /// <summary>カプセル上半分のリキッドグラス光沢 (水滴レンズのようなスペキュラーハイライト)。</summary>
    private static LinearGradientBrush CreateCapsuleGlassGloss()
    {
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0x62, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x28, 0xE8, 0xF6, 0xFF), 0.38),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0),
            },
            new Point(0.5, 0.0),
            new Point(0.5, 1.0));
        brush.Freeze();
        return brush;
    }

    /// <summary>カプセル表面を斜めに横切るプリズム・ガラス反射 (シマー)。</summary>
    private static LinearGradientBrush CreateCapsuleGlassSheen()
    {
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.20),
                new GradientStop(Color.FromArgb(0x2E, 0xE0, 0xF2, 0xFE), 0.34),
                new GradientStop(Color.FromArgb(0x12, 0xC7, 0xD2, 0xFE), 0.48),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.64),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0),
            },
            new Point(0.0, 0.0),
            new Point(1.0, 1.0));
        brush.Freeze();
        return brush;
    }

    /// <summary>カプセル外周のリキッドグラス・スペキュラーベベル (上端で鋭く光を拾い、下端でも屈折反射する)。</summary>
    private static Pen CreateCapsuleTopInsetHighlight()
    {
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x38, 0xE0, 0xF2, 0xFE), 0.32),
                new GradientStop(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), 0.68),
                new GradientStop(Color.FromArgb(0x52, 0xE0, 0xF2, 0xFE), 1.0),
            },
            new Point(0.5, 0.0),
            new Point(0.5, 1.0));
        brush.Freeze();
        var pen = new Pen(brush, 1.8);
        pen.Freeze();
        return pen;
    }

    // ==================================================================
    // カプセル: 単色の 2 重の波
    // ==================================================================

    /// <summary>下から上へ: 液面 y = 高さ x (1 - 進捗) に、横方向のサイン波 2 本 (奥と手前で位相と速さをずらす)。</summary>
    private void RenderRising(DrawingContext dc, CapsuleThemePalette palette, double width, double height, double fill, double swell, double phase, bool rest)
    {
        double level = height * (1.0 - fill);
        double amplitude = (rest ? 1.6 : 2.6) * swell;
        double step = width / (HorizontalSamples - 1);
        double k = Math.PI * 2.0 / 150.0;
        for (int i = 0; i < HorizontalSamples; i++)
        {
            double x = step * i;
            _backPoints[i] = new Point(x, level - 1.5 + (amplitude * 1.15 * Math.Sin((k * 0.8 * x) + (phase * 0.7) + 1.9)));
            _frontPoints[i] = new Point(x, level + (amplitude * Math.Sin((k * x) - phase)));
        }

        FillRising(_backGeometry, _backPoints, width, height);
        FillRising(_frontGeometry, _frontPoints, width, height);
        dc.DrawGeometry(palette.LiquidBack, null, _backGeometry);
        dc.DrawGeometry(palette.LiquidFront, null, _frontGeometry);
        StrokeCrest(_frontPoints, HorizontalSamples);
        if (rest)
        {
            dc.DrawGeometry(null, palette.CrestGlow, _crestGeometry);
        }

        dc.DrawGeometry(null, palette.Crest, _crestGeometry);
    }

    /// <summary>
    /// 左から右 (toRight) / 右から左へ: 液の先端 x = 幅 x 進捗 (右から左は幅 - 幅 x 進捗) に、縦方向のサイン波 2 本。
    /// 奥の波を手前より少し先行させ、押し寄せる厚みを出す。
    /// </summary>
    private void RenderSideways(DrawingContext dc, CapsuleThemePalette palette, double width, double height, double fill, double swell, double phase, bool toRight)
    {
        double amplitude = 4.0 * swell;
        double lead = 5.0 * swell;
        double step = height / (VerticalSamples - 1);
        double k = Math.PI * 2.0 / (height * 1.3);
        double front = width * fill;
        for (int i = 0; i < VerticalSamples; i++)
        {
            double y = step * i;
            double backX = front + lead + (amplitude * 1.2 * Math.Sin((k * 0.85 * y) + (phase * 0.75) + 1.3));
            double frontX = front + (amplitude * Math.Sin((k * y) - phase));
            _backPoints[i] = new Point(toRight ? backX : width - backX, y);
            _frontPoints[i] = new Point(toRight ? frontX : width - frontX, y);
        }

        double baseX = toRight ? 0.0 : width;
        FillSideways(_backGeometry, _backPoints, baseX, height);
        FillSideways(_frontGeometry, _frontPoints, baseX, height);
        dc.DrawGeometry(palette.LiquidBack, null, _backGeometry);
        dc.DrawGeometry(palette.LiquidFront, null, _frontGeometry);
        StrokeCrest(_frontPoints, VerticalSamples);
        dc.DrawGeometry(null, palette.Crest, _crestGeometry);
    }

    /// <summary>波線 (左 -> 右) と下辺で閉じた液体の領域を、再利用の StreamGeometry に書き込む。</summary>
    private static void FillRising(StreamGeometry geometry, Point[] wave, double width, double height)
    {
        geometry.Clear();
        using StreamGeometryContext ctx = geometry.Open();
        ctx.BeginFigure(new Point(0.0, height), true, true);
        for (int i = 0; i < HorizontalSamples; i++)
        {
            ctx.LineTo(wave[i], false, true);
        }

        ctx.LineTo(new Point(width, height), false, true);
    }

    /// <summary>波線 (上 -> 下) と起点側の辺 (baseX) で閉じた液体の領域を、再利用の StreamGeometry に書き込む。</summary>
    private static void FillSideways(StreamGeometry geometry, Point[] wave, double baseX, double height)
    {
        geometry.Clear();
        using StreamGeometryContext ctx = geometry.Open();
        ctx.BeginFigure(new Point(baseX, 0.0), true, true);
        for (int i = 0; i < VerticalSamples; i++)
        {
            ctx.LineTo(wave[i], false, true);
        }

        ctx.LineTo(new Point(baseX, height), false, true);
    }

    /// <summary>手前の波 / 液面の境界だけを線で描く (閉じない・塗らない)。</summary>
    private void StrokeCrest(Point[] wave, int count)
    {
        _crestGeometry.Clear();
        using StreamGeometryContext ctx = _crestGeometry.Open();
        ctx.BeginFigure(wave[0], false, false);
        for (int i = 1; i < count; i++)
        {
            ctx.LineTo(wave[i], true, true);
        }
    }
}
