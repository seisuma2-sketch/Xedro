using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// スクショ即装填 (Snipping to Orb、ui.auto_load_screenshot、既定 OFF)。
/// 現在は FeatureFlags.EnableAutoLoadScreenshot = false で機能ごと停止している (2026-11-12 ユーザー指示):
/// コピーの通知を購読せず、PNG の書き出しも THROW DECK への装填も行わず、右クリックの切り替えも出さない。
/// 以下は true に戻した時の動作 (古い screenshots\ の一時ファイルの起動時の削除だけは、停止中も続ける)。
/// - Win + Shift + S / PrtScn などでクリップボードに画像が入ったら、PNG にして THROW DECK へ装填する (自動では送らない = 発射準備完了で止める)。
///   オーブ表示中は装填のシアンになり、光条を 1 回キラッと瞬かせる。送信はオーブのクリック (接続中) / カプセルの操作、変換は右クリック。
/// - 通知は WM_CLIPBOARDUPDATE (SystemHookWatcher.SetClipboardWatch)。この機能が ON の間だけ監視を登録し、OFF なら登録しない
///   (常時同期 FeatureFlags.EnableClipboardAutoSync が無効でも、画像のコピーを知るために必要な最小限)。コピーの通知が来た時だけ動く (0 FPS)。
/// - 1 回のコピーで通知が 2 回届くアプリ (切り取りツール等) は、ScreenshotSettleDelay 待ってから 1 回だけ読み、
///   同じ内容は IsDuplicateLocalClipboard (と同じシーケンス番号) で除く。
/// - 画像はクリップボードの PNG 形式があればそのバイト列、無ければ CF_DIB の画像を不透明 (Bgr32) にして PNG に符号化する
///   (32 ビット DIB のアルファが 0 で透明になる WPF の既知の問題を避ける)。
/// - 書き出しはスレッドプールで screenshots\snip_yyyyMMdd_HHmmss.png へ一時ファイル -> Flush(true) + Dispose -> 最終の名前、の後に UI スレッドで装填する。
///   24 時間より古いスクショの一時ファイルは起動時に消す。送信中は装填し直さない (送っている最中の THROW DECK を差し替えない)。
/// </summary>
public partial class MainWindow
{
    private const string ScreenshotFolderName = "screenshots";
    /// <summary>コピーの通知から読み取るまでの待ち (2 回目の通知と、遅延レンダリングの書き込みを待つ)。</summary>
    private static readonly TimeSpan ScreenshotSettleDelay = TimeSpan.FromMilliseconds(350);

    private DispatcherTimer? _screenshotSettleTimer;
    private bool _screenshotSaving;
    private uint _lastScreenshotSequence;

    private static string ScreenshotDirectory => Path.Combine(AppPaths.DataDirectory, ScreenshotFolderName);

    /// <summary>StartServices で SystemHookWatcher.Start の前に 1 回: 通知を購読し、設定に合わせて監視を登録させる。</summary>
    private void InitializeScreenshotWatch()
    {
        if (FeatureFlags.EnableAutoLoadScreenshot)
        {
            _hookWatcher.ClipboardChanged += OnScreenshotClipboardChanged;
        }

        _hookWatcher.ClipboardChanged += OnRecentClipboardChanged;
        _hookWatcher.SetClipboardWatch(ClipboardWatchWanted);
        _ = Task.Run(() =>
        {
            try
            {
                int removed = AutoActionConverter.PurgeOldFiles(ScreenshotDirectory, TimeSpan.FromHours(24));
                if (removed > 0)
                {
                    Dispatcher.BeginInvoke(new Action(() => AppendEvent("[ INFO ] SCREENSHOT removed " + removed.ToString(CultureInfo.InvariantCulture) + " old file(s)")));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Dispatcher.BeginInvoke(new Action(() => AppendEvent("[ WARN ] SCREENSHOT cleanup failed: " + ex.Message)));
            }
        });
    }

    /// <summary>右クリックの「スクショを自動で装填する」: 切り替えて保存し、監視の登録もその場で合わせる。</summary>
    private void ToggleAutoLoadScreenshot()
    {
        if (!FeatureFlags.EnableAutoLoadScreenshot)
        {
            return;
        }

        bool enabled = !_settings.Ui.AutoLoadScreenshot;
        _settings.Ui.AutoLoadScreenshot = enabled;
        SaveUiPreference("auto load screenshot " + (enabled ? "on" : "off"), () =>
        {
            _settings.Ui.AutoLoadScreenshot = !enabled;
            _hookWatcher.SetClipboardWatch(ClipboardWatchWanted);
        });
        _hookWatcher.SetClipboardWatch(ClipboardWatchWanted);
        if (!_settings.Ui.AutoLoadScreenshot)
        {
            _screenshotSettleTimer?.Stop();
        }

        StatusBarText.Text = _settings.Ui.AutoLoadScreenshot
            ? "[ INFO ] スクショ (画像のコピー) を自動で装填します"
            : "[ INFO ] スクショの自動装填を止めました";
    }

    private void OnScreenshotClipboardChanged(ClipboardSnapshot snapshot)
    {
        if (!FeatureFlags.EnableAutoLoadScreenshot || !_settings.Ui.AutoLoadScreenshot || snapshot.Kind != ClipboardContentKind.Image)
        {
            return;
        }

        if (_screenshotSettleTimer == null)
        {
            _screenshotSettleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = ScreenshotSettleDelay };
            _screenshotSettleTimer.Tick += OnScreenshotSettleTimerTick;
        }

        // 続けて届いた通知は待ちを延ばして 1 回にまとめる (ワンショット)。
        _screenshotSettleTimer.Stop();
        _screenshotSettleTimer.Start();
    }

    private async void OnScreenshotSettleTimerTick(object? sender, EventArgs e)
    {
        _screenshotSettleTimer?.Stop();
        await CaptureScreenshotIntoDeckAsync().ConfigureAwait(true);
    }

    private async Task CaptureScreenshotIntoDeckAsync()
    {
        if (!FeatureFlags.EnableAutoLoadScreenshot || !_settings.Ui.AutoLoadScreenshot || _screenshotSaving)
        {
            return;
        }

        if (_throwSending)
        {
            AppendEvent("[ INFO ] SCREENSHOT skipped (sending)");
            return;
        }

        uint sequence = NativeMethods.GetClipboardSequenceNumber();
        if (sequence == _lastScreenshotSequence)
        {
            return;
        }

        byte[]? png = null;
        BitmapSource? image = null;
        try
        {
            IDataObject? data = Clipboard.GetDataObject();
            if (data != null && data.GetDataPresent("PNG") && data.GetData("PNG") is MemoryStream pngStream)
            {
                using (pngStream)
                {
                    png = pngStream.ToArray();
                }
            }
            else if (Clipboard.ContainsImage())
            {
                BitmapSource? raw = Clipboard.GetImage();
                if (raw != null)
                {
                    var opaque = new FormatConvertedBitmap(raw, PixelFormats.Bgr32, null, 0);
                    opaque.Freeze();
                    image = opaque;
                }
            }
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or OutOfMemoryException)
        {
            // 他のアプリがクリップボードを開いたまま / 大きすぎる画像: 今回は装填しない (次のコピーで読み直す)。
            AppendEvent("[ WARN ] SCREENSHOT clipboard read failed: " + ex.Message);
            return;
        }

        if ((png == null || png.Length == 0) && image == null)
        {
            return;
        }

        _lastScreenshotSequence = sequence;
        _screenshotSaving = true;
        string? path = null;
        string? failure = null;
        try
        {
            if (png == null || png.Length == 0)
            {
                BitmapSource captured = image!;
                png = await Task.Run(() => EncodeScreenshotPng(captured)).ConfigureAwait(true);
            }

            // 1 回のコピーで 2 回届いた通知 (同じ内容) は装填し直さない。
            if (IsDuplicateLocalClipboard(new ClipboardSnapshot(sequence, ClipboardContentKind.Image, null, null, png)))
            {
                return;
            }

            byte[] bytes = png;
            string directory = ScreenshotDirectory;
            string stem = "snip_" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            path = await Task.Run(() =>
            {
                Directory.CreateDirectory(directory);
                return AutoActionConverter.WriteAtomically(directory, stem, ".png", stream => stream.Write(bytes, 0, bytes.Length));
            }).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ExternalException or OutOfMemoryException)
        {
            failure = ex.Message;
        }
        finally
        {
            _screenshotSaving = false;
        }

        if (failure != null)
        {
            StatusBarText.Text = "[ WARN ] スクショを保存できませんでした (" + failure + ")";
            AppendEvent("[ WARN ] SCREENSHOT save failed: " + failure);
            return;
        }

        if (path == null)
        {
            return;
        }

        // 書き出しの間に送信が始まっていたら差し替えない (保存したファイルは残す)。
        if (_throwSending)
        {
            AppendEvent("[ INFO ] SCREENSHOT saved but not loaded (sending): " + Path.GetFileName(path));
            return;
        }

        if (!LoadDeckItems(new[] { path }, "SCREENSHOT"))
        {
            return;
        }

        StatusBarText.Text = _p2p.State == P2PConnectionState.Connected
            ? "[ OK ] スクショを装填しました (オーブのクリックで送信)"
            : "[ OK ] スクショを装填しました";
        AppendEvent("[ OK ] SCREENSHOT loaded " + Path.GetFileName(path));
        if (_uiMode == UiMode.FloatingOrb)
        {
            UpdateOrbVisuals();
            StartOrbTwinkle("screenshot loaded");
        }
    }

    private static byte[] EncodeScreenshotPng(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>終了時: 待ちのワンショット タイマーを止め、購読を外す。</summary>
    private void DisposeScreenshotWatch()
    {
        _hookWatcher.ClipboardChanged -= OnScreenshotClipboardChanged;
        _hookWatcher.ClipboardChanged -= OnRecentClipboardChanged;
        if (_screenshotSettleTimer != null)
        {
            _screenshotSettleTimer.Stop();
            _screenshotSettleTimer.Tick -= OnScreenshotSettleTimerTick;
            _screenshotSettleTimer = null;
        }
    }
}
