using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Storage;
using Windows.System;

namespace _1210M14R10;

/// <summary>
/// 受信ファイルの即時活用 (仕様書 5.6)。
/// - MiniCapsule / ThreeRingHud / 格納中に受信した時は Full へ展開せず、カプセルの拡張パネル (または HUD の上) に受信カードを出す:
///   画像はサムネイル、それ以外は拡張子バッジ、ファイル名とサイズ、[ 開く ] [ フォルダ ] [ x ]。
///   ui.received_card_seconds (既定 20 秒) で自動で閉じ、出している間は自動格納しない。
/// - Full 表示中は従来どおり受信フォトビューアー / 受信完了カード (どちらにも [ 開く ] を追加)。
/// - [ 開く ]: WinRT の Launcher に既定のアプリでの起動を依頼する (アプリから外部プロセスを直接起動しない。CLAUDE.md 5)。
///   [ フォルダ ]: SHOpenFolderAndSelectItems (シェル API) で保存先を選択状態で表示する。
/// - 保存先は settings.json の receive.save_directory (空 = received_files、"downloads" = ダウンロード、絶対パス)。
///   写真・画像は受信の後に receive.photo_save_directory_mode のフォルダ (既定 ピクチャ\1210M14R10) へ移す (MainWindow.PhotoSort.cs)。
/// Windows のトースト通知は使わない (未パッケージのアプリでボタン付きの通知を出すには AUMID と COM アクティベーターの
/// 登録が必要なため、アプリ内のカードで同じ操作を提供する)。
/// </summary>
public partial class MainWindow
{
    /// <summary>受信カードのサムネイルのデコード幅 (HUD の 88 x 66 を高 DPI でも粗くしない大きさ)。</summary>
    private const int ReceivedThumbDecodeWidth = 192;

    private string? _receivedCardPath;
    private bool _receivedCardOpen;
    private int _receivedThumbGeneration;
    private DispatcherTimer? _receivedCardTimer;

    /// <summary>起動時と設定の保存時: receive.save_directory を解決して受信エンジンへ渡す。</summary>
    private void ApplyReceiveDirectorySetting()
    {
        string resolved = AppPaths.ResolveReceiveDirectory(_settings.Receive.SaveDirectory, _p2p.DefaultReceivedDirectory, out string? warning);
        if (warning != null)
        {
            AppendEvent("[ WARN ] RECEIVE folder: " + warning + " -> using " + resolved);
        }

        _p2p.SetReceivedDirectory(resolved);
    }

    /// <summary>保存先フォルダの表示名 (received_files / Downloads など)。</summary>
    private string ReceivedFolderLabel
    {
        get
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(_p2p.ReceivedDirectory));
            return name.Length > 0 ? name : _p2p.ReceivedDirectory;
        }
    }

    /// <summary>コンパクト表示 (カプセル / リング / 格納中) で受信した時に、Full へ展開せずに受信カードを出す。</summary>
    private void ShowCompactReceived(FileReceivedEventArgs args)
    {
        if (_uiMode == UiMode.TopEdgeSensor)
        {
            // 格納中: 直前のモード (カプセル / リング) で展開してから出す。
            SetUiMode(_lastCompactMode);
        }
        else if (_uiMode == UiMode.FloatingOrb)
        {
            // オーブ表示中: 受信カードを出せるカプセルへ展開する。
            SetUiMode(UiMode.MiniCapsule);
        }

        string path = args.FilePath;
        string name = Path.GetFileName(path);
        string info = P2PNetworkEngine.FormatBytes(args.Size) + "  " + args.PeerName + " から  -> " + ReceivedFolderLabelFor(path);
        string badge = "[ " + ExtensionLabel(path) + " ]";
        bool isZip = IsZipFile(path);
        Visibility extractVisibility = isZip ? Visibility.Visible : Visibility.Collapsed;
        _receivedCardPath = path;
        _receivedCardOpen = true;
        int generation = ++_receivedThumbGeneration;
        HudReceivedExtractButton.Visibility = extractVisibility;
        CapsuleReceivedExtractButton.Visibility = extractVisibility;
        if (_uiMode == UiMode.ThreeRingHud)
        {
            HudReceivedName.Text = name;
            HudReceivedInfo.Text = info;
            HudReceivedPanel.ToolTip = path;
            HudReceivedThumb.Source = null;
            HudReceivedBadge.Text = badge;
            HudReceivedPanel.Visibility = Visibility.Visible;
        }
        else
        {
            CapsuleReceivedName.Text = name;
            CapsuleReceivedInfo.Text = info;
            CapsuleReceivedPanel.ToolTip = path;
            CapsuleReceivedThumb.Source = null;
            CapsuleReceivedBadge.Text = badge;
            SetCapsulePanel(CapsulePanel.Received, applyGeometry: true);
        }

        if (IsPreviewable(path))
        {
            _ = LoadReceivedThumbAsync(path, generation);
        }

        _retractTimer?.Stop();
        RestartReceivedCardTimer();
        AppendEvent("[ OK ] RECEIVED CARD " + name + " <- " + args.PeerName + " (" + (_uiMode == UiMode.ThreeRingHud ? "ring" : "capsule") + ")");
    }

    private async Task LoadReceivedThumbAsync(string path, int generation)
    {
        BitmapSource? thumb = await Task.Run(() => DecodeThumbnail(path, ReceivedThumbDecodeWidth)).ConfigureAwait(true);
        if (generation != _receivedThumbGeneration || !_receivedCardOpen || thumb == null)
        {
            return;
        }

        HudReceivedThumb.Source = thumb;
        CapsuleReceivedThumb.Source = thumb;
        HudReceivedBadge.Text = "";
        CapsuleReceivedBadge.Text = "";
    }

    private static BitmapSource? DecodeThumbnail(string path, int decodeWidth)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.DecodePixelWidth = decodeWidth;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or UnauthorizedAccessException or FileFormatException or ArgumentException or InvalidOperationException or UriFormatException)
        {
            Debug.WriteLine($"[ WARN ] Received thumbnail failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>ui.received_card_seconds 後に受信カードを閉じるワンショット タイマー (0 以下なら自動では閉じない)。</summary>
    private void RestartReceivedCardTimer()
    {
        double seconds = _settings.Ui.ReceivedCardSeconds;
        if (!double.IsFinite(seconds) || seconds <= 0)
        {
            _receivedCardTimer?.Stop();
            return;
        }

        if (_receivedCardTimer == null)
        {
            _receivedCardTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
            _receivedCardTimer.Tick += OnReceivedCardTimerTick;
        }

        _receivedCardTimer.Stop();
        _receivedCardTimer.Interval = TimeSpan.FromSeconds(seconds);
        _receivedCardTimer.Start();
    }

    private void OnReceivedCardTimerTick(object? sender, EventArgs e)
    {
        _receivedCardTimer?.Stop();
        if (IsMouseOver)
        {
            // カードを操作しようとしている: マウスが離れてから数え直す。
            RestartReceivedCardTimer();
            return;
        }

        CloseReceivedCard(applyGeometry: true);
        EvaluateAutoRetract();
    }

    /// <summary>受信カードを閉じる (自動 / [ x ] / モードの切り替え)。サムネイルの参照も外してメモリを解放する。</summary>
    private void CloseReceivedCard(bool applyGeometry)
    {
        _receivedCardTimer?.Stop();
        if (!_receivedCardOpen)
        {
            return;
        }

        _receivedCardOpen = false;
        _receivedThumbGeneration++;
        HudReceivedPanel.Visibility = Visibility.Collapsed;
        HudReceivedThumb.Source = null;
        CapsuleReceivedThumb.Source = null;
        if (_capsulePanel == CapsulePanel.Received)
        {
            SetCapsulePanel(CapsulePanel.None, applyGeometry);
        }
    }

    private static bool IsZipFile(string? path)
    {
        return !string.IsNullOrEmpty(path) &&
               string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase);
    }

    private void ReceivedOpenButton_Click(object sender, RoutedEventArgs e)
    {
        string? path = _receivedCardPath;
        CloseReceivedCard(applyGeometry: true);
        EvaluateAutoRetract();
        if (path != null)
        {
            _ = OpenReceivedFileAsync(path);
        }
    }

    private void ReceivedExtractButton_Click(object sender, RoutedEventArgs e)
    {
        string? path = _receivedCardPath;
        CloseReceivedCard(applyGeometry: true);
        EvaluateAutoRetract();
        if (path != null)
        {
            _ = ExtractAndOpenZipAsync(path);
        }
    }

    private void ReceivedShowButton_Click(object sender, RoutedEventArgs e)
    {
        string? path = _receivedCardPath;
        CloseReceivedCard(applyGeometry: true);
        EvaluateAutoRetract();
        if (path != null)
        {
            ShowInFolder(path);
        }
    }

    private void ReceivedCloseButton_Click(object sender, RoutedEventArgs e)
    {
        CloseReceivedCard(applyGeometry: true);
        EvaluateAutoRetract();
    }

    private void FileCardOpenButton_Click(object sender, RoutedEventArgs e)
    {
        string? path = _fileCardPath;
        CloseFileReceivedCard();
        if (path != null)
        {
            _ = OpenReceivedFileAsync(path);
        }
    }

    private void FileCardExtractButton_Click(object sender, RoutedEventArgs e)
    {
        string? path = _fileCardPath;
        CloseFileReceivedCard();
        if (path != null)
        {
            _ = ExtractAndOpenZipAsync(path);
        }
    }

    private void PhotoViewerOpenButton_Click(object sender, RoutedEventArgs e)
    {
        string path = PhotoViewerPathText.Text;
        CloseReceivedPhoto();
        if (path.Length > 0)
        {
            _ = OpenReceivedFileAsync(path);
        }
    }

    /// <summary>
    /// 受信した ZIP ファイルを安全に解凍し、展開先フォルダを WinRT Launcher で開く (外部プロセスは起動しない)。
    /// </summary>
    private async Task ExtractAndOpenZipAsync(string zipPath)
    {
        if (!File.Exists(zipPath))
        {
            AppendEvent("[ WARN ] EXTRACT " + Path.GetFileName(zipPath) + ": file no longer exists");
            ShowInFolder(zipPath);
            return;
        }

        string fileName = Path.GetFileName(zipPath);
        StatusBarText.Text = "[ INFO ] 解凍中: " + fileName;
        AppendEvent("[ INFO ] EXTRACT start: " + fileName);

        ZipExtractLoadingWindow? loadingWindow = null;
        if (_settings.Ui.ZipExtractLoadingEnabled)
        {
            loadingWindow = new ZipExtractLoadingWindow();
            loadingWindow.ShowForFile(fileName);
        }

        SmartZipPolicy.ZipExtractResult result;
        try
        {
            Action<int, int, long, long>? progressCallback = loadingWindow == null
                ? null
                : (extracted, total, written, totalBytes) =>
                {
                    _ = Dispatcher.BeginInvoke(
                        DispatcherPriority.Render,
                        new Action(() => loadingWindow.UpdateProgress(extracted, total, written, totalBytes)));
                };

            result = await Task.Run(() => SmartZipPolicy.ExtractZipSafely(zipPath, onProgress: progressCallback)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            StatusBarText.Text = "[ FAIL ] 解凍に失敗しました: " + fileName + " (" + ex.Message + ")";
            AppendEvent("[ FAIL ] EXTRACT " + fileName + ": " + ex.Message);
            ShowInFolder(zipPath);
            return;
        }
        finally
        {
            loadingWindow?.Dismiss();
        }

        string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(result.OutputDirectory));
        string skippedNote = result.SkippedEntries > 0 ? " (skipped " + result.SkippedEntries + ")" : "";
        StatusBarText.Text = "[ OK ] 解凍しました: " + folderName + " (" + result.ExtractedFiles + " ファイル)";
        AppendEvent("[ OK ] EXTRACT " + fileName + " -> " + folderName + " (" + result.ExtractedFiles + " file(s))" + skippedNote);

        try
        {
            bool opened = await Launcher.LaunchFolderPathAsync(result.OutputDirectory);
            if (opened)
            {
                return;
            }

            AppendEvent("[ WARN ] EXTRACT open folder returned false, falling back to ShowInFolder");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or FileNotFoundException or ArgumentException or InvalidOperationException)
        {
            AppendEvent("[ WARN ] EXTRACT open folder failed: " + ex.Message);
        }

        ShowInFolder(result.OutputDirectory);
    }

    /// <summary>
    /// 受信したファイルを既定のアプリで開く。Windows.System.Launcher (WinRT) にシェル経由の起動を依頼し、
    /// このアプリから外部プロセスを直接起動しない (CLAUDE.md 5)。開けなければ保存先をフォルダ表示する。
    /// </summary>
    private async Task OpenReceivedFileAsync(string path)
    {
        if (!File.Exists(path))
        {
            AppendEvent("[ WARN ] OPEN " + Path.GetFileName(path) + ": file no longer exists");
            ShowInFolder(path);
            return;
        }

        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            bool launched = await Launcher.LaunchFileAsync(file);
            if (launched)
            {
                AppendEvent("[ OK ] OPEN " + Path.GetFileName(path));
                return;
            }

            AppendEvent("[ WARN ] OPEN " + Path.GetFileName(path) + ": no app accepted the file, showing the folder");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or FileNotFoundException or ArgumentException or InvalidOperationException)
        {
            AppendEvent("[ WARN ] OPEN " + Path.GetFileName(path) + " failed: " + ex.Message);
        }

        ShowInFolder(path);
    }
}
