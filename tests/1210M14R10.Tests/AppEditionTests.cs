using Velopack;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>
/// Standard Edition / Gesture Edition のエディション判定、Velopack 更新チャンネル分離、
/// ビジョン起動可否、および P2P 更新パッケージ互換性判定の単体テスト。
/// </summary>
public sealed class AppEditionTests
{
    [Theory]
    [InlineData(false, EditionKind.Standard)]
    [InlineData(true, EditionKind.Gesture)]
    public void ResolveEdition_MapsBuildFlagCorrectly(bool isGestureBuild, EditionKind expected)
    {
        Assert.Equal(expected, AppEdition.ResolveEdition(isGestureBuild));
    }

    [Theory]
    [InlineData(EditionKind.Standard, "win")]
    [InlineData(EditionKind.Gesture, "win-gesture")]
    public void GetUpdateChannel_ReturnsDistinctVelopackChannel(EditionKind kind, string expectedChannel)
    {
        Assert.Equal(expectedChannel, AppEdition.GetUpdateChannel(kind));
    }

    [Theory]
    [InlineData(EditionKind.Standard, "win")]
    [InlineData(EditionKind.Gesture, "win-gesture")]
    public void CreateUpdateOptions_SetsExplicitChannelForEdition(EditionKind kind, string expectedChannel)
    {
        UpdateOptions options = AppUpdater.CreateUpdateOptions(kind);
        Assert.Equal(expectedChannel, options.ExplicitChannel);
    }

    [Theory]
    [InlineData(EditionKind.Standard, "releases.win.json")]
    [InlineData(EditionKind.Gesture, "releases.win-gesture.json")]
    public void GetPeerFeedFileName_MatchesEditionChannel(EditionKind kind, string expectedFeed)
    {
        Assert.Equal(expectedFeed, AppEdition.GetPeerFeedFileName(kind));
    }

    [Theory]
    [InlineData(EditionKind.Standard, false, false)]
    [InlineData(EditionKind.Standard, true, false)]
    [InlineData(EditionKind.Gesture, false, false)]
    [InlineData(EditionKind.Gesture, true, true)]
    public void ShouldStartVision_NeverStartsInStandardEdition(EditionKind kind, bool settingEnabled, bool expected)
    {
        Assert.Equal(expected, AppEdition.ShouldStartVision(kind, settingEnabled));
    }

    [Theory]
    [InlineData(EditionKind.Standard, "1210M14R10-1.6.5-full.nupkg", true)]
    [InlineData(EditionKind.Standard, "1210M14R10-1.6.5-full (1).nupkg", true)]
    [InlineData(EditionKind.Standard, "1210M14R10-1.6.5-win-gesture-full.nupkg", false)]
    [InlineData(EditionKind.Standard, "1210M14R10-1.6.5-win-gesture-full (1).nupkg", false)]
    [InlineData(EditionKind.Standard, "1210M14R10-1.6.5-WIN-GESTURE-full.nupkg", false)]
    [InlineData(EditionKind.Standard, "", false)]
    [InlineData(EditionKind.Standard, "   ", false)]
    [InlineData(EditionKind.Gesture, "1210M14R10-1.6.5-win-gesture-full.nupkg", true)]
    [InlineData(EditionKind.Gesture, "1210M14R10-1.6.5-win-gesture-full (1).nupkg", true)]
    [InlineData(EditionKind.Gesture, "1210M14R10-1.6.5-WIN-GESTURE-full.nupkg", true)]
    [InlineData(EditionKind.Gesture, "1210M14R10-1.6.5-full.nupkg", false)]
    [InlineData(EditionKind.Gesture, "1210M14R10-1.6.5-full (1).nupkg", false)]
    [InlineData(EditionKind.Gesture, "", false)]
    [InlineData(EditionKind.Gesture, "   ", false)]
    public void IsPeerPackageCompatibleWithEdition_PreventsCrossEditionOverwrite(EditionKind kind, string fileName, bool expected)
    {
        Assert.Equal(expected, AppEdition.IsPeerPackageCompatibleWithEdition(kind, fileName));
    }

    [Fact]
    public void VisionSettingsDefaultEnabled_MatchesBuildEdition()
    {
        var vision = new VisionSettings();
        Assert.Equal(AppEdition.IsGestureEdition, vision.Enabled);
    }

    [Fact]
    public void DisplayNamesAndLabels_AreDistinctAndNonEmpty()
    {
        Assert.NotEqual(AppEdition.GetDisplayName(EditionKind.Standard), AppEdition.GetDisplayName(EditionKind.Gesture));
        Assert.NotEqual(AppEdition.GetDisplayLabel(EditionKind.Standard), AppEdition.GetDisplayLabel(EditionKind.Gesture));
        Assert.False(string.IsNullOrWhiteSpace(AppEdition.GetDisplayName(EditionKind.Standard)));
        Assert.False(string.IsNullOrWhiteSpace(AppEdition.GetDisplayName(EditionKind.Gesture)));
        Assert.False(string.IsNullOrWhiteSpace(AppEdition.GetDisplayLabel(EditionKind.Standard)));
        Assert.False(string.IsNullOrWhiteSpace(AppEdition.GetDisplayLabel(EditionKind.Gesture)));
    }

    [Fact]
    public void CurrentBuildProperties_AreInternallyConsistent()
    {
        EditionKind expected = AppEdition.IsGestureEdition ? EditionKind.Gesture : EditionKind.Standard;
        Assert.Equal(expected, AppEdition.Current);
        Assert.Equal(AppEdition.GetUpdateChannel(expected), AppEdition.UpdateChannel);
        Assert.Equal(AppEdition.GetPeerFeedFileName(expected), AppEdition.PeerFeedFileName);
        Assert.Equal(AppEdition.GetDisplayName(expected), AppEdition.DisplayName);
        Assert.Equal(AppEdition.GetDisplayLabel(expected), AppEdition.DisplayLabel);
    }
}
