using System;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>P2PWireProtocol: 制御行 / RFCOMM ヘッダー / WFD_READY / HotSync マニフェストの解析・組み立て・検証。</summary>
public sealed class P2PWireProtocolTests
{
    private static readonly string s_sha = new string('a', 64);

    // ---- 名前 ----

    [Theory]
    [InlineData("VAIO-WATERFALL", "VAIO-WATERFALL")]
    [InlineData("  PC-A  ", "PC-A")]
    [InlineData("PC:A|B", "PCAB")]
    [InlineData("PC\u0000\u0007\nA", "PCA")]
    [InlineData("東京の PC", "東京の PC")]
    [InlineData("", "")]
    public void SanitizePeerName_RemovesControlAndSeparators(string raw, string expected)
    {
        Assert.Equal(expected, P2PWireProtocol.SanitizePeerName(raw.AsSpan()));
    }

    [Fact]
    public void SanitizePeerName_LimitsLength()
    {
        Assert.Equal(P2PWireProtocol.MaxPeerNameLength, P2PWireProtocol.SanitizePeerName(new string('x', 500).AsSpan()).Length);
    }

    [Fact]
    public void SanitizeWiFiDirectName_AlsoRemovesQuotes()
    {
        Assert.Equal("DIRECT-ab-PC", P2PWireProtocol.SanitizeWiFiDirectName("\"DIRECT-ab-PC\"\r\n"));
    }

    [Theory]
    [InlineData("VAIO_WATERFALL", "vaio_waterfall", true)]
    [InlineData("VAIO_WATERFA", "VAIO_WATERFALL", true)]
    [InlineData("VAIO_WATERFALL", "VAIO_WATERFA", true)]
    [InlineData("VAIO_WAT", "VAIO_WATERFALL", true)]
    [InlineData("VAIO_WA", "VAIO_WATERFALL", false)]
    [InlineData("DESK", "DESKTOP-123", false)]
    [InlineData("PC-A", "PC-B", false)]
    [InlineData("VAIO_WATERFALX", "VAIO_WATERFALL", false)]
    public void NamesMatch_AllowsPrefixOnlyForLongEnoughNames(string a, string b, bool expected)
    {
        Assert.Equal(expected, P2PWireProtocol.NamesMatch(a, b));
    }

    [Fact]
    public void GetTruncatedNameLength_StopsOnCharacterBoundary()
    {
        byte[] ascii = Encoding.UTF8.GetBytes("ABCDEFGHIJKLMNOP");
        byte[] japanese = Encoding.UTF8.GetBytes("あいうえお");

        Assert.Equal(12, P2PWireProtocol.GetTruncatedNameLength(ascii, 12));
        Assert.Equal(4, P2PWireProtocol.GetTruncatedNameLength(Encoding.UTF8.GetBytes("ABCD"), 12));
        // 3 バイトの文字を 12 バイトで切ると 4 文字 (12 バイト)、13 バイトでも 4 文字、11 バイトなら 3 文字。
        Assert.Equal(12, P2PWireProtocol.GetTruncatedNameLength(japanese, 12));
        Assert.Equal(12, P2PWireProtocol.GetTruncatedNameLength(japanese, 13));
        Assert.Equal(9, P2PWireProtocol.GetTruncatedNameLength(japanese, 11));
        Assert.Equal(0, P2PWireProtocol.GetTruncatedNameLength(japanese, 2));
    }

    // ---- 制御行 ----

    [Theory]
    [InlineData("FILE_FAIL:HASH_MISMATCH", "FILE_FAIL", "HASH_MISMATCH")]
    [InlineData("FILE_FAIL", "FILE_FAIL", "NO_REASON")]
    [InlineData("FILE_FAIL:", "FILE_FAIL", "NO_REASON")]
    [InlineData("FILE_FAIL::X", "FILE_FAIL", "X")]
    [InlineData("SOMETHING_ELSE", "FILE_FAIL", "SOMETHING_ELSE")]
    public void StripCommand_ReturnsReason(string line, string command, string expected)
    {
        Assert.Equal(expected, P2PWireProtocol.StripCommand(line, command));
    }

    [Fact]
    public void TryParseOffer_ParsesNormalFile()
    {
        Assert.True(P2PWireProtocol.TryParseOffer("report:v2.pdf:12345", hotSync: false, out string name, out long size, out DateTime lastWrite));

        Assert.Equal("report_v2.pdf", name);
        Assert.Equal(12345, size);
        Assert.Equal(DateTime.MinValue, lastWrite);
    }

    [Fact]
    public void TryParseOffer_SanitizesTraversalInName()
    {
        Assert.True(P2PWireProtocol.TryParseOffer(@"..\..\Windows\evil.exe:10", hotSync: false, out string name, out _, out _));

        Assert.Equal("evil.exe", name);
    }

    [Theory]
    [InlineData("name")]
    [InlineData(":10")]
    [InlineData("name:")]
    [InlineData("name:-1")]
    [InlineData("name:+5")]
    [InlineData("name:1.5")]
    [InlineData("name:99999999999999999999")]
    public void TryParseOffer_RejectsMalformedNormalOffer(string payload)
    {
        Assert.False(P2PWireProtocol.TryParseOffer(payload, hotSync: false, out _, out _, out _));
    }

    [Fact]
    public void TryParseOffer_ParsesHotSyncWithCanonicalName()
    {
        long ticks = new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc).Ticks;

        Assert.True(P2PWireProtocol.TryParseOffer("SETTINGS.JSON:2048:" + ticks, hotSync: true, out string name, out long size, out DateTime lastWrite));

        Assert.Equal("settings.json", name);
        Assert.Equal(2048, size);
        Assert.Equal(ticks, lastWrite.Ticks);
        Assert.Equal(DateTimeKind.Utc, lastWrite.Kind);
    }

    [Theory]
    [InlineData("vision_engine.py:100:0")]
    [InlineData("settings.json:100")]
    [InlineData("settings.json:100:x")]
    [InlineData("settings.json:16777217:0")]
    [InlineData("settings.json:100:9999999999999999999")]
    public void TryParseOffer_RejectsInvalidHotSyncOffer(string payload)
    {
        Assert.False(P2PWireProtocol.TryParseOffer(payload, hotSync: true, out _, out _, out _));
    }

    [Fact]
    public void TryParseOffer_HotSyncSizeLimitIsInclusive()
    {
        Assert.True(P2PWireProtocol.TryParseOffer("settings.json:" + P2PWireProtocol.MaxHotSyncFileBytes + ":0", hotSync: true, out _, out _, out _));
    }

    // ---- HotSync のマニフェスト ----

    [Fact]
    public void Manifest_RoundTrips()
    {
        var entry = new HotSyncEntry("settings.json", s_sha.ToUpperInvariant(), new DateTime(638000000000000000, DateTimeKind.Utc), 3202);

        string text = P2PWireProtocol.FormatManifest(new[] { entry });
        HotSyncEntry[] parsed = P2PWireProtocol.ParseManifest(text);

        Assert.Equal("settings.json|" + s_sha.ToUpperInvariant() + "|638000000000000000|3202", text);
        Assert.Single(parsed);
        Assert.Equal(entry, parsed[0]);
    }

    [Fact]
    public void ParseManifest_UppercasesHashAndCanonicalizesName()
    {
        HotSyncEntry[] parsed = P2PWireProtocol.ParseManifest("Settings.Json|" + s_sha + "|0|1");

        Assert.Single(parsed);
        Assert.Equal("settings.json", parsed[0].FileName);
        Assert.Equal(s_sha.ToUpperInvariant(), parsed[0].Sha256);
    }

    [Theory]
    [InlineData("")]
    [InlineData("vision_engine.py|{sha}|0|1")]
    [InlineData("settings.json|abc|0|1")]
    [InlineData("settings.json|{bad}|0|1")]
    [InlineData("settings.json|{sha}|x|1")]
    [InlineData("settings.json|{sha}|0|-1")]
    [InlineData("settings.json|{sha}|0")]
    [InlineData("settings.json|{sha}|0|1|extra")]
    [InlineData("settings.json|{sha}|9999999999999999999|1")]
    public void ParseManifest_SkipsInvalidItems(string template)
    {
        string payload = template.Replace("{sha}", s_sha, StringComparison.Ordinal).Replace("{bad}", new string('g', 64), StringComparison.Ordinal);

        Assert.Empty(P2PWireProtocol.ParseManifest(payload));
    }

    [Fact]
    public void ParseManifest_DropsDuplicatesAndLimitsCount()
    {
        string item = "settings.json|" + s_sha + "|0|1";

        Assert.Single(P2PWireProtocol.ParseManifest(item + ";" + item + ";" + item));
    }

    [Fact]
    public void FindEntry_IsCaseInsensitive()
    {
        var entries = new[] { new HotSyncEntry("settings.json", s_sha, DateTime.UnixEpoch, 1) };

        Assert.NotNull(P2PWireProtocol.FindEntry(entries, "SETTINGS.json"));
        Assert.Null(P2PWireProtocol.FindEntry(entries, "other.json"));
    }

    [Fact]
    public void HotSyncFiles_IsOnlySettingsJson()
    {
        Assert.Equal(new[] { "settings.json" }, P2PWireProtocol.HotSyncFiles);
        Assert.False(P2PWireProtocol.TryGetHotSyncFileName("vision_engine.py", out _));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("0123456789abcdefABCDEF", true)]
    [InlineData("12g4", false)]
    [InlineData("١٢", false)]
    public void IsHex_AcceptsAsciiHexOnly(string value, bool expected)
    {
        Assert.Equal(expected, P2PWireProtocol.IsHex(value));
    }

    // ---- RFCOMM ----

    [Theory]
    [InlineData("0123456789abcdef0123456789ABCDEF", true)]
    [InlineData("0123456789abcdef0123456789ABCDE", false)]
    [InlineData("0123456789abcdef0123456789ABCDEFF", false)]
    [InlineData("0123456789abcdef0123456789ABCDEZ", false)]
    [InlineData(null, false)]
    public void IsValidTransferId_Requires32Hex(string? id, bool expected)
    {
        Assert.Equal(expected, P2PWireProtocol.IsValidTransferId(id));
    }

    [Theory]
    [InlineData("READY", 100, 0)]
    [InlineData("READY:0", 100, 0)]
    [InlineData("READY:40", 100, 40)]
    [InlineData("READY:100", 100, 100)]
    [InlineData("READY:101", 100, -1)]
    [InlineData("READY:-1", 100, -1)]
    [InlineData("READY:", 100, -1)]
    [InlineData("READY:x", 100, -1)]
    [InlineData("REJECTED", 100, -1)]
    [InlineData("ready", 100, -1)]
    [InlineData(null, 100, -1)]
    public void ParseReadyOffset_ReturnsOffsetOrMinusOne(string? line, long size, long expected)
    {
        Assert.Equal(expected, P2PWireProtocol.ParseReadyOffset(line, size));
    }

    [Fact]
    public void RfcommHeader_PlainRoundTrip()
    {
        string line = P2PWireProtocol.BuildRfcommHeaderLine("PC-A", "FILE", "photo.jpg", 1234, "0123456789abcdef0123456789abcdef",
            "AABBCCDDEEFF00112233445566778899", null, null, keyExchange: "E2EE1:ignored", sealer: null);

        RfcommHeader? header = P2PWireProtocol.ParseRfcommHeader(line, out string sender);

        Assert.NotNull(header);
        Assert.Equal("PC-A", sender);
        Assert.True(P2PWireProtocol.IsOwnApp(header!));
        Assert.Equal("FILE", header!.Type);
        Assert.Equal("photo.jpg", header.FileName);
        Assert.Equal(1234, header.TotalBytes);
        Assert.Equal("0123456789abcdef0123456789abcdef", header.TransferId);
        Assert.Equal("AABBCCDDEEFF00112233445566778899", header.SessionToken);
        // 鍵交換の行は CONNECT_REQ にだけ入れる。null の項目は書かない。
        Assert.Null(header.KeyExchange);
        Assert.DoesNotContain("KeyExchange", line, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", line, StringComparison.Ordinal);
    }

    [Fact]
    public void RfcommHeader_ConnectRequestKeepsTokenAndKeyExchangeAndIsNeverSealed()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            string line = P2PWireProtocol.BuildRfcommHeaderLine("PC-A", P2PWireProtocol.RfcommTypeConnectReq, null, 0, null,
                "AABBCCDDEEFF00112233445566778899", null, null, "E2EE1:key:nonce", sealer: a);

            RfcommHeader? header = P2PWireProtocol.ParseRfcommHeader(line, out _);

            Assert.NotNull(header);
            Assert.Null(header!.Sealed);
            Assert.Equal("AABBCCDDEEFF00112233445566778899", header.SessionToken);
            Assert.Equal("E2EE1:key:nonce", header.KeyExchange);
        }
    }

    [Fact]
    public void RfcommHeader_SealedRoundTripHidesSecrets()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            string line = P2PWireProtocol.BuildRfcommHeaderLine("PC-A", "LAN_REQ", "secret-name.txt", 77, null,
                "AABBCCDDEEFF00112233445566778899", "11223344556677889900AABBCCDDEEFF", "192.168.1.20", null, sealer: a);

            Assert.DoesNotContain("secret-name", line, StringComparison.Ordinal);
            Assert.DoesNotContain("192.168.1.20", line, StringComparison.Ordinal);
            Assert.DoesNotContain("AABBCCDDEEFF00112233445566778899", line, StringComparison.Ordinal);

            RfcommHeader? outer = P2PWireProtocol.ParseRfcommHeader(line, out string sender);
            Assert.NotNull(outer);
            Assert.NotNull(outer!.Sealed);
            Assert.Equal("LAN_REQ", outer.Type);

            RfcommHeader? inner = P2PWireProtocol.OpenRfcommHeader(outer, sender, b, out string failure);

            Assert.Equal("", failure);
            Assert.NotNull(inner);
            Assert.Equal("secret-name.txt", inner!.FileName);
            Assert.Equal(77, inner.TotalBytes);
            Assert.Equal("AABBCCDDEEFF00112233445566778899", inner.SessionToken);
            Assert.Equal("11223344556677889900AABBCCDDEEFF", inner.UpgradeToken);
            Assert.Equal("192.168.1.20", inner.UpgradeAddress);
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"App\":\"1210M14R10\",\"SenderName\":\"\",\"Type\":\"FILE\"}")]
    [InlineData("{\"App\":\"1210M14R10\",\"SenderName\":\"::||\",\"Type\":\"FILE\"}")]
    [InlineData("{\"App\":\"1210M14R10\",\"SenderName\":\"PC\",\"Type\":\"FILE\",\"TotalBytes\":-1}")]
    [InlineData("{\"App\":\"1210M14R10\",\"SenderName\":\"PC\",\"TotalBytes\":\"x\"}")]
    public void ParseRfcommHeader_RejectsInvalidLines(string line)
    {
        Assert.Null(P2PWireProtocol.ParseRfcommHeader(line, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("DynamicCapsule")]
    [InlineData("1210m14r10")]
    public void IsOwnApp_RejectsOtherApps(string? app)
    {
        var header = new RfcommHeader { App = app, SenderName = "PC", Type = "FILE" };

        Assert.False(P2PWireProtocol.IsOwnApp(header));
    }

    [Fact]
    public void OpenRfcommHeader_WithoutCipherPassesPlainAndRejectsSealed()
    {
        var plain = new RfcommHeader { App = P2PWireProtocol.RfcommAppId, SenderName = "PC-A", Type = "FILE" };
        var sealedHeader = new RfcommHeader { App = P2PWireProtocol.RfcommAppId, SenderName = "PC-A", Type = "FILE", Sealed = "AAAA" };

        Assert.Same(plain, P2PWireProtocol.OpenRfcommHeader(plain, "PC-A", null, out _));
        Assert.Null(P2PWireProtocol.OpenRfcommHeader(sealedHeader, "PC-A", null, out string failure));
        Assert.Contains("without an encrypted RFCOMM session", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenRfcommHeader_EncryptedPeerMustSeal()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            var plain = new RfcommHeader { App = P2PWireProtocol.RfcommAppId, SenderName = "PC-A", Type = "FILE" };

            Assert.Null(P2PWireProtocol.OpenRfcommHeader(plain, "PC-A", b, out string failure));
            Assert.Contains("unsealed header", failure, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OpenRfcommHeader_RejectsOuterTypeOrSenderMismatch()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            string fileLine = P2PWireProtocol.BuildRfcommHeaderLine("PC-A", "FILE", "x.txt", 1, null, null, null, null, null, a);
            string disconnectLine = P2PWireProtocol.BuildRfcommHeaderLine("PC-A", "DISCONNECT", null, 0, null, null, null, null, null, a);
            RfcommHeader fileOuter = P2PWireProtocol.ParseRfcommHeader(fileLine, out _)!;
            RfcommHeader disconnectOuter = P2PWireProtocol.ParseRfcommHeader(disconnectLine, out _)!;

            // 外側の Type を書き換えて中身 (FILE) を別の用途に流用する。
            var swapped = new RfcommHeader { App = fileOuter.App, SenderName = "PC-A", Type = "DISCONNECT", Sealed = fileOuter.Sealed };
            Assert.Null(P2PWireProtocol.OpenRfcommHeader(swapped, "PC-A", b, out string failure));
            Assert.Equal("sealed header does not match the outer header", failure);

            // 送り手の名前が違う。
            Assert.Null(P2PWireProtocol.OpenRfcommHeader(disconnectOuter, "PC-B", b, out failure));
            Assert.Equal("sealed header does not match the outer header", failure);
        }
    }

    [Fact]
    public void OpenRfcommHeader_RejectsTamperedOrReplayedSeal()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            string line = P2PWireProtocol.BuildRfcommHeaderLine("PC-A", "FILE", "x.txt", 1, null, null, null, null, null, a);
            RfcommHeader outer = P2PWireProtocol.ParseRfcommHeader(line, out _)!;
            byte[] blob = Convert.FromBase64String(outer.Sealed!);
            blob[^1] ^= 0x01;
            var tampered = new RfcommHeader { App = outer.App, SenderName = outer.SenderName, Type = outer.Type, Sealed = Convert.ToBase64String(blob) };

            Assert.Null(P2PWireProtocol.OpenRfcommHeader(tampered, "PC-A", b, out string failure));
            Assert.StartsWith("E2EE", failure, StringComparison.Ordinal);

            Assert.NotNull(P2PWireProtocol.OpenRfcommHeader(outer, "PC-A", b, out _));
            Assert.Null(P2PWireProtocol.OpenRfcommHeader(outer, "PC-A", b, out failure));
            Assert.Contains("replayed", failure, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OpenRfcommHeader_RejectsDoubleSealedOrNegativeSize()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            var nested = new RfcommHeader { App = P2PWireProtocol.RfcommAppId, SenderName = "PC-A", Type = "FILE", Sealed = "x" };
            var negative = new RfcommHeader { App = P2PWireProtocol.RfcommAppId, SenderName = "PC-A", Type = "FILE", TotalBytes = -5 };
            foreach (RfcommHeader innerHeader in new[] { nested, negative })
            {
                string innerJson = JsonSerializer.Serialize(innerHeader, RfcommJsonContext.Default.RfcommHeader);
                var outer = new RfcommHeader { App = P2PWireProtocol.RfcommAppId, SenderName = "PC-A", Type = "FILE", Sealed = a.SealText(P2PWireProtocol.RfcommSealHeaderPurpose, innerJson) };

                Assert.Null(P2PWireProtocol.OpenRfcommHeader(outer, "PC-A", b, out string failure));
                Assert.Equal("sealed header does not match the outer header", failure);
            }
        }
    }

    private static (E2ee.RfcommCipher, E2ee.RfcommCipher) CreateRfcommPair()
    {
        using E2ee.Hello initiator = E2ee.Hello.Create();
        using E2ee.Hello responder = E2ee.Hello.Create();
        return (
            E2ee.DeriveRfcomm(initiator, responder.PublicKey, responder.Nonce, initiator: true),
            E2ee.DeriveRfcomm(responder, initiator.PublicKey, initiator.Nonce, initiator: false));
    }

    // ---- WFD_READY ----

    [Fact]
    public void ParseWfdReady_ParsesAllFields()
    {
        WfdReadyInfo? info = P2PWireProtocol.ParseWfdReady("DIRECT-1210-AB:passphrase1:0011AABBCCDD:192.168.137.1:PC-A|pc-a|PC-A-FULL");
        Assert.NotNull(info);
        Assert.Equal("DIRECT-1210-AB", info!.Ssid);
        Assert.Equal("passphrase1", info.Passphrase);
        Assert.Equal(0x0011AABBCCDDUL, info.BluetoothAddress);
        Assert.Equal(IPAddress.Parse("192.168.137.1"), info.GroupOwnerAddress);
        Assert.Equal(new[] { "PC-A", "PC-A-FULL" }, info.Names);
        Assert.Equal(new[] { "PC-A", "PC-A-FULL", "DIRECT-1210-AB" }, info.CandidateNames);
    }

    [Fact]
    public void ParseWfdReady_ToleratesBadAddressAndIp()
    {
        WfdReadyInfo? info = P2PWireProtocol.ParseWfdReady("DIRECT-x:pw:zz:not-ip:PC");

        Assert.NotNull(info);
        Assert.Equal(0UL, info!.BluetoothAddress);
        Assert.Null(info.GroupOwnerAddress);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a:b:c:d")]
    [InlineData("::::")]
    [InlineData(":pw:00:1.2.3.4:|||")]
    public void ParseWfdReady_RejectsWithoutAnyName(string payload)
    {
        Assert.Null(P2PWireProtocol.ParseWfdReady(payload));
    }

    [Fact]
    public void ParseWfdReady_SanitizesNames()
    {
        WfdReadyInfo? info = P2PWireProtocol.ParseWfdReady("\"DIRECT-q\":pw::: \"PC\u0007-A\" ");

        Assert.NotNull(info);
        Assert.Equal("DIRECT-q", info!.Ssid);
        Assert.Equal(new[] { "PC-A" }, info.Names);
    }
}
