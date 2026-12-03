using Xunit;

namespace _1210M14R10.Tests;

/// <summary>
/// フローティングオーブのテーマ色・状態シグナル判定 (ResolveOrbPalettes) の単体テスト。
/// </summary>
public sealed class OrbVisualsTests
{
    [Fact]
    public void ResolveOrbPalettes_ConnectedWithCrimsonRed_KeepsThemeInsteadOfGreenSignal()
    {
        (CapsuleThemePalette themePalette, CapsuleThemePalette? signal, bool usePendingRing) = MainWindow.ResolveOrbPalettes(
            CapsuleTheme.CrimsonRed,
            P2PConnectionState.Connected,
            loaded: false,
            stateColorSync: true,
            isRedGiant: false);

        Assert.Same(CapsuleThemePalette.Get(CapsuleTheme.CrimsonRed), themePalette);
        Assert.Null(signal);
        Assert.False(usePendingRing);
    }

    [Fact]
    public void ResolveOrbPalettes_LoadedWithStateSync_ReturnsLoadedSignal()
    {
        (CapsuleThemePalette themePalette, CapsuleThemePalette? signal, bool usePendingRing) = MainWindow.ResolveOrbPalettes(
            CapsuleTheme.CrimsonRed,
            P2PConnectionState.Connected,
            loaded: true,
            stateColorSync: true,
            isRedGiant: false);

        Assert.Same(CapsuleThemePalette.Get(CapsuleTheme.CrimsonRed), themePalette);
        Assert.Same(CapsuleThemePalette.LoadedSignal, signal);
        Assert.False(usePendingRing);
    }

    [Theory]
    [InlineData(P2PConnectionState.Requesting)]
    [InlineData(P2PConnectionState.WaitingApproval)]
    [InlineData(P2PConnectionState.Connecting)]
    public void ResolveOrbPalettes_PendingWithStateSync_SetsUsePendingRing(P2PConnectionState state)
    {
        (_, CapsuleThemePalette? signal, bool usePendingRing) = MainWindow.ResolveOrbPalettes(
            CapsuleTheme.CrimsonRed,
            state,
            loaded: false,
            stateColorSync: true,
            isRedGiant: false);

        Assert.Null(signal);
        Assert.True(usePendingRing);
    }

    [Fact]
    public void ResolveOrbPalettes_StateSyncDisabled_NeverUsesSignalOrPendingRing()
    {
        (CapsuleThemePalette themePalette, CapsuleThemePalette? signal, bool usePendingRing) = MainWindow.ResolveOrbPalettes(
            CapsuleTheme.CrimsonRed,
            P2PConnectionState.Requesting,
            loaded: true,
            stateColorSync: false,
            isRedGiant: false);

        Assert.Same(CapsuleThemePalette.Get(CapsuleTheme.CrimsonRed), themePalette);
        Assert.Null(signal);
        Assert.False(usePendingRing);
    }

    [Fact]
    public void ResolveOrbPalettes_RedGiantOnlyAppliesWhenIdleAndUnloaded()
    {
        (CapsuleThemePalette idlePalette, _, _) = MainWindow.ResolveOrbPalettes(
            CapsuleTheme.DeepAzure,
            P2PConnectionState.Idle,
            loaded: false,
            stateColorSync: true,
            isRedGiant: true);
        (CapsuleThemePalette connectedPalette, _, _) = MainWindow.ResolveOrbPalettes(
            CapsuleTheme.DeepAzure,
            P2PConnectionState.Connected,
            loaded: false,
            stateColorSync: true,
            isRedGiant: true);

        Assert.Same(CapsuleThemePalette.RedGiantSignal, idlePalette);
        Assert.Same(CapsuleThemePalette.Get(CapsuleTheme.DeepAzure), connectedPalette);
    }
}
