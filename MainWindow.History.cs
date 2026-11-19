using System;
using System.IO;
using System.Windows;

namespace _1210M14R10;

/// <summary>
/// 送受信ヒストリー (永続履歴台帳) と再送・ピン留めの MainWindow 連携 (提案 6)。
/// </summary>
public partial class MainWindow
{
    private TransferHistoryStore? _historyStore;
    private HistoryWindow? _historyWindow;

    private void InitializeTransferHistory()
    {
        string path = Path.Combine(AppPaths.DataDirectory, TransferHistoryStore.FileName);
        _historyStore = new TransferHistoryStore(path, _settings.History.MaxEntries);
        _historyStore.Load();
    }

    private void RecordHistoryFileSend(string[]? paths, string peerName, long sizeBytes, string route, bool succeeded)
    {
        if (!_settings.History.Enabled || _historyStore == null || paths == null || paths.Length == 0)
        {
            return;
        }

        string first = paths[0];
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(first));
        if (name.Length == 0)
        {
            name = first;
        }

        string display = paths.Length > 1
            ? paths.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 件 (" + name + " ...)"
            : name;
        TransferEntryKind kind = paths.Length == 1 && AppPaths.IsPhotoFileName(first)
            ? TransferEntryKind.Image
            : TransferEntryKind.File;
        _historyStore.Add(TransferDirection.Send, peerName, kind, display, paths, null, sizeBytes, route, succeeded);
    }

    private void RecordHistoryFileReceive(FileReceivedEventArgs args)
    {
        if (!_settings.History.Enabled || _historyStore == null)
        {
            return;
        }

        string name = Path.GetFileName(args.FilePath);
        TransferEntryKind kind = AppPaths.IsPhotoFileName(args.FilePath) ? TransferEntryKind.Image : TransferEntryKind.File;
        _historyStore.Add(
            TransferDirection.Receive,
            args.PeerName,
            kind,
            name,
            new[] { args.FilePath },
            null,
            args.Size,
            RouteLabel(args.Route),
            succeeded: true);
    }

    private void RecordHistoryHandoff(bool isSend, string peerName, P2PHandoffKind handoffKind, string content, bool succeeded)
    {
        if (!_settings.History.Enabled || _historyStore == null)
        {
            return;
        }

        TransferEntryKind kind = handoffKind == P2PHandoffKind.Url ? TransferEntryKind.Url : TransferEntryKind.Text;
        string display = HandoffValidator.FormatPreviewTitle(handoffKind, content);
        _historyStore.Add(
            isSend ? TransferDirection.Send : TransferDirection.Receive,
            peerName,
            kind,
            display,
            null,
            content,
            System.Text.Encoding.UTF8.GetByteCount(content),
            "HANDOFF",
            succeeded);
    }

    private void OpenHistoryWindow()
    {
        if (_historyStore == null)
        {
            InitializeTransferHistory();
        }

        if (_historyWindow == null)
        {
            _historyWindow = new HistoryWindow(
                _historyStore!,
                OnHistoryResend,
                OnHistoryOpen,
                OnHistoryAddToShelf);
        }

        _historyWindow.RefreshList();
        if (!_historyWindow.IsVisible)
        {
            _historyWindow.Show();
        }

        _historyWindow.Activate();
    }

    private void OnHistoryResend(TransferHistoryEntry entry)
    {
        if (entry.Kind is TransferEntryKind.Url or TransferEntryKind.Text)
        {
            if (string.IsNullOrWhiteSpace(entry.TextContent))
            {
                StatusBarText.Text = "[ WARN ] 再送する本文がありません";
                return;
            }

            if (_p2p.State != P2PConnectionState.Connected)
            {
                TrySetClipboardTextSafe(entry.TextContent);
                StatusBarText.Text = "[ INFO ] 未接続のためクリップボードへコピーしました";
                return;
            }

            _ = SendHandoffTextCoreAsync(entry.TextContent, "HISTORY_RESEND");
            return;
        }

        string[]? paths = entry.Paths;
        if (paths == null || paths.Length == 0)
        {
            StatusBarText.Text = "[ WARN ] ファイルパスが記録されていません";
            return;
        }

        for (int i = 0; i < paths.Length; i++)
        {
            if (!File.Exists(paths[i]) && !Directory.Exists(paths[i]))
            {
                StatusBarText.Text = "[ WARN ] ファイルが見つかりません: " + Path.GetFileName(paths[i]);
                AppendEvent("[ WARN ] HISTORY missing file: " + paths[i]);
                return;
            }
        }

        if (!LoadDeckItems(paths, "HISTORY"))
        {
            return;
        }

        if (_p2p.State == P2PConnectionState.Connected && !_throwSending)
        {
            _ = ThrowDeckAsync("HISTORY_RESEND");
        }
        else
        {
            StatusBarText.Text = "[ OK ] 履歴から THROW DECK へ装填しました: " + entry.DisplayName;
        }
    }

    private void OnHistoryOpen(TransferHistoryEntry entry)
    {
        if (entry.Kind == TransferEntryKind.Url)
        {
            if (HandoffValidator.TryParseSafeHttpUrl(entry.TextContent, out Uri? uri) && uri != null)
            {
                _ = LaunchHandoffUrlAsync(uri, entry.PeerName);
            }
            else
            {
                StatusBarText.Text = "[ WARN ] 安全な http/https URL ではありません";
            }

            return;
        }

        if (entry.Paths is { Length: > 0 } paths)
        {
            string first = paths[0];
            if (File.Exists(first))
            {
                _ = OpenReceivedFileAsync(first);
            }
            else if (Directory.Exists(first))
            {
                ShowInFolder(first);
            }
            else
            {
                StatusBarText.Text = "[ WARN ] ファイルが見つかりません: " + Path.GetFileName(first);
            }
        }
    }

    private void OnHistoryAddToShelf(TransferHistoryEntry entry)
    {
        if (entry.Kind is TransferEntryKind.Url or TransferEntryKind.Text)
        {
            if (!string.IsNullOrWhiteSpace(entry.TextContent))
            {
                AddTextToDropShelf(entry.TextContent, entry.Kind == TransferEntryKind.Url ? ShelfItemKind.Url : ShelfItemKind.Text);
                OpenDropShelfWindow();
            }

            return;
        }

        if (entry.Paths is { Length: > 0 } paths)
        {
            AddPathsToDropShelf(paths);
            OpenDropShelfWindow();
        }
    }

    private void DisposeTransferHistory()
    {
        if (_historyWindow != null)
        {
            _historyWindow.AllowRealClose = true;
            _historyWindow.Close();
            _historyWindow = null;
        }
    }
}
