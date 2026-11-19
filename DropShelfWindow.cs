using System;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace _1210M14R10;

/// <summary>
/// 「Drop Shelf (一時ストック棚)」独立ウィンドウ (Yoink / Dropover 風ワークフロー、提案 2)。
/// - 未接続時でもブラウザ画像・複数フォルダのファイル・URL・テキスト断片を次々とドロップして一時ストックできる。
/// - ストックした各カード (または「全件ドラッグ」ハンドル) から別アプリ / 別仮想デスクトップへ DragDrop.DoDragDrop で取り出せる。
/// - 「まとめて THROW DECK へ」ボタンで、ストック全件を一括装填 / 相手 PC へ送信できる。
/// - AllowsTransparency="False" + WindowChrome (CLAUDE.md 4) を厳守する。
/// </summary>
internal sealed class DropShelfWindow : Window
{
    private static readonly SolidColorBrush s_bgBrush = CreateFrozenBrush(0x10, 0x12, 0x14);
    private static readonly SolidColorBrush s_cardBrush = CreateFrozenBrush(0x16, 0x1A, 0x20);
    private static readonly SolidColorBrush s_borderBrush = CreateFrozenBrush(0x2B, 0x33, 0x3E);
    private static readonly SolidColorBrush s_accentBrush = CreateFrozenBrush(0x00, 0xE5, 0xFF);
    private static readonly SolidColorBrush s_limeBrush = CreateFrozenBrush(0x84, 0xCC, 0x16);
    private static readonly SolidColorBrush s_textBrush = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush s_dimBrush = CreateFrozenBrush(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush s_btnBgBrush = CreateFrozenBrush(0x1E, 0x25, 0x2D);
    private static readonly SolidColorBrush s_btnSendBgBrush = CreateFrozenBrush(0x24, 0x36, 0x14);

    private readonly DropShelfStore _store;
    private readonly Action<string[]> _onSendAllToDeck;
    private readonly StackPanel _itemsPanel;
    private readonly TextBlock _countText;
    private readonly Border _outerBorder;
    private readonly Border _dragAllHandle;

    private Point _dragStartPoint;
    private bool _dragCandidate;

    public DropShelfWindow(DropShelfStore store, Action<string[]> onSendAllToDeck)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _onSendAllToDeck = onSendAllToDeck ?? throw new ArgumentNullException(nameof(onSendAllToDeck));

        Title = "1210M14R10 // DROP SHELF";
        Width = 310;
        Height = 460;
        MinWidth = 260;
        MinHeight = 280;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false;
        Topmost = true;
        ShowInTaskbar = false;
        AllowDrop = true;
        Background = s_bgBrush;
        Foreground = s_textBrush;

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            ResizeBorderThickness = new Thickness(5),
            CornerRadius = new CornerRadius(0),
        });

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ヘッダー (ここを掴んでウィンドウ移動。カードの Drag-Out と操作を完全分離)
        var header = new DockPanel { Background = s_cardBrush };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        };

        Button closeBtn = CreateButton("x", accent: false);
        closeBtn.Margin = new Thickness(4, 6, 8, 6);
        closeBtn.Padding = new Thickness(8, 2, 8, 2);
        closeBtn.Click += (_, _) => Hide();
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);

        _countText = new TextBlock
        {
            Text = "0 件",
            Foreground = s_dimBrush,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        DockPanel.SetDock(_countText, Dock.Right);
        header.Children.Add(_countText);

        header.Children.Add(new TextBlock
        {
            Text = "● DROP SHELF (一時ストック棚)",
            Foreground = s_accentBrush,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 8, 0, 8),
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // 全件ドラッグアウト用ハンドル
        _dragAllHandle = new Border
        {
            Background = s_btnBgBrush,
            BorderBrush = s_borderBrush,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(10, 8, 10, 4),
            Padding = new Thickness(8, 6, 8, 6),
            Cursor = Cursors.Hand,
            ToolTip = "ここをドラッグして、ストックした全ファイルを別アプリやフォルダへまとめて取り出せます",
            Child = new TextBlock
            {
                Text = "[ DRAG OUT ] 全件をまとめて別アプリへドラッグ",
                Foreground = s_accentBrush,
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
        };
        AttachDragOutEvents(_dragAllHandle, () => BuildDataObjectForPaths(_store.GetExistingPaths(), null));
        Grid.SetRow(_dragAllHandle, 1);
        root.Children.Add(_dragAllHandle);

        // ストック一覧
        _itemsPanel = new StackPanel { Margin = new Thickness(10, 4, 10, 8) };
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _itemsPanel,
        };
        Grid.SetRow(scroller, 2);
        root.Children.Add(scroller);

        // フッター操作
        var footer = new DockPanel
        {
            Background = s_cardBrush,
            Margin = new Thickness(0, 1, 0, 0),
        };

        Button clearBtn = CreateButton("空にする", accent: false);
        clearBtn.Margin = new Thickness(4, 8, 10, 8);
        clearBtn.Click += (_, _) => _store.Clear();
        DockPanel.SetDock(clearBtn, Dock.Right);
        footer.Children.Add(clearBtn);

        Button sendAllBtn = CreateButton("まとめて THROW DECK へ送る", accent: true);
        sendAllBtn.Margin = new Thickness(10, 8, 4, 8);
        sendAllBtn.Click += (_, _) =>
        {
            string[] paths = _store.GetExistingPaths();
            if (paths.Length > 0)
            {
                _onSendAllToDeck(paths);
            }
        };
        footer.Children.Add(sendAllBtn);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        _outerBorder = new Border
        {
            BorderBrush = s_accentBrush,
            BorderThickness = new Thickness(1.5),
            Child = root,
        };
        Content = _outerBorder;

        DragOver += OnShelfDragOver;
        DragLeave += OnShelfDragLeave;
        Drop += OnShelfDrop;

        _store.Changed += OnStoreChanged;
        Closing += (_, e) =>
        {
            if (!AllowRealClose)
            {
                e.Cancel = true;
                Hide();
            }
        };

        PositionRightEdge();
        RefreshItems();
    }

    public bool AllowRealClose { get; set; }

    protected override void OnClosed(EventArgs e)
    {
        _store.Changed -= OnStoreChanged;
        base.OnClosed(e);
    }

    private void PositionRightEdge()
    {
        Rect work = SystemParameters.WorkArea;
        Left = work.Right - Width - 16;
        Top = work.Top + Math.Max(40, (work.Height - Height) * 0.35);
    }

    private void OnStoreChanged()
    {
        Dispatcher.InvokeAsync(RefreshItems);
    }

    public void RefreshItems()
    {
        _itemsPanel.Children.Clear();
        int count = _store.Count;
        _countText.Text = count.ToString(CultureInfo.InvariantCulture) + " 件";
        _dragAllHandle.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (count == 0)
        {
            _itemsPanel.Children.Add(new TextBlock
            {
                Text = "ファイル / 画像 / URL / テキストを\nここにドラッグ＆ドロップしてストック。\n\n別アプリや別仮想デスクトップへ\nそのままドラッグして取り出せます。",
                Foreground = s_dimBrush,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 20, 6, 6),
            });
            return;
        }

        for (int i = 0; i < count; i++)
        {
            _itemsPanel.Children.Add(BuildItemCard(_store.Items[i]));
        }
    }

    private Border BuildItemCard(ShelfItem item)
    {
        string tag = item.Kind switch
        {
            ShelfItemKind.Image => "[IMG]",
            ShelfItemKind.Url => "[URL]",
            ShelfItemKind.Text => "[TXT]",
            _ => "[FILE]",
        };

        Button removeBtn = CreateButton("x", accent: false);
        removeBtn.Margin = new Thickness(6, 0, 0, 0);
        removeBtn.Padding = new Thickness(6, 2, 6, 2);
        removeBtn.Click += (_, _) => _store.Remove(item.Id);

        var textStack = new StackPanel();
        textStack.Children.Add(new TextBlock
        {
            Text = tag + " " + item.DisplayName,
            Foreground = s_textBrush,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        textStack.Children.Add(new TextBlock
        {
            Text = item.IsTemporaryFile ? "ドラッグで取り出し可 (一時保存)" : item.FilePath,
            Foreground = s_dimBrush,
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var row = new DockPanel();
        DockPanel.SetDock(removeBtn, Dock.Right);
        row.Children.Add(removeBtn);
        row.Children.Add(textStack);

        var card = new Border
        {
            Background = s_cardBrush,
            BorderBrush = s_borderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand,
            ToolTip = "ドラッグして別のアプリやフォルダへ取り出せます",
            Child = row,
        };

        AttachDragOutEvents(card, () => BuildDataObjectForItem(item));
        return card;
    }

    private void AttachDragOutEvents(FrameworkElement element, Func<DataObject?> dataFactory)
    {
        element.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject dep && FindAncestorButton(dep) != null)
            {
                _dragCandidate = false;
                return;
            }

            _dragStartPoint = e.GetPosition(null);
            _dragCandidate = true;
        };

        element.PreviewMouseMove += (_, e) =>
        {
            if (!_dragCandidate || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }

            Point current = e.GetPosition(null);
            if (Math.Abs(current.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(current.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _dragCandidate = false;
            DataObject? data = dataFactory();
            if (data != null)
            {
                try
                {
                    DragDrop.DoDragDrop(element, data, DragDropEffects.Copy);
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
                {
                    // 外部アプリのドロップ中断は無視する。
                }
            }
        };

        element.PreviewMouseLeftButtonUp += (_, _) => _dragCandidate = false;
    }

    private static DataObject? BuildDataObjectForItem(ShelfItem item)
    {
        string[] paths = !string.IsNullOrEmpty(item.FilePath) && (File.Exists(item.FilePath) || Directory.Exists(item.FilePath))
            ? new[] { item.FilePath }
            : Array.Empty<string>();
        return BuildDataObjectForPaths(paths, item.TextContent);
    }

    private static DataObject? BuildDataObjectForPaths(string[] paths, string? textContent)
    {
        if (paths.Length == 0 && string.IsNullOrEmpty(textContent))
        {
            return null;
        }

        var data = new DataObject();
        if (paths.Length > 0)
        {
            var files = new StringCollection();
            files.AddRange(paths);
            data.SetFileDropList(files);
        }

        if (!string.IsNullOrEmpty(textContent))
        {
            data.SetText(textContent, TextDataFormat.UnicodeText);
        }

        return data;
    }

    private void OnShelfDragOver(object sender, DragEventArgs e)
    {
        bool accepted = e.Data.GetDataPresent(DataFormats.FileDrop) ||
                        e.Data.GetDataPresent(DataFormats.UnicodeText) ||
                        e.Data.GetDataPresent(DataFormats.Text) ||
                        e.Data.GetDataPresent(DataFormats.Bitmap);
        e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        _outerBorder.BorderBrush = accepted ? s_limeBrush : s_accentBrush;
        e.Handled = true;
    }

    private void OnShelfDragLeave(object sender, DragEventArgs e)
    {
        _outerBorder.BorderBrush = s_accentBrush;
    }

    private void OnShelfDrop(object sender, DragEventArgs e)
    {
        _outerBorder.BorderBrush = s_accentBrush;
        e.Handled = true;

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            _store.AddPaths(files);
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.Bitmap) &&
            e.Data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
        {
            _store.AddBitmap(bitmap);
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.UnicodeText) &&
            e.Data.GetData(DataFormats.UnicodeText) is string text &&
            !string.IsNullOrWhiteSpace(text))
        {
            _store.AddTextOrUrl(text);
        }
        else if (e.Data.GetDataPresent(DataFormats.Text) &&
                 e.Data.GetData(DataFormats.Text) is string asciiText &&
                 !string.IsNullOrWhiteSpace(asciiText))
        {
            _store.AddTextOrUrl(asciiText);
        }
    }

    private static Button? FindAncestorButton(DependencyObject current)
    {
        DependencyObject? node = current;
        while (node != null)
        {
            if (node is Button button)
            {
                return button;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return null;
    }

    private static Button CreateButton(string text, bool accent)
    {
        return new Button
        {
            Content = text,
            Padding = new Thickness(10, 5, 10, 5),
            FontSize = 11.5,
            Cursor = Cursors.Hand,
            Foreground = accent ? s_limeBrush : s_textBrush,
            Background = accent ? s_btnSendBgBrush : s_btnBgBrush,
            BorderBrush = accent ? s_limeBrush : s_borderBrush,
            BorderThickness = new Thickness(1),
        };
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
