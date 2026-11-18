using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>P2PFileReceiver: 保存先の解決、ファイル名の正規化、承認の判定、一時ファイル、SHA-256 の照合、名前の確定、再開位置と後始末。</summary>
public sealed class P2PFileReceiverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "1210M14R10_recv_tests_" + Guid.NewGuid().ToString("N"));

    public P2PFileReceiverTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ---- ファイル名 ----

    [Theory]
    [InlineData("photo.jpg", "photo.jpg")]
    [InlineData(@"C:\Users\me\photo.jpg", "photo.jpg")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"..\..\Windows\System32\drivers\etc\hosts", "hosts")]
    [InlineData("report:v2.txt", "report_v2.txt")]
    [InlineData("C:evil.txt", "evil.txt")]
    [InlineData("tab\tname.txt", "tab_name.txt")]
    [InlineData("what?.txt", "what_.txt")]
    [InlineData("  spaced.txt  ", "spaced.txt")]
    [InlineData("trailing.txt. . ", "trailing.txt")]
    [InlineData("", "received.bin")]
    [InlineData("..", "received.bin")]
    [InlineData("/", "received.bin")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("東京の写真.jpg", "東京の写真.jpg")]
    public void SanitizeFileName_ProducesSingleSafeName(string raw, string expected)
    {
        Assert.Equal(expected, P2PFileReceiver.SanitizeFileName(raw));
    }

    [Fact]
    public void SanitizeFileName_TruncatesAndKeepsShortExtension()
    {
        string result = P2PFileReceiver.SanitizeFileName(new string('a', 300) + ".pdf");

        Assert.Equal(P2PFileReceiver.MaxFileNameLength, result.Length);
        Assert.EndsWith(".pdf", result, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizeFileName_DropsOverlongExtensionWhenTruncating()
    {
        string result = P2PFileReceiver.SanitizeFileName(new string('a', 300) + "." + new string('e', 20));

        Assert.Equal(P2PFileReceiver.MaxFileNameLength, result.Length);
        Assert.DoesNotContain('.', result);
    }

    // ---- 承認の判定 ----

    [Theory]
    [InlineData("photo.jpg", 1024)]
    [InlineData("PHOTO.PNG", 1024)]
    [InlineData("movie.mp4", 100L * 1024 * 1024)]
    [InlineData("notes.txt", 0)]
    [InlineData("report.v2.pdf", 10)]
    public void RequiresReceiveApproval_FalseForSafeSmallFiles(string name, long size)
    {
        Assert.False(P2PFileReceiver.RequiresReceiveApproval(name, size));
    }

    [Theory]
    [InlineData("setup.exe", 10)]
    [InlineData("script.ps1", 10)]
    [InlineData("archive.zip", 10)]
    [InlineData("macro.docm", 10)]
    [InlineData("shortcut.lnk", 10)]
    [InlineData("unknown.xyz", 10)]
    [InlineData("noextension", 10)]
    [InlineData("invoice.exe.pdf", 10)]
    [InlineData("photo.scr .jpg", 10)]
    [InlineData("photo\u202Egpj.exe", 10)]
    [InlineData("photo.jpg ", 10)]
    [InlineData("photo.jpg.", 10)]
    [InlineData("photo.jpg", 100L * 1024 * 1024 + 1)]
    [InlineData("photo.jpg", -1)]
    [InlineData("", 10)]
    public void RequiresReceiveApproval_TrueForRiskyFiles(string name, long size)
    {
        Assert.True(P2PFileReceiver.RequiresReceiveApproval(name, size));
    }

    // ---- 保存先 ----

    [Fact]
    public void ResolveTargetDirectory_UsesReceivedDirectoryForNormalFiles()
    {
        Assert.Equal(_root, P2PFileReceiver.ResolveTargetDirectory(hotSync: false, "photo.jpg", _root));
    }

    [Fact]
    public void ResolveTargetDirectory_UsesSettingsFolderForHotSync()
    {
        string expected = Path.GetDirectoryName(AppPaths.SettingsPath)!;

        Assert.Equal(expected, P2PFileReceiver.ResolveTargetDirectory(hotSync: true, "settings.json", _root));
        Assert.Equal(AppPaths.SettingsPath, P2PFileReceiver.GetHotSyncPath("SETTINGS.JSON"));
    }

    [Fact]
    public void NewTempPath_IsHiddenPartFileInsideDirectory()
    {
        string first = P2PFileReceiver.NewTempPath(_root);
        string second = P2PFileReceiver.NewTempPath(_root);

        Assert.Equal(_root, Path.GetDirectoryName(first));
        Assert.Matches(@"^\.[0-9a-f]{32}\.part$", Path.GetFileName(first));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void HasFreeSpace_FalseForImpossibleSizeAndTrueForSmall()
    {
        Assert.True(P2PFileReceiver.HasFreeSpace(_root, 0));
        Assert.False(P2PFileReceiver.HasFreeSpace(_root, long.MaxValue / 2));
    }

    // ---- 一時ファイル ----

    [Fact]
    public void CreateTempFile_PreallocatesAndRefusesExistingFile()
    {
        string temp = P2PFileReceiver.NewTempPath(_root);
        using (FileStream stream = P2PFileReceiver.CreateTempFile(temp, 4096, 65536))
        {
            Assert.Equal(4096, stream.Length);
            Assert.True(stream.IsAsync);
            Assert.True(stream.CanWrite);
            Assert.False(stream.CanRead);
        }

        Assert.Throws<IOException>(() => P2PFileReceiver.CreateTempFile(temp, 0, 65536));
    }

    [Fact]
    public void CreateTempFile_ZeroSizeIsEmpty()
    {
        string temp = P2PFileReceiver.NewTempPath(_root);
        using FileStream stream = P2PFileReceiver.CreateTempFile(temp, 0, 65536);

        Assert.Equal(0, stream.Length);
    }

    // ---- SHA-256 ----

    [Fact]
    public void DigestMatches_ComparesFirst32Bytes()
    {
        byte[] data = RandomNumberGenerator.GetBytes(1000);
        byte[] digest = SHA256.HashData(data);
        byte[] expected = new byte[40];
        digest.CopyTo(expected, 0);

        Assert.True(P2PFileReceiver.DigestMatches(digest, expected));

        expected[31] ^= 0x01;
        Assert.False(P2PFileReceiver.DigestMatches(digest, expected));
    }

    [Fact]
    public void DigestMatches_RejectsWrongLengths()
    {
        byte[] digest = SHA256.HashData(new byte[1]);

        Assert.False(P2PFileReceiver.DigestMatches(digest[..31], digest));
        Assert.False(P2PFileReceiver.DigestMatches(digest, digest[..31]));
    }

    // ---- 確定 ----

    private string WriteTemp(string content)
    {
        string temp = P2PFileReceiver.NewTempPath(_root);
        File.WriteAllText(temp, content);
        return temp;
    }

    [Fact]
    public void MoveToUniquePath_UsesNumberedNamesForDuplicates()
    {
        string first = P2PFileReceiver.MoveToUniquePath(WriteTemp("1"), _root, "photo.jpg");
        string second = P2PFileReceiver.MoveToUniquePath(WriteTemp("2"), _root, "photo.jpg");
        Directory.CreateDirectory(Path.Combine(_root, "photo (2).jpg"));
        string third = P2PFileReceiver.MoveToUniquePath(WriteTemp("3"), _root, "photo.jpg");

        Assert.Equal(Path.Combine(_root, "photo.jpg"), first);
        Assert.Equal(Path.Combine(_root, "photo (1).jpg"), second);
        Assert.Equal(Path.Combine(_root, "photo (3).jpg"), third);
        Assert.Equal("1", File.ReadAllText(first));
        Assert.Equal("3", File.ReadAllText(third));
        Assert.Empty(Directory.GetFiles(_root, "*" + P2PFileReceiver.PartialFileExtension));
    }

    [Fact]
    public void MoveToUniquePath_SanitizesNameAndStaysInDirectory()
    {
        string final = P2PFileReceiver.MoveToUniquePath(WriteTemp("x"), _root, @"..\..\evil.txt");

        Assert.Equal(Path.Combine(_root, "evil.txt"), final);
    }

    [Fact]
    public void MoveToUniquePath_AppliesMarkOfTheWeb()
    {
        string final = P2PFileReceiver.MoveToUniquePath(WriteTemp("x"), _root, "doc.txt");

        Assert.True(MarkOfTheWeb.IsApplied(final), "Zone.Identifier stream was not written");
        Assert.Contains("ZoneId=3", File.ReadAllText(final + ":Zone.Identifier"), StringComparison.Ordinal);
    }

    // ---- 再開と後始末 ----

    [Fact]
    public void GetResumeOffset_ClampsToSizeAndHandlesMissingFile()
    {
        string temp = P2PFileReceiver.NewTempPath(_root);

        Assert.Equal(0, P2PFileReceiver.GetResumeOffset(temp, 100));

        File.WriteAllBytes(temp, new byte[60]);
        Assert.Equal(60, P2PFileReceiver.GetResumeOffset(temp, 100));
        Assert.Equal(50, P2PFileReceiver.GetResumeOffset(temp, 50));
    }

    [Fact]
    public void TryDeleteFile_AndDeleteFiles_RemoveFilesQuietly()
    {
        string a = WriteTemp("a");
        string b = WriteTemp("b");
        string missing = Path.Combine(_root, "missing.bin");

        P2PFileReceiver.TryDeleteFile(missing);
        P2PFileReceiver.DeleteFiles(null);
        P2PFileReceiver.DeleteFiles(new List<string> { a, missing, b });

        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
    }
}
