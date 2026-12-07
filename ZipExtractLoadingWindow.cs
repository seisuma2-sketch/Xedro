using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// ZIP ファイル解凍中に回転リングと進捗バーを表示する軽量ローディングウィンドウ。
/// - AllowsTransparency="False" + WindowChrome (CLAUDE.md 4) を厳守する。
/// - ShowActivated = false + WS_EX_NOACTIVATE により、作業中アプリのフォーカスを奪わない。
/// - 回転アニメーション用タイマーは表示中のみ動かし、閉じたら即座に停止する (待機時 0 FPS)。
/// </summary>
internal sealed class ZipExtractLoadingWindow : Window
{
    private static readonly SolidColorBrush s_bgBrush = CreateFrozenBrush(0x14, 0x18, 0x1D);
    private static readonly SolidColorBrush s_borderBrush = CreateFrozenBrush(0x84, 0xCC, 0x16);
    private static readonly SolidColorBrush s_textBrush = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush s_dimBrush = CreateFrozenBrush(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush s_accentBrush = CreateFrozenBrush(0xA3, 0xE6, 0x35);
    private static readonly SolidColorBrush s_trackBrush = CreateFrozenBrush(0x27, 0x31, 0x3C);

    private const double ProgressBarWidth = 276.0;

    private readonly DispatcherTimer _spinTimer;
    private readonly RotateTransform _spinnerRotate;
    private readonly TextBlock _fileNameText;
    private readonly TextBlock _detailText;
    private readonly Border _progressFill;
    private double _angle;
    private bool _closed;

    public ZipExtractLoadingWindow()
    {
        Title = "1210M14R10 ZIP Extract";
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

        // 背景の薄いリング + 回転するアクセント円弧 (32 x 32)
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

        var headerText = new TextBlock
        {
            Text = "● ZIP を解凍しています...",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = s_accentBrush,
        };

        _fileNameText = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = s_textBrush,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _detailText = new TextBlock
        {
            Text = "準備中...",
            FontSize = 11,
            Foreground = s_dimBrush,
            Margin = new Thickness(0, 2, 0, 8),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _progressFill = new Border
        {
            Height = 5,
            Width = 18,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(2.5),
            Background = s_accentBrush,
        };

        var progressTrack = new Border
        {
            Height = 5,
            Width = ProgressBarWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(2.5),
            Background = s_trackBrush,
            Child = _progressFill,
        };

        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        textStack.Children.Add(headerText);
        textStack.Children.Add(_fileNameText);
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

        // 解凍中のみ約 30 FPS で滑らかに回転する。閉じたら必ず停止する。
        _spinTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _spinTimer.Tick += OnSpinTick;

        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) =>
        {
            _closed = true;
            _spinTimer.Stop();
        };
    }

    public void ShowForFile(string fileName)
    {
        if (_closed)
        {
            return;
        }

        _fileNameText.Text = fileName;
        _detailText.Text = "展開先を準備しています...";
        _progressFill.Width = 18;
        PositionBottomRight();
        Show();
        _spinTimer.Start();
    }

    public void UpdateProgress(int extractedFiles, int totalFiles, long writtenBytes, long totalBytes)
    {
        if (_closed)
        {
            return;
        }

        double ratio;
        if (totalBytes > 0)
        {
            ratio = Math.Clamp((double)writtenBytes / totalBytes, 0.0, 1.0);
        }
        else if (totalFiles > 0)
        {
            ratio = Math.Clamp((double)extractedFiles / totalFiles, 0.0, 1.0);
        }
        else
        {
            ratio = 0.0;
        }

        int percent = (int)Math.Round(ratio * 100.0);
        _progressFill.Width = Math.Max(14.0, ProgressBarWidth * ratio);
        _detailText.Text = totalFiles > 0
            ? extractedFiles.ToString(CultureInfo.InvariantCulture) + " / " +
              totalFiles.ToString(CultureInfo.InvariantCulture) + " ファイル  (" +
              percent.ToString(CultureInfo.InvariantCulture) + "%)"
            : percent.ToString(CultureInfo.InvariantCulture) + "%";
    }

    public void Dismiss()
    {
        _spinTimer.Stop();
        if (!_closed)
        {
            _closed = true;
            Close();
        }
    }

    private void OnSpinTick(object? sender, EventArgs e)
    {
        _angle = (_angle + 12.0) % 360.0;
        _spinnerRotate.Angle = _angle;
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
