using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// P2PNetworkEngine のクリップボード同期 (CLIPBOARD_SYNC) および
/// ワンアクション・ハンドオフ (HANDOFF: URL / テキスト瞬間送信) 担当部分。
/// </summary>
public sealed partial class P2PNetworkEngine
{
    // ==================================================================
    // クリップボード同期 (CLIPBOARD_SYNC)
    // ==================================================================

    private volatile bool _clipboardShareEnabled;

    /// <summary>クリップボード共有 (オンデマンド送受信) を有効にするか (既定 false)。設定画面の保存で即時反映する。</summary>
    public bool ClipboardShareEnabled
    {
        get => _clipboardShareEnabled;
        set => _clipboardShareEnabled = value;
    }

    /// <summary>
    /// テキストを相手 PC のクリップボードへ同期する。
    /// LAN: CLIPBOARD_SYNC:TEXT:&lt;Base64(UTF-8)&gt; / Bluetooth: RFCOMM の TEXT ヘッダー + UTF-8 本体。
    /// </summary>
    public Task<bool> SendClipboardTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!FeatureFlags.EnableClipboardShare || !_clipboardShareEnabled || text.Length == 0 || text.Length > MaxClipboardTextChars)
        {
            return Task.FromResult(false);
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        Session? session = GetConnectedSession();
        if (session != null && session.Link == P2PLinkKind.Bluetooth)
        {
            return SendRfcommBytesAsync(session, RfcommTypeText, utf8, cancellationToken);
        }

        string line = CmdClipboardSync + ClipboardKindText + ":" + Convert.ToBase64String(utf8);
        return SendSessionLineAsync(line, cancellationToken);
    }

    /// <summary>Bluetooth 接続中にクリップボード画像を Wi-Fi Direct へ自動昇格するサイズしきい値 (300 KB)。</summary>
    private const int ClipboardImageWiFiDirectThresholdBytes = 300 * 1024;

    /// <summary>
    /// PNG 画像を相手 PC のクリップボードへ同期する。
    /// LAN / Wi-Fi Direct: CLIPBOARD_SYNC:IMAGE:&lt;Base64(PNG)&gt; / Bluetooth: RFCOMM の IMAGE ヘッダー (FileName なし) + PNG 本体。
    /// Bluetooth 接続中かつ 300 KB 以上の画像は、自動で Wi-Fi Direct への昇格を試み、失敗時は Bluetooth へフォールバックする。
    /// </summary>
    public async Task<bool> SendClipboardImageAsync(byte[] pngBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (!FeatureFlags.EnableClipboardShare || !_clipboardShareEnabled || pngBytes.Length == 0 || pngBytes.Length > MaxClipboardImageBytes)
        {
            return false;
        }

        Session? session = GetConnectedSession();
        if (session != null &&
            session.Link == P2PLinkKind.Bluetooth &&
            pngBytes.Length >= ClipboardImageWiFiDirectThresholdBytes)
        {
            ReportDiagnostic($"[ INFO ] CLIPBOARD IMAGE ({pngBytes.Length / 1024} KB) over Bluetooth -> trying Wi-Fi Direct upgrade");
            await PrepareRouteForLargeTransferAsync(
                "CLIPBOARD_IMAGE",
                pngBytes.Length,
                cancellationToken,
                force: true,
                blockBluetoothFallback: false).ConfigureAwait(false);
            session = GetConnectedSession();
        }

        if (session != null && session.Link == P2PLinkKind.Bluetooth)
        {
            return await SendRfcommBytesAsync(session, RfcommTypeImage, pngBytes, cancellationToken).ConfigureAwait(false);
        }

        string line = CmdClipboardSync + ClipboardKindImage + ":" + Convert.ToBase64String(pngBytes);
        return await SendSessionLineAsync(line, cancellationToken).ConfigureAwait(false);
    }

    private void HandleClipboardLine(Session session, ReadOnlySpan<char> payload)
    {
        // クリップボード共有が OFF の間は、相手から届いても復号・適用せずに破棄する。
        if (!FeatureFlags.EnableClipboardShare || !_clipboardShareEnabled)
        {
            ReportDiagnostic($"[ INFO ] CLIPBOARD from {session.PeerName} dropped (clipboard share disabled)");
            return;
        }

        int separator = payload.IndexOf(':');
        if (separator <= 0)
        {
            return;
        }

        ReadOnlySpan<char> kind = payload.Slice(0, separator);
        string encoded = payload.Slice(separator + 1).ToString();
        byte[] data;
        try
        {
            data = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            ReportDiagnostic("[ WARN ] CLIPBOARD invalid payload");
            return;
        }

        if (kind.SequenceEqual(ClipboardKindText))
        {
            string text = Encoding.UTF8.GetString(data);
            if (text.Length is > 0 and <= MaxClipboardTextChars)
            {
                ClipboardReceived?.Invoke(new P2PClipboardData(session.PeerName, P2PClipboardKind.Text, text, null));
            }
        }
        else if (kind.SequenceEqual(ClipboardKindImage))
        {
            if (data.Length is > 0 and <= MaxClipboardImageBytes)
            {
                ClipboardReceived?.Invoke(new P2PClipboardData(session.PeerName, P2PClipboardKind.Image, null, data));
            }
        }
    }

    // ==================================================================
    // ワンアクション・ハンドオフ (HANDOFF: URL / テキスト瞬間送信)
    // ==================================================================

    /// <summary>
    /// URL または選択テキストを接続中の相手 PC へ瞬間送信する。
    /// クリップボード共有 (clipboard.enabled) とは独立して動作し、送信前に厳格な検証を行う。
    /// </summary>
    public Task<bool> SendHandoffAsync(P2PHandoffKind kind, string content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!HandoffValidator.TryClassify(content, out P2PHandoffKind validatedKind, out string normalized))
        {
            return Task.FromResult(false);
        }

        // URL 指定であっても安全検証を通過しなければ Text へ格下げする。
        P2PHandoffKind effectiveKind = kind == P2PHandoffKind.Url && validatedKind == P2PHandoffKind.Url
            ? P2PHandoffKind.Url
            : P2PHandoffKind.Text;

        byte[] utf8 = Encoding.UTF8.GetBytes(normalized);
        if (utf8.Length == 0 || utf8.Length > MaxClipboardTextBytes)
        {
            return Task.FromResult(false);
        }

        Session? session = GetConnectedSession();
        if (session == null)
        {
            return Task.FromResult(false);
        }

        if (session.Link == P2PLinkKind.Bluetooth)
        {
            string rfcommType = effectiveKind == P2PHandoffKind.Url ? RfcommTypeHandoffUrl : RfcommTypeHandoffText;
            return SendRfcommBytesAsync(session, rfcommType, utf8, cancellationToken);
        }

        string kindTag = effectiveKind == P2PHandoffKind.Url ? HandoffKindUrl : HandoffKindText;
        string line = CmdHandoff + kindTag + ":" + Convert.ToBase64String(utf8);
        return SendSessionLineAsync(line, cancellationToken);
    }

    private void HandleHandoffLine(Session session, ReadOnlySpan<char> payload)
    {
        int separator = payload.IndexOf(':');
        if (separator <= 0)
        {
            return;
        }

        ReadOnlySpan<char> kindSpan = payload.Slice(0, separator);
        string encoded = payload.Slice(separator + 1).ToString();
        byte[] data;
        try
        {
            data = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            ReportDiagnostic("[ WARN ] HANDOFF invalid payload");
            return;
        }

        if (data.Length == 0 || data.Length > MaxClipboardTextBytes)
        {
            return;
        }

        string text = Encoding.UTF8.GetString(data);
        bool requestedUrl = kindSpan.SequenceEqual(HandoffKindUrl);
        DispatchReceivedHandoff(session, requestedUrl, text);
    }

    /// <summary>受信したハンドオフ内容を再検証し、URL は安全な http/https のみ許可して通知する。</summary>
    private void DispatchReceivedHandoff(Session session, bool requestedUrl, string content)
    {
        if (string.IsNullOrWhiteSpace(content) || content.Length > HandoffValidator.MaxTextChars)
        {
            return;
        }

        P2PHandoffKind kind = requestedUrl && HandoffValidator.TryParseSafeHttpUrl(content, out Uri? uri) && uri != null
            ? P2PHandoffKind.Url
            : P2PHandoffKind.Text;
        string safeContent = kind == P2PHandoffKind.Url ? content.Trim() : content;
        ulong btAddress;
        lock (_sessionGate)
        {
            btAddress = session.PeerBluetoothAddress;
        }

        bool trusted = IsTrustedPeer(session.PeerName, btAddress);
        HandoffReceived?.Invoke(new P2PHandoffData(session.PeerName, kind, safeContent, trusted));
    }
}
