using System;
using System.Windows;
using System.Windows.Media;

namespace _1210M14R10;

/// <summary>オーブの星の光の等級。</summary>
public enum StarMagnitude
{
    /// <summary>待機中 (常駐・マウスが離れている): 8 方向の光条・純白のコアライン・恒星ハローをすべて表示する (1 等星より少し短く控えめ)。</summary>
    Second,
    /// <summary>1 等星 (マウスが重なる / クリック / ドラッグ / 送受信中 / 充電のキラリ): 光条を伸ばし、外側に第 2 の光輪を重ね、強いコロナ。</summary>
    First,
}

/// <summary>PC 負荷オーラの段階 (MainWindow.OrbAura.cs)。</summary>
public enum OrbAura
{
    /// <summary>通常 (CPU 0 - 49%): テーマの色のまま。</summary>
    None,
    /// <summary>中負荷 (CPU 50 - 79%): コロナにソーラーアンバーが混ざる。</summary>
    Amber,
    /// <summary>高負荷 (CPU 80% 以上): コロナがフレアオレンジに寄る。</summary>
    Flare,
}

/// <summary>
/// フローティングオーブの星と天体アストロラーベの重ね描き (2026-11-09 天体アストロラーベ & 高精細 1 等星オーブ)。
/// - 背景のディープ・コスモス / 星雲のヴェール / 衛星の軌道リング / 伴星は CapsuleLiquidHost、その上をここで描く。
/// - 2026-11-09 改訂 2: 天球儀の極細の同心円の軌道環 (金 / 銀) と、光条の延長上の淡いレンズフレアのゴーストを足し、光条を柔らかくした
///   (純白のコアラインは細く、中心から先へなだらかに消える)。星屑は送受信中だけ、呼吸の段階に合わせて微かに漂う
///   (Freeze 済みの平行移動を段階の数だけ用意して選ぶだけ。待機中は動かさない = 0 FPS)。
/// - 重ね描きの順: 外周の内側のコロナ -> 同心円の軌道環 (金 / 銀) -> 傾いた天球の楕円 2 本 (-30 度 / +60 度) -> 外周の 12 方向の目盛り -> 星屑 (14 個) ->
///   恒星ハロー (待機中から常に。1 等星は外側に第 2 の光輪) -> 斜め 45 度の副光条 -> 縦横の主光条のグロー -> 純白のコアライン -> 恒星コア。
/// - 光条は直線のひし形ではなく、二次ベジェ曲線の凹んだダイヤモンド (中心の近くはふくよかで、先端へ針のように細く伸びる)。
/// - オーブのウィンドウは本体と同じ直径 BodyDiameter の正円だけに抜く (MainWindow.Orb.cs の ApplyOrbRegion)。描くものはすべて円の内側。
/// - 単一の DrawingVisual + Frozen Brush / Pen (CapsuleThemePalette) + サイズが変わった時だけ作る Frozen Geometry。
///   毎フレームの経路 (RenderBreath) では参照型の new / LINQ / 文字列 / クロージャを使わない。待機中は状態が変わった時に 1 回だけ描く (0 FPS)。
///   送受信中だけ、オーブの泡 (CapsuleLiquidHost.FrameRendered、15 FPS) に合わせて光条とコアを呼吸させる。
/// </summary>
public sealed class OrbStarHost : FrameworkElement
{
    /// <summary>オーブ本体 (円) の直径 (DIP)。ウィンドウおよび当たり判定と同じ大きさ。</summary>
    public const double BodyDiameter = 56;
    /// <summary>光条の先端までの長さ (半径に対する割合): 1 等星 / 待機中。</summary>
    private const double FirstReach = 0.92;
    private const double SecondReach = 0.78;
    /// <summary>主光条のグローの中心での半分の太さ (DIP)。曲線で絞るため、直線のひし形より少し太い (柔らかい光条にする)。</summary>
    private const double GlowHalfWidth = 5.0;
    /// <summary>主光条の純白のコアラインの半分の太さと、長さ (光条に対する割合)。</summary>
    private const double CoreLineHalfWidth = 1.0;
    private const double CoreLineReach = 0.80;
    /// <summary>斜め 45 度の副光条の半分の太さと、長さ (光条に対する割合)。</summary>
    private const double DiagonalHalfWidth = 2.4;
    private const double DiagonalReach = 0.48;
    /// <summary>曲線の制御点を中心へ寄せる割合 (小さいほど中ほどから先が細く鋭い)。</summary>
    private const double TaperControl = 0.14;
    private const double FirstMagnitudeCore = 11.0;
    private const double SecondMagnitudeCore = 8.5;
    private const double NightCore = 7.0;
    /// <summary>恒星ハロー (コアの半径に対する割合) と、1 等星の外側の第 2 の光輪。</summary>
    private const double HaloScale = 1.45;
    private const double OuterHaloScale = 2.3;
    /// <summary>光条の明るさ (1 等星 = 1.0): 待機中 (常駐) / 深夜。</summary>
    private const double SecondMagnitudeSpikeOpacity = 0.82;
    private const double NightSpikeOpacity = 0.5;
    /// <summary>天球の楕円 (長半径 / 短半径は半径に対する割合、傾きは度)。</summary>
    private const double AstroMajor = 0.72;
    private const double AstroMinor = 0.26;
    private const double AstroTiltA = -30.0;
    private const double AstroTiltB = 60.0;
    /// <summary>外周の目盛り (外周から内側への開始 / 終了の距離)。</summary>
    private const double TickOuterInset = 3.0;
    private const double TickInnerInset = 5.5;
    private const int TickCount = 12;
    /// <summary>星屑の数と、置く範囲 (半径に対する割合)。</summary>
    private const int StardustCount = 14;
    private const double StardustSpread = 0.84;
    private const int BreathLevels = 8;
    /// <summary>同心円の軌道環の半径 (半径に対する割合): 金 / 銀。</summary>
    private const double GoldRingScale = 0.52;
    private const double SilverRingScale = 0.34;
    /// <summary>レンズフレアのゴースト: 中心からの距離 (半径に対する割合) と大きさ (DIP)。右下の対角線上に 2 つ。</summary>
    private const double GhostNear = 0.42;
    private const double GhostFar = 0.66;
    private const double GhostNearRadius = 3.2;
    private const double GhostFarRadius = 2.0;
    /// <summary>送受信中に星屑が漂う幅 (DIP)。</summary>
    private const double DustDriftRadius = 0.9;

    // 星屑の漂いの平行移動 (呼吸の段階ごと。起動時に 1 回だけ作って Freeze する)。
    private static readonly TranslateTransform[] s_dustDrift = CreateDustDrift();

    // 呼吸の段階ごとの不透明度 (淡い -> 明るい)。起動時に 1 回だけ作る。
    private static readonly double[] s_breathOpacity = CreateBreathOpacity();

    private readonly VisualCollection _children;
    private readonly DrawingVisual _visual = new();
    private StarGeometry? _first;
    private StarGeometry? _second;
    private CelestialGeometry? _celestial;
    private CapsuleThemePalette _palette = CapsuleThemePalette.Get(CapsuleTheme.EmeraldGreen);
    private StarMagnitude _magnitude = StarMagnitude.Second;
    private OrbAura _aura = OrbAura.None;
    private bool _nightDim;

    public OrbStarHost()
    {
        _children = new VisualCollection(this) { _visual };
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        // 非表示の間に色 / 等級が変わっても、表示された時に今の色で必ず描き直す。
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            if (ActualWidth > 1.0 && ActualHeight > 1.0)
            {
                RenderIdle();
            }
            else
            {
                // 表示直後にまだレイアウトが確定していない場合は、確定後に描き直す (サイズ未確定で既存描画を消さない)。
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(RenderIdle));
            }
        }
    }

    /// <summary>今の等級。</summary>
    public StarMagnitude Magnitude => _magnitude;

    protected override int VisualChildrenCount => _children.Count;

    protected override Visual GetVisualChild(int index) => _children[index];

    /// <summary>色一式 (テーマ / 接続中 / 装填中 / 赤色巨星) を差し替えて、待機中の絵を 1 回描き直す (送受信中は次のフレームから)。</summary>
    public void SetPalette(CapsuleThemePalette palette)
    {
        if (ReferenceEquals(palette, _palette))
        {
            return;
        }

        _palette = palette;
        RenderIdle();
    }

    /// <summary>待機中 / 1 等星を切り替えて、待機中の絵を 1 回描き直す。</summary>
    public void SetMagnitude(StarMagnitude magnitude)
    {
        if (magnitude == _magnitude)
        {
            return;
        }

        _magnitude = magnitude;
        RenderIdle();
    }

    /// <summary>深夜の減光 (待機中の光条とコアを控えめにする)。変わった時だけ描き直す。</summary>
    public void SetNightDim(bool dim)
    {
        if (dim == _nightDim)
        {
            return;
        }

        _nightDim = dim;
        RenderIdle();
    }

    /// <summary>PC 負荷オーラの段階を変えて、待機中の絵を 1 回描き直す (送受信中は次のフレームから)。</summary>
    public void SetAura(OrbAura aura)
    {
        if (aura == _aura)
        {
            return;
        }

        _aura = aura;
        RenderIdle();
    }

    /// <summary>待機中の絵 (今の等級の明るさ) を 1 回描く。</summary>
    public void RenderIdle()
    {
        Render(IdleSpikeOpacity, IdleCore, -1);
    }

    /// <summary>送受信中の 1 フレーム (CapsuleLiquidHost.FrameRendered から。phase は位相)。</summary>
    public void RenderBreath(double phase)
    {
        double breath = (Math.Sin(phase * 1.4) + 1.0) * 0.5;
        int level = Math.Clamp((int)(breath * BreathLevels), 0, BreathLevels - 1);
        Render(s_breathOpacity[level] * IdleSpikeOpacity, IdleCore * (0.85 + (0.35 * breath)), level);
    }

    private double IdleSpikeOpacity => _magnitude == StarMagnitude.First ? 1.0 : _nightDim ? NightSpikeOpacity : SecondMagnitudeSpikeOpacity;

    private double IdleCore => _magnitude == StarMagnitude.First ? FirstMagnitudeCore : _nightDim ? NightCore : SecondMagnitudeCore;

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        BuildGeometry(sizeInfo.NewSize.Width, sizeInfo.NewSize.Height);
        RenderIdle();
    }

    /// <summary>光条 (等級ごと) と天体アストロラーベ / 星屑のジオメトリをサイズが変わった時だけ作る (Frozen)。</summary>
    private void BuildGeometry(double width, double height)
    {
        if (width <= 1.0 || height <= 1.0)
        {
            _first = null;
            _second = null;
            _celestial = null;
            return;
        }

        _first = StarGeometry.Create(width, height, FirstReach);
        _second = StarGeometry.Create(width, height, SecondReach);
        _celestial = CelestialGeometry.Create(width, height);
    }

    /// <summary>driftLevel は送受信中の星屑の漂いの段階 (待機中は -1 = 漂わない)。</summary>
    private void Render(double spikeOpacity, double coreRadius, int driftLevel)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 1.0 || height <= 1.0)
        {
            return;
        }

        if (_first == null || _second == null || _celestial == null)
        {
            BuildGeometry(width, height);
        }

        bool first = _magnitude == StarMagnitude.First;
        StarGeometry? star = first ? _first : _second;
        CelestialGeometry? celestial = _celestial;
        if (star == null || celestial == null)
        {
            return;
        }

        using DrawingContext dc = _visual.RenderOpen();

        CapsuleThemePalette palette = _palette;
        var center = new Point(width / 2.0, height / 2.0);
        double bodyRadius = Math.Min(width, height) / 2.0;
        double scale = Math.Min(width, height) / BodyDiameter;
        double scaledCoreRadius = coreRadius * scale;
        // 1. 外周の内側のコロナ (待機中はほどほど、1 等星は強い。PC 負荷オーラで暖色を混ぜる)。
        Brush corona = _aura switch
        {
            OrbAura.Flare => first ? palette.CoronaStrongFlare : palette.CoronaSoftFlare,
            OrbAura.Amber => first ? palette.CoronaStrongAmber : palette.CoronaSoftAmber,
            _ => first ? palette.CoronaStrong : palette.CoronaSoft,
        };
        dc.DrawEllipse(corona, null, center, bodyRadius, bodyRadius);
        // 1.5 天球儀の極細の同心円の軌道環 (金 / 銀)。
        double gold = bodyRadius * GoldRingScale;
        double silver = bodyRadius * SilverRingScale;
        dc.DrawEllipse(null, palette.OrbitGoldPen, center, gold, gold);
        dc.DrawEllipse(null, palette.OrbitSilverPen, center, silver, silver);
        // 2. 天体アストロラーベ: 傾いた天球の楕円 2 本と、外周の 12 方向の目盛り。
        dc.DrawGeometry(null, palette.AstroEllipsePen, celestial.EllipseA);
        dc.DrawGeometry(null, palette.AstroEllipsePen, celestial.EllipseB);
        dc.DrawGeometry(null, palette.AstroTickPen, celestial.Ticks);
        // 3. 星屑 (白 / テーマの淡い色)。送受信中だけ、段階ごとの Freeze 済みの平行移動で微かに漂わせる。
        bool drift = driftLevel >= 0 && driftLevel < s_dustDrift.Length;
        if (drift)
        {
            dc.PushTransform(s_dustDrift[driftLevel]);
        }

        dc.DrawGeometry(palette.StardustWhite, null, celestial.DustWhite);
        dc.DrawGeometry(palette.StardustTint, null, celestial.DustTint);
        if (drift)
        {
            dc.Pop();
        }
        // 4. 恒星ハロー (待機中から常に。1 等星は外側に第 2 の淡い光輪を重ねて 2 重にする)。
        double halo = scaledCoreRadius * HaloScale;
        dc.DrawEllipse(null, palette.StarHaloPen, center, halo, halo);
        if (first)
        {
            double outer = scaledCoreRadius * OuterHaloScale;
            dc.DrawEllipse(null, palette.StarHaloOuterPen, center, outer, outer);
        }

        dc.PushOpacity(spikeOpacity);
        // 5. 斜め 45 度の副光条 (x 字)。
        dc.DrawGeometry(palette.DiagonalSpikeA, null, star.DiagonalA);
        dc.DrawGeometry(palette.DiagonalSpikeB, null, star.DiagonalB);
        // 6. 縦横の主光条のグロー (テーマ色の曲線テーパー)。
        dc.DrawGeometry(palette.SpikeHorizontal, null, star.GlowHorizontal);
        dc.DrawGeometry(palette.SpikeVertical, null, star.GlowVertical);
        // 7. 縦横の主光条の純白のコアライン。
        dc.DrawGeometry(palette.SpikeCoreHorizontal, null, star.CoreHorizontal);
        dc.DrawGeometry(palette.SpikeCoreVertical, null, star.CoreVertical);
        // 7.5 レンズフレアのゴースト (右下の対角線上に淡い光の玉を 2 つ)。
        double diagonal = bodyRadius / Math.Sqrt(2.0);
        dc.DrawEllipse(palette.FlareGhost, null, new Point(center.X + (diagonal * GhostNear), center.Y + (diagonal * GhostNear)), GhostNearRadius * scale, GhostNearRadius * scale);
        dc.DrawEllipse(palette.FlareGhost, null, new Point(center.X + (diagonal * GhostFar), center.Y + (diagonal * GhostFar)), GhostFarRadius * scale, GhostFarRadius * scale);
        dc.Pop();
        // 8. 中心の恒星コア (送受信中は呼吸するように大きさが変わる)。
        dc.DrawEllipse(palette.Core, null, center, scaledCoreRadius, scaledCoreRadius);
    }

    private static TranslateTransform[] CreateDustDrift()
    {
        var values = new TranslateTransform[BreathLevels];
        for (int i = 0; i < BreathLevels; i++)
        {
            double angle = Math.PI * 2.0 * i / BreathLevels;
            var transform = new TranslateTransform(Math.Cos(angle) * DustDriftRadius, Math.Sin(angle) * DustDriftRadius * 0.6);
            transform.Freeze();
            values[i] = transform;
        }

        return values;
    }

    private static double[] CreateBreathOpacity()
    {
        var values = new double[BreathLevels];
        for (int i = 0; i < BreathLevels; i++)
        {
            values[i] = 0.55 + (0.45 * i / (BreathLevels - 1));
        }

        return values;
    }

    /// <summary>1 つの等級の光条のジオメトリ一式 (すべて Frozen。サイズが変わった時だけ作る)。</summary>
    private sealed class StarGeometry
    {
        private StarGeometry(
            StreamGeometry glowHorizontal, StreamGeometry glowVertical,
            StreamGeometry coreHorizontal, StreamGeometry coreVertical,
            StreamGeometry diagonalA, StreamGeometry diagonalB)
        {
            GlowHorizontal = glowHorizontal;
            GlowVertical = glowVertical;
            CoreHorizontal = coreHorizontal;
            CoreVertical = coreVertical;
            DiagonalA = diagonalA;
            DiagonalB = diagonalB;
        }

        public StreamGeometry GlowHorizontal { get; }
        public StreamGeometry GlowVertical { get; }
        public StreamGeometry CoreHorizontal { get; }
        public StreamGeometry CoreVertical { get; }
        public StreamGeometry DiagonalA { get; }
        public StreamGeometry DiagonalB { get; }

        /// <summary>中心から半径 x reach の長さの光条一式を作る (どれも円の内側に収まる)。</summary>
        public static StarGeometry Create(double width, double height, double reach)
        {
            var center = new Point(width / 2.0, height / 2.0);
            double diameter = Math.Min(width, height);
            double scale = diameter / BodyDiameter;
            double length = (diameter / 2.0) * reach;
            double inv = 1.0 / Math.Sqrt(2.0);
            return new StarGeometry(
                TaperedSpike(center, 1.0, 0.0, length, GlowHalfWidth * scale),
                TaperedSpike(center, 0.0, 1.0, length, GlowHalfWidth * scale),
                TaperedSpike(center, 1.0, 0.0, length * CoreLineReach, CoreLineHalfWidth * scale),
                TaperedSpike(center, 0.0, 1.0, length * CoreLineReach, CoreLineHalfWidth * scale),
                TaperedSpike(center, inv, inv, length * DiagonalReach, DiagonalHalfWidth * scale),
                TaperedSpike(center, inv, -inv, length * DiagonalReach, DiagonalHalfWidth * scale));
        }

        /// <summary>
        /// 方向 (dx, dy) の両側へ length だけ伸びる、中心で幅 halfWidth x 2 の凹んだダイヤモンド。4 辺は二次ベジェ曲線で、
        /// 制御点を中心の近く (軸から TaperControl の割合) に寄せるため、中心の近くはふくよかで、中ほどから先端へ針のように細く鋭くなる。
        /// </summary>
        private static StreamGeometry TaperedSpike(Point center, double dx, double dy, double length, double halfWidth)
        {
            // 光条の向きと、それに直交する向き。
            double nx = -dy;
            double ny = dx;
            var tipA = new Point(center.X + (dx * length), center.Y + (dy * length));
            var tipB = new Point(center.X - (dx * length), center.Y - (dy * length));
            var sideA = new Point(center.X + (nx * halfWidth), center.Y + (ny * halfWidth));
            var sideB = new Point(center.X - (nx * halfWidth), center.Y - (ny * halfWidth));
            double along = length * TaperControl;
            double across = halfWidth * TaperControl;
            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                ctx.BeginFigure(tipA, true, true);
                ctx.QuadraticBezierTo(new Point(center.X + (dx * along) + (nx * across), center.Y + (dy * along) + (ny * across)), sideA, true, true);
                ctx.QuadraticBezierTo(new Point(center.X - (dx * along) + (nx * across), center.Y - (dy * along) + (ny * across)), tipB, true, true);
                ctx.QuadraticBezierTo(new Point(center.X - (dx * along) - (nx * across), center.Y - (dy * along) - (ny * across)), sideB, true, true);
                ctx.QuadraticBezierTo(new Point(center.X + (dx * along) - (nx * across), center.Y + (dy * along) - (ny * across)), tipA, true, true);
            }

            geometry.Freeze();
            return geometry;
        }
    }

    /// <summary>天体アストロラーベ (傾いた天球の楕円 2 本 / 12 方向の目盛り) と星屑 (白 / 淡い色) のジオメトリ (Frozen)。</summary>
    private sealed class CelestialGeometry
    {
        private CelestialGeometry(Geometry ellipseA, Geometry ellipseB, StreamGeometry ticks, StreamGeometry dustWhite, StreamGeometry dustTint)
        {
            EllipseA = ellipseA;
            EllipseB = ellipseB;
            Ticks = ticks;
            DustWhite = dustWhite;
            DustTint = dustTint;
        }

        public Geometry EllipseA { get; }
        public Geometry EllipseB { get; }
        public StreamGeometry Ticks { get; }
        public StreamGeometry DustWhite { get; }
        public StreamGeometry DustTint { get; }

        public static CelestialGeometry Create(double width, double height)
        {
            var center = new Point(width / 2.0, height / 2.0);
            double radius = Math.Min(center.X, center.Y);
            return new CelestialGeometry(
                TiltedEllipse(center, radius * AstroMajor, radius * AstroMinor, AstroTiltA),
                TiltedEllipse(center, radius * AstroMajor, radius * AstroMinor, AstroTiltB),
                CreateTicks(center, radius),
                CreateDust(center, radius, white: true),
                CreateDust(center, radius, white: false));
        }

        private static Geometry TiltedEllipse(Point center, double major, double minor, double degrees)
        {
            var rotate = new RotateTransform(degrees, center.X, center.Y);
            rotate.Freeze();
            var ellipse = new EllipseGeometry(center, major, minor, rotate);
            ellipse.Freeze();
            return ellipse;
        }

        /// <summary>外周のすぐ内側の、30 度ごと 12 本の極細の目盛り (1 つのジオメトリにまとめる)。</summary>
        private static StreamGeometry CreateTicks(Point center, double radius)
        {
            double scale = (radius * 2.0) / BodyDiameter;
            double outer = radius - (TickOuterInset * scale);
            double inner = radius - (TickInnerInset * scale);
            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                for (int i = 0; i < TickCount; i++)
                {
                    double angle = Math.PI * 2.0 * i / TickCount;
                    double cos = Math.Cos(angle);
                    double sin = Math.Sin(angle);
                    ctx.BeginFigure(new Point(center.X + (cos * inner), center.Y + (sin * inner)), false, false);
                    ctx.LineTo(new Point(center.X + (cos * outer), center.Y + (sin * outer)), true, false);
                }
            }

            geometry.Freeze();
            return geometry;
        }

        /// <summary>
        /// 黄金角 (137.5 度) で並べた StardustCount 個の星屑のうち、偶数番目 (白) / 奇数番目 (淡い色) を 1 つのジオメトリにまとめる。
        /// 半径は 0.7 - 1.3 DIP。小さな円は 2 つの円弧で描く。
        /// </summary>
        private static StreamGeometry CreateDust(Point center, double radius, bool white)
        {
            const double goldenAngle = 2.399963229728653;
            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                for (int i = white ? 0 : 1; i < StardustCount; i += 2)
                {
                    double distance = Math.Sqrt((i + 0.5) / StardustCount) * radius * StardustSpread;
                    double angle = (i * goldenAngle) + 0.4;
                    double dot = 0.7 + (0.6 * ((i * 7) % StardustCount) / (StardustCount - 1));
                    double x = center.X + (Math.Cos(angle) * distance);
                    double y = center.Y + (Math.Sin(angle) * distance);
                    var size = new Size(dot, dot);
                    ctx.BeginFigure(new Point(x - dot, y), true, true);
                    ctx.ArcTo(new Point(x + dot, y), size, 0.0, false, SweepDirection.Clockwise, true, true);
                    ctx.ArcTo(new Point(x - dot, y), size, 0.0, false, SweepDirection.Clockwise, true, true);
                }
            }

            geometry.Freeze();
            return geometry;
        }
    }
}
