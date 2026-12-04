using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using System.Windows;

namespace _1210M14R10;

/// <summary>
/// 共有フォルダ (Google Drive for Desktop / OneDrive 等) を介した暗号化遠隔送受信の UI 連携。
/// </summary>
public partial class MainWindow
{
    private SharedBoxEngine? _sharedBox;

    private void InitializeSharedBox()
    {
        _sharedBox = new SharedBoxEngine();
        _sharedBox.FileReceived += OnSharedBoxFileReceived;
        _sharedBox.Diagnostic += msg => Dispatcher.BeginInvoke(() => AppendEvent(msg));
        _sharedBox.ApprovalRequested = async (request, ct) =>
        {
            await Dispatcher.InvokeAsync(() => EnqueueApproval(request));
            return await request.WaitAsync(ct).ConfigureAwait(false);
        };
        ApplySharedBoxSettings();
    }

    private void ApplySharedBoxSettings()
    {
        string receiveDir = AppPaths.ResolveReceiveDirectory(_settings.Receive.SaveDirectory, _p2p.DefaultReceivedDirectory, out _);
        _sharedBox?.ApplySettings(_settings.SharedBox, receiveDir);
        UpdateSharedBoxUiState();
    }

    private void DisposeSharedBox()
    {
        if (_sharedBox != null)
        {
            _sharedBox.FileReceived -= OnSharedBoxFileReceived;
            _sharedBox.Dispose();
            _sharedBox = null;
        }
    }

    /// <summary>共有フォルダ連携が有効な時だけ THROW DECK に「共有フォルダへ送信」ボタンを表示する。</summary>
    private void UpdateSharedBoxUiState()
    {
        bool ready = _settings.SharedBox.Enabled &&
                     !string.IsNullOrWhiteSpace(_settings.SharedBox.FolderPath) &&
                     !string.IsNullOrWhiteSpace(_settings.SharedBox.Passphrase);
        DeckSendSharedBoxButton.Visibility = _settings.SharedBox.Enabled ? Visibility.Visible : Visibility.Collapsed;
        DeckSendSharedBoxButton.IsEnabled = ready && _deckPath != null && !_throwSending;
    }

    private async void DeckSendSharedBoxButton_Click(object sender, RoutedEventArgs e)
    {
        await SendDeckToSharedBoxAsync().ConfigureAwait(true);
    }

    private async Task SendDeckToSharedBoxAsync()
    {
        if (_sharedBox == null || _deckPath == null || _deckItems == null || _throwSending)
        {
            return;
        }

        string[] items = _deckItems;
        string path = _deckPath;
        bool isFolder = _deckIsFolder;

        _throwSending = true;
        _throwDone = false;
        _throwFailed = false;
        _throwProgress = 0.2;
        UpdateDeckStatus();
        UpdateSharedBoxUiState();
        AppendEvent("[ OK ] SHARED BOX sending " + DeckNameText.Text);

        string? tempZip = null;
        try
        {
            string sourceToEncrypt;
            if (items.Length > 1 || isFolder)
            {
                string baseName = items.Length > 1
                    ? "1210_bundle_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")
                    : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                tempZip = Path.Combine(Path.GetTempPath(), baseName + "_" + Guid.NewGuid().ToString("N")[..6] + ".zip");
                await Task.Run(() => CreateZipArchive(items, path, isFolder, tempZip)).ConfigureAwait(true);
                sourceToEncrypt = tempZip;
            }
            else
            {
                sourceToEncrypt = path;
            }

            _throwProgress = 0.6;
            UpdateDeckStatus();

            string outBoxPath = await _sharedBox.SendFileAsync(sourceToEncrypt).ConfigureAwait(true);
            long size = new FileInfo(sourceToEncrypt).Length;

            _lastSendRoute = RouteLabel(P2PLinkKind.SharedBox);
            _lastSendSummary = Path.GetFileName(outBoxPath);
            RecordHistoryFileSend(items, "共有フォルダ (BOX)", size, _lastSendRoute, succeeded: true);

            _throwDone = true;
            _throwProgress = 1.0;
            StatusBarText.Text = "[ OK ] 共有フォルダへ暗号化送信しました (" + Path.GetFileName(sourceToEncrypt) + ")";
            AppendEvent("[ OK ] SHARED BOX sent: " + Path.GetFileName(outBoxPath));
        }
        catch (Exception ex)
        {
            _throwFailed = true;
            _throwProgress = 0.0;
            StatusBarText.Text = "[ FAIL ] 共有フォルダ送信失敗: " + ex.Message;
            AppendEvent("[ FAIL ] SHARED BOX send error: " + ex.Message);
        }
        finally
        {
            if (tempZip != null)
            {
                P2PFileReceiver.TryDeleteFile(tempZip);
            }

            _throwSending = false;
            UpdateDeckStatus();
            UpdateSharedBoxUiState();
        }
    }

    private static void CreateZipArchive(string[] items, string primaryPath, bool isFolder, string zipPath)
    {
        if (items.Length == 1 && isFolder)
        {
            ZipFile.CreateFromDirectory(primaryPath, zipPath, CompressionLevel.Optimal, includeBaseDirectory: true);
            return;
        }

        using ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (string item in items)
        {
            if (File.Exists(item))
            {
                archive.CreateEntryFromFile(item, Path.GetFileName(item), CompressionLevel.Optimal);
            }
            else if (Directory.Exists(item))
            {
                string rootName = Path.GetFileName(item.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                foreach (string file in Directory.EnumerateFiles(item, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(item, file);
                    archive.CreateEntryFromFile(file, Path.Combine(rootName, rel), CompressionLevel.Optimal);
                }
            }
        }
    }

    private void OnSharedBoxFileReceived(FileReceivedEventArgs args)
    {
        Dispatcher.BeginInvoke(() => OnP2PFileReceived(args));
    }
}
