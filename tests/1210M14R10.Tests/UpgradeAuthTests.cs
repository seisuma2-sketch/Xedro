using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>
/// P2PNetworkEngine.Auth.cs: トークンの生成 / 形の検証、一定時間の比較、昇格の HMAC による TCP チャネルの束縛、CONNECT_REQ の解析。
/// 対象のメソッドは private static のため、本体を変えずにリフレクションで呼ぶ (InternalsVisibleTo では private に届かない)。
/// </summary>
public sealed class UpgradeAuthTests
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Func<string> s_newAuthToken = Bind<Func<string>>("NewAuthToken");
    private static readonly Func<string?, string?> s_normalizeAuthToken = Bind<Func<string?, string?>>("NormalizeAuthToken");
    private static readonly Func<string?, string?, bool> s_secretEquals = Bind<Func<string?, string?, bool>>("SecretEquals");
    private static readonly Func<string, byte[], byte[], string, string> s_computeUpgradeMac = Bind<Func<string, byte[], byte[], string, string>>("ComputeUpgradeMac");
    private static readonly Func<string?, IPAddress?> s_parseUpgradeAddress = Bind<Func<string?, IPAddress?>>("ParseUpgradeAddress");
    private static readonly MethodInfo s_parseConnectRequest = Method("ParseConnectRequest");
    private static readonly byte[] s_requestLabel = Field<byte[]>("s_upgradeRequestLabel");
    private static readonly byte[] s_ackLabel = Field<byte[]>("s_upgradeAckLabel");

    private static MethodInfo Method(string name)
    {
        MethodInfo? method = typeof(P2PNetworkEngine).GetMethod(name, PrivateStatic);
        Assert.NotNull(method);
        return method!;
    }

    private static T Bind<T>(string name) where T : Delegate => Method(name).CreateDelegate<T>();

    private static T Field<T>(string name)
    {
        FieldInfo? field = typeof(P2PNetworkEngine).GetField(name, PrivateStatic);
        Assert.NotNull(field);
        return (T)field!.GetValue(null)!;
    }

    private static (string RawName, string? Mac) ParseConnectRequest(string payload)
    {
        object?[] args = { payload, null, null };
        s_parseConnectRequest.Invoke(null, args);
        return ((string)args[1]!, (string?)args[2]);
    }

    /// <summary>E2ee の鍵交換を 1 回行い、両端のトランスクリプトのハッシュを返す。</summary>
    private static (byte[] Initiator, byte[] Responder) ExchangeTranscripts()
    {
        using E2ee.Hello initiator = E2ee.Hello.Create();
        using E2ee.Hello responder = E2ee.Hello.Create();
        using E2ee.ControlCipher a = E2ee.Derive(initiator, responder.PublicKey, responder.Nonce, initiator: true);
        using E2ee.ControlCipher b = E2ee.Derive(responder, initiator.PublicKey, initiator.Nonce, initiator: false);
        return (a.TranscriptHash, b.TranscriptHash);
    }

    // ---- トークン ----

    [Fact]
    public void NewAuthToken_Is32UppercaseHexAndUnique()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 64; i++)
        {
            string token = s_newAuthToken();
            Assert.Matches("^[0-9A-F]{32}$", token);
            Assert.True(seen.Add(token));
            Assert.Equal(token, s_normalizeAuthToken(token));
        }
    }

    [Fact]
    public void NormalizeAuthToken_UppercasesValidToken()
    {
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF", s_normalizeAuthToken("0123456789abcdef0123456789ABCdef"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789ABCDEF0123456789ABCDE")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0")]
    [InlineData("0123456789ABCDEF0123456789ABCDEG")]
    [InlineData("0123456789ABCDEF 123456789ABCDEF")]
    [InlineData("0123456789ABCDEF0123456789ABCD٠١")]
    [InlineData("０123456789ABCDEF0123456789ABCDEF")]
    public void NormalizeAuthToken_RejectsMalformedValues(string? value)
    {
        Assert.Null(s_normalizeAuthToken(value));
    }

    // ---- 一定時間の比較 ----

    [Fact]
    public void SecretEquals_MatchesEqualValuesIgnoringCase()
    {
        string token = s_newAuthToken();

        Assert.True(s_secretEquals(token, token));
        Assert.True(s_secretEquals(token, token.ToLowerInvariant()));
    }

    [Fact]
    public void SecretEquals_RejectsDifferencesAtAnyPosition()
    {
        string token = s_newAuthToken();
        for (int i = 0; i < token.Length; i++)
        {
            char[] chars = token.ToCharArray();
            chars[i] = chars[i] == '0' ? '1' : '0';
            Assert.False(s_secretEquals(token, new string(chars)));
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "00")]
    [InlineData("00", null)]
    [InlineData("00", "000")]
    [InlineData("", "0")]
    public void SecretEquals_RejectsNullOrDifferentLength(string? a, string? b)
    {
        Assert.False(s_secretEquals(a, b));
    }

    [Fact]
    public void SecretEquals_RejectsNullStoredTokenEvenForNullCandidate()
    {
        // セッションのトークンと照合する時、相手のトークンの形が不正なら NormalizeAuthToken が null を返す: null 同士は一致としない。
        Assert.False(s_secretEquals(null, s_normalizeAuthToken("not a token")));
    }

    // ---- 昇格の HMAC (チャネル束縛) ----

    [Fact]
    public void UpgradeMac_IsHmacSha256OverLabelTranscriptAndName()
    {
        string token = s_newAuthToken();
        byte[] transcript = RandomNumberGenerator.GetBytes(32);
        const string name = "VAIO-東京";

        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] data = new byte[s_requestLabel.Length + 1 + transcript.Length + 1 + nameBytes.Length];
        s_requestLabel.CopyTo(data, 0);
        transcript.CopyTo(data, s_requestLabel.Length + 1);
        nameBytes.CopyTo(data, s_requestLabel.Length + 1 + transcript.Length + 1);
        string expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.ASCII.GetBytes(token), data));

        string actual = s_computeUpgradeMac(token, transcript, s_requestLabel, name);

        Assert.Equal(expected, actual);
        Assert.Matches("^[0-9A-F]{64}$", actual);
    }

    [Fact]
    public void UpgradeMac_IsDeterministic()
    {
        string token = s_newAuthToken();
        byte[] transcript = RandomNumberGenerator.GetBytes(32);

        Assert.Equal(
            s_computeUpgradeMac(token, transcript, s_requestLabel, "PC-A"),
            s_computeUpgradeMac(token, (byte[])transcript.Clone(), s_requestLabel, "PC-A"));
    }

    [Fact]
    public void UpgradeMac_RequestAndAckLabelsDiffer()
    {
        string token = s_newAuthToken();
        byte[] transcript = RandomNumberGenerator.GetBytes(32);

        Assert.NotEqual(s_requestLabel, s_ackLabel);
        // 要求の HMAC を CONNECT_ACK として跳ね返しても受け入れられない。
        Assert.False(s_secretEquals(
            s_computeUpgradeMac(token, transcript, s_requestLabel, "PC-A"),
            s_computeUpgradeMac(token, transcript, s_ackLabel, "PC-A")));
    }

    [Fact]
    public void UpgradeMac_ChangesWithTokenTranscriptOrName()
    {
        string token = s_newAuthToken();
        byte[] transcript = RandomNumberGenerator.GetBytes(32);
        byte[] otherTranscript = (byte[])transcript.Clone();
        otherTranscript[31] ^= 0x01;
        string baseline = s_computeUpgradeMac(token, transcript, s_requestLabel, "PC-A");

        Assert.NotEqual(baseline, s_computeUpgradeMac(s_newAuthToken(), transcript, s_requestLabel, "PC-A"));
        Assert.NotEqual(baseline, s_computeUpgradeMac(token, otherTranscript, s_requestLabel, "PC-A"));
        Assert.NotEqual(baseline, s_computeUpgradeMac(token, transcript, s_requestLabel, "PC-B"));
    }

    [Fact]
    public void UpgradeMac_FieldSeparatorPreventsNameShifting()
    {
        // ラベル / トランスクリプト / 名前の間の 0 の区切りで、境界をずらした別の入力と同じ値にならない。
        string token = s_newAuthToken();
        byte[] transcript = Encoding.ASCII.GetBytes("ABCD");
        byte[] shorter = Encoding.ASCII.GetBytes("ABC");

        Assert.NotEqual(
            s_computeUpgradeMac(token, transcript, s_requestLabel, "PC"),
            s_computeUpgradeMac(token, shorter, s_requestLabel, "DPC"));
    }

    [Fact]
    public void ChannelBinding_HonestPeersAgreeInBothDirections()
    {
        string upgradeToken = s_newAuthToken();
        (byte[] requesterTranscript, byte[] acceptorTranscript) = ExchangeTranscripts();
        const string requesterName = "PC-REQ";

        // 要求側の CONNECT_REQ の HMAC を受付側が同じ材料で計算して照合する。
        string sentRequestMac = s_computeUpgradeMac(upgradeToken, requesterTranscript, s_requestLabel, requesterName);
        string expectedByAcceptor = s_computeUpgradeMac(upgradeToken, acceptorTranscript, s_requestLabel, requesterName);
        Assert.True(s_secretEquals(sentRequestMac, expectedByAcceptor));

        // 受付側の CONNECT_ACK の HMAC を要求側が照合する。
        string sentAckMac = s_computeUpgradeMac(upgradeToken, acceptorTranscript, s_ackLabel, requesterName);
        string expectedByRequester = s_computeUpgradeMac(upgradeToken, requesterTranscript, s_ackLabel, requesterName);
        Assert.True(s_secretEquals(sentAckMac, expectedByRequester));
    }

    [Fact]
    public void ChannelBinding_ManInTheMiddleIsDetected()
    {
        string upgradeToken = s_newAuthToken();
        // 中間者は要求側と受付側のそれぞれと別々に鍵交換する: 両側のトランスクリプトが一致しない。
        (byte[] requesterSide, _) = ExchangeTranscripts();
        (_, byte[] acceptorSide) = ExchangeTranscripts();
        Assert.NotEqual(requesterSide, acceptorSide);

        string forwardedMac = s_computeUpgradeMac(upgradeToken, requesterSide, s_requestLabel, "PC-REQ");
        string expectedByAcceptor = s_computeUpgradeMac(upgradeToken, acceptorSide, s_requestLabel, "PC-REQ");
        Assert.False(s_secretEquals(forwardedMac, expectedByAcceptor));
    }

    [Fact]
    public void ChannelBinding_WrongUpgradeTokenIsDetected()
    {
        (byte[] requester, byte[] acceptor) = ExchangeTranscripts();

        string forged = s_computeUpgradeMac(s_newAuthToken(), requester, s_requestLabel, "PC-REQ");
        string expected = s_computeUpgradeMac(s_newAuthToken(), acceptor, s_requestLabel, "PC-REQ");

        Assert.False(s_secretEquals(forged, expected));
    }

    // ---- CONNECT_REQ の解析 ----

    [Fact]
    public void ParseConnectRequest_SplitsNameAndMac()
    {
        string mac = s_computeUpgradeMac(s_newAuthToken(), RandomNumberGenerator.GetBytes(32), s_requestLabel, "PC-A");

        (string name, string? parsedMac) = ParseConnectRequest("PC-A:" + mac);

        Assert.Equal("PC-A", name);
        Assert.Equal(mac, parsedMac);
    }

    [Fact]
    public void ParseConnectRequest_UppercasesMacAndKeepsColonsInName()
    {
        string mac = new string('a', 64);

        (string name, string? parsedMac) = ParseConnectRequest("PC:with:colons:" + mac);

        Assert.Equal("PC:with:colons", name);
        Assert.Equal(new string('A', 64), parsedMac);
    }

    [Theory]
    [InlineData("PC-A")]
    [InlineData("PC-A:")]
    [InlineData("PC-A:0123")]
    [InlineData("PC-A:0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEG")]
    [InlineData("PC-A:0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0")]
    public void ParseConnectRequest_WithoutValidMacKeepsWholePayloadAsName(string payload)
    {
        (string name, string? mac) = ParseConnectRequest(payload);

        Assert.Equal(payload, name);
        Assert.Null(mac);
    }

    [Fact]
    public void ParseConnectRequest_MacOnlyWithEmptyNameIsNotSplit()
    {
        string payload = ":" + new string('B', 64);

        (string name, string? mac) = ParseConnectRequest(payload);

        Assert.Equal(payload, name);
        Assert.Null(mac);
    }

    // ---- LAN_REQ の UpgradeAddress ----

    [Fact]
    public void ParseUpgradeAddress_AcceptsIPv4()
    {
        Assert.Equal(IPAddress.Parse("192.168.1.25"), s_parseUpgradeAddress("192.168.1.25"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("not an address")]
    [InlineData("192.168.1.256")]
    public void ParseUpgradeAddress_RejectsNonIPv4(string? text)
    {
        Assert.Null(s_parseUpgradeAddress(text));
    }
}
