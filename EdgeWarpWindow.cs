using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// 「エッジ・ワープ送信」で画面左端 / 右端に出現する縦型ドロップカプセル (提案 4)。
/// - ShowActivated = false + WS_EX_NOACTIVATE により、エクスプローラー等のドラッグ中フォーカスを一切奪わず
///   OLE Drag &amp; Drop をそのまま受け取って相手 PC へ即座に送信する。
/// - AllowsTransparency="False" + WindowChrome (CLAUDE.md 4) を厳守する。
/// </summary>
internal sealed class EdgeWarpWindow : Window
{
    private static readonly SolidColorBrush s_bgBrush = CreateFrozenBrush(0x12, 0x16, 0x1B);
    private static readonly SolidColorBrush s_borderIdle = CreateFrozenBrush(0x84, 0xCC, 0x16);
    private static readonly SolidColorBrush s_borderHot = CreateFrozenBrush(0x00, 0xE5, 0xFF);
    private static readonly SolidColorBrush s_textBrush = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush s_accentBrush = CreateFrozenBrush(0xA3, 0xE6, 0x35);

    private readonly Action<DragEventArgs> _onWarpDrop;
    private readonly Border _border;
    private readonly TextBlock _peerText;
    private readonly TextBlock _hintText;
    private readonly DispatcherTimer _autoHideTimer;

    public EdgeWarpWindow(Action<DragEventArgs> onWarpDrop)
    {
        _onWarpDrop = onWarpDrop ?? throw new ArgumentNullException(nameof(onWarpDrop));

        Title = "1210M14R10 Edge Warp";
        Width = 96;
        Height = 190;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        AllowDrop = true;
        Background = s_bgBrush;

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            ResizeBorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
        });

        _peerText = new TextBlock
        {
            Text = "WARP",
            Foreground = s_accentBrush,
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 0, 4, 8),
        };

        _hintText = new TextBlock
        {
            Text = "ドロップで\n相手 PC へ\n即時送信",
            Foreground = s_textBrush,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        stack.Children.Add(_peerText);
        stack.Children.Add(_hintText);

        _border = new Border
        {
            Background = s_bgBrush,
            BorderBrush = s_borderIdle,
            BorderThickness = new Thickness(2),
            Padding = new Thickness(6),
            Child = stack,
        };
        Content = _border;

        DragEnter += OnWarpDragOver;
        DragOver += OnWarpDragOver;
        DragLeave += OnWarpDragLeave;
        Drop += OnWarpDropInternal;
        MouseLeave += (_, _) => Dismiss();

        _autoHideTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(4),
        };
        _autoHideTimer.Tick += (_, _) => Dismiss();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            IntPtr exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            long updated = exStyle.ToInt64() | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(updated));
        }
    }

    public void ShowAtEdge(IntPtr monitor, bool isRightEdge, int cursorYPhysical, string peerName)
    {
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return;
        }

        double scale = 1.0;
        if (NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
        {
            scale = dpiX / 96.0;
        }

        double workLeft = info.rcWork.Left / scale;
        double workRight = info.rcWork.Right / scale;
        double workTop = info.rcWork.Top / scale;
        double workBottom = info.rcWork.Bottom / scale;
        double cursorYDip = cursorYPhysical / scale;

        Left = isRightEdge ? workRight - Width : workLeft;
        Top = Math.Clamp(cursorYDip - (Height / 2.0), workTop + 8, Math.Max(workTop + 8, workBottom - Height - 8));
        _peerText.Text = (isRightEdge ? "-> " : "<- ") + peerName;
        _border.BorderBrush = s_borderIdle;

        if (!IsVisible)
        {
            Show();
        }

        _autoHideTimer.Stop();
        _autoHideTimer.Start();
    }

    public void Dismiss()
    {
        _autoHideTimer.Stop();
        if (IsVisible)
        {
            Hide();
        }
    }

    private void OnWarpDragOver(object sender, DragEventArgs e)
    {
        bool ok = e.Data.GetDataPresent(DataFormats.FileDrop) ||
                  e.Data.GetDataPresent(DataFormats.UnicodeText) ||
                  e.Data.GetDataPresent(DataFormats.Text) ||
                  e.Data.GetDataPresent(DataFormats.Bitmap);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        _border.BorderBrush = ok ? s_borderHot : s_borderIdle;
        _autoHideTimer.Stop();
        _autoHideTimer.Start();
        e.Handled = true;
    }

    private void OnWarpDragLeave(object sender, DragEventArgs e)
    {
        _border.BorderBrush = s_borderIdle;
        Dismiss();
    }

    private void OnWarpDropInternal(object sender, DragEventArgs e)
    {
        e.Handled = true;
        Dismiss();
        _onWarpDrop(e);
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
