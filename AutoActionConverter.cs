using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace _1210M14R10;

/// <summary>ドロップ・オートアクション (万能変換炉) の種類。</summary>
internal enum AutoActionKind
{
    /// <summary>四隅の色を背景とみなし、外周からつながる単色 / 白の背景を透明にした PNG。</summary>
    RemoveBackground,
    /// <summary>長辺 1920 px 以下に縮小し、品質 82 の JPEG に (Web / 共有向け)。</summary>
    ShrinkJpeg,
    /// <summary>PNG へ変換 (透明を保つ)。</summary>
    ToPng,
    /// <summary>JPEG へ変換 (透明は白で埋める。品質 90)。</summary>
    ToJpeg,
    /// <summary>ファイル / フォルダをまとめて 1 つの ZIP に。</summary>
    Zip,
}

/// <summary>変換の結果。成功なら Outputs に出来上がったファイル (データフォルダの auto_actions の中)、失敗 / 対象なしなら理由。</summary>
internal sealed record AutoActionResult(bool Ok, IReadOnlyList<string> Outputs, string Detail);

/// <summary>
/// ドロップ・オートアクション (万能変換炉) の変換本体。外部プロセスや追加のライブラリは使わず、
/// .NET 標準の WIC (System.Windows.Media.Imaging) と System.IO.Compression だけで行う。スレッドプールから呼ぶ。
/// - 元のファイルは読むだけで、上書きもロックもしない (FileShare.ReadWrite | FileShare.Delete で開き、デコードは OnLoad で読み切ってすぐ閉じる)。
/// - 出力はデータフォルダの auto_actions に、まず一時ファイル (.part) へ書いて Flush(true) + Dispose まで終えてから最終の名前へ移す。
///   呼び出し側はこの後にだけ THROW DECK へ装填するため、送信中に書き途中のファイル (0 バイト / ロック / SHA-256 不一致) を読むことがない。
/// </summary>
internal static class AutoActionConverter
{
    public const string FolderName = "auto_actions";
    private const int MaxLongSide = 1920;
    private const int ShrinkJpegQuality = 82;
    private const int ConvertJpegQuality = 90;
    /// <summary>背景とみなす色の差 (RGB のユークリッド距離)。これより近い色は透明に、2 倍までは距離に応じて半透明にする。</summary>
    private const double BackgroundTolerance = 34.0;
    /// <summary>背景の透過で扱う画素数の上限 (約 4000 万画素。作業用の配列でメモリを使い切らないため)。</summary>
    private const long MaxPixels = 40_000_000;

    private static readonly HashSet<string> s_imageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jpe", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif", ".jxr", ".wdp", ".ico",
    };

    /// <summary>出力先 (データフォルダの auto_actions)。</summary>
    public static string OutputDirectory => Path.Combine(AppPaths.DataDirectory, FolderName);

    /// <summary>拡張子から画像らしいか (WIC で読めるかは変換時に確かめる)。</summary>
    public static bool IsImagePath(string path) => File.Exists(path) && s_imageExtensions.Contains(Path.GetExtension(path));

    /// <summary>種類に応じて変換する。画像の変換は画像ファイルごとに 1 つずつ出力し、画像以外は飛ばす。</summary>
    public static AutoActionResult Run(AutoActionKind kind, IReadOnlyList<string> paths, CancellationToken token)
    {
        Directory.CreateDirectory(OutputDirectory);
        if (kind == AutoActionKind.Zip)
        {
            return ZipItems(paths, token);
        }

        var outputs = new List<string>();
        var failures = new List<string>();
        int images = 0;
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!IsImagePath(path))
            {
                continue;
            }

            images++;
            try
            {
                string converted = ConvertImage(kind, path);
                if (MarkOfTheWeb.IsApplied(path))
                {
                    MarkOfTheWeb.Apply(converted);
                }
                outputs.Add(converted);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException or OverflowException or OutOfMemoryException)
            {
                failures.Add(Path.GetFileName(path) + ": " + ex.Message);
            }
        }

        if (images == 0)
        {
            return new AutoActionResult(false, outputs, "画像ファイルがありません (png / jpg / bmp / gif / tiff / webp など)");
        }

        if (outputs.Count == 0)
        {
            return new AutoActionResult(false, outputs, "変換できませんでした (" + string.Join(" / ", failures) + ")");
        }

        string detail = outputs.Count.ToString(CultureInfo.InvariantCulture) + " 件を変換" +
                        (failures.Count > 0 ? " (失敗 " + failures.Count.ToString(CultureInfo.InvariantCulture) + " 件: " + string.Join(" / ", failures) + ")" : "");
        return new AutoActionResult(true, outputs, detail);
    }

    /// <summary>クリップボードの画像 (UI スレッドで取り出して Freeze 済み) を PNG に書き出す。</summary>
    public static AutoActionResult SaveClipboardImage(BitmapSource image)
    {
        Directory.CreateDirectory(OutputDirectory);
        string output = WriteAtomically("clipboard", ".png", stream => EncodePng(image, stream));
        return new AutoActionResult(true, new[] { output }, "クリップボードの画像を PNG に");
    }

    /// <summary>クリップボードのテキストを UTF-8 (BOM なし) の .txt に書き出す。</summary>
    public static AutoActionResult SaveClipboardText(string text)
    {
        Directory.CreateDirectory(OutputDirectory);
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        string output = WriteAtomically("clipboard", ".txt", stream => stream.Write(bytes, 0, bytes.Length));
        return new AutoActionResult(true, new[] { output }, "クリップボードのテキストを .txt に");
    }

    /// <summary>起動時に 1 回: auto_actions の中で 24 時間より古い出力を消す (使用中で消せないものは残す)。</summary>
    public static int PurgeOldOutputs(TimeSpan maxAge) => PurgeOldFiles(OutputDirectory, maxAge);

    /// <summary>directory の直下で maxAge より古いファイルを消す (使用中で消せないものは残す)。消した数を返す。</summary>
    public static int PurgeOldFiles(string directory, TimeSpan maxAge)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        int removed = 0;
        DateTime limit = DateTime.UtcNow - maxAge;
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < limit)
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 送信中などで使われている: 次の起動で消す。
            }
        }

        return removed;
    }

    // ==================================================================
    // 画像
    // ==================================================================

    private static string ConvertImage(AutoActionKind kind, string path)
    {
        BitmapSource source = LoadImage(path);
        string stem = Path.GetFileNameWithoutExtension(path);
        switch (kind)
        {
            case AutoActionKind.RemoveBackground:
            {
                BitmapSource transparent = RemoveBackground(source);
                return WriteAtomically(stem + "_transparent", ".png", stream => EncodePng(transparent, stream));
            }

            case AutoActionKind.ShrinkJpeg:
            {
                BitmapSource resized = FitLongSide(source, MaxLongSide);
                BitmapSource flattened = FlattenOnWhite(resized);
                string suffix = Math.Max(source.PixelWidth, source.PixelHeight) > MaxLongSide ? "_" + MaxLongSide.ToString(CultureInfo.InvariantCulture) : "_web";
                return WriteAtomically(stem + suffix, ".jpg", stream => EncodeJpeg(flattened, ShrinkJpegQuality, stream));
            }

            case AutoActionKind.ToPng:
                return WriteAtomically(stem, ".png", stream => EncodePng(source, stream));
            case AutoActionKind.ToJpeg:
            {
                BitmapSource flattened = FlattenOnWhite(source);
                return WriteAtomically(stem, ".jpg", stream => EncodeJpeg(flattened, ConvertJpegQuality, stream));
            }

            default:
                throw new InvalidOperationException("unsupported image action " + kind);
        }
    }

    /// <summary>元のファイルをロックせずに読み、最初のフレームを Bgra32 で返す (Freeze 済み。読み切ってからファイルを閉じる)。</summary>
    private static BitmapSource LoadImage(string path)
    {
        BitmapSource frame;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                throw new FileFormatException("no image frame");
            }

            frame = decoder.Frames[0];
        }

        BitmapSource bgra = frame.Format == PixelFormats.Bgra32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        if ((long)bgra.PixelWidth * bgra.PixelHeight > MaxPixels)
        {
            throw new OverflowException("image too large (" + bgra.PixelWidth.ToString(CultureInfo.InvariantCulture) + " x " + bgra.PixelHeight.ToString(CultureInfo.InvariantCulture) + ")");
        }

        // 変換のたびに読み直さないよう、画素をメモリへ写した BitmapSource にしておく。
        int stride = bgra.PixelWidth * 4;
        byte[] pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);
        BitmapSource copy = BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        copy.Freeze();
        return copy;
    }

    /// <summary>
    /// スマート背景透過: 四隅の色を見て背景色を決め (四隅がそろっていなければ、最も多くの隅に近い色)、外周から背景色に近い画素で
    /// つながっている部分だけを透明にする (被写体の中の同じ色は残す)。境目は色の近さに応じて半透明にしてなめらかにする。
    /// </summary>
    private static BitmapSource RemoveBackground(BitmapSource source)
    {
        int width = source.PixelWidth;
        int height = source.PixelHeight;
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        source.CopyPixels(pixels, stride, 0);
        int[] corners = { 0, (width - 1) * 4, (height - 1) * stride, ((height - 1) * stride) + ((width - 1) * 4) };
        int reference = PickBackgroundCorner(pixels, corners);
        byte bgB = pixels[reference];
        byte bgG = pixels[reference + 1];
        byte bgR = pixels[reference + 2];

        var visited = new bool[width * height];
        var queue = new int[width * height];
        int head = 0;
        int tail = 0;
        for (int x = 0; x < width; x++)
        {
            Enqueue(x, 0);
            Enqueue(x, height - 1);
        }

        for (int y = 0; y < height; y++)
        {
            Enqueue(0, y);
            Enqueue(width - 1, y);
        }

        while (head < tail)
        {
            int index = queue[head++];
            int x = index % width;
            int y = index / width;
            int offset = index * 4;
            double distance = ColorDistance(pixels, offset, bgB, bgG, bgR);
            if (distance > BackgroundTolerance * 2.0)
            {
                continue;
            }

            // 近い色は透明、許容の 2 倍までは距離に応じて半透明 (縁取りの残りを目立たせない)。
            double keep = distance <= BackgroundTolerance ? 0.0 : (distance - BackgroundTolerance) / BackgroundTolerance;
            pixels[offset + 3] = (byte)Math.Min(pixels[offset + 3], Math.Round(pixels[offset + 3] * keep));
            if (distance > BackgroundTolerance)
            {
                // 半透明の境目から先へは広げない。
                continue;
            }

            if (x > 0)
            {
                Enqueue(x - 1, y);
            }

            if (x < width - 1)
            {
                Enqueue(x + 1, y);
            }

            if (y > 0)
            {
                Enqueue(x, y - 1);
            }

            if (y < height - 1)
            {
                Enqueue(x, y + 1);
            }
        }

        BitmapSource result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;

        void Enqueue(int x, int y)
        {
            int index = (y * width) + x;
            if (!visited[index])
            {
                visited[index] = true;
                queue[tail++] = index;
            }
        }
    }

    /// <summary>四隅のうち、ほかの隅と近い色の数が最も多い隅 (同数なら左上) の画素の位置。</summary>
    private static int PickBackgroundCorner(byte[] pixels, int[] corners)
    {
        int best = corners[0];
        int bestVotes = -1;
        for (int i = 0; i < corners.Length; i++)
        {
            int votes = 0;
            for (int j = 0; j < corners.Length; j++)
            {
                if (ColorDistance(pixels, corners[j], pixels[corners[i]], pixels[corners[i] + 1], pixels[corners[i] + 2]) <= BackgroundTolerance)
                {
                    votes++;
                }
            }

            if (votes > bestVotes)
            {
                bestVotes = votes;
                best = corners[i];
            }
        }

        return best;
    }

    private static double ColorDistance(byte[] pixels, int offset, byte b, byte g, byte r)
    {
        double db = pixels[offset] - b;
        double dg = pixels[offset + 1] - g;
        double dr = pixels[offset + 2] - r;
        return Math.Sqrt((db * db) + (dg * dg) + (dr * dr));
    }

    /// <summary>長辺が maxSide を超える時だけ縦横比を保って縮める (超えなければそのまま)。</summary>
    private static BitmapSource FitLongSide(BitmapSource source, int maxSide)
    {
        int longSide = Math.Max(source.PixelWidth, source.PixelHeight);
        if (longSide <= maxSide)
        {
            return source;
        }

        double scale = (double)maxSide / longSide;
        var transform = new ScaleTransform(scale, scale);
        transform.Freeze();
        var resized = new TransformedBitmap(source, transform);
        resized.Freeze();
        return resized;
    }

    /// <summary>透明な部分を白の上に重ねて、透明のない Bgr24 にする (JPEG は透明を持てないため)。</summary>
    private static BitmapSource FlattenOnWhite(BitmapSource source)
    {
        BitmapSource bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int width = bgra.PixelWidth;
        int height = bgra.PixelHeight;
        int srcStride = width * 4;
        byte[] src = new byte[srcStride * height];
        bgra.CopyPixels(src, srcStride, 0);
        int dstStride = ((width * 3) + 3) & ~3;
        byte[] dst = new byte[dstStride * height];
        for (int y = 0; y < height; y++)
        {
            int s = y * srcStride;
            int d = y * dstStride;
            for (int x = 0; x < width; x++, s += 4, d += 3)
            {
                int alpha = src[s + 3];
                int white = 255 * (255 - alpha);
                dst[d] = (byte)(((src[s] * alpha) + white) / 255);
                dst[d + 1] = (byte)(((src[s + 1] * alpha) + white) / 255);
                dst[d + 2] = (byte)(((src[s + 2] * alpha) + white) / 255);
            }
        }

        BitmapSource result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, dst, dstStride);
        result.Freeze();
        return result;
    }

    private static void EncodePng(BitmapSource image, Stream stream)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(stream);
    }

    private static void EncodeJpeg(BitmapSource image, int quality, Stream stream)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(stream);
    }

    // ==================================================================
    // ZIP
    // ==================================================================

    /// <summary>ファイル / フォルダ (中身を再帰的に) を 1 つの ZIP にまとめる。元のファイルはロックせずに読む。</summary>
    private static AutoActionResult ZipItems(IReadOnlyList<string> paths, CancellationToken token)
    {
        int files = 0;
        bool anyMotw = false;
        string output = WriteAtomically("bundle_" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture), ".zip", stream =>
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(path))
                {
                    if (!anyMotw && MarkOfTheWeb.IsApplied(path)) anyMotw = true;
                    AddFile(archive, path, UniqueEntryName(used, Path.GetFileName(path)));
                    files++;
                }
                else if (Directory.Exists(path))
                {
                    string root = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                    foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!anyMotw && MarkOfTheWeb.IsApplied(file)) anyMotw = true;
                        string relative = Path.GetRelativePath(path, file).Replace('\\', '/');
                        AddFile(archive, file, UniqueEntryName(used, root + "/" + relative));
                        files++;
                    }
                }
            }
        });

        if (files == 0)
        {
            TryDelete(output);
            return new AutoActionResult(false, Array.Empty<string>(), "ZIP にするファイルがありません");
        }

        if (anyMotw)
        {
            MarkOfTheWeb.Apply(output);
        }

        return new AutoActionResult(true, new[] { output }, files.ToString(CultureInfo.InvariantCulture) + " ファイルを ZIP に");
    }

    private static void AddFile(ZipArchive archive, string path, string entryName)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = ClampZipTime(File.GetLastWriteTime(path));
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        using Stream target = entry.Open();
        source.CopyTo(target, 1 << 16);
    }

    private static string UniqueEntryName(HashSet<string> used, string name)
    {
        if (used.Add(name))
        {
            return name;
        }

        string directory = name.Contains('/') ? name[..(name.LastIndexOf('/') + 1)] : "";
        string file = name[directory.Length..];
        string stem = Path.GetFileNameWithoutExtension(file);
        string extension = Path.GetExtension(file);
        for (int i = 1; ; i++)
        {
            string candidate = directory + stem + " (" + i.ToString(CultureInfo.InvariantCulture) + ")" + extension;
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static DateTimeOffset ClampZipTime(DateTime local)
    {
        // ZIP (DOS 日時) で表現できる範囲は 1980 - 2107 年。
        if (local.Year < 1980)
        {
            local = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Local);
        }
        else if (local.Year > 2107)
        {
            local = new DateTime(2107, 12, 31, 0, 0, 0, DateTimeKind.Local);
        }

        return new DateTimeOffset(local);
    }

    // ==================================================================
    // 書き出し
    // ==================================================================

    /// <summary>
    /// auto_actions に一時ファイル (.part) を作って write で書き、Flush(true) と Dispose を終えてから最終の名前へ移す。
    /// 最終の名前は「名前_時刻.拡張子」(重なれば (1), (2) ...)。失敗したら一時ファイルを消して例外をそのまま返す。
    /// </summary>
    private static string WriteAtomically(string stem, string extension, Action<Stream> write) =>
        WriteAtomically(OutputDirectory, stem, extension, write);

    /// <summary>
    /// directory (作成済みであること) に一時ファイル (.part) を作って write で書き、Flush(true) と Dispose を終えてから
    /// 「stem_時刻.拡張子」へ移す (スクショ即装填も使う)。
    /// </summary>
    public static string WriteAtomically(string directory, string stem, string extension, Action<Stream> write)
    {
        string safeStem = SanitizeStem(stem);
        string temp = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }

            // 同秒内の並列書き込み競合 (TOCTOU) に備え、リトライループで overwrite: false 移動する。
            string baseName = safeStem + "_" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
            for (int attempt = 0; attempt < 32; attempt++)
            {
                string final = UniqueOutputPath(directory, baseName, extension);
                try
                {
                    File.Move(temp, final, overwrite: false);
                    return final;
                }
                catch (IOException) when (File.Exists(final) && attempt < 31)
                {
                    // 別スレッドが先に同名ファイルを作成した場合は次の連番で再試行する。
                }
            }

            string fallback = Path.Combine(directory, baseName + "_" + Guid.NewGuid().ToString("N")[..8] + extension);
            File.Move(temp, fallback, overwrite: false);
            return fallback;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static string UniqueOutputPath(string directory, string stem, string extension)
    {
        string candidate = Path.Combine(directory, stem + extension);
        for (int i = 1; File.Exists(candidate); i++)
        {
            candidate = Path.Combine(directory, stem + " (" + i.ToString(CultureInfo.InvariantCulture) + ")" + extension);
        }

        return candidate;
    }

    private static string SanitizeStem(string stem)
    {
        var builder = new StringBuilder(stem.Length);
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (char c in stem)
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        string result = builder.ToString().Trim();
        if (result.Length == 0)
        {
            return "item";
        }

        // V-11: Windows の予約デバイス名 (CON / NUL / COM1 等) は先頭に _ を付ける。
        return AppPaths.ProtectReservedDeviceName(result.Length > 80 ? result[..80] : result);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 残った一時ファイルは次の起動の掃除で消える。
        }
    }
}
