using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace _1210M14R10;

/// <summary>
/// 送信時の自動 ZIP 化判定と、受信した ZIP ファイルの安全な展開処理を提供する。
/// - フォルダを含む場合や多数のファイル、または圧縮効果が高いファイルは自動で ZIP にまとめる。
/// - すでに圧縮済みの画像・動画・PDF・Office 文書や小ファイル、少数の圧縮不要ファイル群はそのまま送る。
/// - 解凍時は Zip Slip 対策・空き容量確認・Mark of the Web 付与を .NET 標準 API のみで行う (外部プロセス不使用)。
/// </summary>
internal static class SmartZipPolicy
{
    /// <summary>単一ファイルを自動 ZIP 対象とする最小サイズ (256 KiB)。小さいファイルは展開の手間が勝るためそのまま送る。</summary>
    public const long MinAutoZipFileBytes = 256L * 1024;

    /// <summary>複数ファイルのみを送る時、この件数以上なら受信側が散らからないよう 1 つの ZIP にまとめる。</summary>
    public const int MultiFileAutoZipThreshold = 4;

    /// <summary>未知の拡張子で圧縮効果を試算する際に読み取る先頭バイト数 (64 KiB)。</summary>
    public const int SampleBytes = 64 * 1024;

    /// <summary>試し圧縮で自動 ZIP を選ぶ圧縮率の上限 (0.80 = 20% 以上縮む場合のみ ZIP 化)。</summary>
    public const double CompressibleRatioThreshold = 0.80;

    /// <summary>1 回の解凍で展開を許可する最大エントリ数 (Zip Bomb 対策)。</summary>
    public const int MaxExtractEntries = 20_000;

    /// <summary>1 回の解凍で展開を許可する最大合計サイズ (4 GiB)。</summary>
    public const long MaxExtractTotalBytes = 4L * 1024 * 1024 * 1024;

    private const int CopyBufferSize = 65536;

    /// <summary>すでに圧縮済みで ZIP 化してもほぼ縮まない拡張子。</summary>
    private static readonly HashSet<string> s_incompressibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // アーカイブ
        ".zip", ".7z", ".rar", ".gz", ".bz2", ".xz", ".zst", ".lz4", ".cab", ".nupkg", ".apk", ".jar", ".whl", ".epub", ".xpi",
        // 画像 (圧縮済み)
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".heic", ".heif", ".jxl",
        // 動画・音声 (圧縮済み)
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".mpeg", ".mpg",
        ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".flac", ".wma",
        // 文書 (内部が ZIP / 圧縮済み)
        ".pdf", ".docx", ".xlsx", ".pptx", ".docm", ".xlsm", ".pptm", ".odt", ".ods", ".odp",
        // インストーラー / 仮想ディスク等
        ".msi", ".msix", ".appx", ".appxbundle", ".msixbundle", ".dmg", ".iso",
    };

    /// <summary>圧縮効果が高いと分かっている拡張子 (MinAutoZipFileBytes 以上なら即 ZIP 化)。</summary>
    private static readonly HashSet<string> s_compressibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // テキスト・ログ・データ
        ".txt", ".log", ".csv", ".tsv", ".json", ".jsonl", ".ndjson", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf",
        ".md", ".markdown", ".rst", ".rtf", ".sql", ".svg", ".html", ".htm", ".css", ".scss", ".less",
        // ソースコード
        ".cs", ".vb", ".fs", ".c", ".h", ".cpp", ".hpp", ".cc", ".java", ".kt", ".py", ".js", ".ts", ".jsx", ".tsx",
        ".go", ".rs", ".rb", ".php", ".swift", ".sh", ".ps1", ".bat", ".cmd", ".xaml", ".csproj", ".sln",
        // 非圧縮メディア・CAD・旧 Office
        ".bmp", ".wav", ".aiff", ".tif", ".tiff", ".psd", ".ai", ".obj", ".stl", ".ply", ".dae", ".doc", ".xls", ".ppt",
    };

    /// <summary>自動 ZIP 判定の結果。</summary>
    internal readonly record struct ZipDecision(bool ShouldZip, string Reason, string SuggestedZipName);

    /// <summary>ZIP 解凍の結果。</summary>
    internal readonly record struct ZipExtractResult(string OutputDirectory, int ExtractedFiles, int SkippedEntries);

    /// <summary>
    /// 指定された送信項目を自動で ZIP 化して送るべきか判定する。
    /// </summary>
    public static ZipDecision Decide(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0)
        {
            return new ZipDecision(false, "empty", "");
        }

        // フォルダが 1 つでも含まれていれば構造維持のため必ず ZIP 化する。
        int folderCount = 0;
        int fileCount = 0;
        string? singleFolderPath = null;
        string? singleFilePath = null;
        for (int i = 0; i < paths.Count; i++)
        {
            string p = paths[i];
            if (Directory.Exists(p))
            {
                folderCount++;
                singleFolderPath = p;
            }
            else if (File.Exists(p))
            {
                fileCount++;
                singleFilePath = p;
            }
        }

        if (folderCount == 0 && fileCount == 0)
        {
            return new ZipDecision(false, "missing", "");
        }

        if (folderCount > 0)
        {
            string zipName = (folderCount == 1 && fileCount == 0 && singleFolderPath != null)
                ? BuildFolderZipName(singleFolderPath)
                : BuildBundleZipName(folderCount + fileCount);
            return new ZipDecision(true, "folder", zipName);
        }

        // ここからはファイルのみ。
        if (fileCount == 1 && singleFilePath != null)
        {
            bool compress = ShouldCompressSingleFile(singleFilePath, out string reason);
            string zipName = compress ? BuildSingleFileZipName(singleFilePath) : "";
            return new ZipDecision(compress, reason, zipName);
        }

        // 複数ファイル: 件数が多い場合は 1 つにまとめる。
        if (fileCount >= MultiFileAutoZipThreshold)
        {
            return new ZipDecision(true, "multi-file-count", BuildBundleZipName(fileCount));
        }

        // 2 - 3 件のファイル: いずれかに圧縮効果があればまとめて ZIP 化、すべて圧縮不要なら個別送信する。
        for (int i = 0; i < paths.Count; i++)
        {
            string p = paths[i];
            if (File.Exists(p) && ShouldCompressSingleFile(p, out _))
            {
                return new ZipDecision(true, "compressible-multi", BuildBundleZipName(fileCount));
            }
        }

        return new ZipDecision(false, "direct-multi", "");
    }

    /// <summary>単一ファイルを自動 ZIP 化すべきか判定する (拡張子 + サイズ + 未知拡張子は先頭 64 KiB 試し圧縮)。</summary>
    public static bool ShouldCompressSingleFile(string filePath, out string reason)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            reason = "missing";
            return false;
        }

        string ext = info.Extension;
        if (ext.Length > 0 && s_incompressibleExtensions.Contains(ext))
        {
            reason = "already-compressed";
            return false;
        }

        if (info.Length < MinAutoZipFileBytes)
        {
            reason = "small-file";
            return false;
        }

        if (ext.Length > 0 && s_compressibleExtensions.Contains(ext))
        {
            reason = "compressible-ext";
            return true;
        }

        double ratio = MeasureSampleCompressionRatio(filePath, (int)Math.Min(SampleBytes, info.Length));
        if (ratio > 0.0 && ratio <= CompressibleRatioThreshold)
        {
            reason = "compressible-sample";
            return true;
        }

        reason = "incompressible-sample";
        return false;
    }

    /// <summary>ファイル先頭最大 sampleLength バイトを Deflate (Fastest) で試し圧縮し、圧縮率 (圧縮後 / 元) を返す。読めなければ 1.0。</summary>
    internal static double MeasureSampleCompressionRatio(string filePath, int sampleLength)
    {
        if (sampleLength <= 0)
        {
            return 1.0;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(sampleLength);
        try
        {
            int readTotal = 0;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0, FileOptions.SequentialScan))
            {
                while (readTotal < sampleLength)
                {
                    int n = fs.Read(buffer, readTotal, sampleLength - readTotal);
                    if (n <= 0)
                    {
                        break;
                    }

                    readTotal += n;
                }
            }

            if (readTotal <= 0)
            {
                return 1.0;
            }

            using var ms = new MemoryStream(readTotal);
            using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                deflate.Write(buffer, 0, readTotal);
            }

            return (double)ms.Length / readTotal;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 1.0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>ZIP ファイルを同じフォルダ配下へ安全に展開する (Zip Slip 対策・上限検証・Mark of the Web 付与)。</summary>
    public static ZipExtractResult ExtractZipSafely(
        string zipPath,
        CancellationToken cancellationToken = default,
        Action<int, int, long, long>? onProgress = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(zipPath);
        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException("ZIP file not found.", zipPath);
        }

        string parentDir = Path.GetDirectoryName(Path.GetFullPath(zipPath))
            ?? throw new InvalidOperationException("Could not resolve parent directory.");

        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxExtractEntries)
        {
            throw new InvalidDataException("ZIP 内の項目数が上限 (" + MaxExtractEntries.ToString(CultureInfo.InvariantCulture) + ") を超えています。");
        }

        long declaredTotal = 0;
        int totalFiles = 0;
        for (int i = 0; i < archive.Entries.Count; i++)
        {
            ZipArchiveEntry e = archive.Entries[i];
            if (!e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\'))
            {
                totalFiles++;
            }

            long len = e.Length;
            if (len > 0)
            {
                declaredTotal += len;
                if (declaredTotal > MaxExtractTotalBytes)
                {
                    throw new InvalidDataException("ZIP の展開サイズが大きすぎます (上限 4 GiB)。");
                }
            }
        }

        if (!P2PFileReceiver.HasFreeSpace(parentDir, declaredTotal))
        {
            throw new IOException("保存先ドライブの空き容量が不足しています。");
        }

        onProgress?.Invoke(0, totalFiles, 0, declaredTotal);

        // 全エントリが単一のトップレベル フォルダに収まっている場合は二重フォルダを避ける。
        string? singleRoot = DetectSingleRootFolder(archive);
        string desiredFolderName = singleRoot != null
            ? P2PFileReceiver.SanitizeFileName(singleRoot)
            : P2PFileReceiver.SanitizeFileName(Path.GetFileNameWithoutExtension(zipPath));
        if (string.IsNullOrWhiteSpace(desiredFolderName))
        {
            desiredFolderName = "extracted";
        }

        string outputDir = AllocateUniqueDirectory(parentDir, desiredFolderName);
        Directory.CreateDirectory(outputDir);
        string outputRootFull = Path.GetFullPath(outputDir);
        if (!outputRootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            outputRootFull += Path.DirectorySeparatorChar;
        }

        int extractedFiles = 0;
        int skippedEntries = 0;
        long writtenTotal = 0;
        long lastReportTick = Stopwatch.GetTimestamp();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            for (int i = 0; i < archive.Entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ZipArchiveEntry entry = archive.Entries[i];
                string relative = entry.FullName.Replace('\\', '/');
                if (singleRoot != null)
                {
                    // 先頭の "<singleRoot>/" を剥がして出力フォルダ直下へ配置する。
                    string prefix = singleRoot + "/";
                    if (relative.Equals(singleRoot, StringComparison.OrdinalIgnoreCase) ||
                        relative.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        relative = relative.Substring(prefix.Length);
                    }
                }

                relative = relative.TrimStart('/');
                if (relative.Length == 0)
                {
                    continue;
                }

                bool isDir = relative.EndsWith('/');
                string trimmedRelative = isDir ? relative.TrimEnd('/') : relative;
                if (trimmedRelative.Length == 0)
                {
                    continue;
                }

                // 各パス要素の不正文字・ADS (':')・予約デバイス名・親参照を検証する。
                bool invalidSegment = false;
                foreach (string segment in trimmedRelative.Split('/'))
                {
                    if (segment.Length == 0 ||
                        segment == "." ||
                        segment == ".." ||
                        segment.IndexOf(':') >= 0 ||
                        AppPaths.IsReservedDeviceName(segment))
                    {
                        invalidSegment = true;
                        break;
                    }
                }
                if (invalidSegment)
                {
                    skippedEntries++;
                    continue;
                }

                string destPath;
                try
                {
                    destPath = Path.GetFullPath(Path.Combine(outputDir, trimmedRelative.Replace('/', Path.DirectorySeparatorChar)));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    skippedEntries++;
                    continue;
                }

                // Zip Slip 防止: 展開先ルート配下以外への書き込みを遮断する。
                if (!destPath.StartsWith(outputRootFull, StringComparison.OrdinalIgnoreCase))
                {
                    skippedEntries++;
                    continue;
                }

                if (isDir)
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }

                string? destParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destParent))
                {
                    Directory.CreateDirectory(destParent);
                }

                using (Stream src = entry.Open())
                using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize))
                {
                    int read;
                    while ((read = src.Read(buffer, 0, CopyBufferSize)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writtenTotal += read;
                        if (writtenTotal > MaxExtractTotalBytes)
                        {
                            throw new InvalidDataException("ZIP の実展開サイズが上限 (4 GiB) を超えました。");
                        }

                        dst.Write(buffer, 0, read);
                        if (onProgress != null && Stopwatch.GetElapsedTime(lastReportTick).TotalMilliseconds >= 50.0)
                        {
                            lastReportTick = Stopwatch.GetTimestamp();
                            onProgress(extractedFiles, totalFiles, writtenTotal, declaredTotal);
                        }
                    }
                }

                try
                {
                    File.SetLastWriteTime(destPath, entry.LastWriteTime.LocalDateTime);
                }
                catch (Exception ex) when (ex is ArgumentOutOfRangeException or IOException or UnauthorizedAccessException)
                {
                    // タイムスタンプ復元失敗は無視して展開を継続する。
                }

                // 外部由来の ZIP から展開されたファイルにも Mark of the Web を継承する。
                MarkOfTheWeb.Apply(destPath);
                extractedFiles++;
                if (onProgress != null && (extractedFiles == totalFiles || Stopwatch.GetElapsedTime(lastReportTick).TotalMilliseconds >= 50.0))
                {
                    lastReportTick = Stopwatch.GetTimestamp();
                    onProgress(extractedFiles, totalFiles, writtenTotal, declaredTotal);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        onProgress?.Invoke(extractedFiles, totalFiles, writtenTotal, declaredTotal);
        return new ZipExtractResult(outputDir, extractedFiles, skippedEntries);
    }

    /// <summary>ZIP 内の全エントリが単一のトップレベル フォルダに収まっていればそのフォルダ名を返す。そうでなければ null。</summary>
    private static string? DetectSingleRootFolder(ZipArchive archive)
    {
        if (archive.Entries.Count == 0)
        {
            return null;
        }

        string? commonRoot = null;
        bool hasChildEntry = false;
        for (int i = 0; i < archive.Entries.Count; i++)
        {
            string normalized = archive.Entries[i].FullName.Replace('\\', '/').TrimStart('/');
            if (normalized.Length == 0)
            {
                continue;
            }

            int slash = normalized.IndexOf('/');
            if (slash <= 0)
            {
                // ルート直下にファイルがある。
                return null;
            }

            string root = normalized.Substring(0, slash);
            if (root is "." or "..")
            {
                return null;
            }

            if (commonRoot == null)
            {
                commonRoot = root;
            }
            else if (!string.Equals(commonRoot, root, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (slash < normalized.Length - 1)
            {
                hasChildEntry = true;
            }
        }

        return hasChildEntry ? commonRoot : null;
    }

    private static string AllocateUniqueDirectory(string parentDir, string baseName)
    {
        string candidate = Path.Combine(parentDir, baseName);
        if (!Directory.Exists(candidate) && !File.Exists(candidate))
        {
            return candidate;
        }

        for (int i = 1; i < 10_000; i++)
        {
            string next = Path.Combine(parentDir, baseName + " (" + i.ToString(CultureInfo.InvariantCulture) + ")");
            if (!Directory.Exists(next) && !File.Exists(next))
            {
                return next;
            }
        }

        return Path.Combine(parentDir, baseName + "_" + Guid.NewGuid().ToString("N")[..6]);
    }

    private static string BuildFolderZipName(string folderPath)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folderPath));
        return (name.Length > 0 ? name : "folder") + ".zip";
    }

    private static string BuildSingleFileZipName(string filePath)
    {
        string stem = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = Path.GetFileName(filePath);
        }

        return stem + ".zip";
    }

    private static string BuildBundleZipName(int count)
    {
        return "Xedro_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" +
               count.ToString(CultureInfo.InvariantCulture) + "items.zip";
    }
}
