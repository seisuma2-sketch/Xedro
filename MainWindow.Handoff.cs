using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Windows.System;

namespace _1210M14R10;

/// <summary>
/// URL・選択テキストの「ワンアクション・ハンドオフ (瞬間トス)」(提案 3)。
/// - グローバルホットキー (既定 Ctrl+Alt+Shift+H) 押下時: 現在の選択テキストを非破壊 (クリップボード退避/復元) で取得し、
///   接続中の相手 PC へ即座に送信する (選択テキストが無い時は現在のクリップボードテキストを使用)。
/// - カプセル / オーブ / ウィンドウへの URL・テキスト直接ドロップからも送信可能。
/// - 受信側: 安全な http / https URL のみをブラウザ起動対象とし、既定ではフォーカスを奪わない HandoffToastWindow で
///   1 クリック起動を提供する (信頼済みピアかつ設定で明示 ON の時のみ即座に自動起動)。
/// </summary>
public partial class MainWindow
{
    private const int HandoffHotkeyId = 0x1212;
    private bool _handoffHotkeyRegistered;
    private bool _handoffHotkeyHookAdded;
    private bool _handoffSending;
    private HandoffToastWindow? _handoffToast;

    private void InstallHandoffHotkey()
    {
        RemoveHandoffHotkey();
        string setting = (_settings.Handoff.SendHotkey ?? "").Trim();
        if (setting.Length == 0)
        {
            return;
        }

        if (!TryParseHotkey(setting, out uint modifiers, out uint key))
        {
            AppendEvent("[ WARN ] HANDOFF hotkey invalid: " + setting);
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        HwndSource? source = hwnd == IntPtr.Zero ? null : HwndSource.FromHwnd(hwnd);
        if (source == null)
        {
            return;
        }

        if (!_handoffHotkeyHookAdded)
        {
            source.AddHook(HandoffHotkeyWndProc);
            _handoffHotkeyHookAdded = true;
        }

        _handoffHotkeyRegistered = NativeMethods.RegisterHotKey(hwnd, HandoffHotkeyId, modifiers | NativeMethods.MOD_NOREPEAT, key);
        if (_handoffHotkeyRegistered)
        {
            AppendEvent("[ OK ] HANDOFF hotkey " + setting);
        }
        else
        {
            AppendEvent("[ WARN ] HANDOFF hotkey " + setting + " is used by another app (error " + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")");
        }
    }

    private void RemoveHandoffHotkey()
    {
        if (!_handoffHotkeyRegistered)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(hwnd, HandoffHotkeyId);
        }

        _handoffHotkeyRegistered = false;
    }

    private IntPtr HandoffHotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt64() == HandoffHotkeyId)
        {
            handled = true;
            _ = SendSelectionHandoffAsync("HOTKEY");
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 選択中テキストを Ctrl+C (クリップボード退避/復元) で取得して相手 PC へ瞬間送信する。
    /// 選択テキストが取れなければ現在のクリップボードのテキストを送る。
    /// </summary>
    private async Task SendSelectionHandoffAsync(string trigger)
    {
        if (_handoffSending)
        {
            return;
        }

        if (_p2p.State != P2PConnectionState.Connected)
        {
            StatusBarText.Text = "[ WARN ] ハンドオフ送信: 先に相手 PC と接続してください";
            AppendEvent("[ WARN ] HANDOFF (" + trigger + "): not connected");
            return;
        }

        _handoffSending = true;
        try
        {
            string? text = await CaptureSelectedOrClipboardTextAsync().ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(text))
            {
                StatusBarText.Text = "[ INFO ] 送信する URL / テキストが見つかりませんでした";
                return;
            }

            await SendHandoffTextCoreAsync(text, trigger).ConfigureAwait(true);
        }
        finally
        {
            _handoffSending = false;
        }
    }

    /// <summary>指定された文字列 (ドロップされた URL / テキスト等) を接続中の相手 PC へ瞬間送信する。</summary>
    private async Task<bool> SendHandoffTextCoreAsync(string rawText, string trigger)
    {
        if (_p2p.State != P2PConnectionState.Connected)
        {
            return false;
        }

        if (!HandoffValidator.TryClassify(rawText, out P2PHandoffKind kind, out string normalized))
        {
            StatusBarText.Text = "[ WARN ] ハンドオフ対象が空か、上限文字数を超えています";
            return false;
        }

        string peer = _p2p.SessionPeerName ?? "-";
        bool sent = await _p2p.SendHandoffAsync(kind, normalized).ConfigureAwait(true);
        string kindLabel = kind == P2PHandoffKind.Url ? "URL" : "TEXT";
        if (sent)
        {
            string preview = HandoffValidator.FormatPreviewTitle(kind, normalized);
            StatusBarText.Text = "[ OK ] " + kindLabel + " ハンドオフ送信 -> " + peer + " (" + preview + ")";
            AppendEvent("[ OK ] HANDOFF " + kindLabel + " -> " + peer + " (" + trigger + ") " + preview);
            RecordHistoryHandoff(isSend: true, peer, kind, normalized, succeeded: true);
        }
        else
        {
            StatusBarText.Text = "[ FAIL ] ハンドオフ送信に失敗しました";
            AppendEvent("[ FAIL ] HANDOFF " + kindLabel + " -> " + peer + " failed");
            RecordHistoryHandoff(isSend: true, peer, kind, normalized, succeeded: false);
        }

        return sent;
    }

    /// <summary>
    /// 現在のクリップボード文字列を退避し、Ctrl+C を 1 回送出して選択テキストを取得したあと元のテキストを復元する。
    /// </summary>
    private async Task<string?> CaptureSelectedOrClipboardTextAsync()
    {
        string? backupText = TryGetClipboardTextSafe();
        uint beforeSeq = NativeMethods.GetClipboardSequenceNumber();
        SystemHookWatcher.SendCopyShortcut();
        await Task.Delay(130).ConfigureAwait(true);
        uint afterSeq = NativeMethods.GetClipboardSequenceNumber();

        if (afterSeq != beforeSeq)
        {
            string? copied = TryGetClipboardTextSafe();
            if (backupText != null && !string.Equals(backupText, copied, StringComparison.Ordinal))
            {
                TrySetClipboardTextSafe(backupText);
            }

            if (!string.IsNullOrWhiteSpace(copied))
            {
                return copied;
            }
        }

        return backupText;
    }

    private static string? TryGetClipboardTextSafe()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : null;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or OutOfMemoryException)
        {
            return null;
        }
    }

    private static void TrySetClipboardTextSafe(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            // 他アプリがクリップボードを占有している場合は復元を諦める。
        }
    }

    /// <summary>相手 PC からハンドオフを受信した時の処理。</summary>
    private void OnP2PHandoffReceived(P2PHandoffData data)
    {
        string kindLabel = data.Kind == P2PHandoffKind.Url ? "URL" : "TEXT";
        string preview = HandoffValidator.FormatPreviewTitle(data.Kind, data.Content);
        AppendEvent("[ OK ] HANDOFF " + kindLabel + " <- " + data.PeerName + " " + preview);
        RecordHistoryHandoff(isSend: false, data.PeerName, data.Kind, data.Content, succeeded: true);

        if (data.Kind == P2PHandoffKind.Url &&
            data.PeerTrusted &&
            _settings.Handoff.AutoOpenTrustedUrls &&
            HandoffValidator.TryParseSafeHttpUrl(data.Content, out Uri? uri) &&
            uri != null)
        {
            _ = LaunchHandoffUrlAsync(uri, data.PeerName);
            return;
        }

        _handoffToast ??= new HandoffToastWindow(OnHandoffToastOpenUrl, OnHandoffToastCopy);
        _handoffToast.ShowHandoff(data);
        StatusBarText.Text = "[ OK ] " + data.PeerName + " から " + kindLabel + " を受信: " + preview;
    }

    private void OnHandoffToastOpenUrl(P2PHandoffData data)
    {
        if (HandoffValidator.TryParseSafeHttpUrl(data.Content, out Uri? uri) && uri != null)
        {
            _ = LaunchHandoffUrlAsync(uri, data.PeerName);
        }
        else
        {
            StatusBarText.Text = "[ WARN ] 安全な http/https URL ではないため開けませんでした";
        }
    }

    private void OnHandoffToastCopy(P2PHandoffData data)
    {
        TrySetClipboardTextSafe(data.Content);
        StatusBarText.Text = "[ OK ] クリップボードへコピーしました (" + HandoffValidator.FormatPreviewTitle(data.Kind, data.Content) + ")";
    }

    /// <summary>安全な http/https URL を WinRT Launcher 経由で既定のブラウザで開く (外部プロセス直接起動なし)。</summary>
    private async Task LaunchHandoffUrlAsync(Uri uri, string peerName)
    {
        try
        {
            bool launched = await Launcher.LaunchUriAsync(uri);
            if (launched)
            {
                StatusBarText.Text = "[ OK ] ブラウザで開きました (" + peerName + " から): " + uri.Host;
                AppendEvent("[ OK ] HANDOFF OPEN " + uri.Host);
            }
            else
            {
                StatusBarText.Text = "[ WARN ] URL を既定のブラウザで開けませんでした";
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            AppendEvent("[ WARN ] HANDOFF OPEN failed: " + ex.Message);
            StatusBarText.Text = "[ WARN ] URL の起動に失敗しました";
        }
    }

    private void DisposeHandoff()
    {
        RemoveHandoffHotkey();
        if (_handoffToast != null)
        {
            _handoffToast.Close();
            _handoffToast = null;
        }
    }
}
