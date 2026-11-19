using Xunit;

namespace _1210M14R10.Tests;

public sealed class HandoffValidatorTests
{
    [Theory]
    [InlineData("https://example.com/path?a=1&b=2", "https://example.com/path?a=1&b=2")]
    [InlineData("  http://localhost:8080/test  ", "http://localhost:8080/test")]
    public void TryClassify_AcceptsHttpAndHttpsAsUrl(string input, string expected)
    {
        Assert.True(HandoffValidator.TryClassify(input, out P2PHandoffKind kind, out string normalized));
        Assert.Equal(P2PHandoffKind.Url, kind);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData(@"\\attacker\share\evil.exe")]
    [InlineData("https://example.com\nmalicious")]
    [InlineData("https://example.com extra words")]
    public void TryClassify_DowngradesDangerousSchemesToText(string input)
    {
        Assert.True(HandoffValidator.TryClassify(input, out P2PHandoffKind kind, out _));
        Assert.Equal(P2PHandoffKind.Text, kind);
        Assert.False(HandoffValidator.TryParseSafeHttpUrl(input, out _));
    }

    [Fact]
    public void TryClassify_RejectsBlankAndOversized()
    {
        Assert.False(HandoffValidator.TryClassify("   ", out _, out _));
        Assert.False(HandoffValidator.TryClassify(new string('a', HandoffValidator.MaxTextChars + 1), out _, out _));
    }
}
