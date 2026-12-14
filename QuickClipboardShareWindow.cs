using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace _1210M14R10;

/// <summary>
/// クリップボード簡易共有の送信先選択ウィンドウ（クイックビーム・シェルフ）。
/// - 上部に送信予定テキストのプレビュー（誤送信防止）
/// - 中央に BLE 近接 / 発見済み PC のカード一覧（1 クリックで即送信）
/// - 外側クリックまたは Esc キーで閉じる
/// </summary>
internal sealed class QuickClipboardShareWindow : Window
{
    public sealed record TargetPeer(
        string PeerId,
        string DisplayName,
        string DistanceLabel,
        string TransportLabel,
        bool IsTrusted);

    private readonly Action<TargetPeer> _onSelected;
    private bool _closed;

    public QuickClipboardShareWindow(
        string previewText,
        int totalChars,
        IReadOnlyList<TargetPeer> peers,
        Action<TargetPeer> onSelected)
    {
        _onSelected = onSelected;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 360;
        ShowActivated = true;

        Content = BuildContent(previewText, totalChars, peers);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                SafeClose();
            }
        };
        Deactivated += (_, _) => SafeClose();
    }

    private UIElement BuildContent(string previewText, int totalChars, IReadOnlyList<TargetPeer> peers)
    {
        var root = new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x12, 0x18, 0x26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0x55, 0xB9, 0xFF)),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(12),
        };

        var stack = new StackPanel();

        // 1. 誤送信防止のテキストプレビュー帯
        var previewBox = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x1C, 0x26, 0x3A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x3C, 0x55, 0x7D)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 10),
        };
        var previewStack = new StackPanel();
        previewStack.Children.Add(new TextBlock
        {
            Text = $"送信するテキスト ({totalChars}文字)",
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x78, 0xD2, 0xFF)),
        });
        string singleLine = previewText.Replace("\r", " ").Replace("\n", " ").Trim();
        if (singleLine.Length > 48)
        {
            singleLine = singleLine[..48] + "...";
        }
        previewStack.Children.Add(new TextBlock
        {
            Text = $"「{singleLine}」",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xEE, 0xF8)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        });
        previewBox.Child = previewStack;
        stack.Children.Add(previewBox);

        // 2. 発見済みピア一覧（1クリック即送信）
        if (peers.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "近くに送信可能な PC が見つかりません。\n相手 PC でもアプリを起動してください。",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x98, 0xAC, 0xC8)),
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(6, 14, 6, 14),
            });
        }
        else
        {
            foreach (TargetPeer peer in peers)
            {
                stack.Children.Add(BuildPeerCard(peer));
            }
        }

        // 3. フッターヒント
        stack.Children.Add(new TextBlock
        {
            Text = "※ クリックで即送信 / 外側クリックまたは Esc で閉じる",
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x82, 0x96, 0xB4)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
        });

        root.Child = stack;
        return root;
    }

    private UIElement BuildPeerCard(TargetPeer peer)
    {
        var normalBg = new SolidColorBrush(Color.FromRgb(0x1A, 0x21, 0x32));
        var hoverBg = new SolidColorBrush(Color.FromRgb(0x20, 0x3E, 0x66));
        var normalBorder = new SolidColorBrush(Color.FromRgb(0x37, 0x46, 0x62));
        var hoverBorder = new SolidColorBrush(Color.FromRgb(0x64, 0xD2, 0xFF));

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = normalBg,
            BorderBrush = normalBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 9, 10, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Cursor = Cursors.Hand,
        };

        var dock = new DockPanel { LastChildFill = true };

        // 右側の送信バッジ
        var sendPill = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromRgb(0x28, 0x7D, 0xD7)),
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Child = new TextBlock
            {
                Text = "送る >",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
            },
        };
        DockPanel.SetDock(sendPill, Dock.Right);
        dock.Children.Add(sendPill);

        // 左側の PC アイコン丸
        var avatar = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
            Background = peer.IsTrusted
                ? new SolidColorBrush(Color.FromRgb(0x2D, 0x91, 0xE6))
                : new SolidColorBrush(Color.FromRgb(0x37, 0x46, 0x5F)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Child = new TextBlock
            {
                Text = "PC",
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        DockPanel.SetDock(avatar, Dock.Left);
        dock.Children.Add(avatar);

        // 中央のデバイス名 + 距離/経路
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = peer.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0xF6, 0xFF)),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        info.Children.Add(new TextBlock
        {
            Text = $"● {peer.DistanceLabel}  /  {peer.TransportLabel}",
            FontSize = 10.5,
            Foreground = peer.IsTrusted
                ? new SolidColorBrush(Color.FromRgb(0x82, 0xE6, 0xB9))
                : new SolidColorBrush(Color.FromRgb(0x9B, 0xB4, 0xD2)),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        dock.Children.Add(info);

        card.Child = dock;

        card.MouseEnter += (_, _) =>
        {
            card.Background = hoverBg;
            card.BorderBrush = hoverBorder;
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = normalBg;
            card.BorderBrush = normalBorder;
        };
        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SafeClose();
            _onSelected(peer);
        };

        return card;
    }

    /// <summary>呼び出し元（オーブ/カプセル）の近くに画面からはみ出さないよう配置して表示する。</summary>
    public void ShowNear(Rect anchorRect)
    {
        Rect work = SystemParameters.WorkArea;
        double left = anchorRect.Left + (anchorRect.Width - Width) / 2.0;
        double top = anchorRect.Bottom + 8;

        if (left < work.Left + 8) left = work.Left + 8;
        if (left + Width > work.Right - 8) left = work.Right - Width - 8;
        if (top + 260 > work.Bottom) top = Math.Max(work.Top + 8, anchorRect.Top - 240);

        Left = left;
        Top = top;
        Show();
        Activate();
    }

    private void SafeClose()
    {
        if (_closed) return;
        _closed = true;
        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {
            // 既に閉じている。
        }
    }
}
