using System;

namespace _1210M14R10.Tools.IconGen;

/// <summary>
/// --vivid: 小さく表示しても輪郭と色がはっきり見えるようにする加工 (非乗算済み BGRA の画素を直接書き換える)。
/// 1. グローの除去と不透明化: 外側の光のにじみ (アルファ GlowLow 未満) を完全透明にし、GlowLow - GlowHigh を 0 - 255 へ引き伸ばす。
///    それ以上の半透明 (原画で明るく光る部分) は不透明にして、背景に沈まない本来の明るい色で出す。
/// 2. 暗部の持ち上げ: 明度 V を Lift + (1 - Lift) * V^Gamma にする (黒に近い影を中くらいの明るさへ。明部はほぼそのまま)。
/// 3. 彩度: S を Saturation 倍にする。
/// 4. 色相の振り分け: 明るさに応じて暗部を青緑 (ShadowHue)、明部を黄緑 (HighlightHue) へ HueBlend の割合で寄せる (単色の緑に 2 色目を足す)。
/// 5. ハイライト: 明るさ x アルファを高さとみなしてぼかし、左上からの光で手前を向いたふちを白へ寄せる (立体感とメリハリ)。
/// </summary>
internal static class VividFilter
{
    private const double GlowLow = 35.0;
    private const double GlowHigh = 70.0;
    private const double Lift = 0.12;
    private const double Gamma = 0.80;
    private const double Saturation = 1.18;
    private const double ShadowHue = 176.0;
    private const double HighlightHue = 80.0;
    private const double HueBlend = 0.60;
    /// <summary>ハイライトの高さマップのぼかし半径と光の方向のずらし量 (1024 px の原画に対する割合)。</summary>
    private const double HighlightRadiusRatio = 1.0 / 128.0;
    private const double HighlightThreshold = 0.035;
    private const double HighlightGain = 6.0;
    private const double HighlightStrength = 0.75;

    public static void Apply(byte[] pixels, int width, int height)
    {
        int count = width * height;
        float[] heightMap = new float[count];
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            double alpha = pixels[o + 3];
            // 原画は黒背景から色を抜いた「光」の画像で、明るい部分 (中心の丸 / 明るい帯) ほど半透明 (アルファ 75 - 180)。
            // 暗い背景の上では暗く沈むため、外側のにじみ (アルファ 17 - 30 程度) だけを消し、それ以外は不透明にして本来の明るい色で出す。
            double remapped = Math.Clamp((alpha - GlowLow) / (GlowHigh - GlowLow), 0.0, 1.0);
            if (remapped <= 0.0)
            {
                pixels[o] = pixels[o + 1] = pixels[o + 2] = pixels[o + 3] = 0;
                continue;
            }

            RgbToHsv(pixels[o + 2] / 255.0, pixels[o + 1] / 255.0, pixels[o] / 255.0, out double h, out double s, out double v);
            v = Lift + ((1.0 - Lift) * Math.Pow(v, Gamma));
            s = Math.Min(1.0, s * Saturation);
            if (s > 0.15)
            {
                double target = ShadowHue + ((HighlightHue - ShadowHue) * v);
                h += (target - h) * HueBlend;
            }

            HsvToRgb(h, s, v, out double r, out double g, out double b);
            pixels[o + 2] = ToByte(r);
            pixels[o + 1] = ToByte(g);
            pixels[o] = ToByte(b);
            pixels[o + 3] = ToByte(remapped);
            heightMap[i] = (float)(remapped * v);
        }

        int radius = Math.Max(2, (int)Math.Round(Math.Max(width, height) * HighlightRadiusRatio));
        float[] blurred = BoxBlur(heightMap, width, height, radius);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width) + x;
                int o = i * 4;
                if (pixels[o + 3] == 0)
                {
                    continue;
                }

                int lx = Math.Max(0, x - radius);
                int ly = Math.Max(0, y - radius);
                double slope = blurred[i] - blurred[(ly * width) + lx];
                double highlight = Math.Clamp((slope - HighlightThreshold) * HighlightGain, 0.0, 1.0) * HighlightStrength;
                if (highlight <= 0.0)
                {
                    continue;
                }

                for (int c = 0; c < 3; c++)
                {
                    pixels[o + c] = (byte)Math.Round(pixels[o + c] + ((255 - pixels[o + c]) * highlight));
                }
            }
        }
    }

    private static byte ToByte(double value) => (byte)Math.Round(Math.Clamp(value, 0.0, 1.0) * 255.0);



    /// <summary>縦横に分けた箱型ぼかし (累積和)。</summary>
    private static float[] BoxBlur(float[] source, int width, int height, int radius)
    {
        float[] horizontal = new float[source.Length];
        float[] result = new float[source.Length];
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            double sum = 0.0;
            for (int x = -radius; x <= radius; x++)
            {
                sum += source[row + Math.Clamp(x, 0, width - 1)];
            }

            for (int x = 0; x < width; x++)
            {
                horizontal[row + x] = (float)(sum / ((2 * radius) + 1));
                sum += source[row + Math.Min(width - 1, x + radius + 1)] - source[row + Math.Max(0, x - radius)];
            }
        }

        for (int x = 0; x < width; x++)
        {
            double sum = 0.0;
            for (int y = -radius; y <= radius; y++)
            {
                sum += horizontal[(Math.Clamp(y, 0, height - 1) * width) + x];
            }

            for (int y = 0; y < height; y++)
            {
                result[(y * width) + x] = (float)(sum / ((2 * radius) + 1));
                sum += horizontal[(Math.Min(height - 1, y + radius + 1) * width) + x] - horizontal[(Math.Max(0, y - radius) * width) + x];
            }
        }

        return result;
    }

    private static void RgbToHsv(double r, double g, double b, out double h, out double s, out double v)
    {
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;
        v = max;
        s = max <= 0.0 ? 0.0 : delta / max;
        if (delta <= 0.0)
        {
            h = 0.0;
            return;
        }

        if (max == r)
        {
            h = 60.0 * (((g - b) / delta) % 6.0);
        }
        else if (max == g)
        {
            h = 60.0 * (((b - r) / delta) + 2.0);
        }
        else
        {
            h = 60.0 * (((r - g) / delta) + 4.0);
        }

        if (h < 0.0)
        {
            h += 360.0;
        }
    }

    private static void HsvToRgb(double h, double s, double v, out double r, out double g, out double b)
    {
        double c = v * s;
        double hp = ((h % 360.0) + 360.0) % 360.0 / 60.0;
        double x = c * (1.0 - Math.Abs((hp % 2.0) - 1.0));
        (double r1, double g1, double b1) = hp switch
        {
            < 1.0 => (c, x, 0.0),
            < 2.0 => (x, c, 0.0),
            < 3.0 => (0.0, c, x),
            < 4.0 => (0.0, x, c),
            < 5.0 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        double m = v - c;
        r = r1 + m;
        g = g1 + m;
        b = b1 + m;
    }
}
