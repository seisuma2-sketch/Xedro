using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// 格納中 (完全自動隠蔽) の上端タッチ検出 (仕様書 3.10)。画面には何も置かず、低レベル マウス フック (WH_MOUSE_LL) で
/// ポインタが各モニターの上端 (カプセルが下側配置なら作業領域の下端) の決まった幅に触れたことだけを検出する。
/// - フックは格納中だけ専用スレッドで登録し、展開したら外す (表示中はマウスの移動を一切受け取らない)。
/// - フックのスレッドは THREAD_PRIORITY_TIME_CRITICAL + GetMessage のブロッキング待機 (CLAUDE.md 3。IDLE_PRIORITY_CLASS の
///   プロセスでもフックのタイムアウトで OS 全体のマウスを遅らせない)。コールバックは座標の比較だけで、必ず CallNextHookEx を返す
///   (クリックやドラッグを一切吸収しない = 最大化したブラウザのタブ操作を妨害しない)。
/// - スレッドを Per-Monitor v2 にして、フックの座標 (物理ピクセル) とモニター情報の座標系を揃える (表示倍率の違うモニターでもずれない)。
/// - 領域に入った / 出た時だけ UI スレッドへ知らせる (移動のたびには知らせない)。マウスが止まっている間は何も動かない。
/// </summary>
internal sealed unsafe class EdgeRevealHook : IDisposable
{
    /// <summary>下端 (タスクバーの上) の検出帯の高さ (DIP)。高速な移動で 1 行を飛び越えても拾えるように数ピクセル取る。</summary>
    private const double BottomBandDip = 3.0;

    private static EdgeRevealHook? s_active;

    private readonly Dispatcher _dispatcher;
    private readonly Action _notifyAction;
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private ManualResetEventSlim? _ready;
    private Request _request;
    // フック スレッドで作り、フック登録後は読み取りだけ (UI スレッドも通知時に読む)。
    private Zone[] _zones = Array.Empty<Zone>();
    // フック スレッドだけで使う: 今ポインタが入っている領域 (-1 = どこにも入っていない)。
    private int _currentZone = -1;
    // フック スレッドが書き、UI スレッドが読む: 最後に知らせた領域と、通知の投函済みフラグ。
    private int _postedZone = -1;
    private int _notifyPending;
    private bool _disposed;

    public EdgeRevealHook(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _notifyAction = DeliverZoneChange;
    }

    /// <summary>検出する位置: 上端 / 下端、モニターの幅に対する領域の中心の割合 (0 - 1)、領域の幅 (DIP)。</summary>
    public readonly record struct Request(bool Bottom, double CenterFraction, double WidthDip);

    /// <summary>
    /// ポインタが領域に入った (モニター, 下端か) / 領域から出た (IntPtr.Zero, false)。UI スレッドで発火する。
    /// </summary>
    public event Action<IntPtr, bool>? ZoneChanged;

    public bool IsRunning => _hook != IntPtr.Zero;

    /// <summary>領域の数 (直前の Start で作った数。0 なら検出できない)。</summary>
    public int ZoneCount => _zones.Length;

    /// <summary>フックを登録して検出を始める (既に動いていれば止めてから作り直す)。登録できなければ false。UI スレッドから呼ぶ。</summary>
    public bool Start(Request request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Stop();
        if (Interlocked.CompareExchange(ref s_active, this, null) != null)
        {
            return false;
        }

        _request = request;
        _currentZone = -1;
        Volatile.Write(ref _postedZone, -1);
        _ready = new ManualResetEventSlim(false);
        _thread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "Xedro.EdgeRevealHook",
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

    /// <summary>フックを外してスレッドを終える (展開した時 / 終了時)。</summary>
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
        ZoneChanged = null;
    }

    private void HookThreadMain()
    {
        // フックの座標 (物理ピクセル) と同じ座標系でモニターを列挙する。
        NativeMethods.SetThreadDpiAwarenessContext(NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        NativeMethods.SetThreadPriority(NativeMethods.GetCurrentThread(), NativeMethods.THREAD_PRIORITY_TIME_CRITICAL);
        _threadId = NativeMethods.GetCurrentThreadId();
        try
        {
            _zones = BuildZones(_request);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            Debug.WriteLine($"[ WARN ] Edge reveal zones: {ex.Message}");
            _zones = Array.Empty<Zone>();
        }

        _hook = _zones.Length == 0
            ? IntPtr.Zero
            : NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, &MouseHookCallback, NativeMethods.GetModuleHandleW(null), 0);
        if (_hook == IntPtr.Zero)
        {
            if (_zones.Length > 0)
            {
                Debug.WriteLine($"[ FAIL ] SetWindowsHookEx(WH_MOUSE_LL) error={Marshal.GetLastWin32Error()}");
            }

            try { _ready?.Set(); } catch (ObjectDisposedException) { }
            return;
        }

        // PostThreadMessageW(WM_QUIT) がロストしないよう、_ready.Set() の前にメッセージキュー生成を保証する。
        NativeMethods.PeekMessageW(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
        try { _ready?.Set(); } catch (ObjectDisposedException) { }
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
            EdgeRevealHook? self = s_active;
            if (nCode >= 0 && self != null && (int)wParam == NativeMethods.WM_MOUSEMOVE && lParam != IntPtr.Zero)
            {
                self.OnMouseMove(((NativeMethods.MSLLHOOKSTRUCT*)lParam)->pt);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ FAIL ] Edge reveal hook: {ex.Message}");
        }

        // 入力は一切吸収しない (クリック / ドラッグはそのまま下のウィンドウへ届く)。
        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    /// <summary>フック スレッド: 領域の出入りが変わった時だけ UI スレッドへ知らせる (割り当てなし)。</summary>
    private void OnMouseMove(NativeMethods.POINT pt)
    {
        Zone[] zones = _zones;
        int hit = -1;
        for (int i = 0; i < zones.Length; i++)
        {
            ref readonly Zone zone = ref zones[i];
            if (pt.X >= zone.Left && pt.X < zone.Right && pt.Y >= zone.Top && pt.Y < zone.Bottom)
            {
                hit = i;
                break;
            }
        }

        if (hit == _currentZone)
        {
            return;
        }

        _currentZone = hit;
        Volatile.Write(ref _postedZone, hit);
        if (Interlocked.Exchange(ref _notifyPending, 1) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Send, _notifyAction);
        }
    }

    /// <summary>UI スレッド: 最後の出入りだけを知らせる (続けて届いた変化は最新の 1 件にまとまる)。</summary>
    private void DeliverZoneChange()
    {
        Volatile.Write(ref _notifyPending, 0);
        if (_disposed || _hook == IntPtr.Zero)
        {
            return;
        }

        int index = Volatile.Read(ref _postedZone);
        Zone[] zones = _zones;
        if (index >= 0 && index < zones.Length)
        {
            ZoneChanged?.Invoke(zones[index].Monitor, zones[index].IsBottom);
        }
        else
        {
            ZoneChanged?.Invoke(IntPtr.Zero, false);
        }
    }

    /// <summary>
    /// 各モニターの検出領域を物理ピクセルで作る。上端はモニターの最上行 (ポインタがそこで止まる)、下端は作業領域の下端の数ピクセル。
    /// 辺の外側に別のモニターが接している (上下に並べた配置) モニターは、ポインタが横切るだけで誤って展開するため除く。
    /// すべて除かれた場合は、到達できなくならないよう除外せずに作り直す。
    /// </summary>
    private static Zone[] BuildZones(Request request)
    {
        List<IntPtr> monitors = MonitorEdgeHelper.EnumerateMonitors();
        var zones = new List<Zone>(monitors.Count);
        for (int pass = 0; pass < 2 && zones.Count == 0; pass++)
        {
            bool skipShared = pass == 0;
            for (int i = 0; i < monitors.Count; i++)
            {
                if (TryBuildZone(monitors[i], request, skipShared, out Zone zone))
                {
                    zones.Add(zone);
                }
            }
        }

        return zones.ToArray();
    }

    private static bool TryBuildZone(IntPtr monitor, Request request, bool skipShared, out Zone zone)
    {
        zone = default;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        double scale = 1.0;
        if (NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
        {
            scale = dpiX / 96.0;
        }

        NativeMethods.RECT work = info.rcWork;
        NativeMethods.RECT bounds = info.rcMonitor;
        double fraction = double.IsFinite(request.CenterFraction) ? Math.Clamp(request.CenterFraction, 0.0, 1.0) : 0.5;
        int centerX = work.Left + (int)Math.Round((work.Right - work.Left) * fraction);
        int halfWidth = Math.Max(8, (int)Math.Round(Math.Max(16.0, request.WidthDip) * scale / 2.0));
        int left = Math.Max(bounds.Left, centerX - halfWidth);
        int right = Math.Min(bounds.Right, centerX + halfWidth);
        if (right <= left)
        {
            return false;
        }

        int top;
        int bottom;
        if (request.Bottom)
        {
            int band = Math.Max(2, (int)Math.Round(BottomBandDip * scale));
            top = work.Bottom - band;
            bottom = work.Bottom;
            if (skipShared && work.Bottom == bounds.Bottom && MonitorEdgeHelper.HasMonitorAt(centerX, bounds.Bottom))
            {
                return false;
            }
        }
        else
        {
            top = bounds.Top;
            bottom = bounds.Top + 1;
            if (skipShared && MonitorEdgeHelper.HasMonitorAt(centerX, bounds.Top - 1))
            {
                return false;
            }
        }

        zone = new Zone
        {
            Left = left,
            Right = right,
            Top = top,
            Bottom = bottom,
            Monitor = monitor,
            IsBottom = request.Bottom,
        };
        return true;
    }

    /// <summary>検出領域 (物理ピクセル。Right / Bottom は含まない)。</summary>
    private struct Zone
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
        public IntPtr Monitor;
        public bool IsBottom;
    }
}

/// <summary>
/// EdgeRevealHook / EdgeWarpHook 共通のモニター列挙と隣接モニター判定ヘルパー。
/// Per-Monitor DPI v2 スレッド上で物理ピクセル座標のモニター一覧を取得する。
/// </summary>
internal static unsafe class MonitorEdgeHelper
{
    [ThreadStatic]
    private static List<IntPtr>? t_enumMonitors;

    public static bool HasMonitorAt(int x, int y)
    {
        var point = new NativeMethods.POINT { X = x, Y = y };
        return NativeMethods.MonitorFromPoint(point, NativeMethods.MONITOR_DEFAULTTONULL) != IntPtr.Zero;
    }

    public static List<IntPtr> EnumerateMonitors()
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
        catch (Exception ex)
        {
            Debug.WriteLine($"[ FAIL ] EnumDisplayMonitors callback: {ex.Message}");
            return 0;
        }
    }
}
