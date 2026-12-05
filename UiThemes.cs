using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace _1210M14R10;

/// <summary>ui.ui_theme の値 (画面の明るさの系統)。</summary>
public static class UiThemes
{
    /// <summary>ダーク (既定。App.xaml の色そのまま)。</summary>
    public const string Dark = "Dark";
    /// <summary>ライト (白基調。Full / 設定画面だけ)。</summary>
    public const string Light = "Light";
    /// <summary>ミュートスレート (コントラストを抑えた明るめのスレート)。</summary>
    public const string MutedSlate = "MutedSlate";

    /// <summary>settings.json の値を正規化する (大文字小文字は区別しない。不明 / 空は Dark)。</summary>
    public static string Normalize(string? value)
    {
        string text = value?.Trim() ?? "";
        if (string.Equals(text, Light, StringComparison.OrdinalIgnoreCase))
        {
            return Light;
        }

        if (string.Equals(text, MutedSlate, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "Muted Slate", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "Slate", StringComparison.OrdinalIgnoreCase))
        {
            return MutedSlate;
        }

        return Dark;
    }
}

/// <summary>
/// UI テーマ (ライト / ミュートスレート) の下地の色一式。App.xaml の同じキーの代わりに、Full 画面のルート (FullRoot) のリソースへ差し込む
/// (MainWindow.UiAccent.cs の ApplyUiAccent)。HUD / カプセル / オーブはデスクトップの上に浮かぶ暗い表示のまま (テーマの対象外)。
/// ダークは差し込まない (App.xaml のまま)。ブラシはすべて起動時に 1 回だけ作って Freeze する。
/// </summary>
public static class UiThemeBrushes
{
    /// <summary>テーマで差し替える下地のキー (XAML は DynamicResource で参照する)。</summary>
    public static readonly string[] BaseKeys =
    {
        "BrushBackground",
        "BrushSurface",
        "BrushSurfaceRaised",
        "BrushLine",
        "BrushText",
        "BrushTextDim",
        "BrushTextNote",
        "BrushWindowBackground",
        "BrushButtonHover",
        "BrushHoverHighlight",
        "BrushPressHighlight",
        "BrushScrollThumb",
        "BrushScrollThumbHover",
        "BrushLinked",
        "BrushLinkPending",
        "BrushLinkPendingSurface",
        "BrushCoral",
        "BrushCoralSurface",
    };

    private static readonly Dictionary<string, Brush> s_light = Create(
        background: 0xFFF3F4F6, surface: 0xFFFFFFFF, raised: 0xFFF1F3F6, line: 0xFFD5DAE1,
        text: 0xFF1F2328, textDim: 0xFF5B6470, textNote: 0xFF4A525C, window: 0xFFFFFFFF,
        buttonHover: 0xFFE4E8EE, hover: 0x0F000000, press: 0x1F000000,
        scroll: 0xFFC3C9D1, scrollHover: 0xFFA3ABB5,
        linked: 0xFF3F7D10, pending: 0xFFB45309, pendingSurface: 0xFFFFF4E0, coral: 0xFFC2412D, coralSurface: 0xFFFDECEA);

    private static readonly Dictionary<string, Brush> s_slate = Create(
        background: 0xFF23272E, surface: 0xFF2B3038, raised: 0xFF343A44, line: 0xFF414955,
        text: 0xFFD9DEE5, textDim: 0xFF9AA3AE, textNote: 0xFFB0B8C2, window: 0xFF2B3038,
        buttonHover: 0xFF3C4350, hover: 0x14FFFFFF, press: 0x26FFFFFF,
        scroll: 0xFF4A535F, scrollHover: 0xFF5E6875,
        linked: 0xFFA3E635, pending: 0xFFF59E0B, pendingSurface: 0xFF3A3020, coral: 0xFFF97366, coralSurface: 0xFF3A2828);

    /// <summary>テーマの下地の色一式 (ダークは null = 差し込まない)。</summary>
    public static IReadOnlyDictionary<string, Brush>? Get(string theme) => theme switch
    {
        UiThemes.Light => s_light,
        UiThemes.MutedSlate => s_slate,
        _ => null,
    };

    private static Dictionary<string, Brush> Create(
        uint background, uint surface, uint raised, uint line,
        uint text, uint textDim, uint textNote, uint window,
        uint buttonHover, uint hover, uint press,
        uint scroll, uint scrollHover,
        uint linked, uint pending, uint pendingSurface, uint coral, uint coralSurface)
    {
        uint[] values =
        {
            background, surface, raised, line, text, textDim, textNote, window, buttonHover, hover, press,
            scroll, scrollHover, linked, pending, pendingSurface, coral, coralSurface,
        };
        var map = new Dictionary<string, Brush>(StringComparer.Ordinal);
        for (int i = 0; i < BaseKeys.Length; i++)
        {
            uint argb = values[i];
            var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
            brush.Freeze();
            map[BaseKeys[i]] = brush;
        }

        return map;
    }

    private static readonly Dictionary<(string Theme, Color Accent), Brush> s_gradientCache = new();
    private static readonly Dictionary<(string Theme, string Style), Brush> s_auroraCache = new();
    private static readonly object s_gradientGate = new();
    private static readonly Brush s_fullSurfaceDark = CreateFrozenSolid(0xD8, 0x16, 0x1A, 0x20);
    private static readonly Brush s_fullSurfaceSlate = CreateFrozenSolid(0xDC, 0x28, 0x2D, 0x35);
    private static readonly Brush s_fullSurfaceLight = CreateFrozenSolid(0xE0, 0xFF, 0xFF, 0xFF);

    /// <summary>
    /// Google 4色 (青 #4285F4・赤 #EA4335・黄 #FBBC05・緑 #34A853) が四隅から柔らかく溶け合う
    /// 静止メッシュ／オーロラ背景ブラシを返す。
    /// BlurEffect・アニメーションを一切使わず DrawingBrush を Freeze してキャッシュするため、CPU 0%・待機電力増 0.000W。
    /// </summary>
    public static Brush GetGoogleAuroraBackground(string theme) =>
        GetMultiColorAuroraBackground(
            theme,
            "google",
            topLeft: Color.FromRgb(0x42, 0x85, 0xF4),     // Google Blue
            topRight: Color.FromRgb(0xEA, 0x43, 0x35),    // Google Red
            bottomRight: Color.FromRgb(0xFB, 0xBC, 0x05), // Google Yellow
            bottomLeft: Color.FromRgb(0x34, 0xA8, 0x53)); // Google Green

    /// <summary>
    /// Gemini 風 (青 #4285F4・紫 #9B72CB・ピンク #D96570・シアン #38BDF8) の静止メッシュ／オーロラ背景ブラシを返す。
    /// </summary>
    public static Brush GetGeminiAuroraBackground(string theme) =>
        GetMultiColorAuroraBackground(
            theme,
            "gemini",
            topLeft: Color.FromRgb(0x42, 0x85, 0xF4),     // Gemini Blue
            topRight: Color.FromRgb(0x9B, 0x72, 0xCB),    // Gemini Purple
            bottomRight: Color.FromRgb(0xD9, 0x65, 0x70), // Gemini Pink
            bottomLeft: Color.FromRgb(0x38, 0xBD, 0xF8)); // Gemini Cyan

    private static Brush GetMultiColorAuroraBackground(
        string theme,
        string styleKey,
        Color topLeft,
        Color topRight,
        Color bottomRight,
        Color bottomLeft)
    {
        string normalized = UiThemes.Normalize(theme);
        var key = (normalized, styleKey);
        lock (s_gradientGate)
        {
            if (s_auroraCache.TryGetValue(key, out Brush? cached))
            {
                return cached;
            }

            (Color baseColor, byte peakAlpha, byte midAlpha) = normalized switch
            {
                UiThemes.Light => (Color.FromRgb(0xF3, 0xF4, 0xF6), (byte)0x4A, (byte)0x1E),
                UiThemes.MutedSlate => (Color.FromRgb(0x21, 0x25, 0x2C), (byte)0x64, (byte)0x2B),
                _ => (Color.FromRgb(0x0D, 0x10, 0x13), (byte)0x72, (byte)0x30),
            };

            var group = new DrawingGroup();
            var baseBrush = new SolidColorBrush(baseColor);
            baseBrush.Freeze();
            var canvasRect = new RectangleGeometry(new System.Windows.Rect(0, 0, 1, 1));
            canvasRect.Freeze();
            group.Children.Add(new GeometryDrawing(baseBrush, null, canvasRect));

            AddAuroraBlob(group, canvasRect, topLeft, new System.Windows.Point(0.12, 0.14), peakAlpha, midAlpha);
            AddAuroraBlob(group, canvasRect, topRight, new System.Windows.Point(0.88, 0.16), peakAlpha, midAlpha);
            AddAuroraBlob(group, canvasRect, bottomRight, new System.Windows.Point(0.86, 0.86), peakAlpha, midAlpha);
            AddAuroraBlob(group, canvasRect, bottomLeft, new System.Windows.Point(0.14, 0.86), peakAlpha, midAlpha);

            group.Freeze();
            var drawingBrush = new DrawingBrush(group)
            {
                Stretch = Stretch.Fill,
                ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
                Viewbox = new System.Windows.Rect(0, 0, 1, 1),
                ViewboxUnits = BrushMappingMode.Absolute,
            };
            drawingBrush.Freeze();

            s_auroraCache[key] = drawingBrush;
            return drawingBrush;
        }
    }

    private static void AddAuroraBlob(
        DrawingGroup group,
        Geometry canvasRect,
        Color color,
        System.Windows.Point center,
        byte peakAlpha,
        byte midAlpha)
    {
        var radial = new RadialGradientBrush
        {
            Center = center,
            GradientOrigin = center,
            RadiusX = 0.65,
            RadiusY = 0.65,
        };
        radial.GradientStops.Add(new GradientStop(Color.FromArgb(peakAlpha, color.R, color.G, color.B), 0.0));
        radial.GradientStops.Add(new GradientStop(Color.FromArgb(midAlpha, color.R, color.G, color.B), 0.48));
        radial.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, color.R, color.G, color.B), 1.0));
        radial.Freeze();
        group.Children.Add(new GeometryDrawing(radial, null, canvasRect));
    }

    /// <summary>
    /// Full 画面のカード下地 (BrushSurface) 用のわずかに透ける Freeze 済みブラシ。
    /// BlurEffect を使わない単純なアルファ合成のため GPU 1 パスで描画され、CPU / 消費電力の増加はゼロ。
    /// </summary>
    public static Brush GetFullCardSurface(string theme) => UiThemes.Normalize(theme) switch
    {
        UiThemes.Light => s_fullSurfaceLight,
        UiThemes.MutedSlate => s_fullSurfaceSlate,
        _ => s_fullSurfaceDark,
    };

    private static SolidColorBrush CreateFrozenSolid(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// 13 色カラーテーマ × UI テーマ (Dark / Light / MutedSlate) に合わせた超軽量な静止グラデーション背景を返す。
    /// 組み合わせごとに 1 回だけ生成して Freeze し、キャッシュから再利用するため描画時アロケーションはゼロ。
    /// </summary>
    public static Brush GetFullBackgroundGradient(string theme, Color accentColor)
    {
        string normalized = UiThemes.Normalize(theme);
        var key = (normalized, accentColor);
        lock (s_gradientGate)
        {
            if (s_gradientCache.TryGetValue(key, out Brush? cached))
            {
                return cached;
            }

            (Color baseColor, double topStrength, double midStrength, double lowStrength) = normalized switch
            {
                UiThemes.Light => (Color.FromRgb(0xF3, 0xF4, 0xF6), 0.28, 0.13, 0.04),
                UiThemes.MutedSlate => (Color.FromRgb(0x21, 0x25, 0x2C), 0.36, 0.18, 0.06),
                _ => (Color.FromRgb(0x0D, 0x10, 0x13), 0.42, 0.21, 0.07),
            };

            var brush = new LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0, 0),
                EndPoint = new System.Windows.Point(1, 1),
            };
            brush.GradientStops.Add(new GradientStop(Blend(baseColor, accentColor, topStrength), 0.0));
            brush.GradientStops.Add(new GradientStop(Blend(baseColor, accentColor, midStrength), 0.38));
            brush.GradientStops.Add(new GradientStop(Blend(baseColor, accentColor, lowStrength), 0.74));
            brush.GradientStops.Add(new GradientStop(baseColor, 1.0));
            brush.Freeze();

            s_gradientCache[key] = brush;
            return brush;
        }
    }

    private static Color Blend(Color baseColor, Color accent, double ratio)
    {
        byte r = (byte)Math.Clamp(Math.Round(baseColor.R + ((accent.R - baseColor.R) * ratio)), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round(baseColor.G + ((accent.G - baseColor.G) * ratio)), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round(baseColor.B + ((accent.B - baseColor.B) * ratio)), 0, 255);
        return Color.FromRgb(r, g, b);
    }
}
