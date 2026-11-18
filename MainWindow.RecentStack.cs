using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// クリップボード & ファイル装填の「3連スマート・スタック」(RecentItemsStack、最新 3 件、メモリの中だけ)。
/// - 記録: THROW DECK への装填 (LoadDeckItems。スクショ即装填は画像、それ以外はファイル)、コピーしたテキスト (ui.recent_clipboard が ON の間、
///   WM_CLIPBOARDUPDATE の通知で読む。パスワード管理ソフト等が「履歴に残さない」印 (ExcludeClipboardContentFromMonitorProcessing /
///   CanIncludeInClipboardHistory = 0) を付けたコピーと、このアプリ自身が置いた内容は記録しない)。
/// - 呼び出し: オーブの上でホイールを回すと 1 -> 2 -> 3 件目を順に選び、中央に 1.5 秒だけ「[F] 名前」等を出す。その間のクリックで再装填する。
///   右クリックの「直近の履歴から再装填」からも選べる。
/// - 再装填: ファイル / 画像は全部が今もあるか確かめてから LoadDeckItems (無ければ [ WARN ] ファイルが見つかりません で履歴から外す)。
///   テキストは .txt に書き出して (Flush(true) + Dispose の後に) 装填する。自動では送らない。
/// - 表示のワンショット タイマーは出している 1.5 秒の間だけ動かす (待機中は 0 FPS)。
/// </summary>
public partial class MainWindow
{
    private const uint MenuRecentBase = 520;
    /// <summary>コピーしたテキストを履歴に入れる上限の長さ (これより長いものは入れない)。</summary>
    private const int RecentTextMaxLength = 200_000;
    private static readonly TimeSpan RecentToastDuration = TimeSpan.FromMilliseconds(1500);

    private readonly RecentItemsStack _recentItems = new();
    private DispatcherTimer? _recentToastTimer;
    // ホイールで選んでいる件 (-1 = 選んでいない)。表示中だけ有効。
    private int _recentToastIndex = -1;

    /// <summary>コピーの通知 (WM_CLIPBOARDUPDATE) を受けるか: スクショ即装填か、テキストの履歴のどちらかが ON。</summary>
    private bool ClipboardWatchWanted => (FeatureFlags.EnableAutoLoadScreenshot && _settings.Ui.AutoLoadScreenshot) || _settings.Ui.RecentClipboard;

    /// <summary>装填に成功した時 (LoadDeckItems の最後): 履歴の先頭に入れる。履歴からの再装填は入れ直さない (先頭へ移すのは再装填側)。</summary>
    private void RecordRecentDeck(string[] items, string source)
    {
        if (items.Length == 0 || source.StartsWith("RECENT", StringComparison.Ordinal))
        {
            return;
        }

        RecentItemKind kind = string.Equals(source, "SCREENSHOT", StringComparison.Ordinal) ? RecentItemKind.Image : RecentItemKind.File;
        _recentItems.Push(RecentItemsStack.ForPaths(kind, items, DateTime.Now));
    }

    /// <summary>コピーの通知: テキストなら履歴に入れる (画像はスクショ即装填の側で、装填した時に入る)。</summary>
    private void OnRecentClipboardChanged(ClipboardSnapshot snapshot)
    {
        if (!_settings.Ui.RecentClipboard || snapshot.Kind != ClipboardContentKind.Text)
        {
            return;
        }

        string? text;
        try
        {
            IDataObject? data = Clipboard.GetDataObject();
            if (data == null || IsExcludedFromClipboardHistory(data) || !data.GetDataPresent(DataFormats.UnicodeText))
            {
                return;
            }

            text = data.GetData(DataFormats.UnicodeText) as string;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or OutOfMemoryException)
        {
            // 他のアプリがクリップボードを開いたまま: 今回は記録しない。
            return;
        }

        if (string.IsNullOrWhiteSpace(text) || text.Length > RecentTextMaxLength)
        {
            return;
        }

        _recentItems.Push(RecentItemsStack.ForText(text, DateTime.Now));
    }

    /// <summary>パスワード管理ソフト等が「クリップボードの監視 / 履歴に残さない」と印を付けたコピーか。</summary>
    private static bool IsExcludedFromClipboardHistory(IDataObject data)
    {
        if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing"))
        {
            return true;
        }

        if (data.GetDataPresent("CanIncludeInClipboardHistory") && data.GetData("CanIncludeInClipboardHistory") is MemoryStream stream)
        {
            using (stream)
            {
                byte[] value = stream.ToArray();
                return value.Length >= 4 && BitConverter.ToInt32(value, 0) == 0;
            }
        }

        return false;
    }

    // ==================================================================
    // オーブのホイール / 中央の表示
    // ==================================================================

    private void Orb_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_uiMode != UiMode.FloatingOrb)
        {
            return;
        }

        e.Handled = true;
        // 送受信中は中央に % を出しているため履歴を出さない。
        if (_orbLiquidShown || _recentItems.Count == 0)
        {
            return;
        }

        int count = _recentItems.Count;
        int step = e.Delta < 0 ? 1 : -1;
        _recentToastIndex = _recentToastIndex < 0
            ? (step > 0 ? 0 : count - 1)
            : (((_recentToastIndex + step) % count) + count) % count;
        ShowRecentToast(_recentToastIndex);
    }

    private void ShowRecentToast(int index)
    {
        RecentItem item = _recentItems[index];
        string tag = item.Kind switch
        {
            RecentItemKind.Image => "[I]",
            RecentItemKind.Text => "[T]",
            _ => "[F]",
        };
        // オーブ (直径 78) の中に 1 行で収まるよう、名前は先頭の 4 文字だけ。
        string name = item.DisplayName.Length > 4 ? item.DisplayName[..4] + ".." : item.DisplayName;
        SetOrbSymbol((index + 1).ToString(CultureInfo.InvariantCulture) + tag + " " + name);
        if (_recentToastTimer == null)
        {
            _recentToastTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = RecentToastDuration };
            _recentToastTimer.Tick += OnRecentToastTimerTick;
        }

        _recentToastTimer.Stop();
        _recentToastTimer.Start();
    }

    private void OnRecentToastTimerTick(object? sender, EventArgs e)
    {
        HideRecentToast();
    }

    private void HideRecentToast()
    {
        _recentToastTimer?.Stop();
        if (_recentToastIndex < 0)
        {
            return;
        }

        _recentToastIndex = -1;
        if (!_orbLiquidShown)
        {
            SetOrbSymbol(_autoActionRunning ? OrbBusySymbol : OrbNoSymbol);
        }
    }

    /// <summary>オーブの 1 回のクリック: 履歴を出している間なら、その件を再装填する (true を返す。カプセルへは展開しない)。</summary>
    private bool TryReloadFromRecentToast()
    {
        int index = _recentToastIndex;
        if (index < 0 || index >= _recentItems.Count)
        {
            return false;
        }

        HideRecentToast();
        _ = ReloadRecentAsync(index);
        return true;
    }

    // ==================================================================
    // 再装填 / 右クリック メニュー
    // ==================================================================

    /// <summary>右クリックの「直近の履歴から再装填」のサブメニュー (空なら灰色の 1 行)。</summary>
    private void AppendRecentItems(IntPtr menu)
    {
        if (_recentItems.Count == 0)
        {
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING | NativeMethods.MF_GRAYED, (UIntPtr)MenuRecentBase, "(履歴はまだありません)");
            return;
        }

        for (int i = 0; i < _recentItems.Count; i++)
        {
            RecentItem item = _recentItems[i];
            string kind = item.Kind switch
            {
                RecentItemKind.Image => "[画像]",
                RecentItemKind.Text => "[テキスト]",
                _ => "[ファイル]",
            };
            string name = item.DisplayName.Length > 40 ? item.DisplayName[..40] + "..." : item.DisplayName;
            // & はメニューのアクセス キーとして扱われるため && にする。
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (UIntPtr)(MenuRecentBase + (uint)i),
                (i + 1).ToString(CultureInfo.InvariantCulture) + ": " + kind + " " + name.Replace("&", "&&", StringComparison.Ordinal));
        }
    }

    /// <summary>右クリックのコマンドが履歴の再装填なら実行して true。</summary>
    private bool TryRunRecentFromMenu(uint command)
    {
        if (command < MenuRecentBase || command >= MenuRecentBase + RecentItemsStack.Capacity)
        {
            return false;
        }

        int index = (int)(command - MenuRecentBase);
        if (index < _recentItems.Count)
        {
            _ = ReloadRecentAsync(index);
        }

        return true;
    }

    /// <summary>index 番目の履歴を再装填する (ファイルが無ければ知らせて履歴から外す。テキストは .txt にしてから)。</summary>
    private async Task ReloadRecentAsync(int index)
    {
        if (index < 0 || index >= _recentItems.Count)
        {
            return;
        }

        if (_throwSending)
        {
            StatusBarText.Text = "[ WAIT ] 送信中は装填し直せません";
            return;
        }

        RecentItem item = _recentItems[index];
        string[] paths;
        if (item.Kind == RecentItemKind.Text)
        {
            string text = item.Text ?? "";
            AutoActionResult saved;
            try
            {
                saved = await Task.Run(() => AutoActionConverter.SaveClipboardText(text)).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusBarText.Text = "[ WARN ] テキストを保存できませんでした (" + ex.Message + ")";
                AppendEvent("[ WARN ] RECENT text save failed: " + ex.Message);
                return;
            }

            paths = new string[saved.Outputs.Count];
            for (int i = 0; i < paths.Length; i++)
            {
                paths[i] = saved.Outputs[i];
            }
        }
        else
        {
            paths = item.Paths ?? Array.Empty<string>();
            for (int i = 0; i < paths.Length; i++)
            {
                if (!File.Exists(paths[i]) && !Directory.Exists(paths[i]))
                {
                    StatusBarText.Text = "[ WARN ] ファイルが見つかりません: " + Path.GetFileName(paths[i]);
                    AppendEvent("[ WARN ] RECENT missing " + paths[i]);
                    _recentItems.RemoveAt(index);
                    return;
                }
            }
        }

        if (paths.Length == 0 || !LoadDeckItems(paths, "RECENT"))
        {
            return;
        }

        // 選んだ件を先頭へ (テキストは元の本文のまま)。
        _recentItems.Push(item with { Timestamp = DateTime.Now });
        StatusBarText.Text = "[ OK ] 履歴から装填しました: " + item.DisplayName;
        if (_uiMode == UiMode.FloatingOrb)
        {
            UpdateOrbVisuals();
            StartOrbTwinkle("recent reloaded");
        }
    }

    /// <summary>終了時: 表示のワンショット タイマーを外す。</summary>
    private void DisposeRecentStack()
    {
        if (_recentToastTimer != null)
        {
            _recentToastTimer.Stop();
            _recentToastTimer.Tick -= OnRecentToastTimerTick;
            _recentToastTimer = null;
        }
    }
}
