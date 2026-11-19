using System;
using System.Windows;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// 画面端を越える「エッジ・ワープ送信」(簡易 KVM ライク体験) の MainWindow 連携 (提案 4)。
/// - 相手 PC と接続中かつ edge_warp.enabled = true の間だけ EdgeWarpHook を稼働させる (未接続時は CPU 0%)。
/// - 端への押し当て (dwell_ms) 完了で EdgeWarpWindow をフォーカス非奪取で出現させ、ドロップされた瞬間に即送信する。
/// </summary>
public partial class MainWindow
{
    private EdgeWarpHook? _edgeWarpHook;
    private EdgeWarpWindow? _edgeWarpWindow;
    private DispatcherTimer? _edgeWarpDwellTimer;
    private IntPtr _pendingWarpMonitor;
    private bool _pendingWarpIsRight;
    private int _pendingWarpCursorY;

    private EdgeWarpSide ConfiguredEdgeWarpSide
    {
        get
        {
            if (!_settings.EdgeWarp.Enabled)
            {
                return EdgeWarpSide.None;
            }

            string raw = (_settings.EdgeWarp.Edge ?? "").Trim();
            if (raw.Equals("Left", StringComparison.OrdinalIgnoreCase))
            {
                return EdgeWarpSide.Left;
            }

            if (raw.Equals("Right", StringComparison.OrdinalIgnoreCase))
            {
                return EdgeWarpSide.Right;
            }

            return EdgeWarpSide.None;
        }
    }

    /// <summary>接続状態・設定に合わせてエッジ・ワープのフックを開始 / 停止する。</summary>
    private void UpdateEdgeWarpHookState()
    {
        EdgeWarpSide side = ConfiguredEdgeWarpSide;
        bool shouldRun = side != EdgeWarpSide.None && _p2p.State == P2PConnectionState.Connected && !_displayOff;
        if (!shouldRun)
        {
            _edgeWarpDwellTimer?.Stop();
            _edgeWarpWindow?.Dismiss();
            _edgeWarpHook?.Stop();
            return;
        }

        if (_edgeWarpHook == null)
        {
            _edgeWarpHook = new EdgeWarpHook(Dispatcher);
            _edgeWarpHook.WarpEdgeChanged += OnEdgeWarpStateChanged;
        }

        if (!_edgeWarpHook.IsRunning)
        {
            if (_edgeWarpHook.Start(side))
            {
                AppendEvent("[ OK ] EDGE WARP ready (" + side + ")");
            }
        }
    }

    private void SetEdgeWarpMode(EdgeWarpSide side)
    {
        bool prevEnabled = _settings.EdgeWarp.Enabled;
        string prevEdge = _settings.EdgeWarp.Edge;
        _settings.EdgeWarp.Enabled = side != EdgeWarpSide.None;
        if (side != EdgeWarpSide.None)
        {
            _settings.EdgeWarp.Edge = side.ToString();
        }

        _edgeWarpHook?.Stop();
        UpdateEdgeWarpHookState();
        SaveUiPreference("edge warp " + side, () =>
        {
            _settings.EdgeWarp.Enabled = prevEnabled;
            _settings.EdgeWarp.Edge = prevEdge;
            UpdateEdgeWarpHookState();
        });
    }

    private void OnEdgeWarpStateChanged(IntPtr monitor, bool isRight, int cursorY)
    {
        if (monitor == IntPtr.Zero || _p2p.State != P2PConnectionState.Connected)
        {
            _edgeWarpDwellTimer?.Stop();
            return;
        }

        _pendingWarpMonitor = monitor;
        _pendingWarpIsRight = isRight;
        _pendingWarpCursorY = cursorY;
        int dwellMs = Math.Clamp(_settings.EdgeWarp.DwellMs, 50, 1000);
        if (_edgeWarpDwellTimer == null)
        {
            _edgeWarpDwellTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher);
            _edgeWarpDwellTimer.Tick += OnEdgeWarpDwellTick;
        }

        _edgeWarpDwellTimer.Stop();
        _edgeWarpDwellTimer.Interval = TimeSpan.FromMilliseconds(dwellMs);
        _edgeWarpDwellTimer.Start();
    }

    private void OnEdgeWarpDwellTick(object? sender, EventArgs e)
    {
        _edgeWarpDwellTimer?.Stop();
        if (_p2p.State != P2PConnectionState.Connected || _pendingWarpMonitor == IntPtr.Zero)
        {
            return;
        }

        _edgeWarpWindow ??= new EdgeWarpWindow(OnEdgeWarpDrop);
        _edgeWarpWindow.ShowAtEdge(_pendingWarpMonitor, _pendingWarpIsRight, _pendingWarpCursorY, _p2p.SessionPeerName ?? "PEER");
    }

    private async void OnEdgeWarpDrop(DragEventArgs e)
    {
        if (_p2p.State != P2PConnectionState.Connected)
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
        {
            if (LoadDeckItems(paths, "EDGE_WARP") && !_throwSending)
            {
                await ThrowDeckAsync("EDGE_WARP");
            }

            return;
        }

        TryHandleNonFileDrop(e);
    }

    private void DisposeEdgeWarp()
    {
        if (_edgeWarpDwellTimer != null)
        {
            _edgeWarpDwellTimer.Stop();
            _edgeWarpDwellTimer.Tick -= OnEdgeWarpDwellTick;
            _edgeWarpDwellTimer = null;
        }

        _edgeWarpHook?.Dispose();
        _edgeWarpHook = null;
        if (_edgeWarpWindow != null)
        {
            _edgeWarpWindow.Close();
            _edgeWarpWindow = null;
        }
    }
}
