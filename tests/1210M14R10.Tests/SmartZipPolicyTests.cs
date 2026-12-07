using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace _1210M14R10.Tests;

public sealed class SmartZipPolicyTests : IDisposable
{
    private readonly string _tempDir;

    public SmartZipPolicyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "1210M14R10_SmartZipTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Decide_Folder_AlwaysZips()
    {
        string folder = Path.Combine(_tempDir, "docs");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "hello");

        SmartZipPolicy.ZipDecision decision = SmartZipPolicy.Decide(new[] { folder });

        Assert.True(decision.ShouldZip);
        Assert.Equal("folder", decision.Reason);
        Assert.Equal("docs.zip", decision.SuggestedZipName);
    }

    [Fact]
    public void Decide_SmallTextFile_DoesNotZip()
    {
        string file = Path.Combine(_tempDir, "note.txt");
        File.WriteAllText(file, "small text");

        SmartZipPolicy.ZipDecision decision = SmartZipPolicy.Decide(new[] { file });

        Assert.False(decision.ShouldZip);
        Assert.Equal("small-file", decision.Reason);
    }

    [Fact]
    public void Decide_LargeTextFile_Zips()
    {
        string file = Path.Combine(_tempDir, "large.csv");
        File.WriteAllText(file, new string('A', 300 * 1024));

        SmartZipPolicy.ZipDecision decision = SmartZipPolicy.Decide(new[] { file });

        Assert.True(decision.ShouldZip);
        Assert.Equal("compressible-ext", decision.Reason);
        Assert.Equal("large.zip", decision.SuggestedZipName);
    }

    [Fact]
    public void Decide_LargeAlreadyCompressedFile_DoesNotZip()
    {
        string file = Path.Combine(_tempDir, "photo.jpg");
        File.WriteAllBytes(file, new byte[400 * 1024]);

        SmartZipPolicy.ZipDecision decision = SmartZipPolicy.Decide(new[] { file });

        Assert.False(decision.ShouldZip);
        Assert.Equal("already-compressed", decision.Reason);
    }

    [Fact]
    public void Decide_UnknownExtension_UsesSampleCompressionRatio()
    {
        string compressible = Path.Combine(_tempDir, "repeat.bin");
        File.WriteAllBytes(compressible, new byte[300 * 1024]); // すべて 0 で高圧縮率

        string incompressible = Path.Combine(_tempDir, "random.bin");
        byte[] randomBytes = new byte[300 * 1024];
        new Random(42).NextBytes(randomBytes);
        File.WriteAllBytes(incompressible, randomBytes);

        SmartZipPolicy.ZipDecision d1 = SmartZipPolicy.Decide(new[] { compressible });
        SmartZipPolicy.ZipDecision d2 = SmartZipPolicy.Decide(new[] { incompressible });

        Assert.True(d1.ShouldZip);
        Assert.Equal("compressible-sample", d1.Reason);
        Assert.False(d2.ShouldZip);
        Assert.Equal("incompressible-sample", d2.Reason);
    }

    [Fact]
    public void Decide_MultipleFiles_RespectsCountAndCompressibility()
    {
        string img1 = Path.Combine(_tempDir, "a.jpg");
        string img2 = Path.Combine(_tempDir, "b.png");
        string img3 = Path.Combine(_tempDir, "c.webp");
        string img4 = Path.Combine(_tempDir, "d.pdf");
        File.WriteAllBytes(img1, new byte[1024]);
        File.WriteAllBytes(img2, new byte[1024]);
        File.WriteAllBytes(img3, new byte[1024]);
        File.WriteAllBytes(img4, new byte[1024]);

        // 2 - 3 件の圧縮不要ファイルはそのまま送る
        SmartZipPolicy.ZipDecision twoImages = SmartZipPolicy.Decide(new[] { img1, img2 });
        Assert.False(twoImages.ShouldZip);
        Assert.Equal("direct-multi", twoImages.Reason);

        // 4 件以上は自動で 1 つの ZIP にまとめる
        SmartZipPolicy.ZipDecision fourImages = SmartZipPolicy.Decide(new[] { img1, img2, img3, img4 });
        Assert.True(fourImages.ShouldZip);
        Assert.Equal("multi-file-count", fourImages.Reason);

        // 2 件でも圧縮効果の高いファイルが混ざれば ZIP 化
        string bigLog = Path.Combine(_tempDir, "app.log");
        File.WriteAllText(bigLog, new string('X', 300 * 1024));
        SmartZipPolicy.ZipDecision mixed = SmartZipPolicy.Decide(new[] { img1, bigLog });
        Assert.True(mixed.ShouldZip);
        Assert.Equal("compressible-multi", mixed.Reason);
    }

    [Fact]
    public void ExtractZipSafely_SingleRootFolder_AvoidsDoubleNestingAndAppliesMotw()
    {
        string zipPath = Path.Combine(_tempDir, "project.zip");
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry e1 = archive.CreateEntry("project/readme.txt");
            using (var sw = new StreamWriter(e1.Open(), Encoding.UTF8))
            {
                sw.Write("hello world");
            }

            ZipArchiveEntry e2 = archive.CreateEntry("project/sub/data.json");
            using (var sw = new StreamWriter(e2.Open(), Encoding.UTF8))
            {
                sw.Write("{\"ok\":true}");
            }
        }

        SmartZipPolicy.ZipExtractResult result = SmartZipPolicy.ExtractZipSafely(zipPath);

        Assert.Equal(2, result.ExtractedFiles);
        Assert.Equal(0, result.SkippedEntries);
        Assert.Equal(Path.Combine(_tempDir, "project"), result.OutputDirectory);
        string readme = Path.Combine(result.OutputDirectory, "readme.txt");
        string data = Path.Combine(result.OutputDirectory, "sub", "data.json");
        Assert.True(File.Exists(readme));
        Assert.True(File.Exists(data));
        Assert.Equal("hello world", File.ReadAllText(readme));
        Assert.False(Directory.Exists(Path.Combine(result.OutputDirectory, "project")));

        // 同名フォルダが既にある場合は (1) でユニーク展開される
        SmartZipPolicy.ZipExtractResult second = SmartZipPolicy.ExtractZipSafely(zipPath);
        Assert.Equal(Path.Combine(_tempDir, "project (1)"), second.OutputDirectory);
        Assert.True(File.Exists(Path.Combine(second.OutputDirectory, "readme.txt")));
    }

    [Fact]
    public void ExtractZipSafely_BlocksZipSlipEntries()
    {
        string zipPath = Path.Combine(_tempDir, "mixed.zip");
        string escapedPath = Path.Combine(_tempDir, "evil.txt");
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry safe = archive.CreateEntry("safe.txt");
            using (var sw = new StreamWriter(safe.Open(), Encoding.UTF8))
            {
                sw.Write("ok");
            }

            ZipArchiveEntry evil = archive.CreateEntry("../evil.txt");
            using (var sw = new StreamWriter(evil.Open(), Encoding.UTF8))
            {
                sw.Write("bad");
            }
        }

        SmartZipPolicy.ZipExtractResult result = SmartZipPolicy.ExtractZipSafely(zipPath);

        Assert.Equal(1, result.ExtractedFiles);
        Assert.Equal(1, result.SkippedEntries);
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "safe.txt")));
        Assert.False(File.Exists(escapedPath));
    }

    [Fact]
    public void ExtractZipSafely_ReportsProgressFromStartToCompletion()
    {
        string zipPath = Path.Combine(_tempDir, "progress.zip");
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            for (int i = 0; i < 3; i++)
            {
                ZipArchiveEntry e = archive.CreateEntry("file" + i + ".txt");
                using var sw = new StreamWriter(e.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                sw.Write(new string('Z', 4096));
            }
        }

        int calls = 0;
        int lastExtracted = -1;
        int lastTotal = -1;
        long lastWritten = -1;
        long lastTotalBytes = -1;

        SmartZipPolicy.ZipExtractResult result = SmartZipPolicy.ExtractZipSafely(
            zipPath,
            onProgress: (extracted, total, written, totalBytes) =>
            {
                calls++;
                lastExtracted = extracted;
                lastTotal = total;
                lastWritten = written;
                lastTotalBytes = totalBytes;
            });

        Assert.Equal(3, result.ExtractedFiles);
        Assert.True(calls >= 2);
        Assert.Equal(3, lastExtracted);
        Assert.Equal(3, lastTotal);
        Assert.Equal(3 * 4096, lastWritten);
        Assert.Equal(3 * 4096, lastTotalBytes);
    }

    [Fact]
    public void UiSettings_ZipExtractLoadingEnabled_DefaultsTrueAndRoundTrips()
    {
        var defaults = new AppSettings();
        Assert.True(defaults.Ui.ZipExtractLoadingEnabled);

        defaults.Ui.ZipExtractLoadingEnabled = false;
        string settingsPath = Path.Combine(_tempDir, "settings_test.json");
        Assert.True(defaults.TrySave(settingsPath, out _));

        AppSettings reloaded = AppSettings.Load(settingsPath);
        Assert.False(reloaded.Ui.ZipExtractLoadingEnabled);
    }

    [Fact]
    public void SettingsSearch_MatchesDirectAndHiraganaAliases()
    {
        const string card = "ZIP 解凍中のローディングアニメーションを表示 Wi-Fi Direct";
        Assert.True(MainWindow.MatchesAllSearchTerms(card, new[] { "zip", "ローディング" }));
        Assert.True(MainWindow.MatchesAllSearchTerms(card, new[] { "じっぷ" }));
        Assert.True(MainWindow.MatchesAllSearchTerms(card, new[] { "わいふぁい" }));
        Assert.False(MainWindow.MatchesAllSearchTerms(card, new[] { "カメラ" }));
    }
}
