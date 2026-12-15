using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace _1210M14R10;

/// <summary>
/// 起動時に Windows タスクトレイ（通知領域）へ Xedro アイコンを常駐させる。
/// - 左クリック / ダブルクリック: Xedro を前面へ表示・復帰
/// - 右クリック: 「表示」「設定」「終了」の簡易メニューを表示
/// - Explorer 再起動時 (TaskbarCreated) にも自動再登録し、終了時は確実に削除する。
/// </summary>
public partial class MainWindow
{
    private const uint TrayIconId = 1;
    private const int WmTrayCallback = 0x8000 + 0x101; // WM_APP + 0x101
    private const uint NimAdd = 0x00000000;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;

    private const uint CmdTrayShow = 1001;
    private const uint CmdTraySettings = 1002;
    private const uint CmdTrayExit = 1003;

    private HwndSource? _trayHwndSource;
    private IntPtr _trayIconHandle;
    private bool _trayAdded;
    private uint _taskbarCreatedMsg;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrayPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractAssociatedIconW(IntPtr hInst, string lpIconPath, ref ushort lpiIcon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out TrayPoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private void InstallTrayIcon()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
        _trayHwndSource = HwndSource.FromHwnd(hwnd);
        _trayHwndSource?.AddHook(TrayWndProc);

        if (_trayIconHandle == IntPtr.Zero)
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                ushort idx = 0;
                _trayIconHandle = ExtractAssociatedIconW(IntPtr.Zero, exePath, ref idx);
            }
        }

        AddTrayIconInternal(hwnd);
    }

    private void AddTrayIconInternal(IntPtr hwnd)
    {
        var data = new NotifyIconData
        {
            cbSize = Marshal.SizeOf<NotifyIconData>(),
            hWnd = hwnd,
            uID = TrayIconId,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayCallback,
            hIcon = _trayIconHandle,
            szTip = $"Xedro v{AppVersion.Current}",
        };

        _trayAdded = Shell_NotifyIconW(NimAdd, ref data);
    }

    private void RemoveTrayIcon()
    {
        if (_trayHwndSource != null)
        {
            _trayHwndSource.RemoveHook(TrayWndProc);
            IntPtr hwnd = _trayHwndSource.Handle;
            if (_trayAdded && hwnd != IntPtr.Zero)
            {
                var data = new NotifyIconData
                {
                    cbSize = Marshal.SizeOf<NotifyIconData>(),
                    hWnd = hwnd,
                    uID = TrayIconId,
                };
                Shell_NotifyIconW(NimDelete, ref data);
                _trayAdded = false;
            }
            _trayHwndSource = null;
        }

        if (_trayIconHandle != IntPtr.Zero)
        {
            DestroyIcon(_trayIconHandle);
            _trayIconHandle = IntPtr.Zero;
        }
    }

    private IntPtr TrayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            AddTrayIconInternal(hwnd);
            return IntPtr.Zero;
        }

        if (msg == WmTrayCallback)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg is WmLButtonUp or WmLButtonDblClk)
            {
                RestoreFromTray();
                handled = true;
            }
            else if (mouseMsg == WmRButtonUp)
            {
                ShowTrayContextMenu(hwnd);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void RestoreFromTray()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void ShowTrayContextMenu(IntPtr hwnd)
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            AppendMenuW(menu, MfString, (UIntPtr)CmdTrayShow, "Xedro を表示");
            AppendMenuW(menu, MfString, (UIntPtr)CmdTraySettings, "設定を開く");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)CmdTrayExit, "終了");

            GetCursorPos(out TrayPoint pt);
            SetForegroundWindow(hwnd);
            uint cmd = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton, pt.X, pt.Y, hwnd, IntPtr.Zero);
            switch (cmd)
            {
                case CmdTrayShow:
                    RestoreFromTray();
                    break;
                case CmdTraySettings:
                    RestoreFromTray();
                    SetUiMode(UiMode.Full);
                    SettingsButton_Click(this, new RoutedEventArgs());
                    break;
                case CmdTrayExit:
                    Close();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }
}
