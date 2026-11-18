using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// 仮想デスクトップへの追従 (仕様書 3.10、2026-10-28 追加)。
/// - コンパクト表示 (MiniCapsule / ThreeRingHud / TopEdgeSensor) は WS_EX_TOOLWINDOW (WS_EX_APPWINDOW を外す) にして、
///   どの仮想デスクトップへ切り替えてもそのまま表示されるようにする。Full に戻す時は元のスタイルに戻してタスクバーへ出す。
///   WPF が WindowStyle の変更で拡張スタイルを作り直しても外れないよう、WM_STYLECHANGING (CaptionButtonWndProc) で維持する。
/// - Full などが別の仮想デスクトップに置き去りになった時は、IVirtualDesktopManager で現在のデスクトップへ移す
///   (前面ウィンドウのデスクトップ ID へ MoveWindowToDesktop。取れない / 移らない時はフォーカスを奪わずに Hide -> Show で
///   OS に現在のデスクトップへ置き直させる)。
/// 呼ぶのは次のイベントの時だけ (周期的な確認はしない。CLAUDE.md 3):
/// 仮想デスクトップの切り替え (Ctrl + Win + 左右 / ハンド ジェスチャー)、他のウィンドウの前面化 (EVENT_SYSTEM_FOREGROUND)、
/// 上端の検出領域 / センサーからの展開、Copilot キー、承認要求、ファイル受信。
/// </summary>
public partial class MainWindow
{
    /// <summary>仮想デスクトップの切り替えアニメーション (DWM の遷移) が終わるのを待ってからもう一度確かめるまでの時間。</summary>
    private static readonly TimeSpan VirtualDesktopSettleDelay = TimeSpan.FromMilliseconds(150);

    private NativeMethods.IVirtualDesktopManager? _virtualDesktopManager;
    private bool _virtualDesktopManagerFailed;
    // コンパクト表示のために WS_EX_TOOLWINDOW を付けているか (WM_STYLECHANGING で維持する)。
    private bool _desktopPinStyle;
    // 起動時のウィンドウが WS_EX_APPWINDOW を持っていたか (Full に戻す時に元へ戻す)。
    private bool _originalAppWindowStyle;
    private bool _virtualDesktopFollowPending;
    private Action? _virtualDesktopFollowAction;
    private DispatcherTimer? _virtualDesktopSettleTimer;

    /// <summary>OnSourceInitialized で 1 回だけ呼ぶ: 元の拡張スタイルを記憶し、ハンドル作成前に決めたスタイルを反映する。</summary>
    private void InstallVirtualDesktopSupport()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        _originalAppWindowStyle = (exStyle & NativeMethods.WS_EX_APPWINDOW) != 0;
        if (_desktopPinStyle)
        {
            WriteDesktopPinStyle(hwnd, reshow: false);
        }
    }

    /// <summary>WM_STYLECHANGING (GWL_EXSTYLE) で書き換える拡張スタイル。コンパクト表示中は全仮想デスクトップに出すツール ウィンドウ。</summary>
    private long ComputeDesktopPinExStyle(long exStyle)
    {
        if (_desktopPinStyle)
        {
            return (exStyle | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW;
        }

        exStyle &= ~NativeMethods.WS_EX_TOOLWINDOW;
        return _originalAppWindowStyle ? exStyle | NativeMethods.WS_EX_APPWINDOW : exStyle;
    }

    /// <summary>
    /// コンパクト表示 (pinned = true) と Full (false) の拡張スタイルを切り替える (SetUiMode から呼ぶ)。
    /// 表示中のウィンドウはタスクバーと仮想デスクトップの扱いを確実に変えるため、フォーカスを奪わずに隠して出し直す。
    /// </summary>
    private void ApplyVirtualDesktopPinStyle(bool pinned)
    {
        if (_desktopPinStyle == pinned)
        {
            return;
        }

        _desktopPinStyle = pinned;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            WriteDesktopPinStyle(hwnd, reshow: IsVisible && !_autoHidden);
        }
    }

    private void WriteDesktopPinStyle(IntPtr hwnd, bool reshow)
    {
        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        long next = ComputeDesktopPinExStyle(exStyle);
        if (next == exStyle)
        {
            return;
        }

        bool wasActive = reshow && IsActive;
        if (reshow)
        {
            Hide();
        }

        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(next));
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
        if (reshow)
        {
            ShowWithoutActivation();
            ApplyWindowZOrder();
            if (wasActive)
            {
                Activate();
            }
        }
    }

    /// <summary>前面のアプリからフォーカスを奪わずにウィンドウを表示する。</summary>
    private void ShowWithoutActivation()
    {
        bool activate = ShowActivated;
        ShowActivated = false;
        try
        {
            Show();
        }
        finally
        {
            ShowActivated = activate;
        }
    }

    /// <summary>
    /// メインウィンドウが現在の仮想デスクトップに無ければ、現在のデスクトップへ移す。非表示 (格納中を含む) なら何もしない
    /// (次に表示した時に OS が現在のデスクトップへ置く)。
    /// </summary>
    private void EnsureOnCurrentVirtualDesktop()
    {
        if (!IsVisible)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || IsOnCurrentVirtualDesktop(hwnd))
        {
            return;
        }

        bool moved = TryMoveToForegroundDesktop(hwnd) && IsOnCurrentVirtualDesktop(hwnd);
        if (!moved)
        {
            // 空の仮想デスクトップ (前面ウィンドウが無い) 等: 隠して出し直すと、OS が現在のデスクトップへ置き直す。
            Hide();
            ShowWithoutActivation();
        }

        ApplyWindowZOrder();

        AppendEvent(moved ? "[ INFO ] WINDOW -> current virtual desktop" : "[ INFO ] WINDOW -> current virtual desktop (re-shown)");
    }

    /// <summary>
    /// 現在の仮想デスクトップ上にあるか。IVirtualDesktopManager が使えない / 失敗した時は DWM の Cloak 理由
    /// (DWM_CLOAKED_SHELL = 別のデスクトップ) で判定する。どちらも判定できなければ true (何もしない)。
    /// </summary>
    private bool IsOnCurrentVirtualDesktop(IntPtr hwnd)
    {
        NativeMethods.IVirtualDesktopManager? manager = GetVirtualDesktopManager();
        if (manager != null && manager.IsWindowOnCurrentVirtualDesktop(hwnd, out int onCurrent) >= 0)
        {
            return onCurrent != 0;
        }

        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0)
        {
            return (cloaked & NativeMethods.DWM_CLOAKED_SHELL) == 0;
        }

        return true;
    }

    /// <summary>前面ウィンドウ (現在のデスクトップにある) のデスクトップ ID が取れれば、そのデスクトップへ移す。</summary>
    private bool TryMoveToForegroundDesktop(IntPtr hwnd)
    {
        NativeMethods.IVirtualDesktopManager? manager = GetVirtualDesktopManager();
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (manager == null || foreground == IntPtr.Zero || foreground == hwnd)
        {
            return false;
        }

        if (manager.GetWindowDesktopId(foreground, out Guid desktopId) < 0 || desktopId == Guid.Empty)
        {
            return false;
        }

        return manager.MoveWindowToDesktop(hwnd, ref desktopId) >= 0;
    }

    /// <summary>IVirtualDesktopManager を UI スレッド (STA) で 1 回だけ作る。作れなければ以後は DWM の Cloak 理由だけで判定する。</summary>
    private NativeMethods.IVirtualDesktopManager? GetVirtualDesktopManager()
    {
        if (_virtualDesktopManager != null || _virtualDesktopManagerFailed)
        {
            return _virtualDesktopManager;
        }

        object? instance = null;
        try
        {
            Type? type = Type.GetTypeFromCLSID(NativeMethods.CLSID_VirtualDesktopManager, throwOnError: false);
            instance = type != null ? Activator.CreateInstance(type) : null;
            _virtualDesktopManager = instance as NativeMethods.IVirtualDesktopManager;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or TargetInvocationException or UnauthorizedAccessException)
        {
            AppendEvent("[ WARN ] VIRTUAL DESKTOP manager: " + ex.Message);
        }

        if (_virtualDesktopManager == null)
        {
            _virtualDesktopManagerFailed = true;
            if (instance != null && Marshal.IsComObject(instance))
            {
                Marshal.FinalReleaseComObject(instance);
            }

            AppendEvent("[ WARN ] VIRTUAL DESKTOP manager unavailable; using the DWM cloak state");
        }

        return _virtualDesktopManager;
    }

    /// <summary>
    /// 仮想デスクトップの切り替え / 前面化の後に追従を予約する。DWM の遷移が終わった後の Background 優先度で 1 回
    /// (続けて届いた通知はまとめる)、切り替え直後 (afterSwitch) はさらに 150 ミリ秒後のワンショット タイマーで 1 回確かめる。
    /// </summary>
    private void ScheduleVirtualDesktopFollow(bool afterSwitch)
    {
        if (!_virtualDesktopFollowPending)
        {
            _virtualDesktopFollowPending = true;
            _virtualDesktopFollowAction ??= RunVirtualDesktopFollow;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, _virtualDesktopFollowAction);
        }

        if (!afterSwitch)
        {
            return;
        }

        if (_virtualDesktopSettleTimer == null)
        {
            _virtualDesktopSettleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = VirtualDesktopSettleDelay };
            _virtualDesktopSettleTimer.Tick += OnVirtualDesktopSettleTimerTick;
        }

        _virtualDesktopSettleTimer.Stop();
        _virtualDesktopSettleTimer.Start();
    }

    private void RunVirtualDesktopFollow()
    {
        _virtualDesktopFollowPending = false;
        EnsureOnCurrentVirtualDesktop();
    }

    private void OnVirtualDesktopSettleTimerTick(object? sender, EventArgs e)
    {
        _virtualDesktopSettleTimer?.Stop();
        EnsureOnCurrentVirtualDesktop();
    }

    /// <summary>他のウィンドウが前面になった (別のデスクトップのウィンドウがアクティブになった / タスクビューから切り替えた / Win+D 等)。</summary>
    private void OnForegroundWindowChanged()
    {
        if (!_autoHidden && _uiMode is UiMode.FloatingOrb or UiMode.MiniCapsule or UiMode.ThreeRingHud)
        {
            // Win+D (デスクトップの表示) 等で最小化・非表示にされるとタスクバーに出ず消えたままになるため、通常表示へ戻す。
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            if (!IsVisible)
            {
                ShowWithoutActivation();
            }

            if (!_compactMenuOpen && (IsTopmostZOrder || _shownApproval != null))
            {
                ApplyWindowZOrder();
            }
        }

        if (IsVisible)
        {
            ScheduleVirtualDesktopFollow(afterSwitch: false);
        }
    }

    /// <summary>終了時: タイマーを止め、COM オブジェクトを解放する。</summary>
    private void DisposeVirtualDesktopSupport()
    {
        if (_virtualDesktopSettleTimer != null)
        {
            _virtualDesktopSettleTimer.Stop();
            _virtualDesktopSettleTimer.Tick -= OnVirtualDesktopSettleTimerTick;
            _virtualDesktopSettleTimer = null;
        }

        if (_virtualDesktopManager != null)
        {
            if (Marshal.IsComObject(_virtualDesktopManager))
            {
                Marshal.FinalReleaseComObject(_virtualDesktopManager);
            }

            _virtualDesktopManager = null;
        }
    }
}
