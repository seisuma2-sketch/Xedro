using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace _1210M14R10;

/// <summary>
/// キーボードからのアプリ呼び出し (ui.toggle_hotkey、既定 Alt+Shift+C。2026-10-31 ユーザー指示)。
/// - RegisterHotKey (MOD_NOREPEAT) で登録し、WM_HOTKEY が届いた時だけ動く (キー入力の監視や LL フックは使わない)。
/// - 隠れている / 格納中 / 最小化 / 非アクティブなら、現在の仮想デスクトップで最前面に出してアクティブにする。
/// - 既に表示されていてアクティブなら、コンパクト表示は格納 (TopEdgeSensor の完全自動隠蔽)、Full は最小化する。
/// - 他のアプリが同じキーを使っている場合は [ WARN ] を記録して続行する (ボタン / 上端タッチからの操作はそのまま使える)。
/// </summary>
public partial class MainWindow
{
    /// <summary>RegisterHotKey の ID (このウィンドウの中で一意。クリップボード送信は 0x1210)。</summary>
    private const int UiToggleHotkeyId = 0x1211;
    /// <summary>ui.toggle_hotkey の既定値 (設定画面の [ 既定 ])。</summary>
    private const string DefaultUiToggleHotkey = "Alt+Shift+C";

    private bool _uiToggleHotkeyRegistered;
    private bool _uiToggleHookAdded;
    /// <summary>設定画面に出す登録状態 (登録の試行ごとに更新)。</summary>
    private string _uiToggleHotkeyStatus = "";
    /// <summary>
    /// ホットキーで呼び出したコンパクト表示を、マウスがウィンドウの外にあっても 3.5 秒で自動格納しない
    /// (他のウィンドウへフォーカスが移るか、マウスが一度ウィンドウに入ったら通常の自動格納へ戻す)。
    /// </summary>
    private bool _uiHotkeyRevealHold;
    /// <summary>設定画面で編集中の ui.toggle_hotkey ([ 保存 ] まで反映しない)。</summary>
    private string _settingsToggleHotkey = "";

    /// <summary>ui.toggle_hotkey を登録する (登録済みなら先に解放する。設定の変更時にも呼ぶ)。空なら登録しない。</summary>
    private void InstallUiToggleHotkey()
    {
        RemoveUiToggleHotkey();
        string setting = (_settings.Ui.ToggleHotkey ?? "").Trim();
        if (setting.Length == 0)
        {
            _uiToggleHotkeyStatus = "[ INFO ] 無効 (未設定)";
            AppendEvent("[ INFO ] UI hotkey disabled (ui.toggle_hotkey is empty)");
            return;
        }

        if (!TryParseHotkey(setting, out uint modifiers, out uint key))
        {
            _uiToggleHotkeyStatus = "[ WARN ] 形式が正しくありません: " + setting;
            AppendEvent("[ WARN ] UI hotkey invalid: " + setting);
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        HwndSource? source = hwnd == IntPtr.Zero ? null : HwndSource.FromHwnd(hwnd);
        if (source == null)
        {
            return;
        }

        if (!_uiToggleHookAdded)
        {
            source.AddHook(UiToggleHotkeyWndProc);
            _uiToggleHookAdded = true;
        }

        _uiToggleHotkeyRegistered = NativeMethods.RegisterHotKey(hwnd, UiToggleHotkeyId, modifiers | NativeMethods.MOD_NOREPEAT, key);
        if (_uiToggleHotkeyRegistered)
        {
            _uiToggleHotkeyStatus = "[ OK ] 登録済み: " + setting;
            AppendEvent("[ OK ] UI hotkey " + setting);
        }
        else
        {
            int error = Marshal.GetLastWin32Error();
            _uiToggleHotkeyStatus = "[ WARN ] 他のアプリが使用中: " + setting;
            AppendEvent("[ WARN ] UI hotkey " + setting + " is used by another app (error " + error.ToString(CultureInfo.InvariantCulture) + ")");
        }
    }

    private void RemoveUiToggleHotkey()
    {
        if (!_uiToggleHotkeyRegistered)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(hwnd, UiToggleHotkeyId);
        }

        _uiToggleHotkeyRegistered = false;
    }

    private IntPtr UiToggleHotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt64() == UiToggleHotkeyId)
        {
            handled = true;
            if (SettingsToggleHotkeyBox.IsKeyboardFocused)
            {
                // 設定画面でキーを入力中: 登録済みのキーは WM_HOTKEY に変わって TextBox へ届かないため、ここで入力として受け取る。
                _settingsToggleHotkey = (_settings.Ui.ToggleHotkey ?? "").Trim();
                UpdateSettingsToggleHotkeyText();
            }
            else
            {
                ToggleUiFromHotkey();
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>表示されていてアクティブなら格納 / 最小化、それ以外なら最前面に出してアクティブにする。</summary>
    private void ToggleUiFromHotkey()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        bool foreground = hwnd != IntPtr.Zero && NativeMethods.GetForegroundWindow() == hwnd;
        // オーブは格納の一形態として扱う (押すとカプセルへ展開する)。
        bool shown = IsVisible &&
                     !_autoHidden &&
                     _uiMode is not (UiMode.TopEdgeSensor or UiMode.FloatingOrb) &&
                     WindowState != WindowState.Minimized;
        if (shown && (IsActive || foreground))
        {
            StowFromHotkey();
        }
        else
        {
            SummonFromHotkey();
        }
    }

    /// <summary>格納中なら展開し、最小化 / 非表示から戻して、現在の仮想デスクトップで最前面に出してアクティブにする。</summary>
    private void SummonFromHotkey()
    {
        _retractTimer?.Stop();
        if (_uiMode == UiMode.TopEdgeSensor)
        {
            // 完全自動隠蔽 (または極小バー) から直前のモード (カプセル / リング) へ展開する (SetUiMode の中で EndAutoHide)。
            SetUiMode(_lastCompactMode);
        }
        else if (_uiMode == UiMode.FloatingOrb)
        {
            SetUiMode(UiMode.MiniCapsule);
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Show();
        // 別の仮想デスクトップに置き去りなら、Activate (デスクトップごと切り替わる) の前に現在のデスクトップへ移す。
        EnsureOnCurrentVirtualDesktop();

        // 一時的に最前面にしてから Activate し、フォアグラウンドへ確実に引き上げる (WM_HOTKEY を受けたプロセスは前面化を許される)。
        // コンパクト表示は常に最前面のため、元の Topmost へ戻す (Full だけ false に戻る)。
        bool topmost = Topmost;
        Topmost = true;
        Activate();
        Topmost = topmost;

        _uiHotkeyRevealHold = _uiMode != UiMode.Full;
        EvaluateAutoRetract();
        AppendEvent("[ INFO ] UI shown (hotkey)");
    }

    /// <summary>コンパクト表示は格納 (完全自動隠蔽)、Full は最小化する。承認待ちの間は承認バーを隠さない。</summary>
    private void StowFromHotkey()
    {
        if (_shownApproval != null)
        {
            StatusBarText.Text = "[ INFO ] Approval pending  -  answer it before hiding the window";
            AppendEvent("[ INFO ] UI hotkey: approval pending, not hidden");
            return;
        }

        _uiHotkeyRevealHold = false;
        if (_uiMode == UiMode.Full)
        {
            WindowState = WindowState.Minimized;
            AppendEvent("[ INFO ] UI minimized (hotkey)");
            return;
        }

        // カプセル / リング: 上端 (下側配置は下端) へ格納する。フックを登録できない環境は SetUiMode の中で極小バーになる。
        SetUiMode(UiMode.TopEdgeSensor);
        AppendEvent("[ INFO ] UI stowed (hotkey)");
    }

    /// <summary>他のウィンドウへフォーカスが移った: ホットキーで出した表示も通常の自動格納へ戻す。</summary>
    private void ReleaseUiHotkeyRevealHold()
    {
        if (!_uiHotkeyRevealHold)
        {
            return;
        }

        _uiHotkeyRevealHold = false;
        EvaluateAutoRetract();
    }

    // ==================================================================
    // 設定画面: アプリ呼び出しキー
    // ==================================================================

    /// <summary>
    /// キー入力欄: 修飾キー (Ctrl / Alt / Shift / Win) + 英字 / 数字 / F1 - F24 を押すと、その組み合わせを設定する。
    /// 修飾キーなしの Back / Delete で無効 (空) にする。Tab はフォーカス移動、ESC は設定画面を閉じる (Window_PreviewKeyDown)。
    /// </summary>
    private void SettingsToggleHotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys modifiers = Keyboard.Modifiers;
        if (key == Key.Tab && (modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
        {
            return;
        }

        e.Handled = true;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            // 修飾キーだけ: 続けて押す本体のキーを待つ。
            return;
        }

        if (modifiers == ModifierKeys.None && key is Key.Back or Key.Delete)
        {
            _settingsToggleHotkey = "";
            UpdateSettingsToggleHotkeyText();
            return;
        }

        string? keyName = key switch
        {
            >= Key.A and <= Key.Z => ((char)('A' + (key - Key.A))).ToString(),
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            >= Key.F1 and <= Key.F24 => "F" + (key - Key.F1 + 1).ToString(CultureInfo.InvariantCulture),
            _ => null,
        };
        if (keyName == null || modifiers == ModifierKeys.None)
        {
            SettingsToggleHotkeyStatus.Text = "[ WARN ] Ctrl / Alt / Shift / Win と、英字 / 数字 / F1 - F24 を組み合わせてください";
            return;
        }

        string candidate = string.Concat(
            (modifiers & ModifierKeys.Control) != 0 ? "Ctrl+" : "",
            (modifiers & ModifierKeys.Alt) != 0 ? "Alt+" : "",
            (modifiers & ModifierKeys.Shift) != 0 ? "Shift+" : "",
            (modifiers & ModifierKeys.Windows) != 0 ? "Win+" : "",
            keyName);
        if (!TryParseHotkey(candidate, out _, out _))
        {
            SettingsToggleHotkeyStatus.Text = "[ WARN ] このキーは使えません: " + candidate;
            return;
        }

        _settingsToggleHotkey = candidate;
        UpdateSettingsToggleHotkeyText();
    }

    private void SettingsToggleHotkeyPresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string value })
        {
            _settingsToggleHotkey = value == "default" ? DefaultUiToggleHotkey : "";
            UpdateSettingsToggleHotkeyText();
        }
    }

    private void UpdateSettingsToggleHotkeyText()
    {
        SettingsToggleHotkeyBox.Text = _settingsToggleHotkey.Length == 0 ? "(無効)" : _settingsToggleHotkey;
        string saved = (_settings.Ui.ToggleHotkey ?? "").Trim();
        SettingsToggleHotkeyStatus.Text = string.Equals(_settingsToggleHotkey, saved, StringComparison.OrdinalIgnoreCase)
            ? _uiToggleHotkeyStatus
            : "[ INFO ] [ 保存 ] で登録し直します";
    }
}
