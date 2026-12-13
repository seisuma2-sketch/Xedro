using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace _1210M14R10;

/// <summary>
/// Windows のモダンスタンバイ (画面 OFF / カバー閉じ) とスリープとの連動 (仕様書 3.11)。
/// - RegisterPowerSettingNotification(GUID_CONSOLE_DISPLAY_STATE) で画面の表示状態の変化だけを受け取る (イベント駆動。周期確認なし)。
/// - 画面 OFF / PBT_APMSUSPEND: カメラを強制的に休止させて起床要求を止め、未接続なら BLE の発信 / 受信を一時停止し、
///   電力の計測タイマーも止める。
/// - 画面 ON (減光を含む) / PBT_APMRESUME*: 通常へ戻す (カメラは自動では起こさない)。
/// - D-05: PBT_APMSUSPEND で通信エンジンへ休止を知らせ (未完了のセッションを閉じ、自動リンクを止める)、復帰
///   (PBT_APMRESUMEAUTOMATIC / PBT_APMRESUMESUSPEND のうち先に届いた 1 回) で Bluetooth / 探索を作り直し、ビジョン エンジンの
///   応答を 1 回だけ確かめる (応答不能なら RestartAsync)。画面の状態は通知を登録し直して今の値を受け取り直す
///   (RegisterPowerSettingNotification は登録の直後に現在の値を 1 回送る)。
/// - PBT_APMPOWERSTATUSCHANGE / GUID_ACDC_POWER_SOURCE: フローティングオーブの PC バイタル連動 (MainWindow.OrbVitals.cs) へ知らせる。
/// </summary>
public partial class MainWindow
{
    private IntPtr _displayStateNotification;
    private IntPtr _acdcNotification;
    private bool _powerHookInstalled;
    // 画面 OFF / スリープ中か (UI スレッドだけで使う)。
    private bool _displayOff;
    // D-05: 前回のスリープからの復帰を処理済みか (RESUMEAUTOMATIC と RESUMESUSPEND の両方が届くため、先の 1 回だけ処理する)。
    private bool _resumeHandled = true;
    private AppTickScheduler? _tickScheduler;

    /// <summary>MainWindow 周辺のタイマーを集約する単一スケジューラ (モダンスタンバイ連動)。</summary>
    private AppTickScheduler TickScheduler => _tickScheduler ??= new AppTickScheduler(Dispatcher);

    /// <summary>画面の表示状態の通知を登録する (OnSourceInitialized で 1 回だけ)。</summary>
    private void InstallPowerNotifications()
    {
        if (_powerHookInstalled)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        HwndSource? source = hwnd == IntPtr.Zero ? null : HwndSource.FromHwnd(hwnd);
        if (source == null)
        {
            return;
        }

        source.AddHook(PowerWndProc);
        _powerHookInstalled = true;
        _displayStateNotification = NativeMethods.RegisterPowerSettingNotification(
            hwnd,
            in NativeMethods.GUID_CONSOLE_DISPLAY_STATE,
            NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);
        if (_displayStateNotification == IntPtr.Zero)
        {
            AppendEvent("[ WARN ] DISPLAY STATE notification unavailable (error " + Marshal.GetLastWin32Error().ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
        }

        // AC / バッテリーの切り替え (オーブの PC バイタル連動)。残量の変化は登録なしで届く PBT_APMPOWERSTATUSCHANGE で受ける。
        _acdcNotification = NativeMethods.RegisterPowerSettingNotification(
            hwnd,
            in NativeMethods.GUID_ACDC_POWER_SOURCE,
            NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);
        if (_acdcNotification == IntPtr.Zero)
        {
            AppendEvent("[ WARN ] AC/DC notification unavailable (error " + Marshal.GetLastWin32Error().ToString(System.Globalization.CultureInfo.InvariantCulture) + "); battery changes are still received");
        }
    }

    /// <summary>終了時: 通知の登録とタイマースケジューラを外す。</summary>
    private void RemovePowerNotifications()
    {
        _tickScheduler?.Dispose();
        _tickScheduler = null;

        if (_displayStateNotification != IntPtr.Zero)
        {
            NativeMethods.UnregisterPowerSettingNotification(_displayStateNotification);
            _displayStateNotification = IntPtr.Zero;
        }

        if (_acdcNotification != IntPtr.Zero)
        {
            NativeMethods.UnregisterPowerSettingNotification(_acdcNotification);
            _acdcNotification = IntPtr.Zero;
        }
    }

    private unsafe IntPtr PowerWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_POWERBROADCAST)
        {
            return IntPtr.Zero;
        }

        int code = (int)wParam.ToInt64();
        switch (code)
        {
            case NativeMethods.PBT_POWERSETTINGCHANGE when lParam != IntPtr.Zero:
                var setting = (NativeMethods.POWERBROADCAST_SETTING*)lParam;
                if (setting->PowerSetting == NativeMethods.GUID_CONSOLE_DISPLAY_STATE && setting->DataLength >= 1)
                {
                    // 0 = OFF、1 = ON、2 = 減光 (まだ利用者が近くにいるため ON 扱い)。
                    SetDisplayOff(setting->Data == 0, "DISPLAY " + (setting->Data == 0 ? "OFF" : setting->Data == 2 ? "DIMMED" : "ON"));
                }
                else if (setting->PowerSetting == NativeMethods.GUID_ACDC_POWER_SOURCE)
                {
                    OnPowerVitalsChanged();
                }

                break;
            case NativeMethods.PBT_APMPOWERSTATUSCHANGE:
                OnPowerVitalsChanged();
                break;
            case NativeMethods.PBT_APMSUSPEND:
                SetDisplayOff(true, "SUSPEND");
                _resumeHandled = false;
                _p2p.OnSystemSuspending();
                break;
            case NativeMethods.PBT_APMRESUMEAUTOMATIC:
            case NativeMethods.PBT_APMRESUMESUSPEND:
                // 復帰直後は画面がまだ OFF のことがあるため、画面の表示はここでは戻さない。続けて届く画面の状態通知 (ON) で戻す。
                if (!_resumeHandled)
                {
                    _resumeHandled = true;
                    OnSystemResumed(hwnd);
                }

                break;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// D-05: スリープからの復帰。通信エンジン (Bluetooth / 探索の作り直し) とビジョン エンジン (応答の確認) へ知らせ、
    /// 画面の状態の通知を登録し直して今の表示状態を受け取り直す (復帰で画面 ON の通知が届かない環境で、画面 OFF の扱いのまま
    /// 探索とカメラが止まり続けないようにする)。登録し直せなければ、画面は ON とみなして通常へ戻す。
    /// </summary>
    private void OnSystemResumed(IntPtr hwnd)
    {
        AppendEvent("[ INFO ] RESUME: re-initializing Bluetooth / discovery and checking the vision engine");
        _p2p.OnSystemResumed();
        _vision.ProbeAfterResume();
        if (_displayStateNotification != IntPtr.Zero)
        {
            NativeMethods.UnregisterPowerSettingNotification(_displayStateNotification);
            _displayStateNotification = IntPtr.Zero;
        }

        _displayStateNotification = NativeMethods.RegisterPowerSettingNotification(
            hwnd,
            in NativeMethods.GUID_CONSOLE_DISPLAY_STATE,
            NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);
        if (_displayStateNotification == IntPtr.Zero)
        {
            SetDisplayOff(false, "RESUME");
        }
    }

    /// <summary>画面 OFF / ON の切り替え。状態が変わった時だけカメラ / BLE / 計測を止める・戻す。</summary>
    private void SetDisplayOff(bool off, string trigger)
    {
        if (_displayOff == off)
        {
            return;
        }

        _displayOff = off;
        _tickScheduler?.SetSuspended(off);
        // 画面 OFF の間は PC 負荷オーラを計測しない。
        UpdateCpuAuraSampling();
        _vision.SetWakeSuppressed(off);
        _p2p.SetDisplayOff(off);
        UpdatePowerPolling();
        if (off)
        {
            StopRetractTimer();
            AppendEvent("[ INFO ] " + trigger + ": camera forced to sleep, auto wake suspended");
        }
        else
        {
            AppendEvent("[ OK ] " + trigger + ": normal operation resumed");
            EvaluateAutoRetract();
            ApplyWindowZOrder();
            if (_uiMode == UiMode.FloatingOrb)
            {
                ScheduleWindowSizeReapply();
                UpdateOrbVisuals();
            }
        }
    }
}
