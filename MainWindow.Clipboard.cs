using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// クリップボード同期の重複除去と、相手から届いた内容の適用の再試行。
/// - 送信側: 1 回のコピーで WM_CLIPBOARDUPDATE が 2 回届くアプリ (ブラウザ / Office / 切り取りツール等) の 2 回目を送らない。
/// - 受信側: 同じ内容が続けて届き、ローカルのクリップボードがその間変わっていなければ書き直さない (旧版の相手の二重送信も吸収する)。
/// - 受信側: 他プロセスがクリップボードを開いていて書き込めない (BUSY) 場合は、最新の 1 件だけを保持して時間を置いて再試行する。
///   再試行のタイマーは適用待ちがある間だけ動かし、適用・断念・ローカルの新しいコピーで必ず止める。
/// </summary>
public partial class MainWindow
{
    /// <summary>同じ内容のローカルのコピー通知を重複とみなす間隔 (実機ログでは 2 回目が 0.1 - 1.3 秒後に届いた)。</summary>
    private static readonly TimeSpan ClipboardDuplicateWindow = TimeSpan.FromSeconds(3);
    /// <summary>BUSY で適用できなかった内容の再試行間隔。</summary>
    private static readonly TimeSpan ClipboardApplyRetryInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>BUSY の再試行回数の上限 (再試行間隔と合わせて約 10 秒)。</summary>
    private const int ClipboardApplyMaxRetries = 20;

    private const byte ClipboardHashTagText = 1;
    private const byte ClipboardHashTagImage = 2;
    private const byte ClipboardHashTagFiles = 3;

    // 直近のローカルのコピー内容 (重複通知の判定用)。UI スレッドだけで使う。
    private byte[]? _lastLocalClipboardHash;
    private DateTime _lastLocalClipboardUtc;
    // 直近に相手から適用した内容と、適用直後のクリップボードのシーケンス番号。UI スレッドだけで使う。
    private byte[]? _lastAppliedClipboardHash;
    private uint _lastAppliedClipboardSequence;
    // BUSY で適用待ちの内容 (最新の 1 件だけ)。UI スレッドだけで使う。
    private P2PClipboardData? _pendingRemoteClipboard;
    private byte[]? _pendingRemoteClipboardHash;
    private int _pendingRemoteClipboardRetries;
    private const string ClipboardApplyRetryTimerId = "clipboard.retry";

    /// <summary>直前のローカルのコピーと同じ内容が短時間に再通知されたか。内容を取得していない通知は重複とみなさない。</summary>
    private bool IsDuplicateLocalClipboard(ClipboardSnapshot snapshot)
    {
        byte[]? hash = snapshot.Kind switch
        {
            ClipboardContentKind.Text when snapshot.Text != null => ComputeClipboardHash(ClipboardHashTagText, snapshot.Text, null, null),
            ClipboardContentKind.Image when snapshot.PngBytes != null => ComputeClipboardHash(ClipboardHashTagImage, null, snapshot.PngBytes, null),
            ClipboardContentKind.FileDrop when snapshot.FilePaths != null => ComputeClipboardHash(ClipboardHashTagFiles, null, null, snapshot.FilePaths),
            _ => null,
        };
        if (hash == null)
        {
            return false;
        }

        DateTime now = DateTime.UtcNow;
        bool duplicate = _lastLocalClipboardHash != null &&
            now - _lastLocalClipboardUtc < ClipboardDuplicateWindow &&
            hash.AsSpan().SequenceEqual(_lastLocalClipboardHash);
        _lastLocalClipboardHash = hash;
        _lastLocalClipboardUtc = now;
        return duplicate;
    }

    private bool IsClipboardShareEnabled =>
        FeatureFlags.EnableClipboardShare &&
        (_settings.Clipboard.Enabled || _settings.Clipboard.QuickShareEnabled);

    private void ApplyRemoteClipboard(P2PClipboardData data)
    {
        // クリップボード共有・簡易共有がともに OFF の時は破棄する。
        if (!IsClipboardShareEnabled)
        {
            return;
        }

        // 簡易共有のみ ON かつ 自動適用が OFF（既定）のテキスト受信は、作業中のクリップボードを
        // 無断で上書きせず、画面右下の安全トースト通知（コピー / URLを開く / 閉じる）で知らせる。
        if (_settings.Clipboard.QuickShareEnabled &&
            !_settings.Clipboard.QuickShareAutoApply &&
            data.Kind == P2PClipboardKind.Text &&
            !string.IsNullOrWhiteSpace(data.Text))
        {
            P2PHandoffKind kind = P2PHandoffKind.Text;
            string content = data.Text;
            if (HandoffValidator.TryClassify(data.Text, out P2PHandoffKind classified, out string normalized))
            {
                kind = classified;
                content = normalized;
            }

            var toastData = new P2PHandoffData(
                data.PeerName,
                kind,
                content,
                PeerTrusted: false);
            _handoffToast ??= new HandoffToastWindow(OnHandoffToastOpenUrl, OnHandoffToastCopy);
            _handoffToast.ShowHandoff(toastData);
            return;
        }

        byte[]? hash = data.Kind switch
        {
            P2PClipboardKind.Text when data.Text != null => ComputeClipboardHash(ClipboardHashTagText, data.Text, null, null),
            P2PClipboardKind.Image when data.PngBytes != null => ComputeClipboardHash(ClipboardHashTagImage, null, data.PngBytes, null),
            _ => null,
        };
        if (hash == null)
        {
            return;
        }

        if (_pendingRemoteClipboard == null &&
            _lastAppliedClipboardHash != null &&
            hash.AsSpan().SequenceEqual(_lastAppliedClipboardHash) &&
            NativeMethods.GetClipboardSequenceNumber() == _lastAppliedClipboardSequence)
        {
            // 同じ内容がクリップボードに残ったままのため、書き直さない (二重送信の 2 回目)。
            return;
        }

        if (_pendingRemoteClipboard != null && hash.AsSpan().SequenceEqual(_pendingRemoteClipboardHash))
        {
            // 適用待ちと同じ内容: 進行中の再試行に任せる。
            return;
        }

        string label = FormatRemoteClipboardLabel(data);
        switch (TryApplyRemoteClipboard(data))
        {
            case ClipboardApplyResult.Applied:
                StopClipboardApplyRetry();
                RememberAppliedClipboard(hash);
                AppendEvent("[ OK ] " + label);
                break;
            case ClipboardApplyResult.Busy:
                // 新しく届いた内容で適用待ちを置き換える (古い内容は適用しない)。
                _pendingRemoteClipboard = data;
                _pendingRemoteClipboardHash = hash;
                _pendingRemoteClipboardRetries = 0;
                StartClipboardApplyRetry();
                AppendEvent("[ WAIT ] " + label + " BUSY, retrying");
                break;
            default:
                AppendEvent("[ WARN ] " + label + " NOT APPLIED (INVALID)");
                break;
        }
    }

    private void OnClipboardApplyRetryTick(object? sender, EventArgs e)
    {
        P2PClipboardData? data = _pendingRemoteClipboard;
        byte[]? hash = _pendingRemoteClipboardHash;
        if (data == null || hash == null)
        {
            StopClipboardApplyRetry();
            return;
        }

        _pendingRemoteClipboardRetries++;
        string label = FormatRemoteClipboardLabel(data);
        switch (TryApplyRemoteClipboard(data))
        {
            case ClipboardApplyResult.Applied:
                int retries = _pendingRemoteClipboardRetries;
                ClearPendingRemoteClipboard();
                RememberAppliedClipboard(hash);
                AppendEvent("[ OK ] " + label + " (retry " + retries.ToString(CultureInfo.InvariantCulture) + ")");
                break;
            case ClipboardApplyResult.Busy when _pendingRemoteClipboardRetries < ClipboardApplyMaxRetries:
                break;
            case ClipboardApplyResult.Busy:
                ClearPendingRemoteClipboard();
                AppendEvent("[ FAIL ] " + label + " NOT APPLIED (BUSY)");
                break;
            default:
                ClearPendingRemoteClipboard();
                AppendEvent("[ WARN ] " + label + " NOT APPLIED (INVALID)");
                break;
        }
    }

    /// <summary>この PC で新しくコピーした時、相手から届いて適用待ちの内容を破棄する (ローカルの新しい内容を上書きしない)。</summary>
    private void DropPendingRemoteClipboard()
    {
        P2PClipboardData? data = _pendingRemoteClipboard;
        if (data == null)
        {
            return;
        }

        ClearPendingRemoteClipboard();
        AppendEvent("[ INFO ] " + FormatRemoteClipboardLabel(data) + " dropped (newer local copy)");
    }

    private ClipboardApplyResult TryApplyRemoteClipboard(P2PClipboardData data)
    {
        return data.Kind switch
        {
            P2PClipboardKind.Text when data.Text != null => _hookWatcher.ApplyRemoteText(data.Text),
            P2PClipboardKind.Image when data.PngBytes != null => _hookWatcher.ApplyRemoteImagePng(data.PngBytes),
            _ => ClipboardApplyResult.Invalid,
        };
    }

    private void RememberAppliedClipboard(byte[] hash)
    {
        _lastAppliedClipboardHash = hash;
        _lastAppliedClipboardSequence = NativeMethods.GetClipboardSequenceNumber();
    }

    private void StartClipboardApplyRetry()
    {
        // 新しい内容に置き換えた時も、次の再試行は間隔を空けてから行う。
        TickScheduler.Schedule(
            ClipboardApplyRetryTimerId,
            ClipboardApplyRetryInterval,
            () => OnClipboardApplyRetryTick(null, EventArgs.Empty),
            repeating: true,
            pauseOnSuspend: true);
    }

    private void ClearPendingRemoteClipboard()
    {
        _pendingRemoteClipboard = null;
        _pendingRemoteClipboardHash = null;
        _pendingRemoteClipboardRetries = 0;
        TickScheduler.Cancel(ClipboardApplyRetryTimerId);
    }

    /// <summary>適用待ちを破棄して再試行のタイマーを止める (適用成功時、ウィンドウ終了時)。</summary>
    private void StopClipboardApplyRetry()
    {
        ClearPendingRemoteClipboard();
    }

    /// <summary>
    /// Full の NETWORK 欄 / ThreeRingHud の [ クリップボードを送信 ] の初期表示。押せるのは接続中だけ (OnLinkStateChanged で切り替え)。
    /// ショートカット キーを登録できていれば、ボタンの横に表示する。
    /// </summary>
    private void ApplyClipboardShareAvailability()
    {
        bool connected = _p2p.State == P2PConnectionState.Connected;
        ClipboardShareButton.IsEnabled = connected;
        HudClipboardButton.IsEnabled = connected;
        ClipboardShareRow.Visibility = IsClipboardShareEnabled ? Visibility.Visible : Visibility.Collapsed;
        HudClipboardButton.Visibility = ClipboardShareRow.Visibility;
    }

    /// <summary>設定画面の保存時に、クリップボード共有の ON / OFF を再起動なしで反映する。</summary>
    private void ApplyClipboardShareSettingsRuntime()
    {
        bool enabled = IsClipboardShareEnabled;
        _p2p.ClipboardShareEnabled = enabled;
        _hookWatcher.ClipboardShareEnabled = enabled;
        ApplyClipboardShareAvailability();
        if (enabled)
        {
            InstallClipboardHotkey();
        }
        else
        {
            RemoveClipboardHotkey();
            ClipboardHotkeyText.Text = "";
        }
    }

    // ==================================================================
    // オンデマンド送信: ボタン / ショートカット キーを押した時だけ、今のクリップボードを 1 回送る
    // ==================================================================

    /// <summary>RegisterHotKey の ID (このウィンドウの中で一意)。</summary>
    private const int ClipboardHotkeyId = 0x1210;
    private bool _clipboardHotkeyRegistered;
    private bool _clipboardHotkeyHookAdded;
    private bool _clipboardSending;

    private async void ClipboardSendButton_Click(object sender, RoutedEventArgs e)
    {
        await SendClipboardNowAsync("BUTTON");
    }

    /// <summary>
    /// 今のクリップボードを接続中の相手へ送る。テキスト / 画像は相手のクリップボードへ、ファイル (エクスプローラーでコピーした項目) は
    /// THROW DECK に装填してファイルとして送る。未接続・空・読めない時は理由を出して何もしない。
    /// </summary>
    private async Task SendClipboardNowAsync(string trigger)
    {
        if (!IsClipboardShareEnabled || _clipboardSending)
        {
            return;
        }

        if (_p2p.State != P2PConnectionState.Connected)
        {
            StatusBarText.Text = "[ WARN ] Clipboard not sent  -  connect to a peer first";
            AppendEvent("[ WARN ] CLIPBOARD SEND (" + trigger + "): not connected");
            return;
        }

        ClipboardSnapshot? snapshot = _hookWatcher.CaptureClipboardNow();
        if (snapshot == null)
        {
            AppendEvent("[ WARN ] CLIPBOARD SEND (" + trigger + "): clipboard is busy, try again");
            return;
        }

        _clipboardSending = true;
        try
        {
            string peer = _p2p.SessionPeerName ?? "-";
            switch (snapshot.Kind)
            {
                case ClipboardContentKind.Text when !string.IsNullOrEmpty(snapshot.Text):
                    bool textSent = await _p2p.SendClipboardTextAsync(snapshot.Text);
                    AppendEvent(textSent
                        ? "[ OK ] CLIPBOARD TEXT -> " + peer + " (" + snapshot.Text.Length.ToString(CultureInfo.InvariantCulture) + " chars, " + trigger + ")"
                        : "[ FAIL ] CLIPBOARD TEXT not sent (too large or link lost)");
                    StatusBarText.Text = textSent ? "[ OK ] Clipboard text sent to " + peer : "[ FAIL ] Clipboard text not sent (see EVENTS)";
                    break;
                case ClipboardContentKind.Image when snapshot.PngBytes is { Length: > 0 } png:
                    bool imageSent = await _p2p.SendClipboardImageAsync(png);
                    AppendEvent(imageSent
                        ? "[ OK ] CLIPBOARD IMAGE -> " + peer + " (" + P2PNetworkEngine.FormatBytes(png.Length) + ", " + trigger + ")"
                        : "[ FAIL ] CLIPBOARD IMAGE not sent (too large or link lost)");
                    StatusBarText.Text = imageSent ? "[ OK ] Clipboard image sent to " + peer : "[ FAIL ] Clipboard image not sent (see EVENTS)";
                    break;
                case ClipboardContentKind.FileDrop when snapshot.FilePaths is { Length: > 0 } files:
                    if (LoadDeckItems(files, "CLIPBOARD"))
                    {
                        await ThrowDeckAsync("CLIPBOARD");
                    }

                    break;
                default:
                    AppendEvent("[ INFO ] CLIPBOARD SEND (" + trigger + "): nothing to send (no text / image / files)");
                    StatusBarText.Text = "[ INFO ] Clipboard is empty (copy text, an image or files first)";
                    break;
            }
        }
        finally
        {
            _clipboardSending = false;
        }
    }

    /// <summary>clipboard.send_hotkey を RegisterHotKey で登録する (WM_HOTKEY が届くだけで、キー入力の監視はしない)。</summary>
    private void InstallClipboardHotkey()
    {
        RemoveClipboardHotkey();
        string setting = _settings.Clipboard.SendHotkey ?? "";
        if (!IsClipboardShareEnabled || setting.Trim().Length == 0)
        {
            ClipboardHotkeyText.Text = "";
            return;
        }

        if (!TryParseHotkey(setting, out uint modifiers, out uint key))
        {
            AppendEvent("[ WARN ] CLIPBOARD hotkey invalid: " + setting);
            ClipboardHotkeyText.Text = "";
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        HwndSource? source = hwnd == IntPtr.Zero ? null : HwndSource.FromHwnd(hwnd);
        if (source == null)
        {
            return;
        }

        if (!_clipboardHotkeyHookAdded)
        {
            source.AddHook(ClipboardHotkeyWndProc);
            _clipboardHotkeyHookAdded = true;
        }
        _clipboardHotkeyRegistered = NativeMethods.RegisterHotKey(hwnd, ClipboardHotkeyId, modifiers | NativeMethods.MOD_NOREPEAT, key);
        if (_clipboardHotkeyRegistered)
        {
            ClipboardHotkeyText.Text = setting;
            HudClipboardButton.ToolTip = "今のクリップボード (テキスト / 画像) を接続中の相手へ送る (" + setting + ")";
            AppendEvent("[ OK ] CLIPBOARD hotkey " + setting);
        }
        else
        {
            // 他のアプリが同じキーを使っている。ボタンからは送れる。
            ClipboardHotkeyText.Text = "";
            AppendEvent("[ WARN ] CLIPBOARD hotkey " + setting + " is used by another app (error " + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")");
        }
    }

    private void RemoveClipboardHotkey()
    {
        if (!_clipboardHotkeyRegistered)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(hwnd, ClipboardHotkeyId);
        }

        _clipboardHotkeyRegistered = false;
    }

    private IntPtr ClipboardHotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt64() == ClipboardHotkeyId)
        {
            handled = true;
            if (SettingsToggleHotkeyBox.IsKeyboardFocused)
            {
                // 設定画面でアプリ呼び出しキーを入力中: 送信せず、押したキー (登録済みの送信キー) を入力として受け取る。
                _settingsToggleHotkey = (_settings.Clipboard.SendHotkey ?? "").Trim();
                UpdateSettingsToggleHotkeyText();
            }
            else
            {
                _ = SendClipboardNowAsync("HOTKEY");
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>"Ctrl+Alt+Shift+C" 形式を RegisterHotKey の修飾キーと仮想キーへ変換する (英字 / 数字 / F1 - F24)。</summary>
    private static bool TryParseHotkey(string text, out uint modifiers, out uint key)
    {
        modifiers = 0;
        key = 0;
        string[] parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.MOD_CONTROL;
            }
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.MOD_ALT;
            }
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.MOD_SHIFT;
            }
            else if (part.Equals("Win", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.MOD_WIN;
            }
            else if (i == parts.Length - 1 && key == 0)
            {
                if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0]))
                {
                    key = char.ToUpperInvariant(part[0]);
                }
                else if (part.Length is 2 or 3 && (part[0] == 'F' || part[0] == 'f') &&
                         int.TryParse(part.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int function) &&
                         function is >= 1 and <= 24)
                {
                    key = (uint)(0x70 + function - 1);
                }
                else
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        // 修飾キーなしの単独キーはシステム全体の通常の入力を奪うため受け付けない。
        return key != 0 && modifiers != 0;
    }

    private static string FormatRemoteClipboardLabel(P2PClipboardData data)
    {
        return (data.Kind == P2PClipboardKind.Image ? "CLIPBOARD IMAGE <- " : "CLIPBOARD TEXT <- ") + data.PeerName;
    }

    /// <summary>種類 + 内容の SHA-256 (テキストは UTF-16、ファイル一覧は各パスを NUL 区切り)。</summary>
    private static byte[] ComputeClipboardHash(byte tag, string? text, byte[]? pngBytes, string[]? filePaths)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(new[] { tag });
        if (text != null)
        {
            hash.AppendData(MemoryMarshal.AsBytes(text.AsSpan()));
        }

        if (pngBytes != null)
        {
            hash.AppendData(pngBytes);
        }

        if (filePaths != null)
        {
            ReadOnlySpan<byte> separator = stackalloc byte[2];
            for (int i = 0; i < filePaths.Length; i++)
            {
                hash.AppendData(MemoryMarshal.AsBytes(filePaths[i].AsSpan()));
                hash.AppendData(separator);
            }
        }

        return hash.GetHashAndReset();
    }
}
