using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace _1210M14R10;

/// <summary>
/// THROW DECK: 写真 / ファイル / フォルダの装填 (ドラッグ &amp; ドロップ、フォトアプリ検知) とプレビュー、
/// THROW_CHARGE 中のチャージ表示、THROW_RELEASE での接続中ピアへの即時送信 (仕様書 1.1 / 4.2 / 6.1)。
/// </summary>
public partial class MainWindow
{
    /// <summary>THROW リングが満タンになるまでのチャージ時間 (表示用)。</summary>
    private const double ChargeFullSeconds = 0.8;
    private const int PreviewDecodeWidth = 320;
    /// <summary>受信フォトビューアーのデコード幅の上限 (これより大きい画像だけ縮小デコードしてメモリを抑える)。</summary>
    private const int ViewerMaxDecodeWidth = 2560;

    private static readonly string[] s_previewExtensions =
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif", ".jxr", ".ico",
    };

    /// <summary>受信時に受信フォトビューアーで大きく表示する画像の拡張子。</summary>
    private static readonly string[] s_receivedPhotoExtensions =
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif",
    };

    private int _viewerGeneration;

    /// <summary>フォルダ / 一括送信の統計で数えるエントリ数の上限 (巨大なフォルダでの長時間列挙を避ける)。</summary>
    private const int MaxStatEntries = 200_000;
    private const int MaxBadgeExtensionChars = 6;

    /// <summary>表示上の代表パス (単一項目ならそのパス、複数なら先頭)。</summary>
    private string? _deckPath;
    /// <summary>装填中の全項目 (2 件以上なら送信時に 1 つの一時 ZIP へまとめる)。</summary>
    private string[]? _deckItems;
    private bool _deckIsFolder;
    // 受信進捗 (XFER 行と ThreeRingHud の THROW リング)。
    private bool _receiving;
    // 装填中の項目の合計サイズ (フォルダ / 複数項目は集計が終わるまで 0)。Wi-Fi Direct の事前昇格の判断に使う。
    private long _deckEstimatedBytes;
    private double _receiveProgress;
    private int _previewGeneration;
    private bool _throwSending;
    // 大きなファイルの送信前に Wi-Fi Direct への切り替えを待っている間の説明 (それ以外は null)。
    private string? _routeSwitchDetail;
    private bool _throwDone;
    private bool _throwFailed;
    // 直近の送信に使った経路 (LAN / WFD / BT) と、サイズ / 所要時間 (THROW DECK の表示用)。
    private string _lastSendRoute = "-";
    private string _lastSendSummary = "";
    private double _throwProgress;
    private bool _charging;
    private long _chargeStartTimestamp;

    // ==================================================================
    // 装填
    // ==================================================================

    private void DeckPanel_DragOver(object sender, DragEventArgs e)
    {
        bool supported = IsRichDropSupported(e.Data);
        e.Effects = supported ? DragDropEffects.Copy : DragDropEffects.None;
        DeckPanel.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, supported ? "BrushAccent" : "BrushLine");
        e.Handled = true;
    }

    private void DeckPanel_DragLeave(object sender, DragEventArgs e)
    {
        DeckPanel.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "BrushLine");
    }

    private void DeckPanel_Drop(object sender, DragEventArgs e)
    {
        DeckPanel.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "BrushLine");
        e.Handled = true;
        LoadDeckFromDrop(e);
    }

    /// <summary>ウィンドウ全体 (THROW DECK 枠以外を含む、コンパクト表示中も) へのドラッグを受け付ける。</summary>
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = IsRichDropSupported(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        LoadDeckFromDrop(e);
    }

    /// <summary>ドロップされたファイル / フォルダを装填する。URL・テキスト・画像はハンドオフまたは Drop Shelf へ振り分ける。</summary>
    private void LoadDeckFromDrop(DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths)
        {
            TryHandleNonFileDrop(e);
            return;
        }

        if (LoadDeckItems(paths, "DROP"))
        {
            RequestAutoWake("DECK");
        }
    }

    // ==================================================================
    // 参照 (ファイルを選んで装填)
    // ==================================================================

    // ファイル選択ダイアログを開いている間は自動格納しない (カプセルが隠れるとダイアログの持ち主ごと消えるため)。
    private bool _deckPickerOpen;

    private void DeckBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        BrowseDeckFiles("BROWSE");
    }

    /// <summary>プレビュー枠のクリックでもファイルを選べるようにする。</summary>
    private void DeckPreview_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        BrowseDeckFiles("BROWSE");
    }

    /// <summary>カプセルのファイルチップのクリックでファイルを選ぶ (チップの上ではカプセルのドラッグ移動を始めない)。</summary>
    private void CapsuleDeckChip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 1)
        {
            BrowseDeckFiles("CAPSULE BROWSE");
        }
    }

    /// <summary>
    /// ファイルを選んで THROW DECK に装填する (複数選択は送信時に ZIP へまとめる)。ドラッグ &amp; ドロップと同じく装填だけを行い、
    /// 送信は [ 送信 ] / THROW で行う。送信側 PC のカメラだけを起こして THROW に備える (仕様書 3.9)。
    /// </summary>
    private void BrowseDeckFiles(string source)
    {
        if (_deckPickerOpen)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "1210M14R10 - THROW DECK に装填するファイル",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (_deckPath != null && !_deckIsFolder)
        {
            string? directory = Path.GetDirectoryName(_deckPath);
            if (directory != null && Directory.Exists(directory))
            {
                dialog.InitialDirectory = directory;
            }
        }

        _deckPickerOpen = true;
        _retractTimer?.Stop();
        bool? chosen;
        try
        {
            chosen = dialog.ShowDialog(this);
        }
        finally
        {
            _deckPickerOpen = false;
        }

        if (chosen == true && LoadDeckItems(dialog.FileNames, source))
        {
            RequestAutoWake("DECK");
        }

        EvaluateAutoRetract();
    }

    /// <summary>1 つのファイルまたはフォルダを THROW DECK に装填する (カメラは起こさない。起こすかは呼び出し側が決める)。</summary>
    private bool LoadDeck(string path, string source)
    {
        return LoadDeckItems(new[] { path }, source);
    }

    /// <summary>
    /// ファイル / フォルダを THROW DECK に装填する (拡張子は問わない)。
    /// - 1 ファイル: 画像はサムネイル、それ以外は拡張子バッジ ([ PDF ] 等) とサイズ
    /// - 1 フォルダ: [ FOLDER ] バッジ、合計サイズとファイル数 (送信時に ZIP 化)
    /// - 複数: [ n ITEMS ] バッジ、合計サイズとファイル数 (送信時に 1 つの一時 ZIP へまとめる)
    /// カメラは起こさない (起こすかは呼び出し側が決める。受信側では起こさない)。
    /// </summary>
    private bool LoadDeckItems(IReadOnlyList<string> paths, string source)
    {
        var items = new List<string>(paths.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < paths.Count; i++)
        {
            string raw = paths[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string candidate = raw.Trim();
            if (candidate.StartsWith(WindowsIntegration.AutoSendPrefix, StringComparison.OrdinalIgnoreCase))
            {
                candidate = candidate.Substring(WindowsIntegration.AutoSendPrefix.Length).Trim(' ', '"');
            }

            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                continue;
            }

            if ((File.Exists(full) || Directory.Exists(full)) && seen.Add(full))
            {
                items.Add(full);
            }
        }

        if (items.Count == 0)
        {
            AppendEvent("[ WARN ] DECK NOT FOUND " + (paths.Count > 0 ? Path.GetFileName(paths[0]) : ""));
            return false;
        }

        string first = items[0];
        _deckItems = items.ToArray();
        _deckPath = first;
        _deckIsFolder = items.Count == 1 && Directory.Exists(first);
        _throwDone = false;
        _throwFailed = false;
        _throwProgress = 0.0;
        _deckEstimatedBytes = 0;

        int generation = ++_previewGeneration;
        DeckPreviewImage.Source = null;
        DeckBadgeText.Visibility = Visibility.Collapsed;
        DeckPlaceholderText.Visibility = Visibility.Visible;
        string firstName = DisplayName(first);
        if (items.Count > 1)
        {
            DeckNameText.Text = items.Count.ToString(CultureInfo.InvariantCulture) + " ITEMS  (" + firstName + " ...)";
            DeckInfoText.Text = "COUNTING ...";
            ShowDeckBadge("[ " + items.Count.ToString(CultureInfo.InvariantCulture) + " ITEMS ]");
            _ = LoadDeckStatsAsync(_deckItems, generation, "ZIP ON SEND");
        }
        else if (_deckIsFolder)
        {
            DeckNameText.Text = firstName;
            DeckInfoText.Text = "COUNTING ...";
            ShowDeckBadge("[ FOLDER ]");
            _ = LoadDeckStatsAsync(_deckItems, generation, "ZIP ON SEND");
        }
        else
        {
            DeckNameText.Text = firstName;
            string label = ExtensionLabel(first);
            long size = TryGetFileLength(first);
            _deckEstimatedBytes = size;
            DeckInfoText.Text = P2PNetworkEngine.FormatBytes(size) + "  " + label + "  1 FILE";
            if (IsPreviewable(first))
            {
                DeckPlaceholderText.Text = "LOADING";
                _ = LoadPreviewAsync(first, generation);
            }
            else
            {
                ShowDeckBadge("[ " + label + " ]");
            }
        }

        DeckClearButton.IsEnabled = true;
        AppendEvent("[ OK ] DECK LOADED " + DeckNameText.Text + " (" + source + ")");
        // 3連スマート・スタック (直近の履歴) に入れる。
        RecordRecentDeck(_deckItems, source);
        // 装填した瞬間に Wi-Fi Direct への事前昇格を裏で始める (Wi-Fi Direct 接続中ならアイドル切断を延ばす)。
        // フォルダ / 複数項目は合計サイズの集計後 (LoadDeckStatsAsync) にもう一度呼ぶ。
        _p2p.WarmupWiFiDirectForDeck(_deckEstimatedBytes);
        UpdateDeckStatus();
        UpdateHudThrow();
        UpdateCapsule();
        return true;
    }

    private void ShowDeckBadge(string text)
    {
        DeckBadgeText.Text = text;
        DeckBadgeText.Visibility = Visibility.Visible;
        DeckPlaceholderText.Visibility = Visibility.Collapsed;
    }

    private static string DisplayName(string path)
    {
        string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return name.Length > 0 ? name : path;
    }

    /// <summary>拡張子バッジ用の表記 (大文字、最大 6 文字。拡張子なしは FILE)。</summary>
    private static string ExtensionLabel(string path)
    {
        string extension = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        if (extension.Length == 0)
        {
            return "FILE";
        }

        return extension.Length > MaxBadgeExtensionChars ? extension.Substring(0, MaxBadgeExtensionChars) : extension;
    }

    private static long TryGetFileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>フォルダ / 複数項目の合計サイズとファイル数をバックグラウンドで数えて表示する。</summary>
    private async Task LoadDeckStatsAsync(string[] items, int generation, string suffix)
    {
        (long bytes, int files, bool truncated) = await Task.Run(() => MeasureItems(items)).ConfigureAwait(true);
        if (generation != _previewGeneration)
        {
            return;
        }

        DeckInfoText.Text = P2PNetworkEngine.FormatBytes(bytes) + (truncated ? "+" : "") + "  " +
                            files.ToString(CultureInfo.InvariantCulture) + (truncated ? "+" : "") + " FILES  " + suffix;
        // 合計サイズが分かったので、送信前の昇格の条件に当たれば Wi-Fi Direct への事前昇格を始める。
        _deckEstimatedBytes = bytes;
        _p2p.WarmupWiFiDirectForDeck(bytes);
    }

    /// <summary>合計バイト数とファイル数を数える (リパースポイントは辿らない。上限を超えたら打ち切って truncated)。</summary>
    private static (long Bytes, int Files, bool Truncated) MeasureItems(string[] items)
    {
        long bytes = 0;
        int files = 0;
        int entries = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        foreach (string item in items)
        {
            try
            {
                if (File.Exists(item))
                {
                    bytes += new FileInfo(item).Length;
                    files++;
                    continue;
                }

                foreach (FileInfo file in new DirectoryInfo(item).EnumerateFiles("*", options))
                {
                    if (++entries > MaxStatEntries)
                    {
                        return (bytes, files, true);
                    }

                    bytes += file.Length;
                    files++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"[ WARN ] Deck stats skipped {item}: {ex.Message}");
            }
        }

        return (bytes, files, false);
    }

    private static bool IsPreviewable(string path)
    {
        string extension = Path.GetExtension(path);
        for (int i = 0; i < s_previewExtensions.Length; i++)
        {
            if (string.Equals(extension, s_previewExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>縮小デコードしたサムネイルをバックグラウンドで生成し、Freeze して UI へ渡す。</summary>
    private async Task LoadPreviewAsync(string path, int generation)
    {
        BitmapSource? preview = await Task.Run(() => DecodePreview(path)).ConfigureAwait(true);
        if (generation != _previewGeneration)
        {
            return;
        }

        DeckPreviewImage.Source = preview;
        if (preview != null)
        {
            DeckPlaceholderText.Visibility = Visibility.Collapsed;
        }
        else
        {
            // デコードできない画像形式 (コーデック未導入の HEIC 等) は拡張子バッジで示す。
            ShowDeckBadge("[ " + ExtensionLabel(path) + " ]");
        }
    }

    private static BitmapSource? DecodePreview(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.DecodePixelWidth = PreviewDecodeWidth;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or UnauthorizedAccessException or FileFormatException or ArgumentException or InvalidOperationException or UriFormatException)
        {
            Debug.WriteLine($"[ WARN ] Deck preview failed: {ex.Message}");
            return null;
        }
    }

    // ==================================================================
    // 受信フォトビューアー (Received Photo Viewer)
    // ==================================================================

    private static bool IsReceivedPhoto(string path)
    {
        string extension = Path.GetExtension(path);
        for (int i = 0; i < s_receivedPhotoExtensions.Length; i++)
        {
            if (string.Equals(extension, s_receivedPhotoExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 受信した画像を表示する: Full へ展開して前面に出し、本体領域の上に大型ビューアーを開き、THROW DECK にも装填する。
    /// 仕様書 3.9 片側カメラ起動の原則により、受信側ではカメラを起こさない (RequestAutoWake を呼ばない)。
    /// </summary>
    private void ShowReceivedPhoto(FileReceivedEventArgs args)
    {
        string path = args.FilePath;
        string name = Path.GetFileName(path);
        string extension = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        int generation = ++_viewerGeneration;

        PhotoViewerImage.Source = null;
        PhotoViewerPlaceholderText.Text = "LOADING";
        PhotoViewerPlaceholderText.Visibility = Visibility.Visible;
        PhotoViewerNameText.Text = name;
        PhotoViewerInfoText.Text = P2PNetworkEngine.FormatBytes(args.Size) + "  " + extension + "  FROM " + args.PeerName + "  VIA " + RouteLabel(args.Route);
        PhotoViewerPathText.Text = path;
        PhotoViewerOverlay.Visibility = Visibility.Visible;

        BringToFrontForReceive();
        LoadDeck(path, "RECEIVED");
        AppendEvent("[ OK ] PHOTO VIEWER " + name + " <- " + args.PeerName);
        _ = LoadViewerImageAsync(path, generation);
    }

    /// <summary>コンパクト表示 / 最小化中でも Full (1240 x 780) へ展開し、一時的に最前面にしてから通常ウィンドウへ戻す。</summary>
    private void BringToFrontForReceive()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        SetUiMode(UiMode.Full);
        // 別の仮想デスクトップに置き去りのまま Activate すると OS がそのデスクトップへ切り替えるため、先に現在のデスクトップへ移す。
        EnsureOnCurrentVirtualDesktop();
        Topmost = true;
        Activate();
        Topmost = false;
        Focus();
    }

    private async Task LoadViewerImageAsync(string path, int generation)
    {
        (BitmapSource? image, int pixelWidth, int pixelHeight) = await Task.Run(() => DecodeViewerImage(path)).ConfigureAwait(true);
        if (generation != _viewerGeneration)
        {
            return;
        }

        PhotoViewerImage.Source = image;
        if (image != null)
        {
            PhotoViewerPlaceholderText.Visibility = Visibility.Collapsed;
            PhotoViewerInfoText.Text += "  " + pixelWidth.ToString(CultureInfo.InvariantCulture) + " x " + pixelHeight.ToString(CultureInfo.InvariantCulture) + " px";
        }
        else
        {
            PhotoViewerPlaceholderText.Text = "NO PREVIEW";
        }
    }

    /// <summary>
    /// ビューアー用にデコードする。先にヘッダーだけ読んで元の画素サイズを取得し、上限より大きい場合だけ縮小デコードする。
    /// ファイルロックとメモリリークを防ぐため CacheOption = OnLoad で読み切ってから Freeze する。
    /// </summary>
    private static (BitmapSource? Image, int PixelWidth, int PixelHeight) DecodeViewerImage(string path)
    {
        try
        {
            int pixelWidth;
            int pixelHeight;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                BitmapFrame frame = decoder.Frames[0];
                pixelWidth = frame.PixelWidth;
                pixelHeight = frame.PixelHeight;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache;
            if (pixelWidth > ViewerMaxDecodeWidth)
            {
                bitmap.DecodePixelWidth = ViewerMaxDecodeWidth;
            }

            bitmap.EndInit();
            bitmap.Freeze();
            return (bitmap, pixelWidth, pixelHeight);
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or UnauthorizedAccessException or FileFormatException or ArgumentException or InvalidOperationException or UriFormatException)
        {
            Debug.WriteLine($"[ WARN ] Photo viewer decode failed: {ex.Message}");
            return (null, 0, 0);
        }
    }

    /// <summary>ビューアーを閉じて通常の Full 画面へ戻る。デコード済み画像の参照を外してメモリを解放する。</summary>
    private void CloseReceivedPhoto()
    {
        if (PhotoViewerOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        _viewerGeneration++;
        PhotoViewerOverlay.Visibility = Visibility.Collapsed;
        PhotoViewerImage.Source = null;
    }

    private void PhotoViewerCloseButton_Click(object sender, RoutedEventArgs e)
    {
        CloseReceivedPhoto();
    }

    private void PhotoViewerImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CloseReceivedPhoto();
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Ctrl + O: どの表示 (Full / 3連リング / カプセル) からでも、ウィンドウがアクティブな時にオーブへ切り替える。
        // アプリ呼び出しキーの入力欄でキーの組み合わせを登録している間は、その入力欄へ渡す。
        if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control && !SettingsToggleHotkeyBox.IsKeyboardFocusWithin)
        {
            if (_uiMode != UiMode.FloatingOrb)
            {
                SetUiMode(UiMode.FloatingOrb);
            }

            e.Handled = true;
            return;
        }

        // Ctrl + F: 設定画面を開いている時は設定検索ボックスへフォーカスを移す。
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && SettingsOverlay.Visibility == Visibility.Visible)
        {
            SettingsSearchBox.Focus();
            SettingsSearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape)
        {
            return;
        }

        if (CloseSettings())
        {
            e.Handled = true;
        }
        else if (CloseHelp())
        {
            e.Handled = true;
        }
        else if (CloseReleaseNotes())
        {
            e.Handled = true;
        }
        else if (PhotoViewerOverlay.Visibility == Visibility.Visible)
        {
            CloseReceivedPhoto();
            e.Handled = true;
        }
    }

    private void DeckClearButton_Click(object sender, RoutedEventArgs e)
    {
        _deckPath = null;
        _deckItems = null;
        _deckIsFolder = false;
        _throwDone = false;
        _throwFailed = false;
        _throwProgress = 0.0;
        _previewGeneration++;
        DeckPreviewImage.Source = null;
        DeckBadgeText.Visibility = Visibility.Collapsed;
        DeckPlaceholderText.Text = "ファイルをここにドロップ\nまたはクリックして選択";
        DeckPlaceholderText.Visibility = Visibility.Visible;
        DeckNameText.Text = "";
        DeckInfoText.Text = "";
        DeckClearButton.IsEnabled = false;
        UpdateDeckStatus();
        UpdateHudThrow();
        UpdateCapsule();
    }

    private async void DeckSendButton_Click(object sender, RoutedEventArgs e)
    {
        await ThrowDeckAsync("BUTTON");
    }

    private void UpdateDeckStatus()
    {
        bool connected = _p2p.State == P2PConnectionState.Connected;
        bool stabilizing = connected && _p2p.IsLinkStabilizing;
        string lang = DetailLanguageMode;
        if (_deckPath == null)
        {
            DeckStatusText.Text = stabilizing
                ? "● 高速経路 (Wi-Fi Direct) へ昇格中... 接続が安定するまでお待ちください"
                : DetailLanguageFormatter.FormatDeckEmpty(lang);
        }
        else if (stabilizing && !_throwSending)
        {
            DeckStatusText.Text = "● 高速経路 (Wi-Fi Direct) へ昇格中... 接続が安定するまで送信できません";
        }
        else if (_throwSending && _routeSwitchDetail != null)
        {
            // 大きなファイル: Bluetooth では長くかかるため、送る前に Wi-Fi Direct への切り替えを待っている。
            DeckStatusText.Text = DetailLanguageFormatter.FormatDeckSwitching(lang, _routeSwitchDetail);
        }
        else if (_throwSending)
        {
            DeckStatusText.Text = DetailLanguageFormatter.FormatDeckSending(lang, RouteLabel(_p2p.Link), (int)(_throwProgress * 100));
        }
        else if (_throwDone)
        {
            DeckStatusText.Text = DetailLanguageFormatter.FormatDeckSent(lang, _lastSendRoute, _lastSendSummary);
        }
        else if (_throwFailed)
        {
            DeckStatusText.Text = DetailLanguageFormatter.FormatDeckFailed(lang, _lastSendRoute, _lastSendSummary);
        }
        else if (connected)
        {
            DeckStatusText.Text = DetailLanguageFormatter.FormatDeckReady(lang, _p2p.SessionPeerName ?? "PEER", RouteLabel(_p2p.Link));
        }
        else
        {
            DeckStatusText.Text = DetailLanguageFormatter.FormatDeckLoaded(lang);
        }

        DeckSendButton.Content = stabilizing ? "昇格中..." : "今すぐ送信";
        DeckSendButton.IsEnabled = _deckPath != null && connected && !_throwSending && !stabilizing;
        UpdateSharedBoxUiState();
    }

    // ==================================================================
    // THROW_CHARGE / THROW_RELEASE
    // ==================================================================

    /// <summary>
    /// 毎フレーム呼ばれる。チャージ開始 / 終了の遷移時だけ表示を切り替え、チャージ中は THROW リングの値だけを更新する
    /// (Stopwatch のタイムスタンプ演算のみでアロケーションなし)。
    /// </summary>
    private void UpdateThrowCharge(bool charging)
    {
        if (charging != _charging)
        {
            _charging = charging;
            if (charging)
            {
                _chargeStartTimestamp = Stopwatch.GetTimestamp();
            }

            RingHost.SetCharging(charging);
            UpdateHudThrow();
            return;
        }

        if (charging && _uiMode == UiMode.ThreeRingHud)
        {
            // 手を握っている間はチャージ率に応じて時計回りに円弧を伸ばす (値が変わった時だけ再描画)。
            double elapsed = Stopwatch.GetElapsedTime(_chargeStartTimestamp).TotalSeconds;
            RingHost.SetRing(RingGaugeHost.ThrowRing, elapsed / ChargeFullSeconds, true, false, baseLit: _deckPath != null);
        }
    }

    /// <summary>THROW DECK に装填中の項目数 (未装填は 0)。</summary>
    private int DeckItemCount => _deckPath != null ? (_deckItems?.Length ?? 1) : 0;

    /// <summary>
    /// THROW_RELEASE (またはボタン): 装填中の項目を接続中ピアへ即座に送信する。
    /// ZIP 化するかそのまま送るかは SmartZipPolicy が自動で判断する (フォルダ / 大量ファイル / 圧縮効果の高いファイルは自動 ZIP)。
    /// forceBluetooth = true は送信失敗の診断カードの「Bluetooth で強制送信する」(利用者の明示の操作) で、Bluetooth RFCOMM で送る。
    /// </summary>
    private async Task ThrowDeckAsync(string trigger, bool forceBluetooth = false)
    {
        if (_deckPath == null || _deckItems == null)
        {
            AppendEvent("[ WARN ] THROW (" + trigger + ") DECK EMPTY");
            return;
        }

        if (_broadcastMode)
        {
            // ブロードキャスト送信モード: 選んだ相手へ 1 台ずつ接続 -> 送信 -> 切断を順番に行う (未接続でも始められる)。
            await BroadcastDeckAsync(trigger, _deckPath, _deckItems, _deckIsFolder);
            return;
        }

        if (_p2p.State != P2PConnectionState.Connected)
        {
            AppendEvent("[ WARN ] THROW (" + trigger + ") NO LINKED PEER");
            return;
        }

        if (!forceBluetooth && (_p2p.IsLinkStabilizing || _p2p.IsPeerSwitching))
        {
            StatusBarText.Text = _p2p.IsPeerSwitching
                ? "[ WAIT ] 接続先を切り替えています。完了までお待ちください"
                : "[ WAIT ] Wi-Fi Direct へ昇格中です。接続が安定するまでお待ちください";
            AppendEvent("[ WAIT ] THROW (" + trigger + ") blocked while link is stabilizing/switching");
            return;
        }

        if (_throwSending)
        {
            return;
        }

        string[] items = _deckItems;
        _throwSending = true;
        _throwDone = false;
        _throwFailed = false;
        _throwProgress = 0.0;
        UpdateDeckStatus();
        UpdateHudThrow();
        AppendEvent("[ OK ] THROW (" + trigger + ") " + DeckNameText.Text);

        bool sent;
        try
        {
            sent = await _p2p.SendSmartAsync(items, forceBluetooth: forceBluetooth);
        }
        catch (ObjectDisposedException)
        {
            // ウィンドウ終了中。
            return;
        }
        finally
        {
            _throwSending = false;
        }

        _throwDone = sent;
        _throwFailed = !sent;
        _throwProgress = sent ? 1.0 : 0.0;
        UpdateDeckStatus();
        UpdateHudThrow();
    }

    /// <summary>送信進捗を THROW 表示へ反映する (1% 刻みでのみ呼ばれる)。</summary>
    private void UpdateThrowProgress(TransferProgress progress)
    {
        if (!_throwSending || !progress.Outgoing)
        {
            return;
        }

        _throwProgress = progress.Total > 0 ? (double)progress.Transferred / progress.Total : 1.0;
        UpdateDeckStatus();
        UpdateHudThrow();
    }

    /// <summary>
    /// ファイルリング: 未装填 = 0% (消灯)、装填完了 = ベースリング点灯、手を握るチャージ中 = チャージ率で時計回りに円弧が増加、
    /// 送信中 / 受信中 = 転送バイトの進捗率 (0 - 100%)、完了 = 全周点灯、送信失敗 = アンバー。
    /// 中央はファイルアイコン + 装填件数 (例: 3件) または転送進捗 (例: 45%)。状態変化と 1% 刻みの進捗通知の時だけ呼ばれる。
    /// </summary>
    private void UpdateHudThrow()
    {
        bool loaded = _deckPath != null;
        string countText = DeckItemCount.ToString(CultureInfo.InvariantCulture) + "件";
        Brush linked = (Brush)FindResource("BrushLinked");
        Brush text = (Brush)FindResource("BrushText");
        Brush dim = (Brush)FindResource("BrushTextDim");
        if (_charging)
        {
            double elapsed = Stopwatch.GetElapsedTime(_chargeStartTimestamp).TotalSeconds;
            RingHost.SetRing(RingGaugeHost.ThrowRing, elapsed / ChargeFullSeconds, true, false, baseLit: loaded);
            RingHost.SetCenter(RingGaugeHost.ThrowRing, countText, linked, 1.0);
            HudThrowText.Text = "溜め中...";
            HudThrowText.Foreground = linked;
        }
        else if (_throwSending)
        {
            RingHost.SetRing(RingGaugeHost.ThrowRing, _throwProgress, true, false, baseLit: true);
            RingHost.SetCenter(RingGaugeHost.ThrowRing, FormatPercent(_throwProgress), linked, 1.0);
            HudThrowText.Text = "送信中";
            HudThrowText.Foreground = linked;
        }
        else if (_receiving)
        {
            RingHost.SetRing(RingGaugeHost.ThrowRing, _receiveProgress, true, false, baseLit: true);
            RingHost.SetCenter(RingGaugeHost.ThrowRing, FormatPercent(_receiveProgress), linked, 1.0);
            HudThrowText.Text = "受信中";
            HudThrowText.Foreground = linked;
        }
        else if (_throwDone)
        {
            RingHost.SetRing(RingGaugeHost.ThrowRing, 1.0, true, false, baseLit: true);
            RingHost.SetCenter(RingGaugeHost.ThrowRing, countText, linked, 1.0);
            HudThrowText.Text = "完了";
            HudThrowText.Foreground = linked;
        }
        else if (_throwFailed && loaded)
        {
            Brush warn = (Brush)FindResource("BrushLinkPending");
            RingHost.SetRing(RingGaugeHost.ThrowRing, 1.0, false, true, baseLit: true);
            RingHost.SetCenter(RingGaugeHost.ThrowRing, countText, warn, 0.85);
            HudThrowText.Text = "送信失敗";
            HudThrowText.Foreground = warn;
        }
        else if (loaded)
        {
            bool connected = _p2p.State == P2PConnectionState.Connected;
            RingHost.SetRing(RingGaugeHost.ThrowRing, 0.0, false, false, baseLit: true);
            RingHost.SetCenter(RingGaugeHost.ThrowRing, countText, text, 1.0);
            HudThrowText.Text = connected ? "送信OK" : "装填済";
            HudThrowText.Foreground = connected ? (Brush)FindResource("BrushAccentBright") : text;
        }
        else
        {
            RingHost.SetRing(RingGaugeHost.ThrowRing, 0.0, false, false);
            RingHost.SetCenter(RingGaugeHost.ThrowRing, countText, dim, 0.4);
            HudThrowText.Text = "未装填";
            HudThrowText.Foreground = dim;
        }

        // 送受信の進捗はカプセルのファイルチップと下端の進捗バーにも出す (同じ 1% 刻みの更新のみ)。
        UpdateCapsuleProgress();
        UpdateHudHint();
    }

    private static string FormatPercent(double fraction)
    {
        double clamped = double.IsFinite(fraction) ? Math.Clamp(fraction, 0.0, 1.0) : 0.0;
        return ((int)(clamped * 100)).ToString(CultureInfo.InvariantCulture) + "%";
    }
}
