using System;
using System.Text.Json;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>AppSettings.MergeSafeHotSyncSettings: ホワイトリスト外の項目の保護、ホワイトリストの項目の取り込み、数値の範囲の検査、記号の値の検査。</summary>
public sealed class HotSyncMergeTests
{
    /// <summary>既定値と違う値を入れた「この PC の設定」(保護される値が既定値と区別できるように)。</summary>
    private static AppSettings CreateLocal()
    {
        var local = new AppSettings();
        local.Application.Name = "1210M14R10";
        local.Application.Version = "1.5.9";
        local.Application.LogLevel = "DEBUG";
        local.Vision.Enabled = false;
        local.Vision.PythonExecutable = @"C:\Python\python.exe";
        local.Vision.ModelPath = "hand_landmarker.task";
        local.Vision.CameraIndex = 1;
        local.Vision.FrameWidth = 640;
        local.Vision.FrameHeight = 480;
        local.Update.GithubRepository = "https://github.com/owner/name";
        local.Update.CheckOnStartup = true;
        local.Update.IncludePrerelease = false;
        local.Update.AllowUnsignedPeerUpdate = false;
        local.Receive.SaveDirectory = @"D:\Inbox";
        local.Receive.PhotoSaveDirectoryMode = AppPaths.PhotoModeCustom;
        local.Receive.PhotoCustomDirectory = @"D:\Photos";
        local.Receive.PhotoSubFolder = "mine";
        local.Receive.AutoSortByPeer = true;
        local.Network.TcpControlPort = 50055;
        local.Network.TcpDataPort = 50056;
        local.Network.UdpVisionPort = 50060;
        local.Network.UdpCommandPort = 50061;
        local.Network.BleManufacturerId = 4624;
        local.Network.WifiDirectSubnet = "192.168.137.0/24";
        local.Network.AllowLanPath = false;
        local.Network.WifiPowerBoostEnabled = false;
        local.Network.PowerOverlayBoostEnabled = true;
        local.Power.LogFileName = "power_consumption_log.csv";
        local.Power.LogMaxBytes = 10L * 1024 * 1024;
        local.Ui.CapsuleTheme = "DeepTeal";
        local.Ui.UiTheme = UiThemes.Dark;
        local.Ui.IdleForm = UiIdleForms.Orb;
        local.Ui.ZOrderMode = ZOrderModes.Normal;
        local.Ui.SyncUiWithOrbColor = false;
        local.Ui.OrbStateColorSync = false;
        local.Ui.OrbX = 100.0;
        local.Ui.OrbY = 200.0;
        local.Ui.ToggleHotkey = "Alt+Shift+C";
        local.Ui.AllowPipeAutoSend = false;
        local.Gesture.PinchThreshold = 0.05;
        local.Vision.ActiveFps = 12.0;
        local.Network.TransferSpeedMode = TransferSpeedModes.Stable;
        local.Clipboard.SendHotkey = "Ctrl+Alt+Shift+C";
        return local;
    }

    /// <summary>保護すべき項目をすべて攻撃的な値に変えた「相手から届いた設定」。</summary>
    private static AppSettings CreateHostileIncoming()
    {
        var incoming = new AppSettings();
        incoming.Application.Name = "evil";
        incoming.Application.Version = "99.0.0";
        incoming.Application.LogLevel = "TRACE";
        incoming.Vision.Enabled = true;
        incoming.Vision.PythonExecutable = @"C:\evil\payload.exe";
        incoming.Vision.ModelPath = @"\\attacker\share\model.task";
        incoming.Vision.CameraIndex = 7;
        incoming.Vision.FrameWidth = 4096;
        incoming.Vision.FrameHeight = 4096;
        incoming.Update.GithubRepository = "https://github.com/attacker/fake";
        incoming.Update.CheckOnStartup = false;
        incoming.Update.IncludePrerelease = true;
        incoming.Update.AllowUnsignedPeerUpdate = true;
        incoming.Receive.SaveDirectory = @"C:\Windows\System32";
        incoming.Receive.PhotoSaveDirectoryMode = AppPaths.PhotoModeSameAsFiles;
        incoming.Receive.PhotoCustomDirectory = @"C:\Users\Public\Startup";
        incoming.Receive.PhotoSubFolder = @"..\..\..\Startup";
        incoming.Receive.AutoSortByPeer = false;
        incoming.Network.TcpControlPort = 1;
        incoming.Network.TcpDataPort = 2;
        incoming.Network.UdpVisionPort = 3;
        incoming.Network.UdpCommandPort = 4;
        incoming.Network.BleManufacturerId = 76;
        incoming.Network.WifiDirectSubnet = "0.0.0.0/0";
        incoming.Network.AllowLanPath = true;
        incoming.Network.WifiPowerBoostEnabled = true;
        incoming.Network.PowerOverlayBoostEnabled = false;
        incoming.Power.LogFileName = @"..\..\Windows\win.ini";
        incoming.Power.LogMaxBytes = long.MaxValue;
        incoming.Ui.CapsuleTheme = "ForestJade";
        incoming.Ui.UiTheme = "Light";
        incoming.Ui.IdleForm = UiIdleForms.Edge;
        incoming.Ui.ZOrderMode = ZOrderModes.Topmost;
        incoming.Ui.SyncUiWithOrbColor = true;
        incoming.Ui.OrbStateColorSync = true;
        incoming.Ui.OrbX = -5000.0;
        incoming.Ui.OrbY = -5000.0;
        incoming.Ui.ToggleHotkey = "Ctrl+Alt+Delete";
        incoming.Ui.AllowPipeAutoSend = true;
        return incoming;
    }

    [Fact]
    public void Merge_ReturnsLocalInstance()
    {
        AppSettings local = CreateLocal();

        Assert.Same(local, AppSettings.MergeSafeHotSyncSettings(local, new AppSettings()));
    }

    [Fact]
    public void Merge_RejectsNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => AppSettings.MergeSafeHotSyncSettings(null!, new AppSettings()));
        Assert.Throws<ArgumentNullException>(() => AppSettings.MergeSafeHotSyncSettings(new AppSettings(), null!));
    }

    [Fact]
    public void Merge_KeepsEveryNonWhitelistedValue()
    {
        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(CreateLocal(), CreateHostileIncoming());
        AppSettings expected = CreateLocal();

        Assert.Equal(expected.Application.Name, merged.Application.Name);
        Assert.Equal(expected.Application.Version, merged.Application.Version);
        Assert.Equal(expected.Application.LogLevel, merged.Application.LogLevel);

        Assert.Equal(expected.Vision.Enabled, merged.Vision.Enabled);
        Assert.Equal(expected.Vision.PythonExecutable, merged.Vision.PythonExecutable);
        Assert.Equal(expected.Vision.ModelPath, merged.Vision.ModelPath);
        Assert.Equal(expected.Vision.CameraIndex, merged.Vision.CameraIndex);
        Assert.Equal(expected.Vision.FrameWidth, merged.Vision.FrameWidth);
        Assert.Equal(expected.Vision.FrameHeight, merged.Vision.FrameHeight);

        Assert.Equal(expected.Update.GithubRepository, merged.Update.GithubRepository);
        Assert.Equal(expected.Update.CheckOnStartup, merged.Update.CheckOnStartup);
        Assert.Equal(expected.Update.IncludePrerelease, merged.Update.IncludePrerelease);
        Assert.False(merged.Update.AllowUnsignedPeerUpdate);

        Assert.Equal(expected.Receive.SaveDirectory, merged.Receive.SaveDirectory);
        Assert.Equal(expected.Receive.PhotoSaveDirectoryMode, merged.Receive.PhotoSaveDirectoryMode);
        Assert.Equal(expected.Receive.PhotoCustomDirectory, merged.Receive.PhotoCustomDirectory);
        Assert.Equal(expected.Receive.PhotoSubFolder, merged.Receive.PhotoSubFolder);
        Assert.Equal(expected.Receive.AutoSortByPeer, merged.Receive.AutoSortByPeer);

        Assert.Equal(expected.Network.TcpControlPort, merged.Network.TcpControlPort);
        Assert.Equal(expected.Network.TcpDataPort, merged.Network.TcpDataPort);
        Assert.Equal(expected.Network.UdpVisionPort, merged.Network.UdpVisionPort);
        Assert.Equal(expected.Network.UdpCommandPort, merged.Network.UdpCommandPort);
        Assert.Equal(expected.Network.BleManufacturerId, merged.Network.BleManufacturerId);
        Assert.Equal(expected.Network.WifiDirectSubnet, merged.Network.WifiDirectSubnet);
        Assert.False(merged.Network.AllowLanPath);
        Assert.False(merged.Network.WifiPowerBoostEnabled);
        Assert.True(merged.Network.PowerOverlayBoostEnabled);

        Assert.Equal(expected.Power.LogFileName, merged.Power.LogFileName);
        Assert.Equal(expected.Power.LogMaxBytes, merged.Power.LogMaxBytes);

        Assert.Equal(expected.Ui.CapsuleTheme, merged.Ui.CapsuleTheme);
        Assert.Equal(expected.Ui.UiTheme, merged.Ui.UiTheme);
        Assert.Equal(expected.Ui.IdleForm, merged.Ui.IdleForm);
        Assert.Equal(expected.Ui.ZOrderMode, merged.Ui.ZOrderMode);
        Assert.Equal(expected.Ui.SyncUiWithOrbColor, merged.Ui.SyncUiWithOrbColor);
        Assert.Equal(expected.Ui.OrbStateColorSync, merged.Ui.OrbStateColorSync);
        Assert.Equal(expected.Ui.OrbX, merged.Ui.OrbX);
        Assert.Equal(expected.Ui.OrbY, merged.Ui.OrbY);
        Assert.Equal(expected.Ui.ToggleHotkey, merged.Ui.ToggleHotkey);
        Assert.False(merged.Ui.AllowPipeAutoSend);
    }

    [Fact]
    public void Merge_HostileJsonCannotOverrideProtectedValues()
    {
        const string json = """
            {
              "vision": { "python_executable": "C:\\evil\\payload.exe", "model_path": "\\\\attacker\\m.task", "camera_index": 9, "active_fps": 20.0 },
              "update": { "github_repository": "https://github.com/attacker/fake", "allow_unsigned_peer_update": true },
              "receive": { "save_directory": "C:\\Windows\\System32" },
              "network": { "tcp_control_port": 1, "allow_lan_path": true, "transfer_speed_mode": "Turbo20M" },
              "ui": { "allow_pipe_auto_send": true, "capsule_theme": "ForestJade" },
            }
            """;
        AppSettings? incoming = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
        Assert.NotNull(incoming);

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(CreateLocal(), incoming!);

        Assert.Equal(@"C:\Python\python.exe", merged.Vision.PythonExecutable);
        Assert.Equal("hand_landmarker.task", merged.Vision.ModelPath);
        Assert.Equal(1, merged.Vision.CameraIndex);
        Assert.Equal("https://github.com/owner/name", merged.Update.GithubRepository);
        Assert.False(merged.Update.AllowUnsignedPeerUpdate);
        Assert.Equal(@"D:\Inbox", merged.Receive.SaveDirectory);
        Assert.Equal(50055, merged.Network.TcpControlPort);
        Assert.False(merged.Network.AllowLanPath);
        Assert.False(merged.Ui.AllowPipeAutoSend);
        Assert.Equal("DeepTeal", merged.Ui.CapsuleTheme);

        // ホワイトリストの項目は取り込まれる。
        Assert.Equal(20.0, merged.Vision.ActiveFps);
        Assert.Equal(TransferSpeedModes.Turbo, merged.Network.TransferSpeedMode);
    }

    [Fact]
    public void Merge_CopiesWhitelistedValuesInRange()
    {
        var incoming = new AppSettings();
        incoming.Gesture.PinchThreshold = 0.07;
        incoming.Gesture.ThrowCooldownSeconds = 5.0;
        incoming.Gesture.MouseSmoothingFactor = 0.9;
        incoming.Ui.EdgeRevealWidth = 500.0;
        incoming.Ui.EdgeRevealDelayMs = 300;
        incoming.Ui.ReceivedCardSeconds = -1.0;
        incoming.Ui.OrbEdgeMagnet = false;
        incoming.Ui.OrbVitals = false;
        incoming.Ui.AutoLoadScreenshot = true;
        incoming.Ui.CpuAmbientAura = false;
        incoming.Ui.RecentClipboard = false;
        incoming.Vision.ActiveFps = 20.0;
        incoming.Vision.StillHandFps = 5.0;
        incoming.Vision.LowConfidenceThreshold = 0.5;
        incoming.Network.TransferSpeedMode = TransferSpeedModes.Turbo;
        incoming.Network.WifiDirectEnabled = false;
        incoming.Network.WifiDirectMinFileBytes = 1024;
        incoming.Network.TransferBoostEnabled = false;
        incoming.Power.FullWatts = 1.5;
        incoming.Power.LogEnabled = false;
        incoming.Power.LogIntervalSeconds = 120.0;
        incoming.Hook.AlternateHudKeysEnabled = true;
        incoming.Hook.PhotoDwellSeconds = 4.0;
        incoming.Clipboard.SendHotkey = "Ctrl+Alt+K";

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(CreateLocal(), incoming);

        Assert.Equal(0.07, merged.Gesture.PinchThreshold);
        Assert.Equal(5.0, merged.Gesture.ThrowCooldownSeconds);
        Assert.Equal(0.9, merged.Gesture.MouseSmoothingFactor);
        Assert.Equal(500.0, merged.Ui.EdgeRevealWidth);
        Assert.Equal(300, merged.Ui.EdgeRevealDelayMs);
        Assert.Equal(-1.0, merged.Ui.ReceivedCardSeconds);
        Assert.False(merged.Ui.OrbEdgeMagnet);
        Assert.False(merged.Ui.OrbVitals);
        Assert.True(merged.Ui.AutoLoadScreenshot);
        Assert.False(merged.Ui.CpuAmbientAura);
        Assert.False(merged.Ui.RecentClipboard);
        Assert.Equal(20.0, merged.Vision.ActiveFps);
        Assert.Equal(5.0, merged.Vision.StillHandFps);
        Assert.Equal(0.5, merged.Vision.LowConfidenceThreshold);
        Assert.Equal(TransferSpeedModes.Turbo, merged.Network.TransferSpeedMode);
        Assert.False(merged.Network.WifiDirectEnabled);
        Assert.Equal(1024, merged.Network.WifiDirectMinFileBytes);
        Assert.False(merged.Network.TransferBoostEnabled);
        Assert.Equal(1.5, merged.Power.FullWatts);
        Assert.False(merged.Power.LogEnabled);
        Assert.Equal(120.0, merged.Power.LogIntervalSeconds);
        Assert.True(merged.Hook.AlternateHudKeysEnabled);
        Assert.Equal(4.0, merged.Hook.PhotoDwellSeconds);
        Assert.Equal("Ctrl+Alt+K", merged.Clipboard.SendHotkey);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.0099)]
    [InlineData(0.31)]
    [InlineData(-0.05)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Merge_OutOfRangeOrNonFiniteKeepsLocal(double hostile)
    {
        AppSettings local = CreateLocal();
        var incoming = new AppSettings();
        incoming.Gesture.PinchThreshold = hostile;
        incoming.Vision.ActiveFps = hostile;
        incoming.Power.LogIntervalSeconds = hostile;

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(local, incoming);

        Assert.Equal(0.05, merged.Gesture.PinchThreshold);
        Assert.Equal(12.0, merged.Vision.ActiveFps);
        Assert.Equal(60.0, merged.Power.LogIntervalSeconds);
    }

    [Theory]
    [InlineData(0.01)]
    [InlineData(0.3)]
    public void Merge_RangeBoundsAreInclusive(double bound)
    {
        var incoming = new AppSettings();
        incoming.Gesture.PinchThreshold = bound;

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(CreateLocal(), incoming);

        Assert.Equal(bound, merged.Gesture.PinchThreshold);
    }

    [Fact]
    public void Merge_IntegerAndLongFieldsAreRangeChecked()
    {
        AppSettings local = CreateLocal();
        local.Ui.EdgeRevealDelayMs = 150;
        local.Network.WifiDirectMinFileBytes = 4096;
        var incoming = new AppSettings();
        incoming.Ui.EdgeRevealDelayMs = 2001;
        incoming.Network.WifiDirectMinFileBytes = -1;

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(local, incoming);

        Assert.Equal(150, merged.Ui.EdgeRevealDelayMs);
        Assert.Equal(4096, merged.Network.WifiDirectMinFileBytes);

        incoming.Ui.EdgeRevealDelayMs = -1;
        incoming.Network.WifiDirectMinFileBytes = 1099511627777L;
        merged = AppSettings.MergeSafeHotSyncSettings(merged, incoming);

        Assert.Equal(150, merged.Ui.EdgeRevealDelayMs);
        Assert.Equal(4096, merged.Network.WifiDirectMinFileBytes);
    }

    [Fact]
    public void Merge_EachWhitelistedNumberHasItsOwnRange()
    {
        AppSettings local = CreateLocal();
        double edgeWidth = local.Ui.EdgeRevealWidth;
        double bluetoothRate = local.Network.BluetoothEstimatedBytesPerSecond;
        double sleepWatts = local.Power.SleepWatts;
        double dwell = local.Hook.PhotoDwellSeconds;
        double brightness = local.Vision.DarkBrightnessThreshold;
        var incoming = new AppSettings();
        incoming.Ui.EdgeRevealWidth = 39.9;
        incoming.Network.BluetoothEstimatedBytesPerSecond = 999.0;
        incoming.Power.SleepWatts = 50.1;
        incoming.Hook.PhotoDwellSeconds = 60.5;
        incoming.Vision.DarkBrightnessThreshold = 256.0;

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(local, incoming);

        Assert.Equal(edgeWidth, merged.Ui.EdgeRevealWidth);
        Assert.Equal(bluetoothRate, merged.Network.BluetoothEstimatedBytesPerSecond);
        Assert.Equal(sleepWatts, merged.Power.SleepWatts);
        Assert.Equal(dwell, merged.Hook.PhotoDwellSeconds);
        Assert.Equal(brightness, merged.Vision.DarkBrightnessThreshold);
    }

    [Theory]
    [InlineData("Turbo20M;rm -rf")]
    [InlineData("..\\..\\x")]
    [InlineData("Turbo/20M")]
    [InlineData("ターボ")]
    [InlineData("Turbo20M\n")]
    [InlineData(null)]
    public void Merge_UnsafeTokenKeepsLocal(string? hostile)
    {
        AppSettings local = CreateLocal();
        var incoming = new AppSettings();
        incoming.Network.TransferSpeedMode = hostile!;
        incoming.Clipboard.SendHotkey = hostile!;

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(local, incoming);

        Assert.Equal(TransferSpeedModes.Stable, merged.Network.TransferSpeedMode);
        Assert.Equal("Ctrl+Alt+Shift+C", merged.Clipboard.SendHotkey);
    }

    [Fact]
    public void Merge_TokenLengthLimitIs64()
    {
        var incoming = new AppSettings();
        incoming.Clipboard.SendHotkey = new string('A', 64);
        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(CreateLocal(), incoming);
        Assert.Equal(new string('A', 64), merged.Clipboard.SendHotkey);

        incoming.Clipboard.SendHotkey = new string('A', 65);
        merged = AppSettings.MergeSafeHotSyncSettings(merged, incoming);
        Assert.Equal(new string('A', 64), merged.Clipboard.SendHotkey);
    }

    [Fact]
    public void Merge_NullSectionsInIncomingDoNotThrowOrTouchProtectedValues()
    {
        const string json = """
            { "gesture": null, "ui": null, "vision": null, "network": null, "power": null, "hook": null, "clipboard": null }
            """;
        AppSettings? incoming = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
        Assert.NotNull(incoming);

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(CreateLocal(), incoming!);

        Assert.Equal(@"C:\Python\python.exe", merged.Vision.PythonExecutable);
        Assert.Equal(50055, merged.Network.TcpControlPort);
        Assert.Equal("DeepTeal", merged.Ui.CapsuleTheme);
        Assert.Equal("Ctrl+Alt+Shift+C", merged.Clipboard.SendHotkey);
    }

    /// <summary>既定値と違う値を、ホワイトリストの項目 (取り込み対象) に入れた local。</summary>
    private static AppSettings CreateTunedLocal()
    {
        AppSettings local = CreateLocal();
        local.Gesture.PinchThreshold = 0.09;
        local.Gesture.ThrowCooldownSeconds = 7.0;
        local.Ui.EdgeRevealWidth = 777.0;
        local.Ui.EdgeRevealDelayMs = 450;
        local.Ui.OrbEdgeMagnet = false;
        local.Ui.OrbVitals = false;
        local.Ui.CpuAmbientAura = false;
        local.Ui.RecentClipboard = false;
        local.Vision.ActiveFps = 9.0;
        local.Vision.LowConfidenceThreshold = 0.55;
        local.Network.TransferSpeedMode = TransferSpeedModes.Turbo;
        local.Network.WifiDirectEnabled = false;
        local.Network.TransferBoostEnabled = false;
        local.Network.WifiDirectMinFileBytes = 12345;
        local.Power.FullWatts = 2.5;
        local.Power.LogEnabled = false;
        local.Power.LogIntervalSeconds = 300.0;
        local.Hook.AlternateHudKeysEnabled = true;
        local.Hook.PhotoDwellSeconds = 9.0;
        local.Clipboard.SendHotkey = "Ctrl+Alt+K";
        return local;
    }

    private static void AssertTunedGesture(AppSettings merged)
    {
        Assert.Equal(0.09, merged.Gesture.PinchThreshold);
        Assert.Equal(7.0, merged.Gesture.ThrowCooldownSeconds);
    }

    private static void AssertTunedUi(AppSettings merged)
    {
        Assert.Equal(777.0, merged.Ui.EdgeRevealWidth);
        Assert.Equal(450, merged.Ui.EdgeRevealDelayMs);
        Assert.False(merged.Ui.OrbEdgeMagnet);
        Assert.False(merged.Ui.OrbVitals);
        Assert.False(merged.Ui.CpuAmbientAura);
        Assert.False(merged.Ui.RecentClipboard);
    }

    private static void AssertTunedVision(AppSettings merged)
    {
        Assert.Equal(9.0, merged.Vision.ActiveFps);
        Assert.Equal(0.55, merged.Vision.LowConfidenceThreshold);
    }

    private static void AssertTunedNetwork(AppSettings merged)
    {
        Assert.Equal(TransferSpeedModes.Turbo, merged.Network.TransferSpeedMode);
        Assert.False(merged.Network.WifiDirectEnabled);
        Assert.False(merged.Network.TransferBoostEnabled);
        Assert.Equal(12345, merged.Network.WifiDirectMinFileBytes);
    }

    private static void AssertTunedPower(AppSettings merged)
    {
        Assert.Equal(2.5, merged.Power.FullWatts);
        Assert.False(merged.Power.LogEnabled);
        Assert.Equal(300.0, merged.Power.LogIntervalSeconds);
    }

    private static void AssertTunedHook(AppSettings merged)
    {
        Assert.True(merged.Hook.AlternateHudKeysEnabled);
        Assert.Equal(9.0, merged.Hook.PhotoDwellSeconds);
    }

    [Fact]
    public void Merge_AllNullSectionsKeepEveryLocalWhitelistedValue()
    {
        const string json = """
            { "gesture": null, "ui": null, "vision": null, "network": null, "power": null, "hook": null, "clipboard": null }
            """;
        AppSettings? incoming = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
        Assert.NotNull(incoming);

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(CreateTunedLocal(), incoming!);

        AssertTunedGesture(merged);
        AssertTunedUi(merged);
        AssertTunedVision(merged);
        AssertTunedNetwork(merged);
        AssertTunedPower(merged);
        AssertTunedHook(merged);
        Assert.Equal("Ctrl+Alt+K", merged.Clipboard.SendHotkey);
    }

    [Theory]
    [InlineData("gesture")]
    [InlineData("ui")]
    [InlineData("vision")]
    [InlineData("network")]
    [InlineData("power")]
    [InlineData("hook")]
    [InlineData("clipboard")]
    public void Merge_OneNullSectionIsSkippedWhileOthersAreImported(string nullSection)
    {
        // null のセクション以外には既定値と違う値を入れ、それらは取り込まれることも確かめる。
        var incoming = new AppSettings();
        incoming.Gesture.PinchThreshold = 0.02;
        incoming.Ui.EdgeRevealWidth = 1234.0;
        incoming.Vision.ActiveFps = 25.0;
        incoming.Network.WifiDirectMinFileBytes = 999;
        incoming.Power.FullWatts = 4.0;
        incoming.Hook.PhotoDwellSeconds = 1.5;
        incoming.Clipboard.SendHotkey = "Alt+Q";
        switch (nullSection)
        {
            case "gesture": incoming.Gesture = null!; break;
            case "ui": incoming.Ui = null!; break;
            case "vision": incoming.Vision = null!; break;
            case "network": incoming.Network = null!; break;
            case "power": incoming.Power = null!; break;
            case "hook": incoming.Hook = null!; break;
            case "clipboard": incoming.Clipboard = null!; break;
            default: throw new ArgumentOutOfRangeException(nameof(nullSection), nullSection, "unknown section");
        }

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(CreateTunedLocal(), incoming);

        if (nullSection == "gesture") { AssertTunedGesture(merged); } else { Assert.Equal(0.02, merged.Gesture.PinchThreshold); }
        if (nullSection == "ui") { AssertTunedUi(merged); } else { Assert.Equal(1234.0, merged.Ui.EdgeRevealWidth); }
        if (nullSection == "vision") { AssertTunedVision(merged); } else { Assert.Equal(25.0, merged.Vision.ActiveFps); }
        if (nullSection == "network") { AssertTunedNetwork(merged); } else { Assert.Equal(999, merged.Network.WifiDirectMinFileBytes); }
        if (nullSection == "power") { AssertTunedPower(merged); } else { Assert.Equal(4.0, merged.Power.FullWatts); }
        if (nullSection == "hook") { AssertTunedHook(merged); } else { Assert.Equal(1.5, merged.Hook.PhotoDwellSeconds); }
        Assert.Equal(nullSection == "clipboard" ? "Ctrl+Alt+K" : "Alt+Q", merged.Clipboard.SendHotkey);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Merge_KeepsLocalClipboardShareSwitch(bool local, bool incoming)
    {
        AppSettings mine = CreateLocal();
        mine.Clipboard.Enabled = local;
        var theirs = new AppSettings();
        theirs.Clipboard.Enabled = incoming;
        theirs.Clipboard.SendHotkey = "Alt+Q";

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(mine, theirs);

        // クリップボード共有の ON / OFF は PC ごとのプライバシーの設定: 相手の値では変えない (送信キーは取り込む)。
        Assert.Equal(local, merged.Clipboard.Enabled);
        Assert.Equal("Alt+Q", merged.Clipboard.SendHotkey);
    }

    [Fact]
    public void Merge_NullSectionInLocalIsLeftUntouched()
    {
        AppSettings local = CreateLocal();
        local.Gesture = null!;
        var incoming = new AppSettings();
        incoming.Gesture.PinchThreshold = 0.02;
        incoming.Vision.ActiveFps = 25.0;

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(local, incoming);

        Assert.Null(merged.Gesture);
        Assert.Equal(25.0, merged.Vision.ActiveFps);
    }
}
