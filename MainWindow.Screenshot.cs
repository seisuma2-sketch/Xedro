using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// クリップボード監視の初期化と、旧スクショ即装填機能が残した一時ファイル (screenshots\) の起動時掃除。
/// スクショ即装填機能自体は廃止済み (2026-11-12 ユーザー指示)。
/// </summary>
public partial class MainWindow
{
    private const string ScreenshotFolderName = "screenshots";

    private static string ScreenshotDirectory => Path.Combine(AppPaths.DataDirectory, ScreenshotFolderName);

    /// <summary>StartServices で SystemHookWatcher.Start の前に 1 回: 直近クリップボード履歴の購読と監視要否を設定し、旧一時ファイルを掃除する。</summary>
    private void InitializeScreenshotWatch()
    {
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

    /// <summary>終了時: クリップボード履歴の購読を外す。</summary>
    private void DisposeScreenshotWatch()
    {
        _hookWatcher.ClipboardChanged -= OnRecentClipboardChanged;
    }
}
