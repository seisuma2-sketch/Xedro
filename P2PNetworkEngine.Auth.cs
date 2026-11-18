using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// RFCOMM のなりすまし防止 (V-02) と、TCP 50055 への昇格のチャネル束縛 (V-01 / V-03)。2026-11-09 セキュリティ修正。
/// - RFCOMM セッション トークン: CONNECT_REQ の要求側が 128 ビットの乱数 (32 桁の 16 進数) を作ってヘッダーの SessionToken に入れ、
///   承認側は対応していれば "APPROVED:TOKEN" で答えて両端のセッションに保存する。以後の RFCOMM の要求 (FILE / IMAGE / TEXT /
///   LAN_REQ / WFD_REQ / WFD_LISTEN_REQ / WFD_FW_QUERY / DISCONNECT) は SessionToken を付けて送り、受け取る側はセッションがトークンを
///   持っていれば FixedTimeEquals で照合する。加えて、ソケットの実際の接続元の Bluetooth アドレスがセッションの相手のアドレスと
///   一致することを必須にする (ヘッダーの SenderName の自己申告だけでは照合しない)。
/// - 昇格トークン: LAN_REQ / WFD_REQ / WFD_LISTEN_REQ を送る側 (TCP で接続する側) が 128 ビットの乱数を作ってヘッダーの UpgradeToken に入れ、
///   LAN_REQ では自分の LAN の IPv4 も UpgradeAddress に入れる。TCP 50055 の鍵交換 (E2EE) の後の CONNECT_REQ では、トークンそのものではなく
///   HMAC-SHA256 (鍵 = トークン、内容 = 用途 + 鍵交換のトランスクリプトのハッシュ + PC 名) を送り、受付側は同じ値を計算して照合する。
///   受付側も CONNECT_ACK に同じ方式の HMAC を付けて返す。トランスクリプトは両端の ECDH 公開鍵と乱数のハッシュのため、
///   TCP の途中に入った中間者 (両側と別々に鍵交換する) は、Bluetooth で共有したトークンを知らない限り正しい HMAC を作れない。
///   LAN では接続元の IPv4 が UpgradeAddress と一致すること、Wi-Fi Direct では Wi-Fi Direct のサブネットからの接続であることも必須にする。
///   条件に合わない接続は CONNECT_DENY で断り、受付中の状態 (LanUpgradePending / WfdUpgradePending / トークン) は壊さない。
/// </summary>
public sealed partial class P2PNetworkEngine
{
    /// <summary>昇格の照合に失敗した接続への応答 (受付中の状態は変えない)。</summary>
    private const string CmdConnectDeny = "CONNECT_DENY";
    /// <summary>セッション トークンに対応した承認側の応答 (旧版は "APPROVED" だけを返す)。</summary>
    private const string RfcommReplyApprovedToken = "APPROVED:TOKEN";
    private const int AuthTokenHexLength = 32;
    private const int UpgradeMacHexLength = 64;
    private static readonly byte[] s_upgradeRequestLabel = Encoding.ASCII.GetBytes("1210M14R10 UPGRADE REQ v1");
    private static readonly byte[] s_upgradeAckLabel = Encoding.ASCII.GetBytes("1210M14R10 UPGRADE ACK v1");

    /// <summary>128 ビットの暗号論的乱数のトークン (32 桁の 16 進数大文字)。</summary>
    private static string NewAuthToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(AuthTokenHexLength / 2));

    /// <summary>トークンの形 (32 桁の 16 進数) なら大文字にして返す。違えば null。</summary>
    private static string? NormalizeAuthToken(string? value)
    {
        if (value == null || value.Length != AuthTokenHexLength)
        {
            return null;
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return null;
            }
        }

        return value.ToUpperInvariant();
    }

    /// <summary>2 つのトークン / HMAC を一定時間で比較する (どちらかが null なら false)。</summary>
    private static bool SecretEquals(string? a, string? b)
    {
        if (a == null || b == null || a.Length != b.Length)
        {
            return false;
        }

        byte[] left = Encoding.ASCII.GetBytes(a.ToUpperInvariant());
        byte[] right = Encoding.ASCII.GetBytes(b.ToUpperInvariant());
        try
        {
            return CryptographicOperations.FixedTimeEquals(left, right);
        }
        finally
        {
            // D-01: 比較に使った秘密の写しを消す。
            CryptographicOperations.ZeroMemory(left);
            CryptographicOperations.ZeroMemory(right);
        }
    }

    /// <summary>昇格の HMAC-SHA256 (64 桁の 16 進数大文字): 鍵 = トークン、内容 = 用途 + 0 + 鍵交換のトランスクリプト + 0 + PC 名。</summary>
    private static string ComputeUpgradeMac(string token, byte[] transcript, byte[] label, string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] data = new byte[label.Length + 1 + transcript.Length + 1 + nameBytes.Length];
        Buffer.BlockCopy(label, 0, data, 0, label.Length);
        Buffer.BlockCopy(transcript, 0, data, label.Length + 1, transcript.Length);
        Buffer.BlockCopy(nameBytes, 0, data, label.Length + 1 + transcript.Length + 1, nameBytes.Length);
        byte[] key = Encoding.ASCII.GetBytes(token);
        byte[]? mac = null;
        try
        {
            mac = HMACSHA256.HashData(key, data);
            return Convert.ToHexString(mac);
        }
        finally
        {
            // D-01: 鍵 (トークンの写し) と HMAC の生の値を消す。
            CryptographicOperations.ZeroMemory(key);
            if (mac != null)
            {
                CryptographicOperations.ZeroMemory(mac);
            }
        }
    }

    /// <summary>
    /// RFCOMM の要求 (CONNECT_REQ 以外) の送り手を照合する (V-02)。今のセッションの相手と同じ名前を名乗る接続について、
    /// 接続元の Bluetooth アドレスがセッションの相手のアドレスと一致し、セッションがトークンを持っていればヘッダーのトークンも一致すること。
    /// 名前が今の相手と違う (または今セッションが無い) 接続は、各処理がそれぞれ断るためここでは通す。合わなければ false と理由。
    /// </summary>
    private bool VerifyRfcommCaller(string sender, ulong callerAddress, string? headerToken, out string reason)
    {
        lock (_sessionGate)
        {
            Session? session = _session;
            if (session == null || !P2PWireProtocol.NamesMatch(session.PeerName, sender))
            {
                reason = "";
                return true;
            }

            if (session.PeerBluetoothAddress != 0 && (callerAddress == 0 || callerAddress != session.PeerBluetoothAddress))
            {
                reason = "sender address mismatch (" + FormatBluetoothAddress(callerAddress) + " is not " + FormatBluetoothAddress(session.PeerBluetoothAddress) + ")";
                return false;
            }

            if (session.RfcommToken != null && !SecretEquals(session.RfcommToken, NormalizeAuthToken(headerToken)))
            {
                reason = "session token mismatch";
                return false;
            }
        }

        reason = "";
        return true;
    }

    /// <summary>今のセッションの RFCOMM セッション トークン (無ければ null)。RFCOMM の要求のヘッダーに付ける。</summary>
    private string? CurrentRfcommToken()
    {
        lock (_sessionGate)
        {
            return _session?.RfcommToken;
        }
    }

    /// <summary>この PC の LAN の IPv4 (LAN_REQ の UpgradeAddress に入れる。無ければ null)。</summary>
    private string? LocalLanAddressText()
    {
        uint value;
        lock (_nicGate)
        {
            value = _lanAddressValue;
        }

        return value != 0 ? FromUInt32(value).ToString() : null;
    }

    /// <summary>
    /// 要求側: 鍵交換を済ませた制御チャネルで、昇格トークンの HMAC 付きの CONNECT_REQ を送り、受付側の CONNECT_ACK の HMAC を確かめる。
    /// 成功すれば null、断られた / 照合できなければ理由。
    /// </summary>
    private async Task<string?> SendAuthenticatedConnectAsync(P2PControlChannel channel, string upgradeToken, CancellationToken token)
    {
        byte[]? transcript = channel.TranscriptHash;
        if (transcript == null)
        {
            return "control channel is not encrypted";
        }

        string mac = ComputeUpgradeMac(upgradeToken, transcript, s_upgradeRequestLabel, _machineName);
        await channel.WriteLineAsync(CmdConnectReq + _machineName + ":" + mac, token).ConfigureAwait(false);
        string? reply = await ReadLineWithTimeoutAsync(channel, HandshakeTimeout, token).ConfigureAwait(false);
        string ackPrefix = CmdConnectAck + ":";
        if (reply == null || !reply.StartsWith(ackPrefix, StringComparison.Ordinal))
        {
            return reply ?? "NO_REPLY";
        }

        string expected = ComputeUpgradeMac(upgradeToken, transcript, s_upgradeAckLabel, _machineName);
        if (!SecretEquals(reply.Substring(ackPrefix.Length), expected))
        {
            ReportDiagnostic("[ WARN ] E2EE upgrade: CONNECT_ACK is not authenticated by the upgrade token (possible man-in-the-middle), not using this TCP path");
            return "CONNECT_ACK not authenticated";
        }

        return null;
    }

    /// <summary>CONNECT_REQ の本体 (PC 名[:HMAC]) を PC 名と HMAC に分ける。HMAC が無い / 形が違えば mac は null。</summary>
    private static void ParseConnectRequest(string payload, out string rawName, out string? mac)
    {
        int colon = payload.LastIndexOf(':');
        if (colon > 0 && payload.Length - colon - 1 == UpgradeMacHexLength)
        {
            string candidate = payload.Substring(colon + 1);
            bool hex = true;
            foreach (char c in candidate)
            {
                hex &= char.IsAsciiHexDigit(c);
            }

            if (hex)
            {
                rawName = payload.Substring(0, colon);
                mac = candidate.ToUpperInvariant();
                return;
            }
        }

        rawName = payload;
        mac = null;
    }

    /// <summary>LAN_REQ の UpgradeAddress (相手の LAN の IPv4)。読めなければ null。</summary>
    private static IPAddress? ParseUpgradeAddress(string? text)
    {
        return text != null && IPAddress.TryParse(text, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetwork
            ? address
            : null;
    }
}
