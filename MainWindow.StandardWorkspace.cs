using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace _1210M14R10;

/// <summary>Standard 版ワークスペース内の一時ファイル置き場 1 件の表示用行モデル。</summary>
public sealed class WorkspaceShelfRow
{
    public string Id { get; init; } = "";
    public string KindTag { get; init; } = "FILE";
    public string DisplayName { get; init; } = "";
    public string DetailText { get; init; } = "";
    public string FilePath { get; init; } = "";
}

/// <summary>Standard 版ワークスペース内の最近の送受信履歴 1 件の表示用行モデル。</summary>
public sealed class WorkspaceHistoryRow
{
    public TransferHistoryEntry Entry { get; init; } = null!;
    public string DirectionBadge { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string MetaText { get; init; } = "";
    public bool CanOpen { get; init; }
}

/// <summary>
/// Standard Edition (カメラなし軽量版) のフル画面上段ハイブリッドワークスペース。
/// - 「2分割」モード (案 A): 上段左に一時ファイル置き場、上段右に最近の送受信履歴、下段は元のサイズの送信デッキ＋イベント。
/// - 「ワイド」モード (案 B): 上段全面に広い一時ファイル置き場、下段右を「最近の履歴 / イベント」タブ切替。
/// - 転送中はどちらのモードでも自動的にリアルタイム速度・経路・進捗モニタを上段に表示し、完了後に元へ戻す (待機時は 0 FPS)。
/// </summary>
public partial class MainWindow
{
    private const int WorkspaceHistoryLimit = 10;
    private bool _standardWorkspaceInitialized;
    private bool _wideBottomShowEvents;
    private DispatcherTimer? _liveTransferHideTimer;

    private void InitializeStandardWorkspace()
    {
        if (_standardWorkspaceInitialized)
        {
            return;
        }

        _standardWorkspaceInitialized = true;

        if (_dropShelfStore == null)
        {
            InitializeDropShelf();
        }

        if (_historyStore == null)
        {
            InitializeTransferHistory();
        }

        if (_dropShelfStore != null)
        {
            _dropShelfStore.Changed += () => Dispatcher.InvokeAsync(RefreshStandardWorkspaceShelf);
        }

        if (_historyStore != null)
        {
            _historyStore.Changed += () => Dispatcher.InvokeAsync(RefreshStandardWorkspaceHistory);
        }

        WorkspaceToRadarButton.Visibility = AppEdition.IsGestureEdition ? Visibility.Visible : Visibility.Collapsed;
        ApplyStandardWorkspaceMode(_settings.Ui.StandardWorkspaceMode, save: false);
        RefreshStandardWorkspaceShelf();
        RefreshStandardWorkspaceHistory();
    }

    /// <summary>
    /// Gesture Edition でフル画面の上段 UI を「ハンドレーダー (ジェスチャー UI)」と「ワークスペース (標準版 UI)」の間で切り替える。
    /// Standard Edition では常にワークスペース表示となる。
    /// </summary>
    private void ApplyGestureFullViewMode(string? mode, bool save)
    {
        if (!AppEdition.IsGestureEdition)
        {
            return;
        }

        string normalized = GestureFullViewModes.Normalize(mode);
        bool useWorkspace = string.Equals(normalized, GestureFullViewModes.Workspace, StringComparison.Ordinal);
        _settings.Ui.GestureFullViewMode = normalized;

        if (useWorkspace)
        {
            InitializeStandardWorkspace();
            RadarPanel.Visibility = Visibility.Collapsed;
            StandardWorkspacePanel.Visibility = Visibility.Visible;
            ApplyStandardWorkspaceMode(_settings.Ui.StandardWorkspaceMode, save: false);
            RefreshStandardWorkspaceShelf();
            RefreshStandardWorkspaceHistory();
        }
        else
        {
            HideStandardLiveTransfer();
            StandardWorkspacePanel.Visibility = Visibility.Collapsed;
            RadarPanel.Visibility = Visibility.Visible;
            // ハンドレーダー表示時は下段右をイベントログ固定へ戻す。
            WorkspaceBottomTabRow.Visibility = Visibility.Collapsed;
            EventsHeaderText.Visibility = Visibility.Visible;
            BottomHistoryScroll.Visibility = Visibility.Collapsed;
            EventLogScroll.Visibility = Visibility.Visible;
        }

        if (save)
        {
            _ = _settings.SaveAsync(AppPaths.SettingsPath);
        }
    }

    private void ApplyStandardWorkspaceMode(string? mode, bool save)
    {
        string normalized = StandardWorkspaceModes.Normalize(mode);
        bool isWide = string.Equals(normalized, StandardWorkspaceModes.Wide, StringComparison.Ordinal);

        _settings.Ui.StandardWorkspaceMode = normalized;

        // 上段ヘッダーの切替ボタンの強調状態を更新する。
        WorkspaceModeSplitButton.Style = (Style)FindResource(isWide ? "ChromeButton" : "PrimaryButton");
        WorkspaceModeWideButton.Style = (Style)FindResource(isWide ? "PrimaryButton" : "ChromeButton");

        if (StandardWorkspacePanel.Visibility != Visibility.Visible)
        {
            if (save)
            {
                _ = _settings.SaveAsync(AppPaths.SettingsPath);
            }

            return;
        }

        if (isWide)
        {
            // ワイドモード: 上段は一時ファイル置き場を横いっぱいに広げ、下段右を「履歴 / イベント」タブ切替にする。
            WorkspaceSpacerColDef.Width = new GridLength(0);
            WorkspaceHistoryColDef.Width = new GridLength(0);
            WorkspaceHistoryCard.Visibility = Visibility.Collapsed;
            WorkspaceBottomTabRow.Visibility = Visibility.Visible;
            EventsHeaderText.Visibility = Visibility.Collapsed;
            ApplyWideBottomTab(_wideBottomShowEvents);
        }
        else
        {
            // 2分割モード: 上段左に一時置き場・上段右に最近の履歴、下段右は従来通りイベントログ固定。
            WorkspaceSpacerColDef.Width = new GridLength(12);
            WorkspaceHistoryColDef.Width = new GridLength(1, GridUnitType.Star);
            WorkspaceHistoryCard.Visibility = Visibility.Visible;
            WorkspaceBottomTabRow.Visibility = Visibility.Collapsed;
            EventsHeaderText.Visibility = Visibility.Visible;
            BottomHistoryScroll.Visibility = Visibility.Collapsed;
            EventLogScroll.Visibility = Visibility.Visible;
        }

        if (save)
        {
            _ = _settings.SaveAsync(AppPaths.SettingsPath);
        }
    }

    private void ApplyWideBottomTab(bool showEvents)
    {
        _wideBottomShowEvents = showEvents;
        BottomTabHistoryButton.Style = (Style)FindResource(showEvents ? "ChromeButton" : "PrimaryButton");
        BottomTabEventsButton.Style = (Style)FindResource(showEvents ? "PrimaryButton" : "ChromeButton");
        BottomHistoryScroll.Visibility = showEvents ? Visibility.Collapsed : Visibility.Visible;
        EventLogScroll.Visibility = showEvents ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshStandardWorkspaceShelf()
    {
        if (!_standardWorkspaceInitialized || _dropShelfStore == null)
        {
            return;
        }

        IReadOnlyList<ShelfItem> items = _dropShelfStore.Items;
        var rows = new List<WorkspaceShelfRow>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            ShelfItem item = items[i];
            rows.Add(new WorkspaceShelfRow
            {
                Id = item.Id,
                KindTag = FormatShelfKindTag(item),
                DisplayName = item.DisplayName,
                DetailText = FormatShelfDetail(item),
                FilePath = item.FilePath,
            });
        }

        WorkspaceShelfList.ItemsSource = rows;
        bool empty = rows.Count == 0;
        WorkspaceShelfEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceShelfScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        WorkspaceShelfSendAllButton.IsEnabled = !empty;
        WorkspaceShelfClearButton.IsEnabled = !empty;
        WorkspaceShelfCountText.Text = empty
            ? "0 件"
            : rows.Count.ToString(CultureInfo.InvariantCulture) + " 件";
    }

    private void RefreshStandardWorkspaceHistory()
    {
        if (!_standardWorkspaceInitialized || _historyStore == null)
        {
            return;
        }

        IReadOnlyList<TransferHistoryEntry> entries = _historyStore.Entries;
        int take = Math.Min(entries.Count, WorkspaceHistoryLimit);
        var rows = new List<WorkspaceHistoryRow>(take);
        for (int i = 0; i < take; i++)
        {
            TransferHistoryEntry e = entries[i];
            string dir = e.Direction == TransferDirection.Send ? "送信" : "受信";
            string time = e.TimestampUtc.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
            string size = e.SizeBytes > 0 ? P2PNetworkEngine.FormatBytes(e.SizeBytes) : "-";
            string peer = string.IsNullOrWhiteSpace(e.PeerName) ? "" : " · " + e.PeerName;
            bool canOpen = e.Kind == TransferEntryKind.Url ||
                           (e.Paths is { Length: > 0 } p && (File.Exists(p[0]) || Directory.Exists(p[0])));
            rows.Add(new WorkspaceHistoryRow
            {
                Entry = e,
                DirectionBadge = dir,
                DisplayName = e.DisplayName,
                MetaText = $"{time} · {size}{peer}",
                CanOpen = canOpen,
            });
        }

        WorkspaceHistoryList.ItemsSource = rows;
        BottomHistoryList.ItemsSource = rows;
        bool empty = rows.Count == 0;
        WorkspaceHistoryEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceHistoryScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        BottomHistoryEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        BottomHistoryList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Standard Edition のフル画面表示中、転送進捗に合わせて上段へライブ転送モニタを自動表示する。
    /// </summary>
    private void UpdateStandardLiveTransfer(TransferProgress progress)
    {
        if (StandardWorkspacePanel.Visibility != Visibility.Visible)
        {
            return;
        }

        bool done = progress.Transferred >= progress.Total && progress.Total > 0;
        double pct = progress.Total > 0
            ? Math.Clamp((double)progress.Transferred * 100.0 / progress.Total, 0.0, 100.0)
            : 100.0;

        LiveTransferDirectionText.Text = progress.Outgoing ? "送信中" : "受信中";
        LiveTransferRouteText.Text = _p2p.DescribeRouteMode(progress.Route);
        LiveTransferFileText.Text = progress.FileName;
        LiveTransferSpeedText.Text = string.IsNullOrEmpty(_xferRateText) ? "-- MB/s" : _xferRateText;
        LiveTransferProgressBar.Value = pct;
        string liveEta = !done && _xferEtaText.Length > 0
            ? "   " + _xferEtaText + (_xferEtaClockText.Length > 0 ? " (" + _xferEtaClockText + ")" : "")
            : "";
        LiveTransferDetailText.Text = done
            ? $"完了  {P2PNetworkEngine.FormatBytes(progress.Total)} (100 %)"
            : $"{pct:0.0} %   {P2PNetworkEngine.FormatBytes(progress.Transferred)} / {P2PNetworkEngine.FormatBytes(progress.Total)}{liveEta}";

        WorkspaceLiveTransferPanel.Visibility = Visibility.Visible;
        WorkspaceContentGrid.Visibility = Visibility.Collapsed;

        if (_liveTransferHideTimer == null)
        {
            _liveTransferHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            _liveTransferHideTimer.Tick += (_, _) =>
            {
                _liveTransferHideTimer.Stop();
                HideStandardLiveTransfer();
            };
        }

        if (done)
        {
            _liveTransferHideTimer.Stop();
            _liveTransferHideTimer.Start();
        }
        else
        {
            _liveTransferHideTimer.Stop();
        }
    }

    private void HideStandardLiveTransfer()
    {
        WorkspaceLiveTransferPanel.Visibility = Visibility.Collapsed;
        WorkspaceContentGrid.Visibility = Visibility.Visible;
    }

    private static string FormatShelfKindTag(ShelfItem item)
    {
        if (item.Kind == ShelfItemKind.Url) return "URL";
        if (item.Kind == ShelfItemKind.Text) return "TXT";
        if (item.Kind == ShelfItemKind.Image) return "IMG";
        if (!string.IsNullOrEmpty(item.FilePath) && Directory.Exists(item.FilePath)) return "DIR";
        string ext = Path.GetExtension(item.DisplayName).TrimStart('.').ToUpperInvariant();
        return ext.Length is > 0 and <= 5 ? ext : "FILE";
    }

    private static string FormatShelfDetail(ShelfItem item)
    {
        if (item.Kind is ShelfItemKind.Url or ShelfItemKind.Text)
        {
            return item.Kind == ShelfItemKind.Url ? "リンク" : "テキスト";
        }

        if (!string.IsNullOrEmpty(item.FilePath))
        {
            if (Directory.Exists(item.FilePath))
            {
                return "フォルダ";
            }

            try
            {
                var fi = new FileInfo(item.FilePath);
                if (fi.Exists)
                {
                    return P2PNetworkEngine.FormatBytes(fi.Length);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return "";
    }

    // ------------------------------------------------------------------
    // イベントハンドラ
    // ------------------------------------------------------------------

    private void WorkspaceModeSplitButton_Click(object sender, RoutedEventArgs e)
    {
        HideStandardLiveTransfer();
        ApplyStandardWorkspaceMode(StandardWorkspaceModes.Split, save: true);
    }

    private void WorkspaceModeWideButton_Click(object sender, RoutedEventArgs e)
    {
        HideStandardLiveTransfer();
        ApplyStandardWorkspaceMode(StandardWorkspaceModes.Wide, save: true);
    }

    private void BottomTabHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyWideBottomTab(showEvents: false);
    }

    private void BottomTabEventsButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyWideBottomTab(showEvents: true);
    }

    private void WorkspaceShelf_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = IsRichDropSupported(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void WorkspaceShelf_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            AddPathsToDropShelf(files);
            e.Handled = true;
            return;
        }

        if (TryHandleNonFileDrop(e))
        {
            e.Handled = true;
        }
    }

    private void WorkspaceShelfAddButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "一時ファイル置き場に追加するファイルを選択",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
        {
            AddPathsToDropShelf(dialog.FileNames);
        }
    }

    private void WorkspaceShelfEmptyHint_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        WorkspaceShelfAddButton_Click(sender, e);
    }

    private void WorkspaceShelfLoadOneButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path } && !string.IsNullOrEmpty(path))
        {
            if (LoadDeckItems(new[] { path }, "SHELF"))
            {
                StatusBarText.Text = "[ OK ] 送信デッキへ装填しました: " + Path.GetFileName(path);
            }
        }
    }

    private void WorkspaceShelfRemoveOneButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && !string.IsNullOrEmpty(id))
        {
            _dropShelfStore?.Remove(id);
        }
    }

    private void WorkspaceShelfSendAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dropShelfStore == null)
        {
            return;
        }

        string[] paths = _dropShelfStore.GetExistingPaths();
        if (paths.Length == 0)
        {
            StatusBarText.Text = "[ WARN ] 送信できるファイルがありません";
            return;
        }

        OnDropShelfSendAllToDeck(paths);
    }

    private void WorkspaceShelfClearButton_Click(object sender, RoutedEventArgs e)
    {
        _dropShelfStore?.Clear();
        StatusBarText.Text = "[ INFO ] 一時ファイル置き場をクリアしました";
    }

    private void WorkspaceHistoryOpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TransferHistoryEntry entry })
        {
            OnHistoryOpen(entry);
        }
    }

    private void WorkspaceHistoryResendButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TransferHistoryEntry entry })
        {
            OnHistoryResend(entry);
        }
    }

    private void LiveTransferCloseButton_Click(object sender, RoutedEventArgs e)
    {
        _liveTransferHideTimer?.Stop();
        HideStandardLiveTransfer();
    }

    private void RadarToWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ApplyGestureFullViewMode(GestureFullViewModes.Workspace, save: true);
        UpdateSettingsAppearanceSection();
    }

    private void WorkspaceToRadarButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyGestureFullViewMode(GestureFullViewModes.Radar, save: true);
        UpdateSettingsAppearanceSection();
    }
}
