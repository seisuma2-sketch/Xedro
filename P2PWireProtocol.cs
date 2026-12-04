using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace _1210M14R10;

/// <summary>
/// P2P の電文 (TCP 50055 の制御行 / Bluetooth RFCOMM の JSON ヘッダーと応答行 / WFD_READY / HotSync のマニフェスト) の
/// 解析・組み立て・検証 (2026-11-18 P2PNetworkEngine から分離、ステップ 4)。
/// 状態 (セッション / ソケット / 無線) を持たず、文字列とバイト列だけを扱う純粋な処理に限る。電文の形式と値は分離前と同じ。
/// </summary>
internal static class P2PWireProtocol
{
    /// <summary>RFCOMM の JSON ヘッダーの App (他アプリの同じ形式の接続を断るための識別子)。</summary>
    public const string RfcommAppId = "1210M14R10";
    /// <summary>RFCOMM の最初の要求 (鍵交換とセッション トークンを含み、封じない唯一の種類)。</summary>
    public const string RfcommTypeConnectReq = "CONNECT_REQ";
    /// <summary>V-07: 封じたヘッダーの AAD (用途)。</summary>
    public const string RfcommSealHeaderPurpose = "HDR";
    /// <summary>受信側が本体の受け取りを始める合図 (最初から)。</summary>
    public const string RfcommReplyReady = "READY";
    /// <summary>受信側が本体の受け取りを始める合図 (途中から: "READY:&lt;受信済みバイト数&gt;")。</summary>
    public const string RfcommReadyOffsetPrefix = "READY:";

    /// <summary>PC 名の最大文字数 (受け取った名前はこれで切り詰める)。</summary>
    public const int MaxPeerNameLength = 64;
    /// <summary>BLE の切り詰め名を前方一致で同一視する最短の長さ (UTF-8 のバイト数)。</summary>
    public const int MinNamePrefixLength = 8;
    /// <summary>HotSync で受け取るファイルの上限 (16 MiB)。</summary>
    public const long MaxHotSyncFileBytes = 16L * 1024 * 1024;

    /// <summary>HotSync の対象ファイル (この一覧に無い名前は受け取らない)。</summary>
    private static readonly string[] s_hotSyncFiles = { "settings.json" };

    /// <summary>HotSync の対象ファイルの一覧 (読み取り専用)。</summary>
    public static IReadOnlyList<string> HotSyncFiles => s_hotSyncFiles;

    // ------------------------------------------------------------------
    // 名前
    // ------------------------------------------------------------------

    /// <summary>UTF-8 バイト列を文字境界で limit バイト以内に収める長さ。</summary>
    public static int GetTruncatedNameLength(byte[] utf8, int limit)
    {
        int length = Math.Min(utf8.Length, limit);
        while (length > 0 && length < utf8.Length && (utf8[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return length;
    }

    /// <summary>受け取った PC 名から制御文字と区切り記号 (':' / '|') を除き、MaxPeerNameLength 文字までにして前後の空白を除く。</summary>
    public static string SanitizePeerName(ReadOnlySpan<char> raw)
    {
        var builder = new StringBuilder(Math.Min(raw.Length, MaxPeerNameLength));
        foreach (char c in raw)
        {
            if (char.IsControl(c) || c == ':' || c == '|')
            {
                continue;
            }

            builder.Append(c);
            if (builder.Length == MaxPeerNameLength)
            {
                break;
            }
        }

        return builder.ToString().Trim();
    }

    /// <summary>Wi-Fi Direct の名前として送受信する文字列 (制御文字・区切り記号・引用符を除去)。</summary>
    public static string SanitizeWiFiDirectName(string raw)
    {
        string name = SanitizePeerName(raw.AsSpan());
        return name.Replace("\"", "", StringComparison.Ordinal);
    }

    /// <summary>PC 名の一致判定。BLE 由来の名前は 12 バイトに切り詰められている場合があるため、短い側が UTF-8 で 8 バイト以上の時だけ前方一致も許可する。</summary>
    public static bool NamesMatch(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // BLE で 12 バイトに切り詰められた名前 (例: VAIO_WATERFA) を完全名 (VAIO_WATERFALL) と同一視する前方一致 (大文字小文字無視)。
        string shorter = a.Length <= b.Length ? a : b;
        string longer = a.Length <= b.Length ? b : a;
        return Encoding.UTF8.GetByteCount(shorter) >= MinNamePrefixLength &&
               longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // TCP 50055 の制御行
    // ------------------------------------------------------------------

    /// <summary>
    /// 応答行から理由を取り出す: line が command で始まれば、その後ろ (先頭の ':' を除く。空なら "NO_REASON")。
    /// 始まらなければ line をそのまま返す。
    /// </summary>
    public static string StripCommand(string line, string command)
    {
        if (line.StartsWith(command, StringComparison.Ordinal))
        {
            string rest = line.Substring(command.Length).TrimStart(':');
            return rest.Length == 0 ? "NO_REASON" : rest;
        }

        return line;
    }

    /// <summary>
    /// FILE_START の本体を解析する: 通常は "&lt;名前&gt;:&lt;大きさ&gt;"、HotSync は "&lt;名前&gt;:&lt;大きさ&gt;:&lt;最終更新の Ticks (UTC)&gt;"。
    /// 通常のファイル名は P2PFileReceiver.SanitizeFileName で単一の安全な名前にする。HotSync は対象一覧の名前
    /// (正規の大文字小文字) で、MaxHotSyncFileBytes 以下の時だけ受け付ける。形が違えば false。
    /// </summary>
    public static bool TryParseOffer(string payload, bool hotSync, out string name, out long size, out DateTime lastWriteUtc)
    {
        name = "";
        size = 0;
        lastWriteUtc = DateTime.MinValue;
        string rest = payload;
        if (hotSync)
        {
            int tickSeparator = rest.LastIndexOf(':');
            if (tickSeparator <= 0 ||
                !long.TryParse(rest.AsSpan(tickSeparator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
                ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            {
                return false;
            }

            lastWriteUtc = new DateTime(ticks, DateTimeKind.Utc);
            rest = rest.Substring(0, tickSeparator);
        }

        int sizeSeparator = rest.LastIndexOf(':');
        if (sizeSeparator <= 0 ||
            !long.TryParse(rest.AsSpan(sizeSeparator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out size))
        {
            return false;
        }

        string rawName = rest.Substring(0, sizeSeparator);
        if (hotSync)
        {
            if (!TryGetHotSyncFileName(rawName, out string canonical) || size > MaxHotSyncFileBytes)
            {
                return false;
            }

            name = canonical;
            return true;
        }

        name = P2PFileReceiver.SanitizeFileName(rawName);
        return name.Length > 0;
    }

    /// <summary>
    /// FILE_RESUME のオファー行 ("&lt;transferId&gt;:&lt;streams&gt;:&lt;size&gt;:&lt;sha256&gt;:&lt;wireName&gt;") を組み立てる。
    /// </summary>
    public static string FormatFileResumeOffer(string transferId, int streams, long size, string sha256Hex, string wireName)
    {
        return transferId + ":" +
               streams.ToString(CultureInfo.InvariantCulture) + ":" +
               size.ToString(CultureInfo.InvariantCulture) + ":" +
               sha256Hex + ":" +
               wireName;
    }

    /// <summary>
    /// FILE_RESUME のオファー行を解析する。
    /// </summary>
    public static bool TryParseFileResumeOffer(
        string payload,
        out string transferId,
        out int streams,
        out long size,
        out string sha256Hex,
        out string name)
    {
        transferId = "";
        streams = 1;
        size = 0;
        sha256Hex = "";
        name = "";

        string[] parts = payload.Split(':', 5);
        if (parts.Length != 5)
        {
            return false;
        }

        if (!IsValidTransferId(parts[0]) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out streams) ||
            streams is < 1 or > 8 ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out size) ||
            size < 0 ||
            parts[3].Length != P2PFileReceiver.Sha256Length * 2 ||
            !IsHex(parts[3]))
        {
            return false;
        }

        transferId = parts[0].ToUpperInvariant();
        sha256Hex = parts[3].ToUpperInvariant();
        name = P2PFileReceiver.SanitizeFileName(parts[4]);
        return name.Length > 0;
    }

    /// <summary>FILE_ACK_RESUME の応答 ("&lt;resumeOffset&gt;:&lt;acceptedStreams&gt;") を組み立てる。</summary>
    public static string FormatFileResumeAck(long resumeOffset, int acceptedStreams)
    {
        return resumeOffset.ToString(CultureInfo.InvariantCulture) + ":" +
               acceptedStreams.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>FILE_ACK_RESUME の応答を解析する。</summary>
    public static bool TryParseFileResumeAck(string payload, long maxSize, out long resumeOffset, out int acceptedStreams)
    {
        resumeOffset = 0;
        acceptedStreams = 0;
        string[] parts = payload.Split(':');
        if (parts.Length != 2 ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out resumeOffset) ||
            resumeOffset < 0 ||
            resumeOffset > maxSize ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out acceptedStreams) ||
            acceptedStreams is < 0 or > 8)
        {
            return false;
        }

        return (resumeOffset == maxSize && acceptedStreams == 0) || (resumeOffset < maxSize && acceptedStreams >= 1);
    }

    // ------------------------------------------------------------------
    // HotSync のマニフェスト ("名前|SHA-256|Ticks|大きさ" を ';' でつなぐ)
    // ------------------------------------------------------------------

    /// <summary>HotSync のマニフェストを組み立てる。</summary>
    public static string FormatManifest(HotSyncEntry[] entries)
    {
        var builder = new StringBuilder(256);
        for (int i = 0; i < entries.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(';');
            }

            HotSyncEntry entry = entries[i];
            builder.Append(entry.FileName).Append('|')
                   .Append(entry.Sha256).Append('|')
                   .Append(entry.LastWriteUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('|')
                   .Append(entry.Size.ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>
    /// HotSync のマニフェストを解析する。対象一覧に無い名前 / 重複 / SHA-256 が 64 桁の 16 進数でない / 数値が読めない項目は捨てる。
    /// 項目数は対象一覧の数まで。
    /// </summary>
    public static HotSyncEntry[] ParseManifest(string payload)
    {
        var entries = new List<HotSyncEntry>(s_hotSyncFiles.Length);
        foreach (string item in payload.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entries.Count >= s_hotSyncFiles.Length)
            {
                break;
            }

            string[] fields = item.Split('|');
            if (fields.Length != 4 ||
                !TryGetHotSyncFileName(fields[0], out string fileName) ||
                FindEntry(entries, fileName) != null ||
                fields[1].Length != P2PFileReceiver.Sha256Length * 2 ||
                !IsHex(fields[1]) ||
                !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
                ticks > DateTime.MaxValue.Ticks ||
                !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                continue;
            }

            entries.Add(new HotSyncEntry(fileName, fields[1].ToUpperInvariant(), new DateTime(ticks, DateTimeKind.Utc), size));
        }

        return entries.ToArray();
    }

    /// <summary>名前 (大文字小文字無視) が一致する項目。無ければ null。</summary>
    public static HotSyncEntry? FindEntry(IReadOnlyList<HotSyncEntry> entries, string fileName)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].FileName, fileName, StringComparison.OrdinalIgnoreCase))
            {
                return entries[i];
            }
        }

        return null;
    }

    /// <summary>HotSync の対象一覧にある名前なら、一覧の正規の表記を返す。</summary>
    public static bool TryGetHotSyncFileName(string name, out string canonical)
    {
        foreach (string candidate in s_hotSyncFiles)
        {
            if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
            {
                canonical = candidate;
                return true;
            }
        }

        canonical = "";
        return false;
    }

    /// <summary>すべて ASCII の 16 進数字か (空文字列は true)。</summary>
    public static bool IsHex(string value)
    {
        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    // ------------------------------------------------------------------
    // Bluetooth RFCOMM
    // ------------------------------------------------------------------

    /// <summary>TransferId は 32 桁の 16 進 (Guid "N" 形式) だけを受け付ける。</summary>
    public static bool IsValidTransferId(string? transferId)
    {
        if (transferId == null || transferId.Length != 32)
        {
            return false;
        }

        for (int i = 0; i < transferId.Length; i++)
        {
            if (!char.IsAsciiHexDigit(transferId[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>"READY" なら 0、"READY:&lt;n&gt;" (0 以上 size 以下) なら n。それ以外は -1。</summary>
    public static long ParseReadyOffset(string? line, long size)
    {
        if (line == null)
        {
            return -1;
        }

        if (line == RfcommReplyReady)
        {
            return 0;
        }

        if (line.StartsWith(RfcommReadyOffsetPrefix, StringComparison.Ordinal) &&
            long.TryParse(line.AsSpan(RfcommReadyOffsetPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long offset) &&
            offset >= 0 && offset <= size)
        {
            return offset;
        }

        return -1;
    }

    /// <summary>
    /// RFCOMM の要求のヘッダー (JSON 1 行) を組み立てる。sessionToken はそのまま入れ (CONNECT_REQ では要求側が作った値、それ以外は
    /// 今のセッションの値を呼び出し側が渡す)、keyExchange は CONNECT_REQ だけに入れる。
    /// V-07: CONNECT_REQ 以外で sealer (RFCOMM の暗号) があれば、ヘッダー全体を封じて Sealed に入れ、外側には App / SenderName / Type だけを
    /// 平文で残す (トークン / IPv4 / ファイル名を平文で流さない)。
    /// </summary>
    public static string BuildRfcommHeaderLine(string senderName, string type, string? fileName, long totalBytes, string? transferId,
        string? sessionToken, string? upgradeToken, string? upgradeAddress, string? keyExchange, E2ee.RfcommCipher? sealer,
        string? sha256 = null, bool encryptedBody = false, bool sasSupported = false,
        string? identityPublicKey = null, string? identitySignature = null)
    {
        bool connectRequest = type == RfcommTypeConnectReq;
        var header = new RfcommHeader
        {
            App = RfcommAppId,
            SenderName = senderName,
            Type = type,
            FileName = fileName,
            TotalBytes = totalBytes,
            TransferId = transferId,
            SessionToken = sessionToken,
            UpgradeToken = upgradeToken,
            UpgradeAddress = upgradeAddress,
            KeyExchange = connectRequest ? keyExchange : null,
            Sha256 = sha256,
            EncryptedBody = encryptedBody ? true : null,
            SasSupported = connectRequest && sasSupported ? true : null,
            IdentityPublicKey = connectRequest ? identityPublicKey : null,
            IdentitySignature = connectRequest ? identitySignature : null,
        };
        if (!connectRequest && sealer != null)
        {
            string inner = JsonSerializer.Serialize(header, RfcommJsonContext.Default.RfcommHeader);
            header = new RfcommHeader
            {
                App = RfcommAppId,
                SenderName = senderName,
                Type = type,
                Sealed = sealer.SealText(RfcommSealHeaderPurpose, inner),
            };
        }

        return JsonSerializer.Serialize(header, RfcommJsonContext.Default.RfcommHeader);
    }

    /// <summary>
    /// 受け取った RFCOMM のヘッダー行を読む。JSON として読めない / 送り手の名前が (サニタイズ後に) 空 / TotalBytes が負なら null。
    /// sender はサニタイズ後の送り手の名前 (null の時は空)。App の照合は呼び出し側で行う (ログに送り手を残すため)。
    /// </summary>
    public static RfcommHeader? ParseRfcommHeader(string line, out string sender)
    {
        RfcommHeader? header;
        try
        {
            header = JsonSerializer.Deserialize(line, RfcommJsonContext.Default.RfcommHeader);
        }
        catch (JsonException)
        {
            header = null;
        }

        sender = header != null ? SanitizePeerName((header.SenderName ?? "").AsSpan()) : "";
        return header == null || sender.Length == 0 || header.TotalBytes < 0 ? null : header;
    }

    /// <summary>ヘッダーの App が 1210M14R10 か (大文字小文字を区別する)。</summary>
    public static bool IsOwnApp(RfcommHeader header) => string.Equals(header.App, RfcommAppId, StringComparison.Ordinal);

    /// <summary>
    /// V-07: 受け取ったヘッダー (CONNECT_REQ 以外) を開く。cipher は今のセッションの相手 (同じ名前) の RFCOMM の暗号。
    /// cipher があれば Sealed を開いて中のヘッダーを返す (封じていない / 開けない / 外側と中身の App・Type・送り手が違う /
    /// 中身がさらに封じてある / TotalBytes が負 なら null と理由)。cipher が無い (旧版の相手 / セッションの外) なら、
    /// 封じていないヘッダーはそのまま返し、Sealed 付きは断る。
    /// </summary>
    public static RfcommHeader? OpenRfcommHeader(RfcommHeader header, string sender, E2ee.RfcommCipher? cipher, out string failure)
    {
        if (cipher == null)
        {
            failure = "sealed header without an encrypted RFCOMM session";
            return header.Sealed == null ? header : null;
        }

        if (header.Sealed == null)
        {
            failure = "unsealed header from an encrypted RFCOMM peer";
            return null;
        }

        RfcommHeader? inner;
        try
        {
            inner = JsonSerializer.Deserialize(cipher.OpenText(RfcommSealHeaderPurpose, header.Sealed), RfcommJsonContext.Default.RfcommHeader);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            failure = ex.Message;
            return null;
        }

        if (inner == null ||
            inner.Sealed != null ||
            !string.Equals(inner.Type, header.Type, StringComparison.Ordinal) ||
            !string.Equals(inner.App, header.App, StringComparison.Ordinal) ||
            !string.Equals(SanitizePeerName((inner.SenderName ?? "").AsSpan()), sender, StringComparison.Ordinal) ||
            inner.TotalBytes < 0)
        {
            failure = "sealed header does not match the outer header";
            return null;
        }

        failure = "";
        return inner;
    }

    // ------------------------------------------------------------------
    // Wi-Fi Direct (WFD_READY:<SSID>:<Passphrase>:<BTアドレス>:<IPv4>:<名前>|<名前>)
    // ------------------------------------------------------------------

    /// <summary>WFD_READY の本体を解析する。SSID も名前も無い場合は null。</summary>
    public static WfdReadyInfo? ParseWfdReady(string payload)
    {
        string[] parts = payload.Split(':', 5);
        if (parts.Length != 5)
        {
            return null;
        }

        string ssid = SanitizeWiFiDirectName(parts[0]);
        string passphrase = parts[1].Trim();
        ulong address = 0;
        if (parts[2].Length > 0 && !ulong.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address))
        {
            address = 0;
        }

        IPAddress? groupOwner = null;
        if (IPAddress.TryParse(parts[3], out IPAddress? parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            groupOwner = parsed;
        }

        var names = new List<string>(2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in parts[4].Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string name = SanitizeWiFiDirectName(raw);
            if (name.Length > 0 && seen.Add(name))
            {
                names.Add(name);
            }
        }

        var candidates = new List<string>(names);
        if (ssid.Length > 0 && seen.Add(ssid))
        {
            candidates.Add(ssid);
        }

        return candidates.Count == 0 ? null : new WfdReadyInfo(ssid, passphrase, address, groupOwner, names.ToArray(), candidates.ToArray());
    }
}

/// <summary>承認側から受け取った Wi-Fi Direct の情報。CandidateNames は接続先として照合する名前 (PC 名 + SSID)。</summary>
internal sealed record WfdReadyInfo(string Ssid, string Passphrase, ulong BluetoothAddress, IPAddress? GroupOwnerAddress, string[] Names, string[] CandidateNames);

/// <summary>RFCOMM の 1 行目に送る JSON ヘッダー。</summary>
internal sealed class RfcommHeader
{
    /// <summary>送信元アプリの識別子 (常に "1210M14R10")。同じヘッダー形式を使う他アプリの接続を受け付けないために照合する。</summary>
    public string? App { get; set; }
    public string SenderName { get; set; } = "";
    public string Type { get; set; } = "";
    public string? FileName { get; set; }
    public long TotalBytes { get; set; }
    /// <summary>
    /// FILE / IMAGE (ファイル): 送信 1 件ごとの識別子 (32 桁 16 進)。途中で切れた送信を再試行する時に同じ値を送り、
    /// 受信側は承認を繰り返さずに受信済みの位置から再開する ("READY:&lt;受信済みバイト数&gt;")。旧版は送らない / 無視する。
    /// </summary>
    public string? TransferId { get; set; }
    /// <summary>
    /// RFCOMM セッション トークン (32 桁の 16 進数。V-02)。CONNECT_REQ では要求側が作った値を入れ、承認後の要求 (FILE / IMAGE / TEXT /
    /// LAN_REQ / WFD_REQ / WFD_LISTEN_REQ / WFD_FW_QUERY / DISCONNECT) では両端で共有した値を入れる。旧版は送らない / 無視する。
    /// </summary>
    public string? SessionToken { get; set; }
    /// <summary>LAN_REQ / WFD_REQ / WFD_LISTEN_REQ の昇格トークン (32 桁の 16 進数。V-03)。TCP 50055 の CONNECT_REQ の HMAC の鍵。</summary>
    public string? UpgradeToken { get; set; }
    /// <summary>LAN_REQ の送り手の LAN の IPv4 (V-03)。受付側は TCP 50055 の接続元がこのアドレスと完全一致することを必須にする。</summary>
    public string? UpgradeAddress { get; set; }
    /// <summary>V-07: CONNECT_REQ の鍵交換の行 ("E2EE1:&lt;公開鍵&gt;:&lt;乱数&gt;")。旧版は送らない / 無視する。</summary>
    public string? KeyExchange { get; set; }
    /// <summary>FILE / IMAGE 本体の SHA-256 (64 桁 16 進)。受信完了後の完全性検証に使う。</summary>
    public string? Sha256 { get; set; }
    /// <summary>FILE / IMAGE 本体が RfcommFileCipher で暗号化されているか。</summary>
    public bool? EncryptedBody { get; set; }
    /// <summary>CONNECT_REQ の要求側が承認前の SAS_HELLO 行の受け取りに対応しているか。</summary>
    public bool? SasSupported { get; set; }
    /// <summary>CONNECT_REQ の要求側の長期識別公開鍵 (ECDSA P-256 SubjectPublicKeyInfo Base64)。</summary>
    public string? IdentityPublicKey { get; set; }
    /// <summary>CONNECT_REQ の KeyExchange に対する長期秘密鍵の ECDSA 署名 (Base64)。</summary>
    public string? IdentitySignature { get; set; }
    /// <summary>V-07: RFCOMM の鍵交換を済ませたセッションの要求で、ヘッダー全体を封じた値 (Base64)。外側は App / SenderName / Type だけ。</summary>
    public string? Sealed { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RfcommHeader))]
internal sealed partial class RfcommJsonContext : JsonSerializerContext
{
}
