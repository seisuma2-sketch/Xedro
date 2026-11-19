using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace _1210M14R10;

/// <summary>
/// 送受信ヒストリー (履歴台帳) とピン留め一覧を表示・操作する独立ウィンドウ (提案 6)。
/// AllowsTransparency="False" + WindowChrome (CLAUDE.md 4) を厳守し、MainWindow.xaml を肥大化させずに分離する。
/// </summary>
internal sealed class HistoryWindow : Window
{
    private static readonly SolidColorBrush s_bgBrush = CreateFrozenBrush(0x10, 0x12, 0x14);
    private static readonly SolidColorBrush s_cardBrush = CreateFrozenBrush(0x16, 0x1A, 0x20);
    private static readonly SolidColorBrush s_borderBrush = CreateFrozenBrush(0x2B, 0x33, 0x3E);
    private static readonly SolidColorBrush s_accentBrush = CreateFrozenBrush(0x84, 0xCC, 0x16);
    private static readonly SolidColorBrush s_textBrush = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush s_dimBrush = CreateFrozenBrush(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush s_warnBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush s_btnBgBrush = CreateFrozenBrush(0x1E, 0x25, 0x2D);
    private static readonly SolidColorBrush s_btnPrimaryBgBrush = CreateFrozenBrush(0x24, 0x36, 0x14);

    private enum FilterMode
    {
        All,
        Send,
        Receive,
        Pinned,
    }

    private readonly TransferHistoryStore _store;
    private readonly Action<TransferHistoryEntry> _onResend;
    private readonly Action<TransferHistoryEntry> _onOpen;
    private readonly Action<TransferHistoryEntry> _onAddToShelf;

    private readonly TextBox _searchBox;
    private readonly StackPanel _listPanel;
    private readonly TextBlock _countText;
    private readonly Button _filterAllButton;
    private readonly Button _filterSendButton;
    private readonly Button _filterReceiveButton;
    private readonly Button _filterPinnedButton;

    private FilterMode _filter = FilterMode.All;

    public HistoryWindow(
        TransferHistoryStore store,
        Action<TransferHistoryEntry> onResend,
        Action<TransferHistoryEntry> onOpen,
        Action<TransferHistoryEntry> onAddToShelf)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _onResend = onResend ?? throw new ArgumentNullException(nameof(onResend));
        _onOpen = onOpen ?? throw new ArgumentNullException(nameof(onOpen));
        _onAddToShelf = onAddToShelf ?? throw new ArgumentNullException(nameof(onAddToShelf));

        Title = "1210M14R10 // 送受信ヒストリー & ピン留め";
        Width = 760;
        Height = 560;
        MinWidth = 600;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false;
        Background = s_bgBrush;
        Foreground = s_textBrush;

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            ResizeBorderThickness = new Thickness(6),
            CornerRadius = new CornerRadius(0),
        });

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // ヘッダー (ドラッグ移動対応)
        var headerBar = new DockPanel
        {
            Background = s_cardBrush,
            Margin = new Thickness(0, 0, 0, 1),
        };
        headerBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        };

        var closeBtn = CreateButton("閉じる", primary: false);
        closeBtn.Margin = new Thickness(8, 8, 12, 8);
        closeBtn.Click += (_, _) => Hide();
        DockPanel.SetDock(closeBtn, Dock.Right);
        headerBar.Children.Add(closeBtn);

        var clearBtn = CreateButton("履歴クリア (ピン除く)", primary: false);
        clearBtn.Margin = new Thickness(0, 8, 4, 8);
        clearBtn.Click += (_, _) => _store.ClearUnpinned();
        DockPanel.SetDock(clearBtn, Dock.Right);
        headerBar.Children.Add(clearBtn);

        var titleText = new TextBlock
        {
            Text = "● 送受信ヒストリー & ピン留め",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = s_accentBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 10, 0, 10),
        };
        headerBar.Children.Add(titleText);
        Grid.SetRow(headerBar, 0);
        rootGrid.Children.Add(headerBar);

        // 検索・フィルタバー
        var filterBar = new DockPanel { Margin = new Thickness(14, 10, 14, 8) };
        var filterButtons = new StackPanel { Orientation = Orientation.Horizontal };
        _filterAllButton = CreateButton("すべて", primary: true);
        _filterSendButton = CreateButton("送信", primary: false);
        _filterReceiveButton = CreateButton("受信", primary: false);
        _filterPinnedButton = CreateButton("ピン留め", primary: false);
        _filterAllButton.Click += (_, _) => SetFilter(FilterMode.All);
        _filterSendButton.Click += (_, _) => SetFilter(FilterMode.Send);
        _filterReceiveButton.Click += (_, _) => SetFilter(FilterMode.Receive);
        _filterPinnedButton.Click += (_, _) => SetFilter(FilterMode.Pinned);
        filterButtons.Children.Add(_filterAllButton);
        filterButtons.Children.Add(_filterSendButton);
        filterButtons.Children.Add(_filterReceiveButton);
        filterButtons.Children.Add(_filterPinnedButton);
        DockPanel.SetDock(filterButtons, Dock.Left);
        filterBar.Children.Add(filterButtons);

        _countText = new TextBlock
        {
            Foreground = s_dimBrush,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        DockPanel.SetDock(_countText, Dock.Right);
        filterBar.Children.Add(_countText);

        _searchBox = new TextBox
        {
            Background = s_cardBrush,
            Foreground = s_textBrush,
            CaretBrush = s_accentBrush,
            BorderBrush = s_borderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 12,
            Margin = new Thickness(12, 0, 0, 0),
            ToolTip = "ファイル名・URL・相手 PC 名で絞り込み",
        };
        _searchBox.TextChanged += (_, _) => RefreshList();
        filterBar.Children.Add(_searchBox);

        Grid.SetRow(filterBar, 1);
        rootGrid.Children.Add(filterBar);

        // 一覧
        _listPanel = new StackPanel { Margin = new Thickness(14, 0, 14, 14) };
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _listPanel,
        };
        Grid.SetRow(scroller, 2);
        rootGrid.Children.Add(scroller);

        Content = new Border
        {
            BorderBrush = s_accentBrush,
            BorderThickness = new Thickness(1),
            Child = rootGrid,
        };

        _store.Changed += OnStoreChanged;
        Closing += (_, e) =>
        {
            // 常駐ウィンドウのため X ボタン等で破棄せず隠す (MainWindow 終了時に明示 Close)。
            if (!AllowRealClose)
            {
                e.Cancel = true;
                Hide();
            }
        };

        RefreshList();
    }

    public bool AllowRealClose { get; set; }

    protected override void OnClosed(EventArgs e)
    {
        _store.Changed -= OnStoreChanged;
        base.OnClosed(e);
    }

    private void OnStoreChanged()
    {
        Dispatcher.InvokeAsync(RefreshList);
    }

    private void SetFilter(FilterMode mode)
    {
        _filter = mode;
        UpdateFilterButtonStyle(_filterAllButton, mode == FilterMode.All);
        UpdateFilterButtonStyle(_filterSendButton, mode == FilterMode.Send);
        UpdateFilterButtonStyle(_filterReceiveButton, mode == FilterMode.Receive);
        UpdateFilterButtonStyle(_filterPinnedButton, mode == FilterMode.Pinned);
        RefreshList();
    }

    public void RefreshList()
    {
        _listPanel.Children.Clear();
        string query = (_searchBox.Text ?? "").Trim();
        IReadOnlyList<TransferHistoryEntry> all = _store.Entries;

        // ピン留めを先頭に並べる。
        var matched = new List<TransferHistoryEntry>(all.Count);
        for (int pass = 0; pass < 2; pass++)
        {
            bool wantPinned = pass == 0;
            for (int i = 0; i < all.Count; i++)
            {
                TransferHistoryEntry entry = all[i];
                if (entry.Pinned != wantPinned)
                {
                    continue;
                }

                if (!MatchesFilter(entry, query))
                {
                    continue;
                }

                matched.Add(entry);
            }
        }

        _countText.Text = matched.Count.ToString(CultureInfo.InvariantCulture) + " 件";
        if (matched.Count == 0)
        {
            _listPanel.Children.Add(new TextBlock
            {
                Text = "該当する履歴はありません。",
                Foreground = s_dimBrush,
                Margin = new Thickness(4, 16, 4, 4),
            });
            return;
        }

        for (int i = 0; i < matched.Count; i++)
        {
            _listPanel.Children.Add(BuildRow(matched[i]));
        }
    }

    private bool MatchesFilter(TransferHistoryEntry entry, string query)
    {
        if (_filter == FilterMode.Send && entry.Direction != TransferDirection.Send)
        {
            return false;
        }

        if (_filter == FilterMode.Receive && entry.Direction != TransferDirection.Receive)
        {
            return false;
        }

        if (_filter == FilterMode.Pinned && !entry.Pinned)
        {
            return false;
        }

        if (query.Length == 0)
        {
            return true;
        }

        return entry.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               entry.PeerName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (entry.TextContent != null && entry.TextContent.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private Border BuildRow(TransferHistoryEntry entry)
    {
        string dirTag = entry.Direction == TransferDirection.Send ? "->" : "<-";
        string kindTag = entry.Kind switch
        {
            TransferEntryKind.Image => "[IMG]",
            TransferEntryKind.Url => "[URL]",
            TransferEntryKind.Text => "[TXT]",
            _ => "[FILE]",
        };
        string pinTag = entry.Pinned ? "[PIN] " : "";
        string statusTag = entry.Succeeded ? "" : " [ FAIL ]";
        string timeText = entry.TimestampUtc.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
        string sizeText = entry.SizeBytes > 0 ? "  " + P2PNetworkEngine.FormatBytes(entry.SizeBytes) : "";
        string routeText = string.IsNullOrEmpty(entry.Route) ? "" : "  " + entry.Route;

        var infoPanel = new StackPanel();
        infoPanel.Children.Add(new TextBlock
        {
            Text = pinTag + kindTag + " " + entry.DisplayName + statusTag,
            Foreground = entry.Succeeded ? s_textBrush : s_warnBrush,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        infoPanel.Children.Add(new TextBlock
        {
            Text = timeText + "  " + dirTag + " " + entry.PeerName + sizeText + routeText,
            Foreground = s_dimBrush,
            FontSize = 11.5,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };

        Button resendBtn = CreateButton("再送", primary: true);
        resendBtn.Click += (_, _) => _onResend(entry);
        actions.Children.Add(resendBtn);

        if (entry.Kind is TransferEntryKind.File or TransferEntryKind.Image or TransferEntryKind.Url)
        {
            Button openBtn = CreateButton("開く", primary: false);
            openBtn.Click += (_, _) => _onOpen(entry);
            actions.Children.Add(openBtn);
        }

        Button shelfBtn = CreateButton("棚へ", primary: false);
        shelfBtn.Click += (_, _) => _onAddToShelf(entry);
        actions.Children.Add(shelfBtn);

        Button pinBtn = CreateButton(entry.Pinned ? "ピン解除" : "ピン留め", primary: false);
        pinBtn.Click += (_, _) => _store.TogglePin(entry.Id);
        actions.Children.Add(pinBtn);

        Button delBtn = CreateButton("削除", primary: false);
        delBtn.Click += (_, _) => _store.Remove(entry.Id);
        actions.Children.Add(delBtn);

        var row = new DockPanel();
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        row.Children.Add(infoPanel);

        return new Border
        {
            Background = s_cardBrush,
            BorderBrush = entry.Pinned ? s_accentBrush : s_borderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Child = row,
        };
    }

    private static Button CreateButton(string text, bool primary)
    {
        var btn = new Button
        {
            Content = text,
            Margin = new Thickness(0, 0, 6, 0),
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 11.5,
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1),
        };
        UpdateFilterButtonStyle(btn, primary);
        return btn;
    }

    private static void UpdateFilterButtonStyle(Button btn, bool active)
    {
        btn.Foreground = active ? s_accentBrush : s_textBrush;
        btn.Background = active ? s_btnPrimaryBgBrush : s_btnBgBrush;
        btn.BorderBrush = active ? s_accentBrush : s_borderBrush;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
