using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// ドロップ・オートアクション (万能変換炉) の画面側 (変換本体は AutoActionConverter)。
/// - 通常のドロップ (修飾キーなし) は今までどおり無加工で装填する。
/// - Shift を押しながらオーブ / カプセルへドロップした時: ドロップが終わってから変換のメニューを出し、選んだ変換の結果を装填する
///   (接続中ならそのまま送信)。
/// - 右クリック メニューの「オート変換して再装填」: 装填中の項目を変換して装填し直す。「クリップボードから装填」はクリップボードの
///   画像 / テキストを一時 .png / .txt にして装填する。
/// - 変換はスレッドプールで行い、出力ファイルが完全に書き終わって (Flush + Dispose + 最終の名前へ移動) から UI スレッドで装填する。
///   同時に 2 つは走らせない。
/// </summary>
public partial class MainWindow
{
    private const uint AutoActionBase = 501;
    private const uint AutoActionClipboard = 510;

    private static readonly (AutoActionKind Kind, string Label)[] s_autoActions =
    {
        (AutoActionKind.RemoveBackground, "スマート背景透過 (PNG)"),
        (AutoActionKind.ShrinkJpeg, "軽量リサイズ圧縮 (長辺 1920 / JPEG)"),
        (AutoActionKind.ToPng, "PNG 変換"),
        (AutoActionKind.ToJpeg, "JPG 変換"),
        (AutoActionKind.Zip, "ZIP 化"),
    };

    private bool _autoActionRunning;

    /// <summary>起動時に 1 回: 前回までの変換の出力で 24 時間より古いものを裏で消す。</summary>
    private void PurgeAutoActionOutputs()
    {
        _ = Task.Run(() =>
        {
            try
            {
                int removed = AutoActionConverter.PurgeOldOutputs(TimeSpan.FromHours(24));
                if (removed > 0)
                {
                    Dispatcher.BeginInvoke(new Action(() => AppendEvent("[ INFO ] AUTO ACTION removed " + removed.ToString(CultureInfo.InvariantCulture) + " old output(s)")));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Dispatcher.BeginInvoke(new Action(() => AppendEvent("[ WARN ] AUTO ACTION cleanup failed: " + ex.Message)));
            }
        });
    }

    /// <summary>
    /// オーブ / カプセルへのドロップで Shift が押されていたら、ドロップが終わってから変換のメニューを出す (true を返す。通常の装填はしない)。
    /// ドロップの最中にメニューを出すとドラッグ元 (エクスプローラー等) を止めてしまうため、Dispatcher で後回しにする。
    /// </summary>
    private bool TryBeginAutoActionDrop(DragEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0 ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths)
        {
            return false;
        }

        e.Handled = true;
        string[] copy = (string[])paths.Clone();
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => ShowAutoActionMenu(copy, sendIfConnected: true)));
        return true;
    }

    /// <summary>カーソルの位置に変換のメニューを出し、選ばれた変換を paths に行う。</summary>
    private void ShowAutoActionMenu(IReadOnlyList<string> paths, bool sendIfConnected)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
        {
            return;
        }

        IntPtr menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            AppendEvent("[ WARN ] AUTO ACTION menu could not be created");
            return;
        }

        int result;
        try
        {
            AppendAutoActionItems(menu, paths, includeClipboard: false);
            NativeMethods.SetForegroundWindow(hwnd);
            result = NativeMethods.TrackPopupMenuEx(
                menu, NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY | NativeMethods.TPM_RIGHTBUTTON,
                cursor.X, cursor.Y, hwnd, IntPtr.Zero);
            NativeMethods.PostMessage(hwnd, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }

        if (result > 0)
        {
            RunAutoActionCommand((uint)result, paths, sendIfConnected);
        }
    }

    /// <summary>
    /// 変換の項目を menu に足す。画像の変換は画像が 1 つも無ければ灰色 (押せない)、ZIP は項目が無ければ灰色。
    /// includeClipboard なら「クリップボードから装填」も足す (クリップボードに画像 / テキストが無ければ灰色)。
    /// </summary>
    private void AppendAutoActionItems(IntPtr menu, IReadOnlyList<string>? paths, bool includeClipboard)
    {
        bool anyImage = false;
        bool anyItem = paths != null && paths.Count > 0;
        if (paths != null)
        {
            foreach (string path in paths)
            {
                if (AutoActionConverter.IsImagePath(path))
                {
                    anyImage = true;
                    break;
                }
            }
        }

        for (int i = 0; i < s_autoActions.Length; i++)
        {
            bool enabled = !_autoActionRunning && (s_autoActions[i].Kind == AutoActionKind.Zip ? anyItem : anyImage);
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING | (enabled ? 0u : NativeMethods.MF_GRAYED), (UIntPtr)(AutoActionBase + (uint)i), s_autoActions[i].Label);
        }

        if (includeClipboard)
        {
            bool clipboard = !_autoActionRunning && ClipboardHasLoadableContent();
            NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING | (clipboard ? 0u : NativeMethods.MF_GRAYED), (UIntPtr)AutoActionClipboard, "クリップボードから装填");
        }
    }

    /// <summary>右クリック メニューの変換の項目を実行する (対象は装填中の項目)。変換の項目でなければ false。</summary>
    private bool TryRunAutoActionFromMenu(uint command)
    {
        if (command == AutoActionClipboard)
        {
            _ = LoadClipboardIntoDeckAsync();
            return true;
        }

        if (command < AutoActionBase || command >= AutoActionBase + (uint)s_autoActions.Length)
        {
            return false;
        }

        string[]? items = _deckItems;
        if (items == null || items.Length == 0)
        {
            StatusBarText.Text = "[ WARN ] 変換する項目が装填されていません";
            return true;
        }

        RunAutoActionCommand(command, items, sendIfConnected: false);
        return true;
    }

    private void RunAutoActionCommand(uint command, IReadOnlyList<string> paths, bool sendIfConnected)
    {
        int index = (int)(command - AutoActionBase);
        if (index < 0 || index >= s_autoActions.Length)
        {
            return;
        }

        _ = RunAutoActionAsync(s_autoActions[index].Kind, s_autoActions[index].Label, paths, sendIfConnected);
    }

    /// <summary>
    /// 変換をスレッドプールで行い、出力が書き終わってから UI スレッドで装填する (sendIfConnected なら接続中はそのまま送信)。
    /// 同時に 2 つは走らせない。元のファイルは変更しない。
    /// </summary>
    private async Task RunAutoActionAsync(AutoActionKind kind, string label, IReadOnlyList<string> paths, bool sendIfConnected)
    {
        if (_autoActionRunning)
        {
            StatusBarText.Text = "[ WAIT ] 前の変換が終わるまでお待ちください";
            return;
        }

        _autoActionRunning = true;
        OnAutoActionBusyChanged(succeeded: false);
        StatusBarText.Text = "[ WAIT ] " + label + " を実行しています";
        AppendEvent("[ WAIT ] AUTO ACTION " + kind + " (" + paths.Count.ToString(CultureInfo.InvariantCulture) + " item(s))");
        string[] input = new string[paths.Count];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = paths[i];
        }

        AutoActionResult result;
        try
        {
            result = await Task.Run(() => AutoActionConverter.Run(kind, input, CancellationToken.None)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException or OutOfMemoryException)
        {
            result = new AutoActionResult(false, Array.Empty<string>(), ex.Message);
        }
        finally
        {
            _autoActionRunning = false;
        }

        OnAutoActionBusyChanged(result.Ok && result.Outputs.Count > 0);

        await FinishAutoActionAsync(label, result, sendIfConnected).ConfigureAwait(true);
    }

    /// <summary>クリップボードの画像 / テキストを一時 .png / .txt にして装填する (クリップボードは UI スレッドで読み、書き出しは裏で行う)。</summary>
    private async Task LoadClipboardIntoDeckAsync()
    {
        if (_autoActionRunning)
        {
            StatusBarText.Text = "[ WAIT ] 前の変換が終わるまでお待ちください";
            return;
        }

        BitmapSource? image = null;
        string? text = null;
        try
        {
            if (Clipboard.ContainsImage())
            {
                image = Clipboard.GetImage();
                image?.Freeze();
            }
            else if (Clipboard.ContainsText())
            {
                text = Clipboard.GetText();
            }
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            // 他のアプリがクリップボードを開いたまま: 少し後でもう一度押してもらう。
            StatusBarText.Text = "[ WARN ] クリップボードを読めませんでした (" + ex.Message + ")";
            return;
        }

        if (image == null && string.IsNullOrEmpty(text))
        {
            StatusBarText.Text = "[ WARN ] クリップボードに画像 / テキストがありません";
            return;
        }

        _autoActionRunning = true;
        OnAutoActionBusyChanged(succeeded: false);
        StatusBarText.Text = "[ WAIT ] クリップボードをファイルにしています";
        AutoActionResult result;
        try
        {
            BitmapSource? capturedImage = image;
            string? capturedText = text;
            result = await Task.Run(() => capturedImage != null
                ? AutoActionConverter.SaveClipboardImage(capturedImage)
                : AutoActionConverter.SaveClipboardText(capturedText!)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            result = new AutoActionResult(false, Array.Empty<string>(), ex.Message);
        }
        finally
        {
            _autoActionRunning = false;
        }

        OnAutoActionBusyChanged(result.Ok && result.Outputs.Count > 0);

        await FinishAutoActionAsync("クリップボードから装填", result, sendIfConnected: false).ConfigureAwait(true);
    }

    /// <summary>変換の結果を知らせ、成功なら出力を THROW DECK へ装填する (sendIfConnected なら接続中はそのまま送信)。</summary>
    private async Task FinishAutoActionAsync(string label, AutoActionResult result, bool sendIfConnected)
    {
        if (!result.Ok || result.Outputs.Count == 0)
        {
            StatusBarText.Text = "[ WARN ] " + label + ": " + result.Detail;
            AppendEvent("[ WARN ] AUTO ACTION failed: " + result.Detail);
            return;
        }

        AppendEvent("[ OK ] AUTO ACTION " + result.Detail + " -> " + string.Join(", ", NamesOf(result.Outputs)));
        if (!LoadDeckItems(result.Outputs, "AUTO_ACTION"))
        {
            StatusBarText.Text = "[ WARN ] " + label + ": 変換したファイルを装填できませんでした";
            return;
        }

        StatusBarText.Text = "[ OK ] " + label + ": " + result.Detail + " (装填しました)";
        if (sendIfConnected && (_p2p.State == P2PConnectionState.Connected || _broadcastMode))
        {
            await ThrowDeckAsync("AUTO_ACTION");
        }
    }

    private static List<string> NamesOf(IReadOnlyList<string> paths)
    {
        var names = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            names.Add(Path.GetFileName(path));
        }

        return names;
    }

    /// <summary>クリップボードに装填できる画像 / テキストがあるか (メニューを開いた時だけ確かめる)。</summary>
    private static bool ClipboardHasLoadableContent()
    {
        try
        {
            return Clipboard.ContainsImage() || Clipboard.ContainsText();
        }
        catch (Exception ex) when (ex is ExternalException)
        {
            return false;
        }
    }
}
