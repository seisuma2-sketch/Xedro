using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>エッジ・ワープ送信の反応辺。</summary>
public enum EdgeWarpSide
{
    None,
    Left,
    Right,
}

/// <summary>
/// 画面端を越える「エッジ・ワープ送信」用の左右端ドラッグ検出フック (提案 4)。
/// - 相手 PC と接続中かつ設定 ON の間だけ専用スレッド (THREAD_PRIORITY_TIME_CRITICAL + Per-Monitor DPI v2) で動作する。
/// - 左ボタン押下中 (ファイルドラッグ中) のみ反応し、GetGUIThreadInfo の GUI_INMOVESIZE により
///   ウィンドウ自体の移動・Windows スナップ操作での誤爆を確実に除外する。
/// - 隣接モニターと接している共有辺は HasMonitorAt で自動除外する。
/// </summary>
internal sealed unsafe class EdgeWarpHook : IDisposable
{
    private const int EdgeBandPixels = 3;

    private static EdgeWarpHook? s_active;
    [ThreadStatic]
    private static List<IntPtr>? t_enumMonitors;

    private readonly Dispatcher _dispatcher;
    private readonly Action _notifyAction;
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private ManualResetEventSlim? _ready;
    private EdgeWarpSide _side;
    private Zone[] _zones = Array.Empty<Zone>();
    private int _currentZone = -1;
    private int _postedZone = -1;
    private int _postedCursorY;
    private int _notifyPending;
    private bool _disposed;

    public EdgeWarpHook(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _notifyAction = DeliverStateChange;
    }

    /// <summary>ドラッグしながら対象辺に入った (Monitor, IsRightEdge, CursorY 物理px) / 出た (IntPtr.Zero, false, 0)。UI スレッドで発火。</summary>
    public event Action<IntPtr, bool, int>? WarpEdgeChanged;

    public bool IsRunning => _hook != IntPtr.Zero;

    public bool Start(EdgeWarpSide side)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Stop();
        if (side == EdgeWarpSide.None)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref s_active, this, null) != null)
        {
            return false;
        }

        _side = side;
        _currentZone = -1;
        Volatile.Write(ref _postedZone, -1);
        _ready = new ManualResetEventSlim(false);
        _thread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "1210M14R10.EdgeWarpHook",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
        if (_hook == IntPtr.Zero)
        {
            Stop();
            return false;
        }

        return true;
    }

    public void Stop()
    {
        Thread? thread = _thread;
        if (thread != null)
        {
            if (_threadId != 0)
            {
                NativeMethods.PostThreadMessageW(_threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }

            thread.Join(TimeSpan.FromSeconds(2));
            _thread = null;
            _threadId = 0;
        }

        _ready?.Dispose();
        _ready = null;
        Interlocked.CompareExchange(ref s_active, null, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _disposed = true;
        WarpEdgeChanged = null;
    }

    private void HookThreadMain()
    {
        NativeMethods.SetThreadDpiAwarenessContext(NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        NativeMethods.SetThreadPriority(NativeMethods.GetCurrentThread(), NativeMethods.THREAD_PRIORITY_TIME_CRITICAL);
        _threadId = NativeMethods.GetCurrentThreadId();
        try
        {
            _zones = BuildZones(_side);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            Debug.WriteLine($"[ WARN ] Edge warp zones: {ex.Message}");
            _zones = Array.Empty<Zone>();
        }

        _hook = _zones.Length == 0
            ? IntPtr.Zero
            : NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, &MouseHookCallback, NativeMethods.GetModuleHandleW(null), 0);
        _ready?.Set();
        if (_hook == IntPtr.Zero)
        {
            return;
        }

        try
        {
            while (NativeMethods.GetMessageW(out NativeMethods.MSG message, IntPtr.Zero, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(in message);
                NativeMethods.DispatchMessageW(in message);
            }
        }
        finally
        {
            NativeMethods.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    [UnmanagedCallersOnly]
    private static IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            EdgeWarpHook? self = s_active;
            if (nCode >= 0 && self != null && (int)wParam == NativeMethods.WM_MOUSEMOVE && lParam != IntPtr.Zero)
            {
                self.OnMouseMove(((NativeMethods.MSLLHOOKSTRUCT*)lParam)->pt);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ FAIL ] Edge warp hook: {ex.Message}");
        }

        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void OnMouseMove(NativeMethods.POINT pt)
    {
        int hit = -1;
        bool leftPressed = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
        if (leftPressed)
        {
            Zone[] zones = _zones;
            for (int i = 0; i < zones.Length; i++)
            {
                ref readonly Zone z = ref zones[i];
                if (pt.X >= z.Left && pt.X < z.Right && pt.Y >= z.Top && pt.Y < z.Bottom)
                {
                    // ウィンドウ自体の移動・スナップ中 (GUI_INMOVESIZE) は誤爆防止のため除外する。
                    if (!IsWindowMovingOrSizing())
                    {
                        hit = i;
                    }

                    break;
                }
            }
        }

        if (hit == _currentZone)
        {
            return;
        }

        _currentZone = hit;
        Volatile.Write(ref _postedZone, hit);
        Volatile.Write(ref _postedCursorY, pt.Y);
        if (Interlocked.Exchange(ref _notifyPending, 1) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Send, _notifyAction);
        }
    }

    private static bool IsWindowMovingOrSizing()
    {
        var info = new NativeMethods.GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
        return NativeMethods.GetGUIThreadInfo(0, ref info) && (info.flags & NativeMethods.GUI_INMOVESIZE) != 0;
    }

    private void DeliverStateChange()
    {
        Volatile.Write(ref _notifyPending, 0);
        if (_disposed || _hook == IntPtr.Zero)
        {
            return;
        }

        int index = Volatile.Read(ref _postedZone);
        int cursorY = Volatile.Read(ref _postedCursorY);
        Zone[] zones = _zones;
        if (index >= 0 && index < zones.Length)
        {
            WarpEdgeChanged?.Invoke(zones[index].Monitor, zones[index].IsRight, cursorY);
        }
        else
        {
            WarpEdgeChanged?.Invoke(IntPtr.Zero, false, 0);
        }
    }

    private static Zone[] BuildZones(EdgeWarpSide side)
    {
        List<IntPtr> monitors = EnumerateMonitors();
        var zones = new List<Zone>(monitors.Count);
        bool isRight = side == EdgeWarpSide.Right;
        for (int pass = 0; pass < 2 && zones.Count == 0; pass++)
        {
            bool skipShared = pass == 0;
            for (int i = 0; i < monitors.Count; i++)
            {
                var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                if (!NativeMethods.GetMonitorInfo(monitors[i], ref info))
                {
                    continue;
                }

                NativeMethods.RECT b = info.rcMonitor;
                int midY = (b.Top + b.Bottom) / 2;
                if (skipShared)
                {
                    int probeX = isRight ? b.Right : b.Left - 1;
                    if (HasMonitorAt(probeX, midY))
                    {
                        continue;
                    }
                }

                int left = isRight ? Math.Max(b.Left, b.Right - EdgeBandPixels) : b.Left;
                int right = isRight ? b.Right : Math.Min(b.Right, b.Left + EdgeBandPixels);
                zones.Add(new Zone
                {
                    Left = left,
                    Right = right,
                    Top = b.Top + 24,
                    Bottom = Math.Max(b.Top + 25, b.Bottom - 24),
                    Monitor = monitors[i],
                    IsRight = isRight,
                });
            }
        }

        return zones.ToArray();
    }

    private static bool HasMonitorAt(int x, int y)
    {
        var pt = new NativeMethods.POINT { X = x, Y = y };
        return NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONULL) != IntPtr.Zero;
    }

    private static List<IntPtr> EnumerateMonitors()
    {
        var monitors = new List<IntPtr>(4);
        t_enumMonitors = monitors;
        try
        {
            NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, &EnumMonitorCallback, IntPtr.Zero);
        }
        finally
        {
            t_enumMonitors = null;
        }

        return monitors;
    }

    [UnmanagedCallersOnly]
    private static int EnumMonitorCallback(IntPtr monitor, IntPtr hdc, NativeMethods.RECT* rect, IntPtr data)
    {
        try
        {
            t_enumMonitors?.Add(monitor);
            return 1;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private struct Zone
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
        public IntPtr Monitor;
        public bool IsRight;
    }
}
