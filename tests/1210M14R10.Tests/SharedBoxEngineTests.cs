using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Xunit;

namespace _1210M14R10.Tests;

public sealed class SharedBoxEngineTests : IDisposable
{
    private readonly string _tempRoot;

    public SharedBoxEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "1210_sharedbox_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // 一時フォルダの掃除失敗は無視
        }
    }

    [Fact]
    public async Task EncryptAndDecrypt_MultiChunk_RoundTripsExactly()
    {
        string srcDir = Path.Combine(_tempRoot, "src");
        string boxDir = Path.Combine(_tempRoot, "box");
        string recvDir = Path.Combine(_tempRoot, "recv");
        Directory.CreateDirectory(srcDir);

        string srcFile = Path.Combine(srcDir, "sample_video.bin");
        byte[] payload = RandomNumberGenerator.GetBytes(200 * 1024 + 123); // 64KB チャンクを複数またぐサイズ
        await File.WriteAllBytesAsync(srcFile, payload);

        string boxPath = await SharedBoxEngine.EncryptFileToBoxAsync(
            srcFile, boxDir, "secret-pass-1234", "PC-A", "aaaa1111");

        Assert.True(File.Exists(boxPath));
        Assert.EndsWith(SharedBoxEngine.BoxExtension, boxPath, StringComparison.Ordinal);

        SharedBoxEngine.BoxReceiveResult result = await SharedBoxEngine.DecryptFileAsync(
            boxPath, recvDir, "secret-pass-1234", "bbbb2222");

        Assert.False(result.SkippedOwnFile);
        Assert.Equal("sample_video.bin", result.OriginalName);
        Assert.Equal("PC-A", result.SenderName);
        Assert.Equal(payload.Length, result.Size);
        Assert.True(File.Exists(result.SavedPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(result.SavedPath));
    }

    [Fact]
    public async Task Decrypt_WrongPassphrase_ThrowsAndLeavesNoFiles()
    {
        string srcDir = Path.Combine(_tempRoot, "src2");
        string boxDir = Path.Combine(_tempRoot, "box2");
        string recvDir = Path.Combine(_tempRoot, "recv2");
        Directory.CreateDirectory(srcDir);

        string srcFile = Path.Combine(srcDir, "memo.txt");
        await File.WriteAllTextAsync(srcFile, "confidential text");

        string boxPath = await SharedBoxEngine.EncryptFileToBoxAsync(
            srcFile, boxDir, "correct-pass", "PC-A", "aaaa1111");

        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            SharedBoxEngine.DecryptFileAsync(boxPath, recvDir, "wrong-pass", "bbbb2222"));

        if (Directory.Exists(recvDir))
        {
            Assert.Empty(Directory.GetFiles(recvDir));
        }
    }

    [Fact]
    public async Task Decrypt_SameSenderTag_IsSkipped()
    {
        string srcDir = Path.Combine(_tempRoot, "src3");
        string boxDir = Path.Combine(_tempRoot, "box3");
        string recvDir = Path.Combine(_tempRoot, "recv3");
        Directory.CreateDirectory(srcDir);

        string srcFile = Path.Combine(srcDir, "photo.png");
        await File.WriteAllBytesAsync(srcFile, new byte[] { 1, 2, 3, 4 });

        string boxPath = await SharedBoxEngine.EncryptFileToBoxAsync(
            srcFile, boxDir, "pass", "PC-A", "same1234");

        SharedBoxEngine.BoxReceiveResult result = await SharedBoxEngine.DecryptFileAsync(
            boxPath, recvDir, "pass", "same1234");

        Assert.True(result.SkippedOwnFile);
        Assert.Empty(Directory.GetFiles(recvDir));
    }

    [Fact]
    public void AppSettings_NewDefaults_AreSimpleAndOptIn()
    {
        var settings = new AppSettings();
        Assert.False(settings.Ui.ShowTitleBarShelf);
        Assert.False(settings.Ui.ShowTitleBarHistory);
        Assert.False(settings.Ui.ShowTitleBarHelp);
        Assert.False(settings.Ui.ShowTitleBarHud);
        Assert.False(settings.Ui.ShowTitleBarOrb);
        Assert.False(settings.Ui.ShowTitleBarMaximize);
        Assert.Empty(settings.Ui.TitleBarButtonOrder);
        Assert.False(settings.SharedBox.Enabled);
        Assert.True(settings.SharedBox.DeleteAfterReceive);
    }

    [Fact]
    public void NormalizeTitleBarOrder_PreservesValidCustomOrderAndCompletesMissing()
    {
        var custom = new[] { "close", "settings", "unknown", "close", "capsule" };
        var normalized = MainWindow.NormalizeTitleBarOrder(custom);

        Assert.Equal("close", normalized[0]);
        Assert.Equal("settings", normalized[1]);
        Assert.Equal("capsule", normalized[2]);
        Assert.Equal(MainWindow.DefaultTitleBarButtonOrder.Length, normalized.Count);
        Assert.DoesNotContain("unknown", normalized);
    }

    [Fact]
    public void ReleaseNotes_ContainJapaneseEntries()
    {
        Assert.NotEmpty(ReleaseNotes.All);
        Assert.Contains(ReleaseNotes.All, e => e.Version == AppVersion.Current);
        Assert.All(ReleaseNotes.All, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Title));
            Assert.NotEmpty(e.Items);
        });
    }

    [Fact]
    public void UiThemeBrushes_FullBackgroundGradient_IsFrozenAndCached()
    {
        var accent = System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81);
        var b1 = UiThemeBrushes.GetFullBackgroundGradient(UiThemes.Dark, accent);
        var b2 = UiThemeBrushes.GetFullBackgroundGradient(UiThemes.Dark, accent);
        var light = UiThemeBrushes.GetFullBackgroundGradient(UiThemes.Light, accent);

        Assert.True(b1.IsFrozen);
        Assert.Same(b1, b2);
        Assert.True(light.IsFrozen);
        Assert.NotSame(b1, light);
    }

    [Fact]
    public void UiThemeBrushes_GoogleAndGeminiAurora_AreFrozenAndCached()
    {
        var g1 = UiThemeBrushes.GetGoogleAuroraBackground(UiThemes.Dark);
        var g2 = UiThemeBrushes.GetGoogleAuroraBackground(UiThemes.Dark);
        var gLight = UiThemeBrushes.GetGoogleAuroraBackground(UiThemes.Light);
        var gem1 = UiThemeBrushes.GetGeminiAuroraBackground(UiThemes.Dark);
        var gem2 = UiThemeBrushes.GetGeminiAuroraBackground(UiThemes.Dark);

        Assert.True(g1.IsFrozen);
        Assert.Same(g1, g2);
        Assert.True(gLight.IsFrozen);
        Assert.NotSame(g1, gLight);
        Assert.True(gem1.IsFrozen);
        Assert.Same(gem1, gem2);
        Assert.NotSame(g1, gem1);
        Assert.Equal("Google 4色オーロラ", CapsuleThemePalette.Get(CapsuleTheme.GoogleAurora).DisplayName);
        Assert.Equal("Gemini オーロラ", CapsuleThemePalette.Get(CapsuleTheme.GeminiAurora).DisplayName);
    }
}
