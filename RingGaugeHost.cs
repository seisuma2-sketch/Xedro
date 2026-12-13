using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace _1210M14R10;

/// <summary>
/// ThreeRingHud の 3 連サークルゲージ (通信 / ファイル / 手認識) 描画ホスト (仕様書 3.10)。
/// 単一の DrawingVisual + Frozen Pen / Brush + リング毎に再利用する StreamGeometry で描画し、
/// 値や中央表示が変わった時だけ再描画する (常時回転などのアニメーションは持たない)。
/// リング中央の空洞には、スマートウォッチの計器のようにアイコンと主要な値 (相手 PC 名 / 件数・進捗 / 認識状態) を描く。
/// 中央の文字 (FormattedText) は SetCenter で内容が変わった時だけ作り直し、描画経路 (Render) では参照型の new を行わない
/// (チャージ中はフレーム毎に SetRing が呼ばれるため)。
/// </summary>
public sealed class RingGaugeHost : FrameworkElement
{
    public const int RingCount = 3;
    public const int LinkRing = 0;
    public const int ThrowRing = 1;
    public const int CameraRing = 2;

    private const double ValueEpsilon = 0.004;
    private const double CenterIconSize = 18.0;
    private const double CenterFontSize = 12.0;
    private const double CenterGap = 3.0;
    /// <summary>中央の空洞のうち文字に使う幅の割合 (リング内側の直径に対して)。</summary>
    private const double CenterTextWidthRatio = 0.86;

    internal const double RingThickness = 6.5;

    private static readonly SolidColorBrush s_ringInnerFill = CreateFrozenBrush(Color.FromArgb(0x48, 0x0A, 0x0C, 0x10));
    private static readonly Pen s_penOuterRim = CreateFrozenPen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF), 1.2);
    private static readonly Pen s_penTrack = CreateFrozenPen(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF), RingThickness);
    // 接続要求中 / 承認待ち / エラー: アンバー (#F59E0B)。状態の意味の色のため、テーマに関係なく固定。
    private static readonly Pen s_penValueWarn = CreateFrozenPen(Color.FromArgb(255, 245, 158, 11), RingThickness);

    private static readonly Typeface s_centerTypeface = new(
        new FontFamily("BIZ UDPGothic, Yu Gothic UI, Meiryo UI, Segoe UI Variable Display"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    // リング中央のアイコン (assets/capsule の 40 x 40 px PNG を DecodePixelWidth 40 でデコードし Freeze 済み)
    private static readonly ImageSource?[] s_centerIcons =
    {
        LoadIcon("link.png"),
        LoadIcon("box.png"),
        LoadIcon("camera.png"),
    };

    private readonly VisualCollection _children;
    private readonly DrawingVisual _visual = new();
    private readonly StreamGeometry[] _arcs = { new(), new(), new() };
    private readonly double[] _values = new double[RingCount];
    private readonly bool[] _highlight = new bool[RingCount];
    private readonly bool[] _warn = new bool[RingCount];
    private readonly bool[] _glow = new bool[RingCount];
    private readonly bool[] _baseLit = new bool[RingCount];
    private readonly string[] _centerStrings = { "", "", "" };
    private readonly Brush?[] _centerBrushes = new Brush?[RingCount];
    private readonly double[] _iconOpacity = { 0.4, 0.4, 0.4 };
    private readonly FormattedText?[] _centerTexts = new FormattedText?[RingCount];
    private bool _charging;
    // Standard Edition では通信 / ファイルの 2 連リング、Gesture Edition では手認識を含む 3 連リングを描画する。
    private readonly int _visibleRingCount = AppEdition.IsGestureEdition ? RingCount : 2;
    // リングの色一式 (標準のライム、または ui.sync_ui_with_orb_color の時はテーマ色。参照を差し替えるだけ)。
    private RingAccentPens _pens = RingAccentPens.Default;
    private double _pixelsPerDip = 1.0;
    private double _centerTextWidth = 48.0;

    public RingGaugeHost()
    {
        _children = new VisualCollection(this) { _visual };
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(_visual, BitmapScalingMode.HighQuality);
        Loaded += (_, _) => UpdatePixelsPerDip();
    }

    protected override int VisualChildrenCount => _children.Count;

    protected override Visual GetVisualChild(int index) => _children[index];

    /// <summary>
    /// リングの値 (0.0 - 1.0) を設定する。変化が無ければ再描画しない。
    /// </summary>
    /// <param name="highlight">明るいアクセント色で描く (稼働中・接続中など)。</param>
    /// <param name="warn">注意色 (アンバー) で描く (接続要求中・承認待ち・エラーなど)。</param>
    /// <param name="glow">外周にネオンライムのグローを重ねる (接続完了 / 手を認識)。</param>
    /// <param name="baseLit">値に関係なくベースリング全周を暗いライムで点灯する (ファイル装填済み / カメラ稼働中)。</param>
    public void SetRing(int index, double value, bool highlight, bool warn, bool glow = false, bool baseLit = false)
    {
        if ((uint)index >= RingCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        double clamped = double.IsNaN(value) ? 0.0 : Math.Clamp(value, 0.0, 1.0);
        if (Math.Abs(_values[index] - clamped) < ValueEpsilon &&
            _highlight[index] == highlight &&
            _warn[index] == warn &&
            _glow[index] == glow &&
            _baseLit[index] == baseLit)
        {
            return;
        }

        _values[index] = clamped;
        _highlight[index] = highlight;
        _warn[index] = warn;
        _glow[index] = glow;
        _baseLit[index] = baseLit;
        Render();
    }

    /// <summary>
    /// リング中央のアイコンの濃さと主要な値 (文字) を設定する。状態が変わった時だけ呼ぶこと。
    /// 文字・色・濃さのいずれも変わらなければ何もしない (FormattedText も作り直さない)。
    /// </summary>
    /// <param name="brush">文字色 (App.xaml の Frozen ブラシ)。</param>
    /// <param name="iconOpacity">アイコンの不透明度 (消灯 0.4 程度 / 点灯 1.0)。</param>
    public void SetCenter(int index, string text, Brush brush, double iconOpacity)
    {
        if ((uint)index >= RingCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(brush);
        double opacity = Math.Clamp(iconOpacity, 0.0, 1.0);
        if (string.Equals(_centerStrings[index], text, StringComparison.Ordinal) &&
            ReferenceEquals(_centerBrushes[index], brush) &&
            Math.Abs(_iconOpacity[index] - opacity) < ValueEpsilon &&
            _centerTexts[index] != null)
        {
            return;
        }

        _centerStrings[index] = text;
        _centerBrushes[index] = brush;
        _iconOpacity[index] = opacity;
        _centerTexts[index] = CreateCenterText(text, brush);
        Render();
    }

    /// <summary>リングの色一式を差し替える (テーマ / 画面全体の色の連動が変わった時だけ)。同じなら描き直さない。</summary>
    public void SetAccent(RingAccentPens pens)
    {
        ArgumentNullException.ThrowIfNull(pens);
        if (ReferenceEquals(_pens, pens))
        {
            return;
        }

        _pens = pens;
        Render();
    }

    /// <summary>THROW リングのチャージ発光表示を切り替える。</summary>
    public void SetCharging(bool charging)
    {
        if (_charging == charging)
        {
            return;
        }

        _charging = charging;
        Render();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        double radius = ComputeRadius(ActualWidth, ActualHeight);
        double width = Math.Max(16.0, ((radius - (RingThickness / 2.0)) * 2.0) * CenterTextWidthRatio);
        if (Math.Abs(width - _centerTextWidth) > 0.5)
        {
            _centerTextWidth = width;
            RebuildCenterTexts();
        }

        Render();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdatePixelsPerDip();
    }

    private void UpdatePixelsPerDip()
    {
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (pixelsPerDip > 0 && Math.Abs(pixelsPerDip - _pixelsPerDip) > 0.001)
        {
            _pixelsPerDip = pixelsPerDip;
            RebuildCenterTexts();
            Render();
        }
    }

    /// <summary>DPI / 大きさが変わった時だけ中央の文字を作り直す (状態変化時以外に呼ばれる経路はこの 2 つのみ)。</summary>
    private void RebuildCenterTexts()
    {
        for (int i = 0; i < RingCount; i++)
        {
            Brush? brush = _centerBrushes[i];
            if (brush != null)
            {
                _centerTexts[i] = CreateCenterText(_centerStrings[i], brush);
            }
        }
    }

    private FormattedText CreateCenterText(string text, Brush brush)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            s_centerTypeface,
            CenterFontSize,
            brush,
            _pixelsPerDip)
        {
            MaxTextWidth = _centerTextWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
        };
        return formatted;
    }

    private double ComputeRadius(double width, double height)
    {
        double cellWidth = width / _visibleRingCount;
        return Math.Max(4.0, (Math.Min(cellWidth, height) / 2.0) - RingThickness - 4.0);
    }

    private void Render()
    {
        double width = ActualWidth;
        double height = ActualHeight;
        using DrawingContext dc = _visual.RenderOpen();
        if (width <= 0 || height <= 0)
        {
            return;
        }

        double cellWidth = width / _visibleRingCount;
        double radius = ComputeRadius(width, height);
        RingAccentPens pens = _pens;
        for (int i = 0; i < _visibleRingCount; i++)
        {
            var center = new Point((cellWidth * i) + (cellWidth / 2.0), height / 2.0);
            // 内側のダークガラス円盤 + 外周の繊細な二重リム + トラック
            dc.DrawEllipse(s_ringInnerFill, null, center, Math.Max(1.0, radius - (RingThickness * 0.5)), Math.Max(1.0, radius - (RingThickness * 0.5)));
            dc.DrawEllipse(null, _baseLit[i] ? pens.TrackLit : s_penTrack, center, radius, radius);
            dc.DrawEllipse(null, s_penOuterRim, center, radius + (RingThickness * 0.65), radius + (RingThickness * 0.65));
            dc.DrawEllipse(null, pens.TrackGlow, center, radius + RingThickness, radius + RingThickness);
            DrawCenter(dc, i, center);

            double value = _values[i];
            if (value <= 0.0)
            {
                continue;
            }

            bool charge = i == ThrowRing && _charging;
            Pen pen = _warn[i]
                ? s_penValueWarn
                : charge
                    ? pens.ValueCharge
                    : _highlight[i] ? pens.ValueBright : pens.Value;

            if (value >= 1.0 - ValueEpsilon)
            {
                if (charge)
                {
                    dc.DrawEllipse(null, pens.ChargeGlow, center, radius, radius);
                }
                else if (_glow[i])
                {
                    dc.DrawEllipse(null, pens.LinkedGlow, center, radius, radius);
                }

                dc.DrawEllipse(null, pen, center, radius, radius);
                continue;
            }

            // 12 時方向から時計回りの円弧。StreamGeometry はリングごとに使い回す。
            double angle = value * 2.0 * Math.PI;
            var start = new Point(center.X, center.Y - radius);
            var end = new Point(center.X + (radius * Math.Sin(angle)), center.Y - (radius * Math.Cos(angle)));
            StreamGeometry arc = _arcs[i];
            arc.Clear();
            using (StreamGeometryContext ctx = arc.Open())
            {
                ctx.BeginFigure(start, false, false);
                ctx.ArcTo(end, new Size(radius, radius), 0.0, value > 0.5, SweepDirection.Clockwise, true, false);
            }

            if (charge)
            {
                dc.DrawGeometry(null, pens.ChargeGlow, arc);
            }

            dc.DrawGeometry(null, pen, arc);
        }
    }

    /// <summary>リング中央: 上にアイコン、下に主要な値。アイコンと文字の塊をリングの中心に揃える。</summary>
    private void DrawCenter(DrawingContext dc, int index, Point center)
    {
        FormattedText? text = _centerTexts[index];
        double textHeight = text?.Height ?? 0.0;
        double blockHeight = CenterIconSize + (text != null ? CenterGap + textHeight : 0.0);
        double top = center.Y - (blockHeight / 2.0);

        ImageSource? icon = s_centerIcons[index];
        if (icon != null)
        {
            dc.PushOpacity(_iconOpacity[index]);
            dc.DrawImage(icon, new Rect(center.X - (CenterIconSize / 2.0), top, CenterIconSize, CenterIconSize));
            dc.Pop();
        }

        if (text != null)
        {
            // TextAlignment.Center は MaxTextWidth の中で中央に揃えるため、原点は幅の半分だけ左へ置く。
            dc.DrawText(text, new Point(center.X - (_centerTextWidth / 2.0), top + CenterIconSize + CenterGap));
        }
    }

    private static ImageSource? LoadIcon(string fileName)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri("pack://application:,,,/assets/capsule/" + fileName, UriKind.Absolute);
            image.DecodePixelWidth = 40;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is System.IO.IOException or NotSupportedException or UriFormatException or InvalidOperationException)
        {
            // アイコンが読めなくてもリングと文字は描画する。
            System.Diagnostics.Debug.WriteLine($"[ WARN ] Ring icon {fileName} could not be loaded: {ex.Message}");
            return null;
        }
    }

    internal static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal static Pen CreateFrozenPen(Color color, double thickness)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        pen.Freeze();
        return pen;
    }
}

/// <summary>
/// ThreeRingHud のリングの色一式 (すべて Frozen Pen)。Default は標準のライム (従来の色)、
/// テーマごとの組は CapsuleThemePalette が 1 回だけ作って持つ (描画では参照を読むだけ)。
/// </summary>
public sealed class RingAccentPens
{
    /// <summary>標準のライム (#84CC16 / #A3E635 / #3F6212)。ui.sync_ui_with_orb_color = false の時に使う。</summary>
    public static RingAccentPens Default { get; } = Create(
        Color.FromRgb(0x84, 0xCC, 0x16), Color.FromRgb(0xA3, 0xE6, 0x35), Color.FromRgb(0x3F, 0x62, 0x12));

    private RingAccentPens(Pen trackGlow, Pen trackLit, Pen value, Pen valueBright, Pen valueCharge, Pen chargeGlow, Pen linkedGlow)
    {
        TrackGlow = trackGlow;
        TrackLit = trackLit;
        Value = value;
        ValueBright = valueBright;
        ValueCharge = valueCharge;
        ChargeGlow = chargeGlow;
        LinkedGlow = linkedGlow;
    }

    /// <summary>ベースリングの外側の細い光。</summary>
    public Pen TrackGlow { get; }
    /// <summary>ベースリング点灯 (ファイル装填済み / カメラ稼働中) の暗いアクセント。</summary>
    public Pen TrackLit { get; }
    /// <summary>値の円弧 (通常 / 強調)。</summary>
    public Pen Value { get; }
    public Pen ValueBright { get; }
    /// <summary>THROW チャージ中の明るい発光色と外周のグロー。</summary>
    public Pen ValueCharge { get; }
    public Pen ChargeGlow { get; }
    /// <summary>接続完了 / 手を認識の外周のグロー。</summary>
    public Pen LinkedGlow { get; }

    /// <summary>アクセント / 明るいアクセント / 暗いアクセントから一式を作る (起動時にテーマの数だけ。描画中には呼ばない)。</summary>
    public static RingAccentPens Create(Color accent, Color bright, Color dim)
    {
        Color white = Color.FromRgb(0xFF, 0xFF, 0xFF);
        Color charge = Mix(bright, white, 0.55);
        Color chargeGlow = Mix(bright, white, 0.35);
        return new RingAccentPens(
            RingGaugeHost.CreateFrozenPen(Color.FromArgb(40, accent.R, accent.G, accent.B), 1.0),
            RingGaugeHost.CreateFrozenPen(dim, RingGaugeHost.RingThickness),
            RingGaugeHost.CreateFrozenPen(accent, RingGaugeHost.RingThickness),
            RingGaugeHost.CreateFrozenPen(bright, RingGaugeHost.RingThickness),
            RingGaugeHost.CreateFrozenPen(charge, RingGaugeHost.RingThickness),
            RingGaugeHost.CreateFrozenPen(Color.FromArgb(90, chargeGlow.R, chargeGlow.G, chargeGlow.B), RingGaugeHost.RingThickness + 8.0),
            RingGaugeHost.CreateFrozenPen(Color.FromArgb(110, bright.R, bright.G, bright.B), RingGaugeHost.RingThickness + 8.0));
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + ((b.R - a.R) * t)),
        (byte)Math.Round(a.G + ((b.G - a.G) * t)),
        (byte)Math.Round(a.B + ((b.B - a.B) * t)));
}
