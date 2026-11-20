using System;
using System.Runtime.InteropServices;

namespace _1210M14R10;

/// <summary>
/// Win32 / NT API の P/Invoke 宣言集約 (CLAUDE.md 7.4)。
/// 外部プロセスを起動せず、すべてこのクラス経由で OS を直接操作する。
/// </summary>
internal static unsafe class NativeMethods
{
    // ==================================================================
    // 省電力・プロセス制御 (kernel32)
    // ==================================================================
    public const uint IDLE_PRIORITY_CLASS = 0x00000040;
    public const uint NORMAL_PRIORITY_CLASS = 0x00000020;
    public const uint ABOVE_NORMAL_PRIORITY_CLASS = 0x00008000;

    public const int ProcessPowerThrottling = 4;
    public const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    public const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    public const int RelationProcessorCore = 0;
    public const ushort ALL_PROCESSOR_GROUPS = 0xFFFF;

    public const int THREAD_PRIORITY_TIME_CRITICAL = 15;

    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessAffinityMask(IntPtr hProcess, IntPtr dwProcessAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessAffinityMask(IntPtr hProcess, out UIntPtr lpProcessAffinityMask, out UIntPtr lpSystemAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetLogicalProcessorInformationEx(int relationshipType, byte* buffer, ref uint returnedLength);

    [DllImport("kernel32.dll")]
    public static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandleW(string? lpModuleName);

    // ==================================================================
    // ジョブオブジェクト (子プロセスの寿命管理)
    // ==================================================================
    public const int JobObjectExtendedLimitInformation = 9;
    public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    // ==================================================================
    // 電源・電力監視 (kernel32 / powrprof)
    // ==================================================================
    public const int SystemBatteryState = 5;
    public const byte AC_LINE_ONLINE = 1;
    public const byte BATTERY_FLAG_NO_BATTERY = 128;
    public const byte BATTERY_PERCENTAGE_UNKNOWN = 255;
    public const int BATTERY_UNKNOWN_RATE = unchecked((int)0x80000000);

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_BATTERY_STATE
    {
        public byte AcOnLine;
        public byte BatteryPresent;
        public byte Charging;
        public byte Discharging;
        public byte Spare1;
        public byte Spare2;
        public byte Spare3;
        public byte Tag;
        public uint MaxCapacity;
        public uint RemainingCapacity;
        public int Rate;
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    /// <summary>PC 全体の累積のアイドル / カーネル (アイドルを含む) / ユーザー時間 (FILETIME = 100ns 単位)。PC 負荷オーラに使用する。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetSystemTimes(out long lpIdleTime, out long lpKernelTime, out long lpUserTime);

    /// <summary>プロセスの累積 CPU 時間 (FILETIME = 100ns 単位)。Python エンジンの CPU 使用率算出に使用する。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("powrprof.dll")]
    public static extern uint CallNtPowerInformation(
        int informationLevel,
        IntPtr inputBuffer,
        uint inputBufferLength,
        out SYSTEM_BATTERY_STATE outputBuffer,
        uint outputBufferLength);

    // ==================================================================
    // 電源プランの値の読み書き (powrprof。転送中のワイヤレス アダプターの省電力モードの一時解除: WirelessPowerBoost)
    // ==================================================================

    /// <summary>電源プランのサブグループ「ワイヤレス アダプターの設定」。</summary>
    public static readonly Guid GUID_WIRELESS_ADAPTER_SUBGROUP = new("19CBB8FA-5279-450E-9FAC-8A3D5FEDD0C1");

    /// <summary>「ワイヤレス アダプターの設定」-「省電力モード」 (0 = 最大パフォーマンス / 1 = 省電力 (低) / 2 = 省電力 (中) / 3 = 省電力 (高))。</summary>
    public static readonly Guid GUID_WIRELESS_POWER_SAVING_MODE = new("12BBEBE6-58D6-4636-95BB-3217EF867C1A");

    /// <summary>ワイヤレス アダプターの省電力モードの「最大パフォーマンス」の値。</summary>
    public const uint WIRELESS_POWER_MAX_PERFORMANCE = 0;

    /// <summary>今の電源プランの GUID を返す。成功は ERROR_SUCCESS (0)。activeScheme は LocalFree で解放する。</summary>
    [DllImport("powrprof.dll")]
    public static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activeScheme);

    [DllImport("powrprof.dll")]
    public static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, in Guid schemeGuid, in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, out uint acValueIndex);

    [DllImport("powrprof.dll")]
    public static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, in Guid schemeGuid, in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, out uint dcValueIndex);

    [DllImport("powrprof.dll")]
    public static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, in Guid schemeGuid, in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, uint acValueIndex);

    [DllImport("powrprof.dll")]
    public static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, in Guid schemeGuid, in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, uint dcValueIndex);

    /// <summary>電源プランを有効にする (書き換えた値をドライバへ反映させるため、同じプランを有効にし直す)。</summary>
    [DllImport("powrprof.dll")]
    public static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, in Guid schemeGuid);

    [DllImport("kernel32.dll")]
    public static extern IntPtr LocalFree(IntPtr hMem);

    // ==================================================================
    // 転送中のスリープ抑制 (PowerCreateRequest) と Windows 電源モードオーバーレイ
    // ==================================================================

    public const uint POWER_REQUEST_CONTEXT_VERSION = 0;
    public const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 0x1;
    public const int PowerRequestSystemRequired = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct POWER_REQUEST_CONTEXT
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string SimpleReasonString;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr PowerCreateRequest(ref POWER_REQUEST_CONTEXT Context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PowerSetRequest(IntPtr PowerRequestHandle, int RequestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PowerClearRequest(IntPtr PowerRequestHandle, int RequestType);

    public static readonly Guid GUID_POWER_OVERLAY_BEST_EFFICIENCY = new("961CC777-2547-4F9D-8174-7D86181B8A7A");
    public static readonly Guid GUID_POWER_OVERLAY_BALANCED = Guid.Empty;
    public static readonly Guid GUID_POWER_OVERLAY_BEST_PERFORMANCE = new("DED574B5-45A0-4F42-8737-46345C09C238");

    [DllImport("powrprof.dll")]
    public static extern uint PowerGetActualOverlayScheme(out Guid actualOverlayGuid);

    [DllImport("powrprof.dll")]
    public static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

    [DllImport("powrprof.dll")]
    public static extern uint PowerSetActiveOverlayScheme(in Guid overlaySchemeGuid);

    // ==================================================================
    // ウィンドウ合成・最前面表示 (user32)
    // ==================================================================
    public static readonly IntPtr HWND_BOTTOM = new(1);
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new(-2);
    public static readonly IntPtr HWND_MESSAGE = new(-3);

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;

    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    /// <summary>システムメニュー。これがあると DefWindowProc が非クライアント描画のたびに既定のキャプションボタンを描く。</summary>
    public const long WS_SYSMENU = 0x00080000L;
    /// <summary>ウィンドウスタイルが変わる直前に届く。lParam は STYLESTRUCT へのポインター (styleNew を書き換えられる)。</summary>
    public const int WM_STYLECHANGING = 0x007C;

    [StructLayout(LayoutKind.Sequential)]
    public struct STYLESTRUCT
    {
        public uint StyleOld;
        public uint StyleNew;
    }

    public const long WS_EX_TOPMOST = 0x00000008L;
    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_APPWINDOW = 0x00040000L;
    /// <summary>クリックされてもアクティブにならない (拡張モニターの TopEdgeSensor が前面のアプリからフォーカスを奪わない)。</summary>
    public const long WS_EX_NOACTIVATE = 0x08000000L;

    // ==================================================================
    // 電源イベント (画面 OFF / カバー閉じ / スリープとの連動)
    // ==================================================================
    public const int WM_POWERBROADCAST = 0x0218;
    public const int PBT_APMSUSPEND = 0x0004;
    public const int PBT_APMRESUMESUSPEND = 0x0007;
    public const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    public const int PBT_POWERSETTINGCHANGE = 0x8013;
    /// <summary>電源の状態 (AC / バッテリー、残量) が変わった (全トップレベル ウィンドウへ届く。登録は不要)。</summary>
    public const int PBT_APMPOWERSTATUSCHANGE = 0x000A;
    public const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

    /// <summary>コンソール (画面) の表示状態。Data[0] = 0: OFF / 1: ON / 2: 減光。モダンスタンバイ / カバー閉じでも届く。</summary>
    public static readonly Guid GUID_CONSOLE_DISPLAY_STATE = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    /// <summary>電源の種類 (AC / DC / 短時間の UPS)。Data は DWORD。変わった時だけ PBT_POWERSETTINGCHANGE で届く。</summary>
    public static readonly Guid GUID_ACDC_POWER_SOURCE = new("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548");

    [StructLayout(LayoutKind.Sequential)]
    public struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, in Guid powerSettingGuid, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterPowerSettingNotification(IntPtr handle);

    // ==================================================================
    // グローバル ショートカット (クリップボードのオンデマンド送信)
    // ==================================================================
    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>モニター構成 (解像度 / 接続・切断) が変わった時にトップレベルウィンドウへ届く。</summary>
    public const int WM_DISPLAYCHANGE = 0x007E;
    /// <summary>システム設定の変更通知。wParam が SPI_SETWORKAREA ならタスクバーの移動などで作業領域が変わった。</summary>
    public const int WM_SETTINGCHANGE = 0x001A;
    public const int SPI_SETWORKAREA = 0x002F;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern int GetWindowTextW(IntPtr hWnd, char* lpString, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    // ==================================================================
    // 空間操作・仮想キー (user32)
    // ==================================================================
    public const int VK_LBUTTON = 0x01;
    public const byte VK_CONTROL = 0x11;
    public const byte VK_LWIN = 0x5B;
    public const byte VK_RWIN = 0x5C;
    public const byte VK_LEFT = 0x25;
    public const byte VK_RIGHT = 0x27;
    public const byte VK_F12 = 0x7B;
    public const byte VK_F23 = 0x86;
    public const byte VK_RCONTROL = 0xA3;
    public const byte VK_VOLUME_DOWN = 0xAE;
    public const byte VK_VOLUME_UP = 0xAF;
    public const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
    /// <summary>未割り当て仮想キー。Win キー単独押下によるスタートメニュー起動の抑止に使用する。</summary>
    public const byte VK_UNASSIGNED_E8 = 0xE8;

    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const uint GUI_INMOVESIZE = 0x00000002;

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern uint GetMessagePos();

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    // ==================================================================
    // システムフック (user32)
    // ==================================================================
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    public const int WM_QUIT = 0x0012;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;
    public const int WM_CLIPBOARDUPDATE = 0x031D;

    public const int WH_KEYBOARD_LL = 13;
    public const uint LLKHF_INJECTED = 0x00000010;

    /// <summary>低レベル マウス フック (格納中の上端タッチ検出。格納中だけ専用スレッドで登録する)。</summary>
    public const int WH_MOUSE_LL = 14;
    public const int WM_MOUSEMOVE = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        /// <summary>Per-Monitor 対応の画面座標 (物理ピクセル)。</summary>
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    /// <summary>スレッド単位の DPI 認識 (Per-Monitor v2)。フック スレッドで物理ピクセルの座標とモニター情報を揃えるために使う。</summary>
    public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    [DllImport("user32.dll")]
    public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    public const int MDT_EFFECTIVE_DPI = 0;

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        delegate* unmanaged<IntPtr, uint, IntPtr, int, int, uint, uint, void> pfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookExW(
        int idHook,
        delegate* unmanaged<int, IntPtr, IntPtr, IntPtr> lpfn,
        IntPtr hmod,
        uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(in MSG lpMsg);

    [DllImport("user32.dll")]
    public static extern IntPtr DispatchMessageW(in MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostThreadMessageW(uint idThread, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    // ==================================================================
    // DWM (Windows 11 角丸指定。Windows 10 では E_INVALIDARG が返るだけで無害)
    // ==================================================================
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWCP_DEFAULT = 0;
    public const int DWMWCP_DONOTROUND = 1;
    public const int DWMWCP_ROUNDSMALL = 3;

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    /// <summary>ウィンドウが DWM に隠されている (Cloak) 理由。0 なら隠されていない。</summary>
    public const int DWMWA_CLOAKED = 14;
    /// <summary>シェルによる Cloak (別の仮想デスクトップにあるウィンドウ等)。</summary>
    public const int DWM_CLOAKED_SHELL = 0x00000002;

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    // ==================================================================
    // 仮想デスクトップ (公開 COM インターフェース IVirtualDesktopManager。shobjidl_core.h)
    // ==================================================================
    public static readonly Guid CLSID_VirtualDesktopManager = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");

    /// <summary>
    /// 自プロセスのトップレベル ウィンドウを仮想デスクトップ間で移す公開 API。
    /// MoveWindowToDesktop は呼び出し元プロセスが所有するウィンドウにだけ使える。HRESULT はそのまま返す (PreserveSig)。
    /// </summary>
    [ComImport]
    [Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IVirtualDesktopManager
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out int onCurrentDesktop);

        [PreserveSig]
        int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);

        [PreserveSig]
        int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    // ==================================================================
    // ウィンドウ領域 (MiniCapsule のピル形状。AllowsTransparency を使わずに四隅を抜く)
    // ==================================================================
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    /// <summary>角丸矩形の領域を作る。右下の座標は含まれないため幅 / 高さに +1 して渡す。</summary>
    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int widthEllipse, int heightEllipse);

    /// <summary>成功するとシステムが領域を所有する (呼び出し側は解放しない)。hRgn = IntPtr.Zero で領域を外す。</summary>
    [DllImport("user32.dll")]
    public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, [MarshalAs(UnmanagedType.Bool)] bool bRedraw);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteObject(IntPtr hObject);

    /// <summary>CombineRgn の合成方法: 和集合 (ピル + クイックピア接続リスト)。</summary>
    public const int RGN_OR = 2;
    /// <summary>CombineRgn の失敗値。</summary>
    public const int RGN_ERROR = 0;

    /// <summary>hrgnSrc1 と hrgnSrc2 を合成して hrgnDest へ書き込む (hrgnDest は既存の領域であること)。</summary>
    [DllImport("gdi32.dll")]
    public static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

    // ==================================================================
    // モニターの作業領域 (MiniCapsule のスナップ配置。タスクバーを除いた領域を物理ピクセルで得る)
    // ==================================================================
    public const uint MONITOR_DEFAULTTONULL = 0x00000000;
    public const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    /// <summary>
    /// 接続中の全モニターを列挙する (拡張モニターごとの TopEdgeSensor)。コールバックは呼び出したスレッド上で同期的に呼ばれ、
    /// 0 を返すと列挙を打ち切る。
    /// </summary>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumDisplayMonitors(
        IntPtr hdc,
        IntPtr lprcClip,
        delegate* unmanaged<IntPtr, IntPtr, RECT*, IntPtr, int> lpfnEnum,
        IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    // ==================================================================
    // シェル: 受信ファイルの位置を標準のフォルダ表示で示す (外部プロセスを起動せずシェル API で依頼する)
    // ==================================================================
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll", ExactSpelling = true)]
    public static extern void ILFree(IntPtr pidl);

    /// <summary>既知のフォルダ (ダウンロード等) の実際のパス。成功時は ppszPath を CoTaskMemFree で解放する。</summary>
    [DllImport("shell32.dll", ExactSpelling = true)]
    public static extern int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [DllImport("shell32.dll", ExactSpelling = true)]
    public static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    // ==================================================================
    // Bluetooth Classic のペアリング済みデバイス列挙 (bthprops.cpl)
    // ==================================================================
    public const int BLUETOOTH_MAX_NAME_SIZE = 248;

    [StructLayout(LayoutKind.Sequential)]
    public struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public uint dwSize;
        public int fReturnAuthenticated;
        public int fReturnRemembered;
        public int fReturnUnknown;
        public int fReturnConnected;
        public int fIssueInquiry;
        public byte cTimeoutMultiplier;
        public IntPtr hRadio;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEMTIME
    {
        public ushort wYear;
        public ushort wMonth;
        public ushort wDayOfWeek;
        public ushort wDay;
        public ushort wHour;
        public ushort wMinute;
        public ushort wSecond;
        public ushort wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct BLUETOOTH_DEVICE_INFO
    {
        public uint dwSize;
        /// <summary>BLUETOOTH_ADDRESS (下位 6 バイトが Public アドレス)。</summary>
        public ulong Address;
        public uint ulClassofDevice;
        public int fConnected;
        public int fRemembered;
        public int fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = BLUETOOTH_MAX_NAME_SIZE)]
        public string szName;
    }

    [DllImport("bthprops.cpl", SetLastError = true, ExactSpelling = true)]
    public static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool BluetoothFindDeviceClose(IntPtr hFind);

    // ==================================================================
    // MiniCapsule / フローティングオーブの右クリック メニュー (Win32 のポップアップ メニュー。WPF の Popup = 透過ウィンドウを使わない)
    // ==================================================================

    public const uint MF_STRING = 0x00000000;
    public const uint MF_GRAYED = 0x00000001;
    public const uint MF_CHECKED = 0x00000008;
    public const uint MF_POPUP = 0x00000010;
    public const uint MF_SEPARATOR = 0x00000800;
    public const uint TPM_RIGHTBUTTON = 0x0002;
    public const uint TPM_RETURNCMD = 0x0100;
    public const uint TPM_NONOTIFY = 0x0080;
    public const int WM_NULL = 0x0000;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyMenu(IntPtr hMenu);

    /// <summary>uIDNewItem は MF_POPUP の時はサブメニューのハンドル、それ以外はコマンド ID。</summary>
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    // ==================================================================
    // ポップアップ メニューのダーク テーマ (uxtheme.dll、Windows 10 1903 以降。序数でだけ公開されている)
    // 古い Windows で序数が無ければ EntryPointNotFoundException になるため、呼び出し側 (MainWindow.CompactMenu.cs) で捕まえる。
    // ==================================================================

    public enum PreferredAppMode
    {
        Default = 0,
        AllowDark = 1,
        ForceDark = 2,
        ForceLight = 3,
        Max = 4,
    }

    /// <summary>このプロセスのメニュー等をダーク テーマで描くか (uxtheme #135)。戻り値は前のモード。</summary>
    [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true, ExactSpelling = true)]
    public static extern int SetPreferredAppMode(PreferredAppMode appMode);

    /// <summary>ウィンドウにダーク テーマを許す (uxtheme #133)。</summary>
    [DllImport("uxtheme.dll", EntryPoint = "#133", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AllowDarkModeForWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool allow);

    /// <summary>キャッシュ済みのメニューのテーマを捨てて、次のメニューから今のモードで描かせる (uxtheme #136)。</summary>
    [DllImport("uxtheme.dll", EntryPoint = "#136", SetLastError = true, ExactSpelling = true)]
    public static extern void FlushMenuThemes();

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string? pszSubIdList);

    /// <summary>TPM_RETURNCMD を付けると、選ばれたコマンド ID (閉じただけなら 0) を返す。</summary>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>ダブルクリックとみなす 2 回のクリックの最大間隔 (ミリ秒。コントロール パネルのマウス設定)。</summary>
    [DllImport("user32.dll")]
    public static extern uint GetDoubleClickTime();

    /// <summary>楕円の領域を作る (フローティングオーブの正円)。右下の座標は含まれないため幅 / 高さに +1 して渡す。</summary>
    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateEllipticRgn(int x1, int y1, int x2, int y2);

    /// <summary>多角形の領域を作る (フローティングオーブの十字の光条のひし形)。fnPolyFillMode は ALTERNATE。</summary>
    [DllImport("gdi32.dll")]
    public static extern IntPtr CreatePolygonRgn([In] POINT[] lppt, int cPoints, int fnPolyFillMode);

    public const int ALTERNATE = 1;

    // ------------------------------------------------------------------
    // Authenticode (WinVerifyTrust): P2P で受け取った更新パッケージの署名を、外部プロセスを使わずに検証する (V-04)。
    // 失効の確認はネットワークへ出ない (WTD_REVOKE_NONE + WTD_CACHE_ONLY_URL_RETRIEVAL)。
    // ------------------------------------------------------------------

    /// <summary>WINTRUST_ACTION_GENERIC_VERIFY_V2 {00AAC56B-CD44-11d0-8CC2-00C04FC295EE}。</summary>
    public static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public const uint WTD_UI_NONE = 2;
    public const uint WTD_REVOKE_NONE = 0;
    public const uint WTD_CHOICE_FILE = 1;
    public const uint WTD_STATEACTION_VERIFY = 1;
    public const uint WTD_STATEACTION_CLOSE = 2;
    public const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x00001000;
    public const uint WTD_UICONTEXT_EXECUTE = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    /// <summary>CRYPT_PROVIDER_SGNR の先頭 (署名者の証明書チェーンまで)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CRYPT_PROVIDER_SGNR
    {
        public uint cbStruct;
        public uint ftVerifyAsOfLow;
        public uint ftVerifyAsOfHigh;
        public uint csCertChain;
        public IntPtr pasCertChain;
    }

    /// <summary>CRYPT_PROVIDER_CERT の先頭 (証明書のコンテキストまで)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CRYPT_PROVIDER_CERT
    {
        public uint cbStruct;
        public IntPtr pCert;
    }

    /// <summary>CERT_CONTEXT の先頭 (エンコードされた証明書まで)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CERT_CONTEXT
    {
        public uint dwCertEncodingType;
        public IntPtr pbCertEncoded;
        public uint cbCertEncoded;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    public static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    public static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    public static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr pProvData, uint idxSigner, [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner, uint idxCounterSigner);

    // ==================================================================
    // DNS (dnsapi.dll): ResilientDns が Windows の名前解決のキャッシュ (否定キャッシュを含む) を通さずに問い合わせる
    // ==================================================================

    /// <summary>DNS_TYPE_A (IPv4 のアドレス)。</summary>
    public const ushort DNS_TYPE_A = 0x0001;
    /// <summary>DnsQuery_W: TCP だけで問い合わせる (UDP の DNS を捨てる / 遅らせるネットワーク向け)。</summary>
    public const uint DNS_QUERY_USE_TCP_ONLY = 0x00000002;
    /// <summary>DnsQuery_W: 名前解決のキャッシュを引かずに問い合わせる (前の失敗の否定キャッシュに当たらない)。</summary>
    public const uint DNS_QUERY_BYPASS_CACHE = 0x00000008;
    /// <summary>DnsRecordListFree: DnsQuery_W が返した一覧を解放する (DnsFreeRecordList)。</summary>
    public const int DnsFreeRecordList = 1;

    /// <summary>名前を問い合わせる。戻り値は DNS_STATUS (0 = 成功)。結果の一覧は必ず DnsRecordListFree で解放する。</summary>
    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int DnsQuery_W(string pszName, ushort wType, uint options, IntPtr pExtra, out IntPtr ppQueryResults, IntPtr pReserved);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    public static extern void DnsRecordListFree(IntPtr pRecordList, int freeType);
}
