using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace _1210M14R10.Tools.IconGen;

/// <summary>
/// 背景完全透過 (アルファチャンネル透過) のファビコン風マルチサイズ ICO を作るビルド時ユーティリティ (配布物には含めない)。
/// 1. 元画像の外周が不透明 (座布団 / 背景プレートがある) なら、外周の色に近い画素を外側から塗りつぶして透明 (RGBA 0,0,0,0) にする。
/// 2. 薄い光のにじみ (アルファがしきい値未満) を完全透明にし、シンボルの外接矩形で正方形に切り出す (シンボルが枠いっぱいに出る)。
/// 3. 背景が Colors.Transparent の RenderTargetBitmap (Pbgra32) に半分ずつ縮小して描き、各サイズの透過 PNG を作る。
///    32 px 以下はにじみのしきい値を上げて輪郭をシャープにする。
/// 4. PNG 圧縮フレーム (Vista 以降の ICO 形式) を 256 / 128 / 96 / 64 / 48 / 40 / 32 / 24 / 20 / 16 px で 1 つの .ico にまとめる。
/// 使い方: dotnet run --project tools\IconGen -- &lt;入力 PNG&gt; &lt;出力 ICO&gt; [--cutoff 16] [--small-cutoff 48] [--padding 0.03]
///        [--vivid] [--preview &lt;比較 PNG&gt;] [--site-assets &lt;website\assets&gt;]
/// --vivid: 小さく表示しても輪郭と色がはっきり見えるように加工する (VividFilter)。
///   外側の光のにじみ (半透明のグロー) を消して輪郭を締め、暗い部分を持ち上げ、彩度を上げ、
///   明るさに応じて色相を振り (暗部 = 青緑 / 明部 = 黄緑) 、左上からの光でふちにハイライトを足す。
/// --preview: 通常の処理と --vivid の処理を 256 / 48 / 32 / 16 px で、暗い背景と明るい背景に並べた比較画像を書く。
/// --site-assets: ダウンロードサイトのアイコン (icon-1024 / icon-512 / favicon-64 / favicon-32 / apple-touch-icon) も同じ処理で書く。
/// 2026-10-26 以降の app.ico とサイトのアイコンは --vivid で作る:
///   dotnet run --project tools\IconGen -- app_icon_transparent.png app.ico --vivid --site-assets website\assets
/// </summary>
internal static class Program
{
    private static readonly int[] s_sizes = { 256, 128, 96, 64, 48, 40, 32, 24, 20, 16 };
    private const int SmallSizeLimit = 32;
    private const int BackgroundTolerance = 48;
    private const byte OpaqueBorderAlpha = 200;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: IconGen <source.png> <output.ico> [--cutoff 16] [--small-cutoff 48] [--padding 0.03]");
            return 2;
        }

        string source = Path.GetFullPath(args[0]);
        string output = Path.GetFullPath(args[1]);
        byte cutoff = 16;
        byte smallCutoff = 48;
        double padding = 0.03;
        bool vivid = false;
        string? preview = null;
        string? siteAssets = null;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--vivid")
            {
                vivid = true;
                continue;
            }

            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine("[ FAIL ] missing value for " + args[i]);
                return 2;
            }

            switch (args[i++])
            {
                case "--preview":
                    preview = Path.GetFullPath(args[i]);
                    break;
                case "--site-assets":
                    siteAssets = Path.GetFullPath(args[i]);
                    break;
                case "--cutoff":
                    cutoff = byte.Parse(args[i], CultureInfo.InvariantCulture);
                    break;
                case "--small-cutoff":
                    smallCutoff = byte.Parse(args[i], CultureInfo.InvariantCulture);
                    break;
                case "--padding":
                    padding = Math.Clamp(double.Parse(args[i], CultureInfo.InvariantCulture), 0.0, 0.25);
                    break;
                default:
                    Console.Error.WriteLine("[ FAIL ] unknown option " + args[i]);
                    return 2;
            }
        }

        try
        {
            Dictionary<int, BitmapSource> images = BuildFrames(source, cutoff, smallCutoff, padding, vivid);
            var frames = new List<(int Size, byte[] Png)>(s_sizes.Length);
            for (int i = 0; i < s_sizes.Length; i++)
            {
                int size = s_sizes[i];
                BitmapSource frame = images[size];
                byte[] png = EncodePng(frame);
                frames.Add((size, png));
                Console.WriteLine($"[ OK ] {size,3} px  {png.Length,6} bytes  corner alpha {CornerAlpha(frame)}");
            }

            WriteIco(output, frames);
            Console.WriteLine($"[ OK ] {output} ({frames.Count} frames){(vivid ? " vivid" : "")}");
            if (preview != null)
            {
                Dictionary<int, BitmapSource> baseline = vivid ? BuildFrames(source, cutoff, smallCutoff, padding, vivid: false) : images;
                Dictionary<int, BitmapSource> processed = vivid ? images : BuildFrames(source, cutoff, smallCutoff, padding, vivid: true);
                WritePreview(preview, baseline, processed);
                Console.WriteLine($"[ OK ] preview {preview}");
            }

            if (siteAssets != null)
            {
                WriteSiteAssets(siteAssets, source, cutoff, padding, vivid, images);
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine("[ FAIL ] " + ex.Message);
            return 1;
        }
    }

    /// <summary>全サイズのフレームを作る (32 px 以下はにじみのしきい値を上げて輪郭をシャープにする)。</summary>
    private static Dictionary<int, BitmapSource> BuildFrames(string source, byte cutoff, byte smallCutoff, double padding, bool vivid)
    {
        BitmapSource symbol = LoadTransparentSymbol(source, cutoff, padding, vivid, out int side);
        var frames = new Dictionary<int, BitmapSource>(s_sizes.Length);
        for (int i = 0; i < s_sizes.Length; i++)
        {
            int size = s_sizes[i];
            BitmapSource frame = ResizeProgressive(symbol, side, size);
            if (size <= SmallSizeLimit)
            {
                frame = ApplyAlphaCutoff(frame, smallCutoff);
            }

            frames[size] = frame;
        }

        return frames;
    }

    /// <summary>元画像を読み、背景プレートとにじみを透明にして、シンボルを中央に置いた正方形 (余白 padding) の画像を返す。</summary>
    private static BitmapSource LoadTransparentSymbol(string path, byte cutoff, double padding, bool vivid, out int side)
    {
        BitmapSource decoded;
        using (FileStream stream = File.OpenRead(path))
        {
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            decoded = decoder.Frames[0];
        }

        // 非乗算済み BGRA でアルファを直接扱う。
        var bgra = new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
        int width = bgra.PixelWidth;
        int height = bgra.PixelHeight;
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);

        int removed = RemoveBackgroundPlate(pixels, width, height);
        if (removed > 0)
        {
            Console.WriteLine($"[ INFO ] background plate removed ({removed} px)");
        }

        if (vivid)
        {
            VividFilter.Apply(pixels, width, height);
        }

        // にじみの除去と外接矩形。透明画素は RGB も 0 にする (縮小時に縁へ色が混ざらないように)。
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * stride) + (x * 4);
                if (pixels[o + 3] < cutoff)
                {
                    pixels[o] = pixels[o + 1] = pixels[o + 2] = pixels[o + 3] = 0;
                    continue;
                }

                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }

        if (maxX < 0)
        {
            throw new InvalidOperationException("source has no visible pixels after the alpha cutoff");
        }

        BitmapSource cleaned = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        cleaned.Freeze();

        int boxWidth = maxX - minX + 1;
        int boxHeight = maxY - minY + 1;
        side = (int)Math.Ceiling(Math.Max(boxWidth, boxHeight) * (1.0 + (2.0 * padding)));
        double offsetX = ((side - boxWidth) / 2.0) - minX;
        double offsetY = ((side - boxHeight) / 2.0) - minY;

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (DrawingContext dc = visual.RenderOpen())
        {
            // 背景は描かない: RenderTargetBitmap の初期値は Colors.Transparent (RGBA 0,0,0,0)。
            dc.DrawImage(cleaned, new Rect(offsetX, offsetY, width, height));
        }

        var square = new RenderTargetBitmap(side, side, 96, 96, PixelFormats.Pbgra32);
        square.Render(visual);
        square.Freeze();
        return square;
    }

    /// <summary>
    /// 外周の画素の大半が不透明なら背景プレートがあるとみなし、外周から色の近い画素を塗りつぶして透明にする。
    /// 透明な外周 (既に背景透過済み) なら何もしない。戻り値は透明にした画素数。
    /// </summary>
    private static int RemoveBackgroundPlate(byte[] pixels, int width, int height)
    {
        int stride = width * 4;
        int opaqueBorder = 0;
        int borderCount = 0;
        long sumB = 0, sumG = 0, sumR = 0;
        for (int x = 0; x < width; x++)
        {
            CountBorder(x, 0);
            CountBorder(x, height - 1);
        }

        for (int y = 1; y < height - 1; y++)
        {
            CountBorder(0, y);
            CountBorder(width - 1, y);
        }

        if (borderCount == 0 || opaqueBorder < borderCount * 3 / 4)
        {
            return 0;
        }

        int plateB = (int)(sumB / opaqueBorder);
        int plateG = (int)(sumG / opaqueBorder);
        int plateR = (int)(sumR / opaqueBorder);
        bool[] visited = new bool[width * height];
        var stack = new Stack<int>(4096);
        for (int x = 0; x < width; x++)
        {
            stack.Push(x);
            stack.Push(((height - 1) * width) + x);
        }

        for (int y = 0; y < height; y++)
        {
            stack.Push(y * width);
            stack.Push((y * width) + width - 1);
        }

        int removed = 0;
        while (stack.Count > 0)
        {
            int index = stack.Pop();
            if (visited[index])
            {
                continue;
            }

            visited[index] = true;
            int o = index * 4;
            int distance = Math.Abs(pixels[o] - plateB) + Math.Abs(pixels[o + 1] - plateG) + Math.Abs(pixels[o + 2] - plateR);
            if (pixels[o + 3] != 0 && distance > BackgroundTolerance)
            {
                continue;
            }

            pixels[o] = pixels[o + 1] = pixels[o + 2] = pixels[o + 3] = 0;
            removed++;
            int x = index % width;
            int y = index / width;
            if (x > 0) stack.Push(index - 1);
            if (x < width - 1) stack.Push(index + 1);
            if (y > 0) stack.Push(index - width);
            if (y < height - 1) stack.Push(index + width);
        }

        return removed;

        void CountBorder(int x, int y)
        {
            int o = (y * stride) + (x * 4);
            borderCount++;
            if (pixels[o + 3] >= OpaqueBorderAlpha)
            {
                opaqueBorder++;
                sumB += pixels[o];
                sumG += pixels[o + 1];
                sumR += pixels[o + 2];
            }
        }
    }

    /// <summary>半分ずつ縮小してから目的のサイズへ描く (一度に大きく縮めるより細部が潰れにくい)。背景は常に透明。</summary>
    private static BitmapSource ResizeProgressive(BitmapSource source, int sourceSide, int size)
    {
        BitmapSource current = source;
        int currentSide = sourceSide;
        while (currentSide / 2 >= size * 2)
        {
            currentSide /= 2;
            current = Resize(current, currentSide);
        }

        return Resize(current, size);
    }

    private static BitmapSource Resize(BitmapSource source, int size)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(source, new Rect(0, 0, size, size));
        }

        var target = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    /// <summary>小さいサイズの輪郭をシャープにする: しきい値未満のアルファの画素を完全透明にする。</summary>
    private static BitmapSource ApplyAlphaCutoff(BitmapSource source, byte cutoff)
    {
        var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = bgra.PixelWidth * 4;
        byte[] pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);
        for (int o = 0; o < pixels.Length; o += 4)
        {
            if (pixels[o + 3] < cutoff)
            {
                pixels[o] = pixels[o + 1] = pixels[o + 2] = pixels[o + 3] = 0;
            }
        }

        BitmapSource result = BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    /// <summary>
    /// 比較画像: 上段 = 暗い背景 (#202020、Windows のダーク デスクトップ相当)、下段 = 明るい背景 (#F3F3F3)。
    /// 各段の左半分に通常の処理、右半分に --vivid の処理を 256 / 48 / 32 / 16 px で並べる (縮小した見え方をそのまま比べられるよう、
    /// 48 px 以下は 1:1 と 4 倍 (最近傍) の両方を描く)。
    /// </summary>
    private static void WritePreview(string path, Dictionary<int, BitmapSource> baseline, Dictionary<int, BitmapSource> vivid)
    {
        int[] sizes = { 256, 48, 32, 16 };
        const int Gap = 24;
        const int Zoom = 4;
        const int LabelHeight = 28;
        int groupWidth = 256 + Gap;
        for (int i = 1; i < sizes.Length; i++)
        {
            groupWidth += Math.Max(sizes[i] * Zoom, 48) + Gap;
        }

        int rowHeight = LabelHeight + 256 + Gap;
        int width = (groupWidth * 2) + (Gap * 3);
        int height = (rowHeight * 2) + Gap;
        var typeface = new Typeface(new FontFamily("Yu Gothic UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (DrawingContext dc = visual.RenderOpen())
        {
            Color[] backgrounds = { Color.FromRgb(0x20, 0x20, 0x20), Color.FromRgb(0xF3, 0xF3, 0xF3) };
            for (int row = 0; row < 2; row++)
            {
                double top = row * rowHeight;
                var background = new SolidColorBrush(backgrounds[row]);
                background.Freeze();
                dc.DrawRectangle(background, null, new Rect(0, top, width, rowHeight + (row == 1 ? Gap : 0)));
                Brush ink = row == 0 ? Brushes.Gainsboro : Brushes.DimGray;
                for (int group = 0; group < 2; group++)
                {
                    Dictionary<int, BitmapSource> frames = group == 0 ? baseline : vivid;
                    double left = Gap + (group * (groupWidth + Gap));
                    string title = group == 0 ? "現在 (通常の処理)" : "くっきり版 (--vivid)";
                    var text = new FormattedText(title, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight, typeface, 15, ink, 1.0);
                    dc.DrawText(text, new Point(left, top + 6));
                    double x = left;
                    for (int i = 0; i < sizes.Length; i++)
                    {
                        int size = sizes[i];
                        BitmapSource frame = frames[size];
                        double y = top + LabelHeight;
                        if (size >= 256)
                        {
                            dc.DrawImage(frame, new Rect(x, y, size, size));
                            x += size + Gap;
                            continue;
                        }

                        // 1:1 (実際の見え方) と、その下に 4 倍 (最近傍) の拡大。
                        dc.DrawImage(frame, new Rect(x, y, size, size));
                        dc.DrawImage(frame, new Rect(x, y + size + 8, size * Zoom, size * Zoom));
                        var label = new FormattedText(size.ToString(CultureInfo.InvariantCulture) + " px", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 12, ink, 1.0);
                        dc.DrawText(label, new Point(x + size + 6, y));
                        x += Math.Max(size * Zoom, 48) + Gap;
                    }
                }
            }
        }

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>
    /// ダウンロードサイトのアイコン (website/assets) を ICO と同じ処理で書く:
    /// icon-1024.png / icon-512.png (背景透過)、favicon-64.png / favicon-32.png (ICO の 64 / 32 px のフレームそのまま)、
    /// apple-touch-icon.png (180 px。iOS は透過部分を黒で塗るため、黒地に余白 15 px で不透明にしたもの)。
    /// </summary>
    private static void WriteSiteAssets(string directory, string source, byte cutoff, double padding, bool vivid, Dictionary<int, BitmapSource> frames)
    {
        Directory.CreateDirectory(directory);
        BitmapSource symbol = LoadTransparentSymbol(source, cutoff, padding, vivid, out int side);
        WritePng(Path.Combine(directory, "icon-1024.png"), ResizeProgressive(symbol, side, 1024));
        WritePng(Path.Combine(directory, "icon-512.png"), ResizeProgressive(symbol, side, 512));
        WritePng(Path.Combine(directory, "favicon-64.png"), frames[64]);
        WritePng(Path.Combine(directory, "favicon-32.png"), frames[32]);

        const int TouchSize = 180;
        const int TouchMargin = 15;
        BitmapSource inner = ResizeProgressive(symbol, side, TouchSize - (TouchMargin * 2));
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, TouchSize, TouchSize));
            dc.DrawImage(inner, new Rect(TouchMargin, TouchMargin, TouchSize - (TouchMargin * 2), TouchSize - (TouchMargin * 2)));
        }

        var touch = new RenderTargetBitmap(TouchSize, TouchSize, 96, 96, PixelFormats.Pbgra32);
        touch.Render(visual);
        touch.Freeze();
        WritePng(Path.Combine(directory, "apple-touch-icon.png"), touch);
    }

    private static void WritePng(string path, BitmapSource image)
    {
        byte[] png = EncodePng(image);
        File.WriteAllBytes(path, png);
        Console.WriteLine($"[ OK ] {Path.GetFileName(path)}  {image.PixelWidth} px  {png.Length} bytes");
    }

    private static byte CornerAlpha(BitmapSource frame)
    {
        var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        byte[] pixel = new byte[4];
        bgra.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        return pixel[3];
    }

    private static byte[] EncodePng(BitmapSource frame)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>ICO (ICONDIR + ICONDIRENTRY x n + PNG 本体) を一時ファイルへ書いてから置き換える。</summary>
    private static void WriteIco(string path, List<(int Size, byte[] Png)> frames)
    {
        string temp = path + ".tmp";
        using (FileStream stream = File.Create(temp))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)frames.Count);
            int offset = 6 + (16 * frames.Count);
            foreach ((int size, byte[] png) in frames)
            {
                writer.Write((byte)(size >= 256 ? 0 : size));
                writer.Write((byte)(size >= 256 ? 0 : size));
                writer.Write((byte)0);
                writer.Write((byte)0);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write(png.Length);
                writer.Write(offset);
                offset += png.Length;
            }

            foreach ((_, byte[] png) in frames)
            {
                writer.Write(png);
            }
        }

        File.Move(temp, path, overwrite: true);
    }
}
