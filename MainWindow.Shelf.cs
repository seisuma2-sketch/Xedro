using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace _1210M14R10;

/// <summary>
/// 「Drop Shelf (一時ストック棚)」モードの MainWindow 連携 (提案 2)。
/// - 独立した DropShelfWindow を管理し、メイン画面 / オーブ / カプセルへの URL・テキスト・画像ドロップも受け入れる。
/// - 接続中に URL / テキストがドロップされた時は瞬間ハンドオフ送信、未接続時は Drop Shelf へストックする。
/// </summary>
public partial class MainWindow
{
    private DropShelfStore? _dropShelfStore;
    private DropShelfWindow? _dropShelfWindow;

    private void InitializeDropShelf()
    {
        string cacheDir = Path.Combine(AppPaths.DataDirectory, DropShelfStore.CacheDirectoryName);
        _dropShelfStore = new DropShelfStore(cacheDir);
        _ = Task.Run(() => _dropShelfStore.PurgeExpiredCache());
    }

    private void OpenDropShelfWindow()
    {
        if (_dropShelfStore == null)
        {
            InitializeDropShelf();
        }

        if (_dropShelfWindow == null)
        {
            _dropShelfWindow = new DropShelfWindow(_dropShelfStore!, OnDropShelfSendAllToDeck);
        }

        _dropShelfWindow.RefreshItems();
        if (!_dropShelfWindow.IsVisible)
        {
            _dropShelfWindow.Show();
        }

        _dropShelfWindow.Activate();
    }

    private void AddPathsToDropShelf(string[] paths)
    {
        if (_dropShelfStore == null)
        {
            InitializeDropShelf();
        }

        int added = _dropShelfStore!.AddPaths(paths);
        if (added > 0)
        {
            StatusBarText.Text = "[ OK ] Drop Shelf に " + added.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 件ストックしました";
            AppendEvent("[ OK ] SHELF +" + added.ToString(System.Globalization.CultureInfo.InvariantCulture) + " item(s)");
        }
    }

    private void AddTextToDropShelf(string text, ShelfItemKind? forcedKind = null)
    {
        if (_dropShelfStore == null)
        {
            InitializeDropShelf();
        }

        ShelfItem? added = _dropShelfStore!.AddTextOrUrl(text, forcedKind);
        if (added != null)
        {
            StatusBarText.Text = "[ OK ] Drop Shelf にストックしました: " + added.DisplayName;
            AppendEvent("[ OK ] SHELF +1 text/url");
        }
    }

    private void OnDropShelfSendAllToDeck(string[] paths)
    {
        if (paths.Length == 0)
        {
            return;
        }

        if (!LoadDeckItems(paths, "SHELF"))
        {
            return;
        }

        if (_p2p.State == P2PConnectionState.Connected && !_throwSending)
        {
            _ = ThrowDeckAsync("SHELF");
        }
        else
        {
            StatusBarText.Text = "[ OK ] Drop Shelf から " + paths.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 件を THROW DECK へ装填しました";
        }
    }

    /// <summary>
    /// ウィンドウ / カプセル / オーブへのドラッグが受け入れ可能か (ファイルに加えて URL / テキスト / 画像も許可)。
    /// </summary>
    private static bool IsRichDropSupported(IDataObject data)
    {
        return data.GetDataPresent(DataFormats.FileDrop) ||
               data.GetDataPresent(DataFormats.UnicodeText) ||
               data.GetDataPresent(DataFormats.Text) ||
               data.GetDataPresent(DataFormats.Bitmap);
    }

    /// <summary>
    /// FileDrop 以外のドロップ (URL / テキスト / 画像) を処理する。
    /// 接続中の URL / テキストは即座にワンアクション・ハンドオフ送信し、未接続時や画像は Drop Shelf へストックする。
    /// </summary>
    private bool TryHandleNonFileDrop(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.Bitmap) &&
            e.Data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
        {
            if (_dropShelfStore == null)
            {
                InitializeDropShelf();
            }

            ShelfItem? added = _dropShelfStore!.AddBitmap(bitmap);
            if (added != null)
            {
                OpenDropShelfWindow();
                StatusBarText.Text = "[ OK ] 画像を Drop Shelf にストックしました";
            }

            return true;
        }

        string? text = null;
        if (e.Data.GetDataPresent(DataFormats.UnicodeText))
        {
            text = e.Data.GetData(DataFormats.UnicodeText) as string;
        }
        else if (e.Data.GetDataPresent(DataFormats.Text))
        {
            text = e.Data.GetData(DataFormats.Text) as string;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (_p2p.State == P2PConnectionState.Connected)
        {
            _ = SendHandoffTextCoreAsync(text, "DROP");
        }
        else
        {
            AddTextToDropShelf(text);
            OpenDropShelfWindow();
        }

        return true;
    }

    private void DisposeDropShelf()
    {
        if (_dropShelfWindow != null)
        {
            _dropShelfWindow.AllowRealClose = true;
            _dropShelfWindow.Close();
            _dropShelfWindow = null;
        }
    }
}
