using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace _1210M14R10;

/// <summary>
/// 拡張モニター用の TopEdgeSensor (仕様書 3.10)。カプセル / リングを格納している間だけ、メインウィンドウが置かれていない
/// 各モニターの上端中央 (カプセルが下側配置なら作業領域の下端中央) に 320 x 8 の極小バーとして置き、マウスが入った瞬間に
/// <see cref="Entered"/> で知らせる (MainWindow がそのモニターへカプセル / リングを復帰させる)。
/// メインウィンドウの EdgeRoot と同じ見た目で、AllowsTransparency は使わず WindowChrome (CaptionHeight 0) で枠を外す。
/// アクティブにならず (WS_EX_NOACTIVATE)、Alt+Tab / タスクバーにも出さない (WS_EX_TOOLWINDOW)。
/// 周期処理は持たず、マウスの出入りだけで動く。
/// </summary>
internal sealed class EdgeSensorWindow : Window
{
    private readonly Border _statusBar;

    public EdgeSensorWindow()
    {
        Title = "1210M14R10 Edge";
        AllowsTransparency = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Background = (Brush)Application.Current.FindResource("BrushSurface");
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            ResizeBorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        var root = new Grid();
        root.Children.Add(new Border
        {
            Height = 2,
            Margin = new Thickness(96, 0, 96, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = (Brush)Application.Current.FindResource("BrushAccentDim"),
        });
        _statusBar = new Border
        {
            Width = 24,
            Height = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = (Brush)Application.Current.FindResource("BrushAccentDim"),
        };
        root.Children.Add(_statusBar);
        Content = root;
    }

    /// <summary>マウスがセンサーに入った (このモニターへ復帰させる)。</summary>
    public event Action<EdgeSensorWindow>? Entered;

    /// <summary>このセンサーを置いたモニターの作業領域 (DIP。MainWindow と同じ座標系)。</summary>
    public Rect WorkArea { get; private set; }

    /// <summary>センサーを指定の位置に置いて表示する (アクティブにはしない)。</summary>
    public void Place(Rect workArea, Rect bounds, Brush statusBrush)
    {
        WorkArea = workArea;
        SetStatusBrush(statusBrush);
        if (Width != bounds.Width)
        {
            Width = bounds.Width;
        }

        if (Height != bounds.Height)
        {
            Height = bounds.Height;
        }

        if (Left != bounds.Left)
        {
            Left = bounds.Left;
        }

        if (Top != bounds.Top)
        {
            Top = bounds.Top;
        }

        if (!IsVisible)
        {
            Show();
        }
    }

    /// <summary>中央の状態バーの色 (メインウィンドウの EdgeStatusBar と同じ色)。変わった時だけ書き換える。</summary>
    public void SetStatusBrush(Brush brush)
    {
        if (!ReferenceEquals(_statusBar.Background, brush))
        {
            _statusBar.Background = brush;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        exStyle &= ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        // 極小バーは角を丸めない (メインウィンドウの TopEdgeSensor と同じ)。
        int preference = NativeMethods.DWMWCP_DONOTROUND;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        Entered?.Invoke(this);
    }
}
