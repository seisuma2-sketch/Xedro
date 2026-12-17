using System;
using System.Windows;
using System.Windows.Media;

namespace _1210M14R10;

/// <summary>MiniCapsule / フローティングオーブ / 波形のカラーテーマ (settings.json の ui.capsule_theme)。</summary>
public enum CapsuleTheme
{
    /// <summary>エメラルドグリーン (既定。元のカプセルの深碧ガラス #102C24 -> #06120E)。</summary>
    EmeraldGreen,
    /// <summary>シアンブルー (クリップボード色)。</summary>
    CyanBlue,
    /// <summary>クリムゾンレッド。</summary>
    CrimsonRed,
    /// <summary>バイオレットパープル。</summary>
    VioletPurple,
    /// <summary>サンセットオレンジ。</summary>
    SunsetOrange,
    /// <summary>ホットピンク。</summary>
    HotPink,
    /// <summary>アンバーゴールド。</summary>
    AmberGold,
    /// <summary>ライムネオン。</summary>
    LimeNeon,
    /// <summary>ディープアズール。</summary>
    DeepAzure,
    /// <summary>プラチナホワイト。</summary>
    PlatinumWhite,
    /// <summary>ディープエメラルド。</summary>
    DeepEmerald,
    /// <summary>ディープティール。</summary>
    DeepTeal,
    /// <summary>フォレストジェイド。</summary>
    ForestJade,
    /// <summary>Google 4色オーロラ (青・赤・黄・緑のマルチカラー背景 + Google Blue アクセント)。</summary>
    GoogleAurora,
    /// <summary>Gemini オーロラ (青・紫・ピンク・シアンのメッシュ背景 + Gemini アクセント)。</summary>
    GeminiAurora,
    /// <summary>キセノンプラズマ (既定。ディープコスモスネイビー #0F2342 -> #060D1A + キセノンブルー #38BDF8 + バイオレット #818CF8)。</summary>
    XenonPlasma,
    /// <summary>無色 (クリアグラス。背景が透き通る高透明リキッドグラス + 繊細なプリズム屈折ハイライト)。</summary>
    ColorlessGlass,
}

/// <summary>
/// 1 つのテーマ (またはオーブの状態シグナル) の色一式。すべて生成時に Freeze 済みで、1 つだけ静的にキャッシュする
/// (Get / LinkedSignal / LoadedSignal は既存のインスタンスを返すだけ。描画ループでは参照を読むだけで new しない)。
/// - カプセル: 元のミニマルなガラス (縦グラデーション + 上半分の淡い艶 + 内側の繊細なハイライトの縁) と、単色の 2 重の波。
/// - オーブ: 中心が少し明るい放射状のガラス + 三日月状の光沢、1 等星のコア / 十字の光条 / コロナ (弱 = 3 等星、強 = 1 等星)、
///   送受信中の炭酸の気泡、衛星ドット。
/// </summary>
public sealed class CapsuleThemePalette
{
    /// <summary>送受信中のオーブ外周 / 衛星ドットのパルス発光の段階数 (淡い -> 濃い)。</summary>
    public const int PulseLevels = 8;

    private static readonly CapsuleThemePalette[] s_palettes =
    {
        new("エメラルドグリーン",
            glassTop: Rgb(0x10, 0x2C, 0x24), glassBottom: Rgb(0x06, 0x12, 0x0E), accent: Rgb(0x34, 0xD3, 0x99),
            edgeIdle: Rgb(0x1E, 0x5A, 0x45), edgeLinked: Rgb(0x34, 0xD3, 0x99), edgeFast: Rgb(0x22, 0xD3, 0xEE),
            liquidBack: Rgb(0x05, 0x96, 0x69), liquidFront: Rgb(0x10, 0xB9, 0x5C), crest: Rgb(0x6E, 0xFF, 0xA8), glow: Rgb(0x34, 0xD3, 0x99),
            core: Rgb(0xA7, 0xF3, 0xD0), spike: Rgb(0x34, 0xD3, 0x99)),
        new("シアンブルー (クリップボード色)",
            glassTop: Rgb(0x0A, 0x25, 0x33), glassBottom: Rgb(0x03, 0x0D, 0x14), accent: Rgb(0x06, 0xB6, 0xD4),
            edgeIdle: Rgb(0x1E, 0x4A, 0x5A), edgeLinked: Rgb(0x06, 0xB6, 0xD4), edgeFast: Rgb(0x67, 0xE8, 0xF9),
            liquidBack: Rgb(0x0E, 0x74, 0x90), liquidFront: Rgb(0x06, 0xB6, 0xD4), crest: Rgb(0xA5, 0xF3, 0xFC), glow: Rgb(0x22, 0xD3, 0xEE),
            core: Rgb(0xCF, 0xFA, 0xFE), spike: Rgb(0x22, 0xD3, 0xEE)),
        new("クリムゾンレッド",
            glassTop: Rgb(0x3B, 0x0A, 0x0A), glassBottom: Rgb(0x12, 0x02, 0x02), accent: Rgb(0xEF, 0x44, 0x44),
            edgeIdle: Rgb(0x5A, 0x1E, 0x1E), edgeLinked: Rgb(0xEF, 0x44, 0x44), edgeFast: Rgb(0xFB, 0x71, 0x85),
            liquidBack: Rgb(0x99, 0x1B, 0x1B), liquidFront: Rgb(0xDC, 0x26, 0x26), crest: Rgb(0xFC, 0xA5, 0xA5), glow: Rgb(0xF8, 0x71, 0x71),
            core: Rgb(0xFF, 0xE4, 0xE8), spike: Rgb(0xFF, 0x2E, 0x4D)),
        new("バイオレットパープル",
            glassTop: Rgb(0x2A, 0x10, 0x40), glassBottom: Rgb(0x0F, 0x05, 0x18), accent: Rgb(0xA8, 0x55, 0xF7),
            edgeIdle: Rgb(0x4C, 0x1D, 0x95), edgeLinked: Rgb(0xA8, 0x55, 0xF7), edgeFast: Rgb(0xE8, 0x79, 0xF9),
            liquidBack: Rgb(0x6D, 0x28, 0xD9), liquidFront: Rgb(0xA8, 0x55, 0xF7), crest: Rgb(0xE9, 0xD5, 0xFF), glow: Rgb(0xC0, 0x84, 0xFC),
            core: Rgb(0xF3, 0xE8, 0xFF), spike: Rgb(0xC0, 0x84, 0xFC)),
        new("サンセットオレンジ",
            glassTop: Rgb(0x3A, 0x1A, 0x08), glassBottom: Rgb(0x14, 0x08, 0x02), accent: Rgb(0xFB, 0x92, 0x3C),
            edgeIdle: Rgb(0x7C, 0x2D, 0x12), edgeLinked: Rgb(0xFB, 0x92, 0x3C), edgeFast: Rgb(0xFD, 0xBA, 0x74),
            liquidBack: Rgb(0xC2, 0x41, 0x0C), liquidFront: Rgb(0xF9, 0x73, 0x16), crest: Rgb(0xFE, 0xD7, 0xAA), glow: Rgb(0xFB, 0x92, 0x3C),
            core: Rgb(0xFF, 0xED, 0xD5), spike: Rgb(0xFB, 0x92, 0x3C)),
        new("ホットピンク",
            glassTop: Rgb(0x3A, 0x0A, 0x26), glassBottom: Rgb(0x14, 0x03, 0x0D), accent: Rgb(0xEC, 0x48, 0x99),
            edgeIdle: Rgb(0x83, 0x18, 0x43), edgeLinked: Rgb(0xEC, 0x48, 0x99), edgeFast: Rgb(0xF9, 0xA8, 0xD4),
            liquidBack: Rgb(0xBE, 0x18, 0x5D), liquidFront: Rgb(0xEC, 0x48, 0x99), crest: Rgb(0xFB, 0xCF, 0xE8), glow: Rgb(0xF4, 0x72, 0xB6),
            core: Rgb(0xFD, 0xF2, 0xF8), spike: Rgb(0xF4, 0x72, 0xB6)),
        new("アンバーゴールド",
            glassTop: Rgb(0x33, 0x22, 0x0A), glassBottom: Rgb(0x14, 0x0C, 0x03), accent: Rgb(0xF5, 0x9E, 0x0B),
            edgeIdle: Rgb(0x5A, 0x45, 0x1E), edgeLinked: Rgb(0xF5, 0x9E, 0x0B), edgeFast: Rgb(0xFC, 0xD3, 0x4D),
            liquidBack: Rgb(0xB4, 0x53, 0x09), liquidFront: Rgb(0xF5, 0x9E, 0x0B), crest: Rgb(0xFD, 0xE6, 0x8A), glow: Rgb(0xFB, 0xBF, 0x24),
            core: Rgb(0xFE, 0xF0, 0x8A), spike: Rgb(0xFB, 0xBF, 0x24)),
        new("ライムネオン",
            glassTop: Rgb(0x1A, 0x2E, 0x05), glassBottom: Rgb(0x0A, 0x14, 0x02), accent: Rgb(0x84, 0xCC, 0x16),
            edgeIdle: Rgb(0x3F, 0x62, 0x12), edgeLinked: Rgb(0xA3, 0xE6, 0x35), edgeFast: Rgb(0xD9, 0xF9, 0x9D),
            liquidBack: Rgb(0x4D, 0x7C, 0x0F), liquidFront: Rgb(0x84, 0xCC, 0x16), crest: Rgb(0xEC, 0xFC, 0xCB), glow: Rgb(0xA3, 0xE6, 0x35),
            core: Rgb(0xF7, 0xFE, 0xE7), spike: Rgb(0xA3, 0xE6, 0x35)),
        new("ディープアズール",
            glassTop: Rgb(0x0F, 0x1E, 0x4A), glassBottom: Rgb(0x05, 0x0A, 0x1C), accent: Rgb(0x3B, 0x82, 0xF6),
            edgeIdle: Rgb(0x1E, 0x3A, 0x8A), edgeLinked: Rgb(0x3B, 0x82, 0xF6), edgeFast: Rgb(0x93, 0xC5, 0xFD),
            liquidBack: Rgb(0x1D, 0x4E, 0xD8), liquidFront: Rgb(0x3B, 0x82, 0xF6), crest: Rgb(0xDB, 0xEA, 0xFE), glow: Rgb(0x60, 0xA5, 0xFA),
            core: Rgb(0xEF, 0xF6, 0xFF), spike: Rgb(0x60, 0xA5, 0xFA)),
        new("プラチナホワイト",
            glassTop: Rgb(0x2A, 0x2D, 0x33), glassBottom: Rgb(0x11, 0x13, 0x17), accent: Rgb(0xE5, 0xE7, 0xEB),
            edgeIdle: Rgb(0x4B, 0x55, 0x63), edgeLinked: Rgb(0xF3, 0xF4, 0xF6), edgeFast: Rgb(0xFF, 0xFF, 0xFF),
            liquidBack: Rgb(0x6B, 0x72, 0x80), liquidFront: Rgb(0xD1, 0xD5, 0xDB), crest: Rgb(0xFF, 0xFF, 0xFF), glow: Rgb(0xF9, 0xFA, 0xFB),
            core: Rgb(0xFF, 0xFF, 0xFF), spike: Rgb(0xE5, 0xE7, 0xEB)),
        new("ディープエメラルド",
            glassTop: Rgb(0x07, 0x24, 0x1B), glassBottom: Rgb(0x02, 0x0E, 0x0A), accent: Rgb(0x05, 0x96, 0x69),
            edgeIdle: Rgb(0x0D, 0x47, 0x35), edgeLinked: Rgb(0x10, 0xB9, 0x81), edgeFast: Rgb(0x34, 0xD3, 0x99),
            liquidBack: Rgb(0x04, 0x6C, 0x4E), liquidFront: Rgb(0x05, 0x96, 0x69), crest: Rgb(0x6E, 0xE7, 0xB7), glow: Rgb(0x10, 0xB9, 0x81),
            core: Rgb(0xA7, 0xF3, 0xD0), spike: Rgb(0x10, 0xB9, 0x81)),
        new("ディープティール",
            glassTop: Rgb(0x06, 0x24, 0x26), glassBottom: Rgb(0x02, 0x0D, 0x0E), accent: Rgb(0x0D, 0x94, 0x88),
            edgeIdle: Rgb(0x11, 0x4A, 0x46), edgeLinked: Rgb(0x14, 0xB8, 0xA6), edgeFast: Rgb(0x2D, 0xD4, 0xBF),
            liquidBack: Rgb(0x0F, 0x76, 0x6E), liquidFront: Rgb(0x0D, 0x94, 0x88), crest: Rgb(0x99, 0xF6, 0xE4), glow: Rgb(0x14, 0xB8, 0xA6),
            core: Rgb(0xCC, 0xFB, 0xF1), spike: Rgb(0x14, 0xB8, 0xA6)),
        new("フォレストジェイド",
            glassTop: Rgb(0x0B, 0x26, 0x16), glassBottom: Rgb(0x03, 0x0F, 0x08), accent: Rgb(0x16, 0xA3, 0x4A),
            edgeIdle: Rgb(0x16, 0x4E, 0x29), edgeLinked: Rgb(0x22, 0xC5, 0x5E), edgeFast: Rgb(0x4A, 0xDE, 0x80),
            liquidBack: Rgb(0x15, 0x80, 0x3D), liquidFront: Rgb(0x16, 0xA3, 0x4A), crest: Rgb(0x86, 0xEF, 0xAC), glow: Rgb(0x22, 0xC5, 0x5E),
            core: Rgb(0xDC, 0xFC, 0xE7), spike: Rgb(0x22, 0xC5, 0x5E)),
        new("Google 4色オーロラ",
            glassTop: Rgb(0x0F, 0x22, 0x46), glassBottom: Rgb(0x07, 0x10, 0x20), accent: Rgb(0x42, 0x85, 0xF4),
            edgeIdle: Rgb(0x23, 0x4E, 0x92), edgeLinked: Rgb(0x34, 0xA8, 0x53), edgeFast: Rgb(0xFB, 0xBC, 0x05),
            liquidBack: Rgb(0x1A, 0x73, 0xE8), liquidFront: Rgb(0x42, 0x85, 0xF4), crest: Rgb(0xAE, 0xCB, 0xFA), glow: Rgb(0x66, 0x9D, 0xF6),
            core: Rgb(0xE8, 0xF0, 0xFE), spike: Rgb(0x42, 0x85, 0xF4)),
        new("Gemini オーロラ",
            glassTop: Rgb(0x1E, 0x16, 0x44), glassBottom: Rgb(0x0B, 0x08, 0x1C), accent: Rgb(0x8B, 0x7C, 0xFF),
            edgeIdle: Rgb(0x4A, 0x3A, 0x8A), edgeLinked: Rgb(0x9B, 0x72, 0xCB), edgeFast: Rgb(0xD9, 0x65, 0x70),
            liquidBack: Rgb(0x42, 0x85, 0xF4), liquidFront: Rgb(0x9B, 0x72, 0xCB), crest: Rgb(0xE8, 0xD5, 0xFF), glow: Rgb(0x9B, 0x72, 0xCB),
            core: Rgb(0xF3, 0xE8, 0xFF), spike: Rgb(0xD9, 0x65, 0x70)),
        new("キセノンプラズマ (デフォルト)",
            glassTop: Rgb(0x0F, 0x23, 0x42), glassBottom: Rgb(0x06, 0x0D, 0x1A), accent: Rgb(0x38, 0xBD, 0xF8),
            edgeIdle: Rgb(0x1E, 0x3A, 0x5F), edgeLinked: Rgb(0x38, 0xBD, 0xF8), edgeFast: Rgb(0x81, 0x8C, 0xF8),
            liquidBack: Rgb(0x1D, 0x4E, 0xD8), liquidFront: Rgb(0x38, 0xBD, 0xF8), crest: Rgb(0xE0, 0xF2, 0xFE), glow: Rgb(0x81, 0x8C, 0xF8),
            core: Rgb(0xF0, 0xF9, 0xFF), spike: Rgb(0x38, 0xBD, 0xF8)),
        new("キュラソー (クリアグラス)",
            glassTop: Rgb(0x1A, 0x22, 0x2E), glassBottom: Rgb(0x0A, 0x0E, 0x16), accent: Rgb(0xE2, 0xE8, 0xF0),
            edgeIdle: Rgb(0x94, 0xA3, 0xB8), edgeLinked: Rgb(0xF8, 0xFA, 0xFC), edgeFast: Rgb(0xE0, 0xF2, 0xFE),
            liquidBack: Rgb(0x94, 0xA3, 0xB8), liquidFront: Rgb(0xE2, 0xE8, 0xF0), crest: Rgb(0xFF, 0xFF, 0xFF), glow: Rgb(0xE0, 0xF2, 0xFE),
            core: Rgb(0xFF, 0xFF, 0xFF), spike: Rgb(0xF8, 0xFA, 0xFC), isColorless: true),
    };

    /// <summary>オーブの状態シグナル: 近接 PC と接続中 (Cyber Lime #84CC16)。</summary>
    public static CapsuleThemePalette LinkedSignal { get; } = new("接続中",
        glassTop: Rgb(0x1F, 0x3A, 0x08), glassBottom: Rgb(0x0A, 0x14, 0x02), accent: Rgb(0x84, 0xCC, 0x16),
        edgeIdle: Rgb(0x4D, 0x7C, 0x0F), edgeLinked: Rgb(0x84, 0xCC, 0x16), edgeFast: Rgb(0xA3, 0xE6, 0x35),
        liquidBack: Rgb(0x4D, 0x7C, 0x0F), liquidFront: Rgb(0x84, 0xCC, 0x16), crest: Rgb(0xEC, 0xFC, 0xCB), glow: Rgb(0xA3, 0xE6, 0x35),
        core: Rgb(0xEC, 0xFC, 0xCB), spike: Rgb(0x84, 0xCC, 0x16));

    /// <summary>
    /// オーブの PC バイタル: 赤色巨星 (Red Giant #FF3B30 -> #991B1B)。バッテリー駆動中で残量 20% 以下の時、未接続・未装填の待機中だけ使う。
    /// </summary>
    public static CapsuleThemePalette RedGiantSignal { get; } = new("赤色巨星",
        glassTop: Rgb(0x5A, 0x10, 0x0C), glassBottom: Rgb(0x2A, 0x05, 0x05), accent: Rgb(0xFF, 0x3B, 0x30),
        edgeIdle: Rgb(0x99, 0x1B, 0x1B), edgeLinked: Rgb(0xFF, 0x3B, 0x30), edgeFast: Rgb(0xFF, 0x8A, 0x80),
        liquidBack: Rgb(0x99, 0x1B, 0x1B), liquidFront: Rgb(0xFF, 0x3B, 0x30), crest: Rgb(0xFF, 0xD0, 0xC8), glow: Rgb(0xFF, 0x6B, 0x5E),
        core: Rgb(0xFF, 0xE2, 0xDC), spike: Rgb(0xFF, 0x3B, 0x30));

    /// <summary>オーブの状態シグナル: ファイル装填中 = 発射準備完了 (Electric Cyan #00E5FF)。ドロップの受け入れ中も同じ色。</summary>
    public static CapsuleThemePalette LoadedSignal { get; } = new("装填中",
        glassTop: Rgb(0x05, 0x3B, 0x47), glassBottom: Rgb(0x02, 0x1A, 0x20), accent: Rgb(0x00, 0xE5, 0xFF),
        edgeIdle: Rgb(0x06, 0xB6, 0xD4), edgeLinked: Rgb(0x00, 0xE5, 0xFF), edgeFast: Rgb(0x67, 0xE8, 0xF9),
        liquidBack: Rgb(0x0E, 0x74, 0x90), liquidFront: Rgb(0x00, 0xE5, 0xFF), crest: Rgb(0xE0, 0xFF, 0xFF), glow: Rgb(0x06, 0xB6, 0xD4),
        core: Rgb(0xE0, 0xFF, 0xFF), spike: Rgb(0x00, 0xE5, 0xFF));

    private CapsuleThemePalette(
        string displayName,
        Color glassTop, Color glassBottom, Color accent,
        Color edgeIdle, Color edgeLinked, Color edgeFast,
        Color liquidBack, Color liquidFront, Color crest, Color glow,
        Color core, Color spike,
        bool isColorless = false)
    {
        Color white = Color.FromRgb(0xFF, 0xFF, 0xFF);
        DisplayName = displayName;
        IsColorless = isColorless;
        GlassFill = isColorless ? Solid(Color.FromArgb(0x00, 0x00, 0x00, 0x00)) : Solid(glassBottom);
        Accent = Solid(accent);
        EdgeIdle = isColorless ? Solid(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)) : Solid(edgeIdle);
        EdgeLinked = Solid(edgeLinked);
        EdgeFast = Solid(edgeFast);
        DeckLoaded = Solid(WithAlpha(edgeLinked, 0x2E));

        // カプセル: マットなガラス (縦のソフトグラデーションだけ。上半分の白い艶は 2026-11-08 のUI刷新で廃止)。
        GlassVertical = VerticalGradient(glassTop, glassBottom);
        // オーブ: キュラソー (クリアグラス) は背景の色に完全に同化する超シアーなガラス玉 (DWM Acrylic ぼかしがそのまま透ける)。
        GlassRadial = isColorless
            ? RadialStops(
                new GradientStop(Color.FromArgb(0x02, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x04, 0x0A, 0x0E, 0x16), 0.65),
                new GradientStop(Color.FromArgb(0x0C, 0xE2, 0xE8, 0xF0), 0.90),
                new GradientStop(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF), 1.0))
            : RadialStops(
                new GradientStop(Mix(glassTop, accent, 0.28), 0.0),
                new GradientStop(Mix(glassBottom, glassTop, 0.65), 0.55),
                new GradientStop(Mix(glassTop, accent, 0.45), 0.85),
                new GradientStop(Mix(accent, white, 0.15), 1.0));
        // バイカラーの星雲のヴェール: 左上から右下へ、色相をずらした副色 (バイオレット寄り) -> 明るいティント -> 透明。
        Color nebula = Mix(accent, Rgb(0x8B, 0x5C, 0xF6), 0.45);
        Color tint = Mix(accent, white, 0.35);
        NebulaBrush = isColorless
            ? Linear(new Point(0.0, 0.0), new Point(1.0, 1.0),
                new GradientStop(Color.FromArgb(0x08, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x04, 0xE0, 0xF2, 0xFE), 0.45),
                new GradientStop(Color.FromArgb(0x04, 0xF3, 0xE8, 0xFF), 0.78),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0))
            : Linear(new Point(0.0, 0.0), new Point(1.0, 1.0),
                new GradientStop(WithAlpha(nebula, 0x38), 0.0),
                new GradientStop(WithAlpha(tint, 0x1C), 0.45),
                new GradientStop(WithAlpha(nebula, 0x10), 0.7),
                new GradientStop(WithAlpha(accent, 0x00), 1.0));
        // 天体アストロラーベ: 衛星の軌道リング / 傾いた天球の楕円 (純白 -> テーマ色) / 外周の 12 方向の目盛り。
        Color astro = Mix(accent, white, 0.5);
        OrbitRingPen = FrozenPen(WithAlpha(astro, 0x38), 0.75);
        var ellipseBrush = Linear(new Point(0.0, 0.0), new Point(1.0, 1.0),
            new GradientStop(WithAlpha(white, 0x2E), 0.0),
            new GradientStop(WithAlpha(accent, 0x2E), 1.0));
        AstroEllipsePen = FrozenPen(ellipseBrush, 0.7);
        AstroTickPen = FrozenPen(WithAlpha(astro, 0x50), 0.8);
        // 天球儀の極細の同心円の軌道環: 金 (内側の外寄り) と銀 (内側)。テーマに関係なく同じ金属色で、品のある計器らしさを出す。
        OrbitGoldPen = FrozenPen(Color.FromArgb(0x4C, 0xE9, 0xC4, 0x6A), 0.6);
        OrbitSilverPen = FrozenPen(Color.FromArgb(0x40, 0xE5, 0xE7, 0xEB), 0.55);
        // レンズフレアのゴースト (光条の延長上に淡く浮かぶ小さな光の玉)。中心は淡い白、縁で透明。
        FlareGhost = RadialStops(
            new GradientStop(WithAlpha(white, 0x3A), 0.0),
            new GradientStop(WithAlpha(Mix(accent, white, 0.5), 0x22), 0.55),
            new GradientStop(WithAlpha(accent, 0x00), 1.0));
        // 星屑: 白とテーマの淡い色の 2 色。
        StardustWhite = Solid(WithAlpha(white, 0x95));
        StardustTint = Solid(WithAlpha(Mix(accent, white, 0.6), 0x70));
        // 伴星 (衛星ドット): 外側の柔らかな光彩リングと、中心の極細の十字フレア。
        SatelliteHaloPen = FrozenPen(WithAlpha(white, 0x60), 0.8);
        SatelliteFlarePen = FrozenPen(WithAlpha(white, 0xB0), 0.6);
        SatelliteLinkedFlarePen = FrozenPen(WithAlpha(Mix(accent, white, 0.4), 0xD0), 0.6);
        // 内側の縁は控えめ (アルファ 0x18) にしてマットな質感にする。
        InnerHighlight = FrozenPen(WithAlpha(Mix(edgeLinked, white, 0.5), 0x18), 1.0);

        // 画面全体のアクセント (ui.sync_ui_with_orb_color = true の時に Full / ThreeRingHud / 設定画面へ差し込む。App.xaml の同名キーの代わり)。
        Color accentSoft = Mix(accent, white, 0.30);
        AccentSoft = Solid(accentSoft);
        SurfaceTint = Solid(Mix(UiSurface, accent, 0.20));
        AccentDim = Solid(Mix(UiBackground, accent, 0.40));
        FrameEdge = Solid(Mix(UiBackground, accent, 0.55));
        CardEdge = Solid(Mix(UiSurface, accent, 0.30));
        RingPens = RingAccentPens.Create(accent, accentSoft, Mix(UiBackground, accent, 0.40));

        // 3連リング HUD / ミニカプセル用のテーマ連動リッチグラデーション (すべて Freeze 済みで消費電力増なし)。
        Color darkBase = Rgb(0x10, 0x12, 0x16);
        Color hudTop = Mix(darkBase, accent, 0.56);
        Color hudMid = Mix(darkBase, accent, 0.42);
        Color hudBottom = Mix(darkBase, accent, 0.24);
        var hudBg = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(hudTop, 0.0),
                new GradientStop(hudMid, 0.48),
                new GradientStop(hudBottom, 1.0),
            },
            new Point(0.15, 0.0),
            new Point(0.85, 1.0));
        hudBg.Freeze();
        HudBackground = hudBg;
        HudFooterBackground = Solid(WithAlpha(Mix(darkBase, accent, 0.16), 0xB8));
        HudFooterBorder = Solid(WithAlpha(accentSoft, 0x3A));
        HudButtonBackground = Solid(WithAlpha(Mix(darkBase, accent, 0.36), 0xB0));
        HudButtonHoverBackground = Solid(WithAlpha(Mix(accent, white, 0.15), 0x60));
        HudButtonBorder = Solid(WithAlpha(accentSoft, 0x55));

        // カプセルのリキッドグラス下地: キュラソーは縁まで背景に溶け込む高透明クリアガラス、通常テーマは深いガラスの陰影。
        Color capTop = isColorless ? Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF) : Mix(glassTop, accent, 0.22);
        Color capUpperMid = isColorless ? Color.FromArgb(0x16, 0x0C, 0x12, 0x1E) : Mix(glassBottom, glassTop, 0.52);
        Color capDeep = isColorless ? Color.FromArgb(0x1C, 0x08, 0x0C, 0x14) : Mix(glassBottom, Rgb(0x03, 0x06, 0x0D), 0.35);
        Color capBottom = isColorless ? Color.FromArgb(0x22, 0xE8, 0xF1, 0xFC) : Mix(Mix(glassTop, accent, 0.45), nebula, 0.28);
        var capBg = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(capTop, 0.0),
                new GradientStop(capUpperMid, 0.30),
                new GradientStop(capDeep, 0.62),
                new GradientStop(capBottom, 1.0),
            },
            new Point(0.5, 0.0),
            new Point(0.5, 1.0));
        capBg.Freeze();
        CapsuleGradientSurface = capBg;

        // リキッドグラス底面の左右オーロラ屈折グロー (無色時はプリズム分光の極淡いアイスブルー & パールラベンダー)。
        Color auraLeftCore = isColorless ? Rgb(0xBF, 0xDB, 0xFE) : Mix(nebula, liquidBack, 0.40);
        var auraLeft = new RadialGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(WithAlpha(Mix(auraLeftCore, white, 0.35), (byte)(isColorless ? 0x6A : 0xB8)), 0.0),
                new GradientStop(WithAlpha(auraLeftCore, (byte)(isColorless ? 0x36 : 0x72)), 0.48),
                new GradientStop(WithAlpha(auraLeftCore, 0x00), 1.0),
            })
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        auraLeft.Freeze();
        CapsuleLiquidAuraLeft = auraLeft;

        Color auraRightCore = isColorless ? Rgb(0xE9, 0xD5, 0xFF) : Mix(accent, edgeFast, 0.45);
        var auraRight = new RadialGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(WithAlpha(Mix(auraRightCore, white, 0.40), (byte)(isColorless ? 0x64 : 0xBC)), 0.0),
                new GradientStop(WithAlpha(auraRightCore, (byte)(isColorless ? 0x32 : 0x76)), 0.48),
                new GradientStop(WithAlpha(auraRightCore, 0x00), 1.0),
            })
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        auraRight.Freeze();
        CapsuleLiquidAuraRight = auraRight;

        // カプセル底面のコースティクス集光 (ガラス底面で強く澄んだアイスホワイト〜テーマ色の光の帯を作る)。
        Color bottomCore = isColorless ? white : Mix(crest, white, 0.58);
        var capBottomGlow = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(WithAlpha(accentSoft, 0x00), 0.0),
                new GradientStop(WithAlpha(accentSoft, 0x00), 0.54),
                new GradientStop(WithAlpha(isColorless ? white : Mix(accent, nebula, 0.30), (byte)(isColorless ? 0x18 : 0x4E)), 0.74),
                new GradientStop(WithAlpha(isColorless ? white : Mix(accentSoft, crest, 0.50), (byte)(isColorless ? 0x38 : 0xA8)), 0.90),
                new GradientStop(WithAlpha(bottomCore, (byte)(isColorless ? 0x58 : 0xE6)), 1.0),
            },
            new Point(0.5, 0.0),
            new Point(0.5, 1.0));
        capBottomGlow.Freeze();
        CapsuleBottomGlow = capBottomGlow;

        // 底面エッジの集中コースティクスライン (中央が最も明るく澄み、両端へテーマ色が溶ける)。
        var bottomRimBrush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(WithAlpha(isColorless ? Rgb(0xE0, 0xF2, 0xFE) : nebula, (byte)(isColorless ? 0x20 : 0x55)), 0.0),
                new GradientStop(WithAlpha(isColorless ? white : accent, (byte)(isColorless ? 0x48 : 0xB8)), 0.18),
                new GradientStop(WithAlpha(bottomCore, (byte)(isColorless ? 0x78 : 0xF5)), 0.50),
                new GradientStop(WithAlpha(isColorless ? white : edgeFast, (byte)(isColorless ? 0x4C : 0xC8)), 0.82),
                new GradientStop(WithAlpha(isColorless ? Rgb(0xF3, 0xE8, 0xFF) : accent, (byte)(isColorless ? 0x20 : 0x55)), 1.0),
            },
            new Point(0.0, 0.5),
            new Point(1.0, 0.5));
        bottomRimBrush.Freeze();
        CapsuleLiquidBottomRimPen = FrozenPen(bottomRimBrush, 2.0);

        // リキッドグラス内側のクロマティック・リム (アクセント色と副色の繊細な屈折エッジ)。
        var innerRimBrush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(WithAlpha(isColorless ? white : accentSoft, (byte)(isColorless ? 0x34 : 0x44)), 0.0),
                new GradientStop(WithAlpha(isColorless ? Rgb(0xE0, 0xF2, 0xFE) : nebula, (byte)(isColorless ? 0x16 : 0x2E)), 0.50),
                new GradientStop(WithAlpha(bottomCore, (byte)(isColorless ? 0x48 : 0x90)), 1.0),
            },
            new Point(0.5, 0.0),
            new Point(0.5, 1.0));
        innerRimBrush.Freeze();
        CapsuleInnerRimPen = FrozenPen(innerRimBrush, 1.4);
        // チップ (操作ピル): ガラスの上に浮かぶすりガラス調の半透明サーフェスとクリアな縁。
        CapsuleChipSurface = isColorless ? Solid(Color.FromArgb(0x36, 0x0C, 0x12, 0x1E)) : Solid(WithAlpha(Mix(darkBase, accent, 0.38), 0x8A));
        CapsuleChipSurfaceHover = isColorless ? Solid(Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF)) : Solid(WithAlpha(Mix(accent, white, 0.22), 0x52));
        CapsuleChipSurfacePress = isColorless ? Solid(Color.FromArgb(0x64, 0x0C, 0x12, 0x1E)) : Solid(WithAlpha(Mix(darkBase, accent, 0.25), 0xB8));
        CapsuleChipLine = isColorless ? Solid(Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF)) : Solid(WithAlpha(Mix(accentSoft, white, 0.45), 0x6A));
        CapsuleChipLineHover = isColorless ? Solid(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF)) : Solid(WithAlpha(Mix(accentSoft, white, 0.65), 0xB0));
        // ライト テーマ (白基調の Full / 設定画面) 用: 白の上で読めるよう暗く寄せたアクセントと、淡い選択の塗り。
        Color ink = Rgb(0x1F, 0x23, 0x28);
        LightAccent = Solid(Mix(accent, ink, 0.18));
        LightAccentInk = Solid(Mix(accent, ink, 0.42));
        LightAccentDim = Solid(Mix(white, accent, 0.32));
        LightSurfaceTint = Solid(Mix(white, accent, 0.14));
        LightFrameEdge = Solid(Mix(white, accent, 0.60));
        LightCardEdge = Solid(Mix(white, accent, 0.38));

        LiquidBack = Solid(WithAlpha(liquidBack, 0x70));
        LiquidFront = Solid(WithAlpha(liquidFront, 0xB8));
        Crest = FrozenPen(WithAlpha(crest, 0xE6), 1.4);
        CrestGlow = FrozenPen(WithAlpha(glow, 0x38), 5.0);

        // 炭酸の気泡 (オーブの送受信中): 半透明の泡、泡の縁、水面で弾ける時の輪、進捗まで満ちる薄い液。
        BubbleFill = Solid(WithAlpha(white, 0x60));
        BubbleRim = FrozenPen(WithAlpha(crest, 0xD0), 0.8);
        BubblePop = FrozenPen(WithAlpha(accent, 0xA0), 0.8);
        FizzLiquid = Solid(WithAlpha(liquidFront, 0x50));
        FizzSurface = FrozenPen(WithAlpha(crest, 0xC0), 1.0);

        SatelliteIdle = Solid(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        SatelliteIdleGlow = Solid(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
        SatelliteLinked = Solid(accent);

        // 1 等星: 中心は純白、コア色を経て透明へ。光条は中心の純白から光条色を経て先端で透明へ。
        // コロナは外周の内側だけが発光する放射状 (ウィンドウを形に抜くため円の外へは広げられない)。弱 = 3 等星、強 = 1 等星。
        // 中心の純白 (0.0 - 0.28) を広げ、0.55 で鮮やかなコア色、1.0 で透明 (ぼやけた色の丸ではなく眩しい純白の恒星核)。
        Core = RadialStops(
            new GradientStop(white, 0.0),
            new GradientStop(white, 0.28),
            new GradientStop(WithAlpha(core, 0xF0), 0.55),
            new GradientStop(WithAlpha(spike, 0x00), 1.0));
        SpikeHorizontal = Spike(new Point(0.0, 0.5), new Point(1.0, 0.5), spike, white);
        SpikeVertical = Spike(new Point(0.5, 0.0), new Point(0.5, 1.0), spike, white);
        // 主光条の内側の鋭い純白のコアライン (中心の純白 -> 先端で透明)。
        SpikeCoreHorizontal = SpikeCore(new Point(0.0, 0.5), new Point(1.0, 0.5), white);
        SpikeCoreVertical = SpikeCore(new Point(0.5, 0.0), new Point(0.5, 1.0), white);
        // 斜め 45 度 (x 字) の副光条 (A = 左上 -> 右下 / B = 右上 -> 左下)。中心の純白 -> 光条色 -> 両端で透明。
        DiagonalSpikeA = Spike(new Point(0.0, 0.0), new Point(1.0, 1.0), spike, white);
        DiagonalSpikeB = Spike(new Point(1.0, 0.0), new Point(0.0, 1.0), spike, white);
        // 恒星コアの周りの繊細な光輪 (待機中から常に描く) と、1 等星の時だけ外側に重ねる第 2 の淡い光輪。
        StarHaloPen = FrozenPen(WithAlpha(white, 0x48), 0.9);
        StarHaloOuterPen = FrozenPen(WithAlpha(Mix(accent, white, 0.6), 0x26), 0.8);
        CoronaSoft = Corona(accent, 0x60, 0xA0);
        CoronaStrong = Corona(accent, 0xB8, 0xFF);
        // PC 負荷オーラ: テーマのアクセント色にソーラーアンバー (#F59E0B) を少し / フレアオレンジ (#EA580C) を多く混ぜたコロナ。
        Color amber = Rgb(0xF5, 0x9E, 0x0B);
        Color flare = Rgb(0xEA, 0x58, 0x0C);
        CoronaSoftAmber = Corona(Mix(accent, amber, 0.45), 0x60, 0xA0);
        CoronaStrongAmber = Corona(Mix(accent, amber, 0.45), 0xB8, 0xFF);
        CoronaSoftFlare = Corona(Mix(accent, flare, 0.85), 0x70, 0xB0);
        CoronaStrongFlare = Corona(Mix(accent, flare, 0.85), 0xC8, 0xFF);

        var pulse = new Pen[PulseLevels];
        var satelliteGlow = new SolidColorBrush[PulseLevels];
        for (int i = 0; i < PulseLevels; i++)
        {
            byte alpha = (byte)(0x40 + ((0xFF - 0x40) * i / (PulseLevels - 1)));
            pulse[i] = FrozenPen(WithAlpha(accent, alpha), 1.6);
            satelliteGlow[i] = Solid(WithAlpha(accent, (byte)(0x30 + ((0x90 - 0x30) * i / (PulseLevels - 1)))));
        }

        PulsePens = pulse;
        SatelliteLinkedGlow = satelliteGlow;
    }

    /// <summary>メニュー / ログに出す名前。</summary>
    public string DisplayName { get; }

    /// <summary>無色 (クリアグラス) テーマか。true の場合は背景透過・クリア屈折表現を有効にする。</summary>
    public bool IsColorless { get; }

    /// <summary>ガラスの下側の色 (CapsuleBorder / オーブ本体の背景の単色。CapsuleLiquidHost が上にグラデーションを描く)。</summary>
    public SolidColorBrush GlassFill { get; }

    /// <summary>テーマのアクセント色 (オーブの外周リング / 接続中の衛星ドット)。</summary>
    public SolidColorBrush Accent { get; }

    /// <summary>カプセルの縁: 未接続 / Bluetooth で接続中 / LAN・Wi-Fi Direct で接続中。</summary>
    public SolidColorBrush EdgeIdle { get; }
    public SolidColorBrush EdgeLinked { get; }
    public SolidColorBrush EdgeFast { get; }

    /// <summary>装填中の装填チップの塗り。</summary>
    public SolidColorBrush DeckLoaded { get; }

    /// <summary>カプセルのガラス (縦のソフトグラデーション。艶は描かない)。</summary>
    public LinearGradientBrush GlassVertical { get; }

    /// <summary>オーブのガラス (放射状。光沢は描かない)。</summary>
    public RadialGradientBrush GlassRadial { get; }

    /// <summary>内側の控えめな縁 (カプセル / オーブ共通。アルファ 0x14)。</summary>
    public Pen InnerHighlight { get; }

    /// <summary>目に優しい明るめのアクセント文字色 (見出し / 選択中のボタンの文字。App.xaml の BrushAccentBright の代わり)。</summary>
    public SolidColorBrush AccentSoft { get; }

    /// <summary>テーマ色を暗く落ち着かせたカードの選択背景 (設定画面の選択中のボタン。BrushChoiceSelected の代わり)。</summary>
    public SolidColorBrush SurfaceTint { get; }

    /// <summary>暗いアクセント (押した時の塗り / TopEdgeSensor の線。BrushAccentDim の代わり)。</summary>
    public SolidColorBrush AccentDim { get; }

    /// <summary>未接続の時のウィンドウの外枠 (BrushFrame の代わり)。</summary>
    public SolidColorBrush FrameEdge { get; }

    /// <summary>設定カードの枠 (BrushEdgeGlow の代わり)。</summary>
    public SolidColorBrush CardEdge { get; }

    /// <summary>ライト テーマ用のアクセント (枠 / 文字 / 押した時の塗り / 選択の塗り / 外枠 / カードの枠)。</summary>
    public SolidColorBrush LightAccent { get; }
    public SolidColorBrush LightAccentInk { get; }
    public SolidColorBrush LightAccentDim { get; }
    public SolidColorBrush LightSurfaceTint { get; }
    public SolidColorBrush LightFrameEdge { get; }
    public SolidColorBrush LightCardEdge { get; }

    /// <summary>ThreeRingHud のリングの色一式 (Frozen Pen)。</summary>
    public RingAccentPens RingPens { get; }

    /// <summary>ThreeRingHud のテーマ連動グラデーション背景とフッター・ボタン用ブラシ。</summary>
    public LinearGradientBrush HudBackground { get; }
    public SolidColorBrush HudFooterBackground { get; }
    public SolidColorBrush HudFooterBorder { get; }
    public SolidColorBrush HudButtonBackground { get; }
    public SolidColorBrush HudButtonHoverBackground { get; }
    public SolidColorBrush HudButtonBorder { get; }

    /// <summary>MiniCapsule のテーマ連動リキッドグラス背景・左右オーロラ屈折・下端コースティクス・内側クロマティック縁と操作ピル用ブラシ。</summary>
    public LinearGradientBrush CapsuleGradientSurface { get; }
    public RadialGradientBrush CapsuleLiquidAuraLeft { get; }
    public RadialGradientBrush CapsuleLiquidAuraRight { get; }
    public LinearGradientBrush CapsuleBottomGlow { get; }
    public Pen CapsuleLiquidBottomRimPen { get; }
    public Pen CapsuleInnerRimPen { get; }
    public SolidColorBrush CapsuleChipSurface { get; }
    public SolidColorBrush CapsuleChipSurfaceHover { get; }
    public SolidColorBrush CapsuleChipSurfacePress { get; }
    public SolidColorBrush CapsuleChipLine { get; }
    public SolidColorBrush CapsuleChipLineHover { get; }

    /// <summary>カプセルの単色の 2 重の波 (奥 = 半透明 / 手前 = 不透明度高め)、波頭の線、波頭のにじみ。</summary>
    public SolidColorBrush LiquidBack { get; }
    public SolidColorBrush LiquidFront { get; }
    public Pen Crest { get; }
    public Pen CrestGlow { get; }

    /// <summary>オーブの炭酸: 泡の塗り / 泡の縁 / 水面で弾ける輪 / 進捗まで満ちる薄い液 / その水面の線。</summary>
    public SolidColorBrush BubbleFill { get; }
    public Pen BubbleRim { get; }
    public Pen BubblePop { get; }
    public SolidColorBrush FizzLiquid { get; }
    public Pen FizzSurface { get; }

    /// <summary>オーブの周りの衛星ドット (発見済みの PC): 未接続の白と、そのにじみ。接続中の相手はアクセント色。</summary>
    public SolidColorBrush SatelliteIdle { get; }
    public SolidColorBrush SatelliteIdleGlow { get; }
    public SolidColorBrush SatelliteLinked { get; }

    /// <summary>接続中の衛星ドットのにじみ (PulseLevels 段階。送受信中は位相で選んでパルスさせる)。</summary>
    public SolidColorBrush[] SatelliteLinkedGlow { get; }

    /// <summary>送受信中のオーブ外周のパルス発光 (PulseLevels 段階。添字が大きいほど濃い。幅 1.6)。</summary>
    public Pen[] PulsePens { get; }

    /// <summary>オーブの 1 等星のコア (中心の純白 -> コア色 -> 透明の放射状)。</summary>
    public Brush Core { get; }

    /// <summary>十字の光条 (横 / 縦。中心の純白 -> 光条色 -> 先端で透明)。1 等星の時だけ描く。</summary>
    public Brush SpikeHorizontal { get; }
    public Brush SpikeVertical { get; }

    /// <summary>主光条の内側の純白のコアライン (横 / 縦。中心の純白 -> 先端で透明)。</summary>
    public Brush SpikeCoreHorizontal { get; }
    public Brush SpikeCoreVertical { get; }

    /// <summary>斜め 45 度の副光条 (A = 左上 -> 右下 / B = 右上 -> 左下)。</summary>
    public Brush DiagonalSpikeA { get; }
    public Brush DiagonalSpikeB { get; }

    /// <summary>恒星コアの周りの光輪 (待機中から常に) と、1 等星の時の外側の第 2 の光輪。</summary>
    public Pen StarHaloPen { get; }
    public Pen StarHaloOuterPen { get; }

    /// <summary>オーブのバイカラーの星雲のヴェール (左上 -> 右下の半透明のグラデーション)。</summary>
    public Brush NebulaBrush { get; }

    /// <summary>天体アストロラーベ: 衛星の軌道リング / 傾いた天球の楕円 / 外周の 12 方向の目盛り。</summary>
    public Pen OrbitRingPen { get; }
    public Pen AstroEllipsePen { get; }
    public Pen AstroTickPen { get; }

    /// <summary>天球儀の同心円の軌道環 (金 / 銀)。</summary>
    public Pen OrbitGoldPen { get; }
    public Pen OrbitSilverPen { get; }

    /// <summary>レンズフレアのゴースト (光条の延長上の淡い光の玉)。</summary>
    public Brush FlareGhost { get; }

    /// <summary>星屑 (白 / テーマの淡い色)。</summary>
    public SolidColorBrush StardustWhite { get; }
    public SolidColorBrush StardustTint { get; }

    /// <summary>伴星 (衛星ドット) の光彩リングと十字フレア (未接続 = 白 / 接続中 = テーマの明るい色)。</summary>
    public Pen SatelliteHaloPen { get; }
    public Pen SatelliteFlarePen { get; }
    public Pen SatelliteLinkedFlarePen { get; }

    /// <summary>外周の内側のコロナ: 3 等星 (控えめ) / 1 等星 (強い)。</summary>
    public Brush CoronaSoft { get; }
    public Brush CoronaStrong { get; }
    /// <summary>PC 負荷オーラ (中負荷 = アンバー / 高負荷 = フレアオレンジ) のコロナ。待機中の星 / 1 等星。</summary>
    public Brush CoronaSoftAmber { get; }
    public Brush CoronaStrongAmber { get; }
    public Brush CoronaSoftFlare { get; }
    public Brush CoronaStrongFlare { get; }

    /// <summary>テーマの色一式 (キャッシュ済みのインスタンスを返す。割り当てなし)。</summary>
    public static CapsuleThemePalette Get(CapsuleTheme theme)
    {
        int index = (int)theme;
        return index >= 0 && index < s_palettes.Length ? s_palettes[index] : s_palettes[0];
    }

    /// <summary>
    /// settings.json の値をテーマへ (大文字小文字は区別しない。不明 / 空は EmeraldGreen)。
    /// 1.3.0 - 1.3.2 の名前も近い色として読む (CyberEmerald -> EmeraldGreen、CrimsonWine / CrimsonSupernova -> CrimsonRed、
    /// NeonCyber -> CyanBlue、StarlightCosmic -> DeepAzure、SolarGold -> AmberGold)。
    /// </summary>
    public static CapsuleTheme Parse(string? value)
    {
        string text = value?.Trim() ?? "";
        if (string.Equals(text, "CyberEmerald", StringComparison.OrdinalIgnoreCase))
        {
            return CapsuleTheme.EmeraldGreen;
        }

        if (string.Equals(text, "CrimsonWine", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "CrimsonSupernova", StringComparison.OrdinalIgnoreCase))
        {
            return CapsuleTheme.CrimsonRed;
        }

        if (string.Equals(text, "NeonCyber", StringComparison.OrdinalIgnoreCase))
        {
            return CapsuleTheme.CyanBlue;
        }

        if (string.Equals(text, "StarlightCosmic", StringComparison.OrdinalIgnoreCase))
        {
            return CapsuleTheme.DeepAzure;
        }

        if (string.Equals(text, "SolarGold", StringComparison.OrdinalIgnoreCase))
        {
            return CapsuleTheme.AmberGold;
        }

        return Enum.TryParse(text, ignoreCase: true, out CapsuleTheme theme) && Enum.IsDefined(theme)
            ? theme
            : CapsuleTheme.XenonPlasma;
    }

    /// <summary>
    /// App.xaml の ColorBackground / ColorSurface (UI のアクセントを混ぜる下地)。s_palettes の静的初期化から使うため、
    /// 宣言順に左右されない式プロパティにする (static readonly のフィールドだと s_palettes の構築時にはまだ既定値)。
    /// </summary>
    private static Color UiBackground => Color.FromRgb(0x12, 0x15, 0x19);
    private static Color UiSurface => Color.FromRgb(0x1A, 0x1E, 0x24);

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    /// <summary>a と b を t (0 = a、1 = b) の割合で混ぜた色。</summary>
    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + ((b.R - a.R) * t)),
        (byte)Math.Round(a.G + ((b.G - a.G) * t)),
        (byte)Math.Round(a.B + ((b.B - a.B) * t)));

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush RadialStops(params GradientStop[] stops)
    {
        var brush = new RadialGradientBrush(new GradientStopCollection(stops));
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush Corona(Color accent, byte rimAlpha, byte edgeAlpha) => RadialStops(
        new GradientStop(WithAlpha(accent, 0x00), 0.0),
        new GradientStop(WithAlpha(accent, 0x00), 0.70),
        new GradientStop(WithAlpha(accent, rimAlpha), 0.92),
        new GradientStop(WithAlpha(accent, edgeAlpha), 1.0));

    /// <summary>光条: 両端で透明、中ほどで光条色、中心で純白の 5 段。</summary>
    private static LinearGradientBrush Spike(Point start, Point end, Color spike, Color center)
    {
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(WithAlpha(spike, 0x00), 0.0),
                new GradientStop(WithAlpha(spike, 0xC0), 0.36),
                new GradientStop(center, 0.5),
                new GradientStop(WithAlpha(spike, 0xC0), 0.64),
                new GradientStop(WithAlpha(spike, 0x00), 1.0),
            },
            start, end);
        brush.Freeze();
        return brush;
    }

    /// <summary>光条の純白のコアライン: 両端で透明、中心で純白の 3 段。</summary>
    private static LinearGradientBrush SpikeCore(Point start, Point end, Color white)
    {
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(WithAlpha(white, 0x00), 0.0),
                new GradientStop(WithAlpha(white, 0x60), 0.3),
                new GradientStop(WithAlpha(white, 0xE6), 0.5),
                new GradientStop(WithAlpha(white, 0x60), 0.7),
                new GradientStop(WithAlpha(white, 0x00), 1.0),
            },
            start, end);
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush VerticalGradient(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush(top, bottom, new Point(0.5, 0.0), new Point(0.5, 1.0));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush Linear(Point start, Point end, params GradientStop[] stops)
    {
        var brush = new LinearGradientBrush(new GradientStopCollection(stops), start, end);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness) => FrozenPen(Solid(color), thickness);

    private static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        return pen;
    }
}
