using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// 受信した URL / テキストを 1 クリックで開く・コピーできる軽量ハンドオフ通知カード。
/// - AllowsTransparency="False" + WindowChrome (CLAUDE.md 4) を厳守する。
/// - ShowActivated = false + WS_EX_NOACTIVATE により、作業中アプリのフォーカスを奪わない。
/// - 自動クローズ タイマーは表示中だけ動かし、閉じたら必ず停止する (待機時 0 FPS)。
/// </summary>
internal sealed class HandoffToastWindow : Window
{
    private static readonly SolidColorBrush s_bgBrush = CreateFrozenBrush(0x14, 0x18, 0x1D);
    private static readonly SolidColorBrush s_borderBrush = CreateFrozenBrush(0x84, 0xCC, 0x16);
    private static readonly SolidColorBrush s_textBrush = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush s_dimBrush = CreateFrozenBrush(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush s_accentBrush = CreateFrozenBrush(0xA3, 0xE6, 0x35);
    private static readonly SolidColorBrush s_btnBgBrush = CreateFrozenBrush(0x1E, 0x25, 0x2D);
    private static readonly SolidColorBrush s_btnPrimaryBgBrush = CreateFrozenBrush(0x28, 0x3A, 0x16);

    private static readonly TimeSpan AutoCloseDuration = TimeSpan.FromSeconds(15);

    private readonly DispatcherTimer _autoCloseTimer;
    private readonly TextBlock _headerText;
    private readonly TextBlock _titleText;
    private readonly TextBlock _detailText;
    private readonly Button _openButton;
    private readonly Button _copyButton;

    private P2PHandoffData? _current;
    private readonly Action<P2PHandoffData> _onOpenUrl;
    private readonly Action<P2PHandoffData> _onCopy;

    public HandoffToastWindow(Action<P2PHandoffData> onOpenUrl, Action<P2PHandoffData> onCopy)
    {
        _onOpenUrl = onOpenUrl ?? throw new ArgumentNullException(nameof(onOpenUrl));
        _onCopy = onCopy ?? throw new ArgumentNullException(nameof(onCopy));

        Title = "1210M14R10 Handoff";
        Width = 380;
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

        _headerText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = s_accentBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _titleText = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = s_textBrush,
            Margin = new Thickness(0, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _detailText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = s_dimBrush,
            Margin = new Thickness(0, 3, 0, 10),
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 42,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _openButton = CreateActionButton("ブラウザで開く", primary: true);
        _openButton.Click += (_, _) =>
        {
            if (_current != null)
            {
                _onOpenUrl(_current);
            }

            Dismiss();
        };

        _copyButton = CreateActionButton("コピー", primary: false);
        _copyButton.Click += (_, _) =>
        {
            if (_current != null)
            {
                _onCopy(_current);
            }

            Dismiss();
        };

        Button closeButton = CreateActionButton("閉じる", primary: false);
        closeButton.Click += (_, _) => Dismiss();

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
        };
        buttonRow.Children.Add(_openButton);
        buttonRow.Children.Add(_copyButton);
        buttonRow.Children.Add(closeButton);

        var body = new StackPanel();
        body.Children.Add(_headerText);
        body.Children.Add(_titleText);
        body.Children.Add(_detailText);
        body.Children.Add(buttonRow);

        Content = new Border
        {
            BorderBrush = s_borderBrush,
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(14, 12, 14, 12),
            Background = s_bgBrush,
            Child = body,
        };

        _autoCloseTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = AutoCloseDuration,
        };
        _autoCloseTimer.Tick += OnAutoCloseTick;
        MouseEnter += (_, _) => _autoCloseTimer.Stop();
        MouseLeave += (_, _) =>
        {
            if (IsVisible)
            {
                _autoCloseTimer.Start();
            }
        };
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

    /// <summary>受信したハンドオフ内容をカードに表示し、画面右下へ配置する。</summary>
    public void ShowHandoff(P2PHandoffData data)
    {
        _current = data;
        bool isUrl = data.Kind == P2PHandoffKind.Url && HandoffValidator.TryParseSafeHttpUrl(data.Content, out _);
        _headerText.Text = isUrl
            ? "[ URL HANDOFF ] " + data.PeerName + " から受信"
            : "[ TEXT HANDOFF ] " + data.PeerName + " から受信";
        _titleText.Text = HandoffValidator.FormatPreviewTitle(data.Kind, data.Content);
        _detailText.Text = data.Content.Length > 180 ? data.Content[..180] + "..." : data.Content;
        _openButton.Visibility = isUrl ? Visibility.Visible : Visibility.Collapsed;

        UpdateLayout();
        PositionBottomRight();
        if (!IsVisible)
        {
            Show();
        }

        _autoCloseTimer.Stop();
        _autoCloseTimer.Start();
    }

    public void Dismiss()
    {
        _autoCloseTimer.Stop();
        _current = null;
        if (IsVisible)
        {
            Hide();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _autoCloseTimer.Stop();
        _autoCloseTimer.Tick -= OnAutoCloseTick;
        base.OnClosed(e);
    }

    private void OnAutoCloseTick(object? sender, EventArgs e)
    {
        if (IsMouseOver)
        {
            return;
        }

        Dismiss();
    }

    private void PositionBottomRight()
    {
        Rect work = SystemParameters.WorkArea;
        double height = ActualHeight > 0 ? ActualHeight : 132;
        Left = work.Right - Width - 16;
        Top = work.Bottom - height - 16;
    }

    private static Button CreateActionButton(string label, bool primary)
    {
        return new Button
        {
            Content = label,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(12, 5, 12, 5),
            FontSize = 12,
            Foreground = primary ? s_accentBrush : s_textBrush,
            Background = primary ? s_btnPrimaryBgBrush : s_btnBgBrush,
            BorderBrush = primary ? s_borderBrush : s_dimBrush,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
