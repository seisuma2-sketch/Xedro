using System;
using System.Diagnostics;

namespace _1210M14R10;

/// <summary>空間ハンドジェスチャーの操作プロファイル (提案 5)。</summary>
public enum SpatialGestureMode
{
    /// <summary>既定: ファイルのスロー送信 + 仮想デスクトップ切替 (12 秒オートウェイク省電力)。</summary>
    Transfer,

    /// <summary>プレゼン操作: スワイプでスライド送り / 戻し (カメラ継続稼働 + バッテリー保護)。</summary>
    Presentation,

    /// <summary>メディア &amp; スクロール操作: 再生/一時停止・音量・人差し指ジョイスティック縦スクロール。</summary>
    Media,
}

/// <summary>
/// 空間ジェスチャーの「プレゼン・メディア操作モード」(提案 5)。
/// - 0.02W 省電力コンセプトとの両立のため、既定は常に Transfer (オートウェイク) とし、
///   Presentation / Media はユーザーの明示切替セッションでのみカメラを継続稼働させる。
/// - バッテリー駆動かつ残量が下限 (既定 20%) 以下になった場合は自動で Transfer へ戻してカメラを休止する。
/// </summary>
public partial class MainWindow
{
    private const double ScrollDeadZoneTop = 0.36;
    private const double ScrollDeadZoneBottom = 0.64;
    private const long ScrollIntervalMs = 90;

    private SpatialGestureMode _gestureMode = SpatialGestureMode.Transfer;
    private long _lastScrollTimestamp;

    private void InitializeGestureMode()
    {
        if (!AppEdition.IsGestureEdition)
        {
            _gestureMode = SpatialGestureMode.Transfer;
            return;
        }

        _gestureMode = ParseGestureMode(_settings.Vision.GestureMode);
        if (_settings.Vision.Enabled && _gestureMode != SpatialGestureMode.Transfer)
        {
            _vision.SetContinuousMode(true);
        }
    }

    private static SpatialGestureMode ParseGestureMode(string? raw)
    {
        string value = (raw ?? "").Trim();
        if (value.Equals("Presentation", StringComparison.OrdinalIgnoreCase))
        {
            return SpatialGestureMode.Presentation;
        }

        if (value.Equals("Media", StringComparison.OrdinalIgnoreCase))
        {
            return SpatialGestureMode.Media;
        }

        return SpatialGestureMode.Transfer;
    }

    private void SetSpatialGestureMode(SpatialGestureMode mode, bool save = true)
    {
        if (!AppEdition.IsGestureEdition)
        {
            return;
        }

        if (mode != SpatialGestureMode.Transfer && !_settings.Vision.Enabled)
        {
            StatusBarText.Text = "[ WARN ] 先に設定画面で「空間ジェスチャー機能 (Web カメラ)」を ON にしてください";
            AppendEvent("[ WARN ] GESTURE MODE change skipped (vision disabled)");
            return;
        }

        SpatialGestureMode previous = _gestureMode;
        string previousText = _settings.Vision.GestureMode;
        _gestureMode = mode;
        _settings.Vision.GestureMode = mode.ToString();
        _vision.SetContinuousMode(mode != SpatialGestureMode.Transfer);

        string label = FormatGestureModeLabel(mode);
        StatusBarText.Text = "[ OK ] ジェスチャーモード: " + label + (mode != SpatialGestureMode.Transfer ? " (カメラ継続稼働)" : " (省電力オートウェイク)");
        AppendEvent("[ OK ] GESTURE MODE -> " + mode);

        if (save)
        {
            SaveUiPreference("gesture mode " + mode, () =>
            {
                _gestureMode = previous;
                _settings.Vision.GestureMode = previousText;
                _vision.SetContinuousMode(previous != SpatialGestureMode.Transfer);
            });
        }
    }

    private static string FormatGestureModeLabel(SpatialGestureMode mode) => mode switch
    {
        SpatialGestureMode.Presentation => "プレゼン操作 (スライド送り/戻し)",
        SpatialGestureMode.Media => "メディア・スクロール操作",
        _ => "ファイル送信・仮想デスクトップ",
    };

    /// <summary>
    /// 現在の SpatialGestureMode に応じてワンショット ジェスチャーを処理する。
    /// Transfer モードで未処理の場合は false を返し、既存の MainWindow 側処理へフォールバックさせる。
    /// </summary>
    private bool TryHandleSpatialModeGesture(VisionGesture gesture)
    {
        if (_gestureMode == SpatialGestureMode.Transfer)
        {
            return false;
        }

        if (_gestureMode == SpatialGestureMode.Presentation)
        {
            switch (gesture)
            {
                case VisionGesture.SwipeLeft:
                    SystemHookWatcher.SendSlideNavigation(next: false);
                    StatusBarText.Text = "[ OK ] スライド戻し (Left)";
                    return true;
                case VisionGesture.SwipeRight:
                case VisionGesture.Push:
                case VisionGesture.ThrowRelease:
                    SystemHookWatcher.SendSlideNavigation(next: true);
                    StatusBarText.Text = "[ OK ] スライド送り (Right)";
                    return true;
                default:
                    return true;
            }
        }

        // Media モード
        switch (gesture)
        {
            case VisionGesture.SwipeLeft:
                SystemHookWatcher.SendMediaVolumeStep(up: false);
                StatusBarText.Text = "[ OK ] 音量ダウン";
                return true;
            case VisionGesture.SwipeRight:
                SystemHookWatcher.SendMediaVolumeStep(up: true);
                StatusBarText.Text = "[ OK ] 音量アップ";
                return true;
            case VisionGesture.Push:
            case VisionGesture.RightClickPose:
            case VisionGesture.ThrowRelease:
                SystemHookWatcher.SendMediaPlayPause();
                StatusBarText.Text = "[ OK ] メディア再生 / 一時停止";
                return true;
            default:
                return true;
        }
    }

    /// <summary>Media モード中、人差し指立て (Point) の上下位置に応じてジョイスティック型縦スクロールを送出する。</summary>
    private void ProcessMediaScrollFrame(VisionFrame frame)
    {
        if (_gestureMode != SpatialGestureMode.Media || !frame.Hand || frame.Gesture != VisionGesture.Point)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_lastScrollTimestamp != 0)
        {
            double elapsedMs = (now - _lastScrollTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs < ScrollIntervalMs)
            {
                return;
            }
        }

        float y = frame.Y;
        int delta = 0;
        if (y < ScrollDeadZoneTop)
        {
            double intensity = Math.Clamp((ScrollDeadZoneTop - y) / ScrollDeadZoneTop, 0.2, 1.0);
            delta = (int)Math.Round(120 * intensity);
        }
        else if (y > ScrollDeadZoneBottom)
        {
            double intensity = Math.Clamp((y - ScrollDeadZoneBottom) / (1.0 - ScrollDeadZoneBottom), 0.2, 1.0);
            delta = -(int)Math.Round(120 * intensity);
        }

        if (delta != 0)
        {
            _lastScrollTimestamp = now;
            SystemHookWatcher.SendVerticalScroll(delta);
        }
    }

    /// <summary>バッテリー残量が下限以下になった場合、カメラ常時稼働モードを自動解除して省電力待機へ戻す。</summary>
    private void EnforceGestureModeBatteryGuard(PowerSample sample)
    {
        if (_gestureMode == SpatialGestureMode.Transfer || sample.AcOnline || !sample.BatteryPresent || sample.BatteryPercent < 0)
        {
            return;
        }

        int floor = Math.Clamp(_settings.Vision.MediaModeBatteryFloorPercent, 5, 50);
        if (sample.BatteryPercent <= floor)
        {
            SetSpatialGestureMode(SpatialGestureMode.Transfer, save: false);
            StatusBarText.Text = "[ WARN ] バッテリー残量低下 (" + sample.BatteryPercent.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%) のためカメラ常時稼働モードを自動停止しました";
            AppendEvent("[ WARN ] GESTURE MODE auto-stopped by battery guard");
        }
    }
}
