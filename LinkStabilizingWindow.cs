using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// 接続直後から Wi-Fi Direct / LAN へ昇格して転送が安定するまで表示する軽量ローディングウィンドウ。
/// - AllowsTransparency="False" + WindowChrome (CLAUDE.md 4) を厳守する。
/// - ShowActivated = false + WS_EX_NOACTIVATE により、作業中アプリのフォーカスを奪わない。
/// - 回転リングと往復スライドバーのタイマーは表示中のみ動かし、昇格完了 / 切断と同時に即座に停止する (待機時 0 FPS)。
/// </summary>
internal sealed class LinkStabilizingWindow : Window
{
    private static readonly SolidColorBrush s_bgBrush = CreateFrozenBrush(0x14, 0x18, 0x1D);
    private static readonly SolidColorBrush s_borderBrush = CreateFrozenBrush(0x38, 0xBD, 0xF8);
    private static readonly SolidColorBrush s_textBrush = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush s_dimBrush = CreateFrozenBrush(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush s_accentBrush = CreateFrozenBrush(0x38, 0xBD, 0xF8);
    private static readonly SolidColorBrush s_trackBrush = CreateFrozenBrush(0x27, 0x31, 0x3C);

    private const double TrackWidth = 276.0;
    private const double SliderWidth = 84.0;

    private readonly DispatcherTimer _animTimer;
    private readonly RotateTransform _spinnerRotate;
    private readonly TranslateTransform _sliderTranslate;
    private readonly TextBlock _headerText;
    private readonly TextBlock _peerText;
    private readonly TextBlock _detailText;
    private double _angle;
    private double _slidePhase;
    private bool _closed;

    public LinkStabilizingWindow()
    {
        Title = "1210M14R10 Link Stabilizing";
        Width = 356;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Background = s_bgBrush;

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            ResizeBorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
        });

        _spinnerRotate = new RotateTransform(0, 16, 16);
        _sliderTranslate = new TranslateTransform(0, 0);

        var trackRing = new Ellipse
        {
            Width = 28,
            Height = 28,
            Stroke = s_trackBrush,
            StrokeThickness = 3.0,
        };
        Canvas.SetLeft(trackRing, 2);
        Canvas.SetTop(trackRing, 2);

        var arcGeometry = new StreamGeometry();
        using (StreamGeometryContext ctx = arcGeometry.Open())
        {
            ctx.BeginFigure(new Point(16, 2), isFilled: false, isClosed: false);
            ctx.ArcTo(new Point(30, 16), new Size(14, 14), 0, isLargeArc: false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }
        arcGeometry.Freeze();

        var spinnerArc = new System.Windows.Shapes.Path
        {
            Data = arcGeometry,
            Stroke = s_accentBrush,
            StrokeThickness = 3.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransform = _spinnerRotate,
        };

        var spinnerCanvas = new Canvas
        {
            Width = 32,
            Height = 32,
            Margin = new Thickness(0, 2, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        spinnerCanvas.Children.Add(trackRing);
        spinnerCanvas.Children.Add(spinnerArc);

        _headerText = new TextBlock
        {
            Text = "● 高速経路 (Wi-Fi Direct) へ昇格中...",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = s_accentBrush,
        };

        _peerText = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = s_textBrush,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _detailText = new TextBlock
        {
            Text = "接続が安定するまでファイル送信を待機しています",
            FontSize = 11,
            Foreground = s_dimBrush,
            Margin = new Thickness(0, 2, 0, 8),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var sliderBar = new Border
        {
            Height = 5,
            Width = SliderWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(2.5),
            Background = s_accentBrush,
            RenderTransform = _sliderTranslate,
        };

        var progressTrack = new Border
        {
            Height = 5,
            Width = TrackWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(2.5),
            Background = s_trackBrush,
            ClipToBounds = true,
            Child = sliderBar,
        };

        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        textStack.Children.Add(_headerText);
        textStack.Children.Add(_peerText);
        textStack.Children.Add(_detailText);
        textStack.Children.Add(progressTrack);

        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(spinnerCanvas, Dock.Left);
        row.Children.Add(spinnerCanvas);
        row.Children.Add(textStack);

        Content = new Border
        {
            Background = s_bgBrush,
            BorderBrush = s_borderBrush,
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(14, 12, 14, 12),
            Child = row,
        };

        // 昇格待機中のみ約 30 FPS で滑らかにアニメーションする。閉じたら必ず停止する。
        _animTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _animTimer.Tick += OnAnimTick;

        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) =>
        {
            _closed = true;
            _animTimer.Stop();
        };
    }

    public void ShowForPeer(string peerName)
    {
        if (_closed)
        {
            return;
        }

        _headerText.Text = "● 高速経路 (Wi-Fi Direct) へ昇格中...";
        _peerText.Text = string.IsNullOrWhiteSpace(peerName) ? "接続先 PC" : peerName;
        _detailText.Text = "接続が安定するまでファイル送信を待機しています";
        EnsureVisibleAndAnimating();
    }

    public void ShowForSwitching(string targetPeerName)
    {
        if (_closed)
        {
            return;
        }

        _headerText.Text = "● 接続先を切り替えています...";
        _peerText.Text = "-> " + (string.IsNullOrWhiteSpace(targetPeerName) ? "接続先 PC" : targetPeerName);
        _detailText.Text = "前の接続を安全に終了し、新しい相手へ接続しています";
        EnsureVisibleAndAnimating();
    }

    private void EnsureVisibleAndAnimating()
    {
        if (!IsVisible)
        {
            PositionBottomRight();
            Show();
        }

        if (!_animTimer.IsEnabled)
        {
            _animTimer.Start();
        }
    }

    public void Dismiss()
    {
        _animTimer.Stop();
        if (!_closed)
        {
            _closed = true;
            Close();
        }
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        _angle = (_angle + 11.0) % 360.0;
        _spinnerRotate.Angle = _angle;

        _slidePhase = (_slidePhase + 0.085) % (Math.PI * 2.0);
        double normalized = 0.5 - 0.5 * Math.Cos(_slidePhase);
        _sliderTranslate.X = normalized * (TrackWidth - SliderWidth);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        IntPtr ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        long updated = ex.ToInt64() | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(updated));
    }

    private void PositionBottomRight()
    {
        Rect work = SystemParameters.WorkArea;
        UpdateLayout();
        double height = ActualHeight > 1 ? ActualHeight : 96;
        Left = work.Right - Width - 18;
        Top = work.Bottom - height - 18;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
