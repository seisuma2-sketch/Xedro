using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// フローティングオーブの PC バイタル連動 (星の呼吸。ui.orb_vitals、既定 ON)。周期的な確認は一切せず (待機中 0 FPS のまま)、
/// Windows の電源の通知 (WM_POWERBROADCAST の PBT_APMPOWERSTATUSCHANGE / PBT_POWERSETTINGCHANGE (GUID_ACDC_POWER_SOURCE)) と、
/// オーブの見た目を更新する時 (モードの切り替え / ホバー / 状態の変化) にだけ反映する:
/// - 赤色巨星: バッテリー駆動中で残量 20% 以下の間、未接続・未装填の待機中のオーブを赤色巨星 (#FF3B30 -> #991B1B) の色にする。
/// - 充電のキラリ: AC 電源につないだ時 / 充電中に残量が 100% に届いた時、1 等星の光条を 1.2 秒だけキラッと瞬かせる
///   (Freeze 済みのキーフレーム アニメーション + 終わりを知らせるワンショット タイマー。終われば即座に止める)。
/// - 深夜の減光: 23:00 - 05:00 の 2 等星の待機中は、不透明度を 0.45 に抑える (時刻は見た目を更新する時に読む。時刻の変化だけでは更新しない)。
/// </summary>
public partial class MainWindow
{
    /// <summary>赤色巨星にするバッテリー残量 (%) の上限。</summary>
    private const int RedGiantBatteryPercent = 20;
    private const int NightStartHour = 23;
    private const int NightEndHour = 5;

    private static readonly TimeSpan s_twinkleDuration = TimeSpan.FromMilliseconds(1200);
    private static readonly DoubleAnimationUsingKeyFrames s_twinkleAnimation = CreateTwinkleAnimation();

    private bool _vitalsKnown;
    private bool _vitalsOnAc;
    private int _vitalsPercent = -1;
    private bool _vitalsHasBattery;
    private bool _orbTwinkling;
    private DispatcherTimer? _orbTwinkleTimer;

    /// <summary>PC バイタル連動が ON か (ui.orb_vitals)。</summary>
    private bool IsOrbVitalsEnabled => _settings.Ui.OrbVitals;

    /// <summary>赤色巨星の色にするか: バイタル連動 ON、バッテリーあり、バッテリー駆動中、残量 20% 以下。</summary>
    private bool IsOrbRedGiant =>
        IsOrbVitalsEnabled && _vitalsKnown && _vitalsHasBattery && !_vitalsOnAc && _vitalsPercent >= 0 && _vitalsPercent <= RedGiantBatteryPercent;

    /// <summary>深夜の減光をするか: バイタル連動 ON で、今が 23:00 - 05:00。</summary>
    private bool IsOrbNightDim
    {
        get
        {
            if (!IsOrbVitalsEnabled)
            {
                return false;
            }

            int hour = DateTime.Now.Hour;
            return hour >= NightStartHour || hour < NightEndHour;
        }
    }

    private static DoubleAnimationUsingKeyFrames CreateTwinkleAnimation()
    {
        // 明るい -> 一瞬沈む -> キラッと全光量 -> 少し沈む -> 全光量。最後は 1.0 のまま止まる。
        var animation = new DoubleAnimationUsingKeyFrames { Duration = new Duration(s_twinkleDuration), FillBehavior = FillBehavior.Stop };
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0.3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220))));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(480))));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0.55, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(760))));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(s_twinkleDuration)));
        animation.Freeze();
        return animation;
    }

    /// <summary>起動時に 1 回: 今の電源の状態を読む (キラリは出さない)。</summary>
    private void InitializeOrbVitals()
    {
        ReadPowerVitals(out _, out _);
    }

    /// <summary>
    /// 電源の状態が変わった (WM_POWERBROADCAST から。UI スレッド)。AC につないだ / 充電で 100% に届いた時はキラリを 1 回だけ出し、
    /// オーブの色 (赤色巨星) を合わせる。
    /// </summary>
    private void OnPowerVitalsChanged()
    {
        ReadPowerVitals(out bool pluggedIn, out bool reachedFull);
        if ((pluggedIn || reachedFull) && IsOrbVitalsEnabled && _uiMode == UiMode.FloatingOrb)
        {
            StartOrbTwinkle(pluggedIn ? "AC connected" : "battery full");
        }

        if (_uiMode == UiMode.FloatingOrb)
        {
            UpdateOrbVisuals();
        }
    }

    /// <summary>GetSystemPowerStatus で AC / 残量を読み、前回からの変化 (AC につないだ / 100% に届いた) を返す。</summary>
    private void ReadPowerVitals(out bool pluggedIn, out bool reachedFull)
    {
        pluggedIn = false;
        reachedFull = false;
        if (!NativeMethods.GetSystemPowerStatus(out NativeMethods.SYSTEM_POWER_STATUS status))
        {
            return;
        }

        bool onAc = status.ACLineStatus == NativeMethods.AC_LINE_ONLINE;
        bool hasBattery = (status.BatteryFlag & NativeMethods.BATTERY_FLAG_NO_BATTERY) == 0;
        int percent = status.BatteryLifePercent == NativeMethods.BATTERY_PERCENTAGE_UNKNOWN ? -1 : status.BatteryLifePercent;
        if (_vitalsKnown)
        {
            pluggedIn = onAc && !_vitalsOnAc;
            reachedFull = hasBattery && onAc && percent >= 100 && _vitalsPercent >= 0 && _vitalsPercent < 100;
        }

        bool lowBefore = IsOrbRedGiant;
        _vitalsKnown = true;
        _vitalsOnAc = onAc;
        _vitalsHasBattery = hasBattery;
        _vitalsPercent = percent;
        bool lowNow = IsOrbRedGiant;
        if (lowNow != lowBefore)
        {
            AppendEvent(lowNow
                ? "[ WARN ] ORB VITALS battery " + percent.ToString(CultureInfo.InvariantCulture) + "% on battery -> red giant"
                : "[ INFO ] ORB VITALS battery recovered (" + (onAc ? "AC" : percent.ToString(CultureInfo.InvariantCulture) + "%") + ")");
        }
    }

    /// <summary>1 等星の光条を 1.2 秒だけキラッと瞬かせる (ワンショット。動いている間に重ねて呼ばれたら出し直す)。</summary>
    private void StartOrbTwinkle(string reason)
    {
        if (_orbTwinkleTimer == null)
        {
            _orbTwinkleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = s_twinkleDuration };
            _orbTwinkleTimer.Tick += OnOrbTwinkleTimerTick;
        }

        _orbTwinkleTimer.Stop();
        _orbTwinkling = true;
        UpdateOrbVisuals();
        OrbStar.BeginAnimation(OpacityProperty, s_twinkleAnimation);
        _orbTwinkleTimer.Start();
        AppendEvent("[ INFO ] ORB VITALS twinkle (" + reason + ")");
    }

    private void OnOrbTwinkleTimerTick(object? sender, EventArgs e)
    {
        StopOrbTwinkle();
        if (_uiMode == UiMode.FloatingOrb)
        {
            UpdateOrbVisuals();
        }
    }

    /// <summary>キラリを止めて、光条の不透明度のアニメーションを外す (タイマーも止める)。</summary>
    private void StopOrbTwinkle()
    {
        _orbTwinkleTimer?.Stop();
        if (!_orbTwinkling)
        {
            return;
        }

        _orbTwinkling = false;
        OrbStar.BeginAnimation(OpacityProperty, null);
    }

    /// <summary>右クリック メニュー: PC バイタル連動の ON / OFF を切り替えて保存し、その場で見た目に反映する。</summary>
    private void ToggleOrbVitals()
    {
        bool enabled = !_settings.Ui.OrbVitals;
        _settings.Ui.OrbVitals = enabled;
        SaveUiPreference("orb vitals " + (enabled ? "on" : "off"), () => _settings.Ui.OrbVitals = !enabled);
        if (!enabled)
        {
            StopOrbTwinkle();
        }

        if (_uiMode == UiMode.FloatingOrb)
        {
            UpdateOrbVisuals();
        }
    }

    /// <summary>終了時: キラリのワンショット タイマーを止める。</summary>
    private void DisposeOrbVitals()
    {
        StopOrbTwinkle();
        if (_orbTwinkleTimer != null)
        {
            _orbTwinkleTimer.Tick -= OnOrbTwinkleTimerTick;
            _orbTwinkleTimer = null;
        }
    }
}
