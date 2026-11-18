using System;
using System.IO;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>AppPaths.cs: パストラバーサルの防止、フォルダ名のサニタイズ (予約デバイス名を含む)、写真の拡張子の判定、保存先の解決。</summary>
public sealed class AppPathsTests
{
    // ---- 写真の拡張子 ----

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("PHOTO.JPG")]
    [InlineData("a.jpeg")]
    [InlineData("a.png")]
    [InlineData("a.webp")]
    [InlineData("a.bmp")]
    [InlineData("a.gif")]
    [InlineData("IMG_0001.HEIC")]
    [InlineData("a.heif")]
    [InlineData("a.tif")]
    [InlineData("a.tiff")]
    [InlineData("favicon.ico")]
    [InlineData(@"C:\Users\me\Pictures\旅行\写真.Png")]
    [InlineData("archive.tar.jpg")]
    public void IsPhotoFileName_AcceptsImageExtensions(string name)
    {
        Assert.True(AppPaths.IsPhotoFileName(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("jpg")]
    [InlineData("photo")]
    [InlineData("photo.")]
    [InlineData("report.pdf")]
    [InlineData("photo.jpg.exe")]
    [InlineData("photo.jpgx")]
    [InlineData("photo.svg")]
    [InlineData(@"C:\images.jpg\readme.txt")]
    public void IsPhotoFileName_RejectsOtherNames(string name)
    {
        Assert.False(AppPaths.IsPhotoFileName(name));
    }

    // ---- パストラバーサルの防止 ----

    [Theory]
    [InlineData(@"..\..\Windows\System32")]
    [InlineData("../../Windows/System32")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData("C:/Windows")]
    [InlineData(@"\\server\share\x")]
    [InlineData(@"\\?\C:\Windows")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\Windows")]
    [InlineData("/etc/passwd")]
    [InlineData(@"a\..\..\..\b")]
    [InlineData(@"...\....\b")]
    [InlineData(@"%WINDIR%\System32")]
    [InlineData("  ..  /  .  / x ")]
    [InlineData("C:")]
    [InlineData("C:..")]
    public void SanitizeRelativeFolder_NeverEscapesBaseDirectory(string input)
    {
        string baseDirectory = Path.Combine(Path.GetTempPath(), "1210M14R10_tests_base");
        string sanitized = AppPaths.SanitizeRelativeFolder(input);

        Assert.False(Path.IsPathRooted(sanitized));
        Assert.DoesNotContain(':', sanitized);
        foreach (string part in sanitized.Split(Path.DirectorySeparatorChar, StringSplitOptions.None))
        {
            Assert.NotEqual("..", part);
            Assert.NotEqual(".", part);
            Assert.NotEqual("", part);
        }

        string full = Path.GetFullPath(Path.Combine(baseDirectory, sanitized));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        Assert.True(
            string.Equals(full, root, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            full + " escaped " + root);
    }

    [Fact]
    public void SanitizeRelativeFolder_DropsDotSegments()
    {
        Assert.Equal(Path.Combine("Windows", "System32"), AppPaths.SanitizeRelativeFolder(@"..\..\Windows\System32"));
        Assert.Equal(Path.Combine("a", "b"), AppPaths.SanitizeRelativeFolder("a/./b/.."));
    }

    [Fact]
    public void SanitizeRelativeFolder_KeepsNestedJapaneseFolders()
    {
        Assert.Equal(Path.Combine("1210M14R10", "旅行"), AppPaths.SanitizeRelativeFolder("1210M14R10/旅行"));
        Assert.Equal(Path.Combine("1210M14R10", "旅行"), AppPaths.SanitizeRelativeFolder(@"\1210M14R10\\旅行\"));
    }

    [Fact]
    public void SanitizeRelativeFolder_ReplacesDriveColon()
    {
        Assert.Equal(Path.Combine("C_", "Windows"), AppPaths.SanitizeRelativeFolder(@"C:\Windows"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/")]
    [InlineData(@"\\\")]
    [InlineData("./../.")]
    public void SanitizeRelativeFolder_EmptyForNothingUsable(string? input)
    {
        Assert.Equal("", AppPaths.SanitizeRelativeFolder(input));
    }

    [Fact]
    public void SanitizeRelativeFolder_ProtectsReservedDeviceNamesInEachSegment()
    {
        Assert.Equal(Path.Combine("_CON", "_nul.txt", "ok"), AppPaths.SanitizeRelativeFolder("CON/nul.txt/ok"));
    }

    // ---- フォルダ名 1 つ分のサニタイズ ----

    [Theory]
    [InlineData("a<b>c", "a_b_c")]
    [InlineData("what?.*", "what_._")]
    [InlineData("pipe|quote\"", "pipe_quote_")]
    [InlineData("tab\there", "tab_here")]
    [InlineData("new\nline", "new_line")]
    [InlineData("  name.. ", "name")]
    [InlineData("trailing. . .", "trailing")]
    [InlineData("VAIO-WATERFALL", "VAIO-WATERFALL")]
    [InlineData("東京の PC", "東京の PC")]
    [InlineData("a/b", "a_b")]
    [InlineData(@"a\b", "a_b")]
    [InlineData("C:", "C_")]
    public void SanitizeFolderSegment_ReplacesInvalidCharacters(string input, string expected)
    {
        Assert.Equal(expected, AppPaths.SanitizeFolderSegment(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData(" . ")]
    public void SanitizeFolderSegment_EmptyForDotsAndBlanks(string input)
    {
        Assert.Equal("", AppPaths.SanitizeFolderSegment(input));
    }

    [Fact]
    public void SanitizeFolderSegment_TruncatesTo80Characters()
    {
        string result = AppPaths.SanitizeFolderSegment(new string('x', 200));

        Assert.Equal(80, result.Length);
    }

    [Fact]
    public void SanitizeFolderSegment_TruncationDoesNotLeaveTrailingDot()
    {
        string input = new string('x', 79) + "." + new string('y', 20);

        string result = AppPaths.SanitizeFolderSegment(input);

        Assert.Equal(new string('x', 79), result);
    }

    [Fact]
    public void SanitizeFolderSegment_OutputHasNoInvalidFileNameCharacters()
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string input = new string(invalid) + "name";

        string result = AppPaths.SanitizeFolderSegment(input);

        Assert.Equal(-1, result.IndexOfAny(invalid));
        Assert.EndsWith("name", result, StringComparison.Ordinal);
    }

    // ---- 予約デバイス名 ----

    [Theory]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("nul.txt")]
    [InlineData("NUL .log")]
    [InlineData(" CON ")]
    [InlineData("COM1")]
    [InlineData("com9.dat")]
    [InlineData("COM1:")]
    [InlineData("LPT1")]
    [InlineData("LPT\u00B9")]
    [InlineData("COM\u00B2")]
    [InlineData("LPT\u00B3")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("CLOCK$")]
    public void IsReservedDeviceName_DetectsReservedNames(string name)
    {
        Assert.True(AppPaths.IsReservedDeviceName(name));
        Assert.Equal("_" + name, AppPaths.ProtectReservedDeviceName(name));
    }

    [Theory]
    [InlineData("CONSOLE")]
    [InlineData("COM0")]
    [InlineData("COM10")]
    [InlineData("LPT")]
    [InlineData("COM")]
    [InlineData("NULL")]
    [InlineData("xCON")]
    [InlineData("AUXILIARY.txt")]
    [InlineData("")]
    public void IsReservedDeviceName_AllowsOrdinaryNames(string name)
    {
        Assert.False(AppPaths.IsReservedDeviceName(name));
        Assert.Equal(name, AppPaths.ProtectReservedDeviceName(name));
    }

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("COM1", "_COM1")]
    [InlineData("COM0", "COM0")]
    public void SanitizeFolderSegment_PrefixesReservedDeviceNames(string input, string expected)
    {
        Assert.Equal(expected, AppPaths.SanitizeFolderSegment(input));
    }

    // ---- 写真の保存先のモード ----

    [Theory]
    [InlineData("custom", AppPaths.PhotoModeCustom)]
    [InlineData(" CUSTOM ", AppPaths.PhotoModeCustom)]
    [InlineData("same_as_files", AppPaths.PhotoModeSameAsFiles)]
    [InlineData("Same_As_Files", AppPaths.PhotoModeSameAsFiles)]
    [InlineData("pictures", AppPaths.PhotoModePictures)]
    [InlineData("", AppPaths.PhotoModePictures)]
    [InlineData(null, AppPaths.PhotoModePictures)]
    [InlineData("unknown", AppPaths.PhotoModePictures)]
    public void NormalizePhotoMode_MapsToKnownModes(string? mode, string expected)
    {
        Assert.Equal(expected, AppPaths.NormalizePhotoMode(mode));
    }

    [Fact]
    public void ResolvePhotoDirectory_SameAsFilesReturnsNull()
    {
        Assert.Null(AppPaths.ResolvePhotoDirectory(AppPaths.PhotoModeSameAsFiles, "x", @"C:\x", "peer", out string? warning));
        Assert.Null(warning);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative\\folder")]
    [InlineData(@"..\escape")]
    [InlineData(@"\rooted\but\not\qualified")]
    public void ResolvePhotoDirectory_CustomRequiresFullyQualifiedPath(string custom)
    {
        Assert.Null(AppPaths.ResolvePhotoDirectory(AppPaths.PhotoModeCustom, null, custom, null, out string? warning));
        Assert.NotNull(warning);
    }

    [Fact]
    public void ResolvePhotoDirectory_PeerNameCannotEscapeCustomDirectory()
    {
        string root = Path.Combine(Path.GetTempPath(), "1210M14R10_tests_" + Guid.NewGuid().ToString("N"));
        try
        {
            string? resolved = AppPaths.ResolvePhotoDirectory(AppPaths.PhotoModeCustom, null, root, @"..\..\evil", out string? warning);

            Assert.Null(warning);
            Assert.NotNull(resolved);
            Assert.Equal(Path.Combine(root, ".._.._evil"), resolved);
            Assert.True(Directory.Exists(resolved));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void ResolvePhotoDirectory_ReservedPeerNameIsPrefixed()
    {
        string root = Path.Combine(Path.GetTempPath(), "1210M14R10_tests_" + Guid.NewGuid().ToString("N"));
        try
        {
            string? resolved = AppPaths.ResolvePhotoDirectory(AppPaths.PhotoModeCustom, null, root, "CON", out string? warning);

            Assert.Null(warning);
            Assert.Equal(Path.Combine(root, "_CON"), resolved);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // ---- 受信の保存先 ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveReceiveDirectory_EmptyUsesDefault(string? setting)
    {
        Assert.Equal(@"C:\default", AppPaths.ResolveReceiveDirectory(setting, @"C:\default", out string? warning));
        Assert.Null(warning);
    }

    [Theory]
    [InlineData("received")]
    [InlineData(@"..\..\Windows")]
    [InlineData(@"\Windows")]
    public void ResolveReceiveDirectory_RejectsRelativePaths(string setting)
    {
        Assert.Equal(@"C:\default", AppPaths.ResolveReceiveDirectory(setting, @"C:\default", out string? warning));
        Assert.NotNull(warning);
    }

    [Fact]
    public void ResolveReceiveDirectory_NormalizesAbsolutePath()
    {
        string root = Path.Combine(Path.GetTempPath(), "1210M14R10_tests_" + Guid.NewGuid().ToString("N"));
        try
        {
            string setting = Path.Combine(root, "a", "..", "inbox");

            string resolved = AppPaths.ResolveReceiveDirectory(setting, @"C:\default", out string? warning);

            Assert.Null(warning);
            Assert.Equal(Path.Combine(root, "inbox"), resolved);
            Assert.True(Directory.Exists(resolved));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
