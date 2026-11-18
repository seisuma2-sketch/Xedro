using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>P2PSecureChannel.cs (E2ee) の鍵交換 / フレームの暗号化と復号 / 改ざんと不正な入力の拒否。</summary>
public sealed class E2eeTests
{
    /// <summary>要求側と受付側の 2 端で鍵交換を済ませた制御チャネルの暗号の組。</summary>
    private sealed class Pair : IDisposable
    {
        public Pair()
        {
            using E2ee.Hello initiator = E2ee.Hello.Create();
            using E2ee.Hello responder = E2ee.Hello.Create();
            Assert.True(E2ee.TryParseHello(initiator.Line, out byte[] initiatorKey, out byte[] initiatorNonce));
            Assert.True(E2ee.TryParseHello(responder.Line, out byte[] responderKey, out byte[] responderNonce));
            Initiator = E2ee.Derive(initiator, responderKey, responderNonce, initiator: true);
            Responder = E2ee.Derive(responder, initiatorKey, initiatorNonce, initiator: false);
        }

        public E2ee.ControlCipher Initiator { get; }
        public E2ee.ControlCipher Responder { get; }

        public void Dispose()
        {
            Initiator.Dispose();
            Responder.Dispose();
        }
    }

    private static byte[] Seal(E2ee.ControlCipher cipher, byte[] plaintext)
    {
        byte[] frame = new byte[plaintext.Length + E2ee.FrameOverhead];
        int written = cipher.Seal(plaintext, frame);
        Assert.Equal(frame.Length, written);
        return frame;
    }

    private static byte[] Open(E2ee.ControlCipher cipher, byte[] frame)
    {
        byte[] plaintext = new byte[frame.Length - E2ee.FrameOverhead];
        cipher.Open(frame.AsSpan(0, E2ee.LengthPrefixSize), frame.AsSpan(E2ee.LengthPrefixSize), plaintext);
        return plaintext;
    }

    private static byte[] Seal(E2ee.DataCipher cipher, byte[] plaintext)
    {
        byte[] frame = new byte[plaintext.Length + E2ee.FrameOverhead];
        Assert.Equal(frame.Length, cipher.Seal(plaintext, frame));
        return frame;
    }

    private static byte[] Open(E2ee.DataCipher cipher, byte[] frame)
    {
        byte[] plaintext = new byte[frame.Length - E2ee.FrameOverhead];
        cipher.Open(frame.AsSpan(0, E2ee.LengthPrefixSize), frame.AsSpan(E2ee.LengthPrefixSize), plaintext);
        return plaintext;
    }

    // ---- 鍵交換の行 ----

    [Fact]
    public void HelloLine_RoundTripsThroughTryParseHello()
    {
        using E2ee.Hello hello = E2ee.Hello.Create();

        Assert.StartsWith(E2ee.HelloPrefix, hello.Line, StringComparison.Ordinal);
        Assert.True(E2ee.TryParseHello(hello.Line, out byte[] publicKey, out byte[] nonce));
        Assert.Equal(hello.PublicKey, publicKey);
        Assert.Equal(hello.Nonce, nonce);
        Assert.Equal(32, nonce.Length);
    }

    [Fact]
    public void HelloCreate_ProducesFreshKeysAndNonces()
    {
        using E2ee.Hello first = E2ee.Hello.Create();
        using E2ee.Hello second = E2ee.Hello.Create();

        Assert.NotEqual(first.PublicKey, second.PublicKey);
        Assert.NotEqual(first.Nonce, second.Nonce);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("E2EE0:AAAA:AAAA")]
    [InlineData("e2ee1:AAAA:AAAA")]
    [InlineData("E2EE1:")]
    [InlineData("E2EE1:AAAA")]
    [InlineData("E2EE1:AAAA:AAAA:AAAA")]
    [InlineData("E2EE1:not base64!:AAAA")]
    [InlineData("E2EE1:AAAA:not base64!")]
    public void TryParseHello_RejectsMalformedLines(string? line)
    {
        Assert.False(E2ee.TryParseHello(line, out _, out _));
    }

    [Fact]
    public void TryParseHello_RejectsWrongNonceLength()
    {
        using E2ee.Hello hello = E2ee.Hello.Create();
        string shortNonce = E2ee.HelloPrefix + Convert.ToBase64String(hello.PublicKey) + ":" + Convert.ToBase64String(new byte[31]);
        string longNonce = E2ee.HelloPrefix + Convert.ToBase64String(hello.PublicKey) + ":" + Convert.ToBase64String(new byte[33]);

        Assert.False(E2ee.TryParseHello(shortNonce, out _, out _));
        Assert.False(E2ee.TryParseHello(longNonce, out _, out _));
    }

    [Fact]
    public void TryParseHello_RejectsEmptyAndOversizedPublicKey()
    {
        string nonce = Convert.ToBase64String(new byte[32]);
        string empty = E2ee.HelloPrefix + ":" + nonce;
        string oversized = E2ee.HelloPrefix + Convert.ToBase64String(new byte[513]) + ":" + nonce;

        Assert.False(E2ee.TryParseHello(empty, out _, out _));
        Assert.False(E2ee.TryParseHello(oversized, out _, out _));
    }

    // ---- 鍵の導出 ----

    [Fact]
    public void Derive_BothEndsAgreeOnTranscriptAndDataMasterKey()
    {
        using var pair = new Pair();

        Assert.Equal(32, pair.Initiator.TranscriptHash.Length);
        Assert.Equal(pair.Initiator.TranscriptHash, pair.Responder.TranscriptHash);
        Assert.Equal(pair.Initiator.DataMasterKey.ToArray(), pair.Responder.DataMasterKey.ToArray());
        Assert.Equal(E2ee.KeySize, pair.Initiator.DataMasterKey.Length);
    }

    [Fact]
    public void Derive_EachExchangeProducesNewKeys()
    {
        using var first = new Pair();
        using var second = new Pair();

        Assert.NotEqual(first.Initiator.TranscriptHash, second.Initiator.TranscriptHash);
        Assert.NotEqual(first.Initiator.DataMasterKey.ToArray(), second.Initiator.DataMasterKey.ToArray());
    }

    [Fact]
    public void Derive_RejectsNonP256PeerKey()
    {
        using E2ee.Hello local = E2ee.Hello.Create();
        using ECDiffieHellman p384 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        byte[] peerKey = p384.ExportSubjectPublicKeyInfo();

        Assert.ThrowsAny<CryptographicException>(() => E2ee.Derive(local, peerKey, new byte[32], initiator: true));
        Assert.ThrowsAny<CryptographicException>(() => E2ee.DeriveRfcomm(local, peerKey, new byte[32], initiator: true));
    }

    [Fact]
    public void Derive_RejectsGarbagePeerKey()
    {
        using E2ee.Hello local = E2ee.Hello.Create();
        byte[] garbage = Encoding.ASCII.GetBytes("this is not a SubjectPublicKeyInfo");

        Assert.ThrowsAny<CryptographicException>(() => E2ee.Derive(local, garbage, new byte[32], initiator: true));
    }

    // ---- 制御チャネルのフレーム ----

    [Fact]
    public void ControlFrames_RoundTripInBothDirections()
    {
        using var pair = new Pair();
        byte[] request = Encoding.UTF8.GetBytes("CONNECT_REQ:PC-A");
        byte[] reply = Encoding.UTF8.GetBytes("CONNECT_ACK:日本語の名前");

        Assert.Equal(request, Open(pair.Responder, Seal(pair.Initiator, request)));
        Assert.Equal(reply, Open(pair.Initiator, Seal(pair.Responder, reply)));
    }

    [Fact]
    public void ControlFrames_ManyFramesInOrderSucceed()
    {
        using var pair = new Pair();
        for (int i = 0; i < 100; i++)
        {
            byte[] line = Encoding.ASCII.GetBytes("LINE " + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(line, Open(pair.Responder, Seal(pair.Initiator, line)));
        }
    }

    [Fact]
    public void ControlFrames_EmptyPayloadRoundTrips()
    {
        using var pair = new Pair();

        Assert.Empty(Open(pair.Responder, Seal(pair.Initiator, Array.Empty<byte>())));
    }

    [Fact]
    public void ControlFrame_LengthPrefixIsBigEndianPlaintextLength()
    {
        using var pair = new Pair();
        byte[] frame = Seal(pair.Initiator, new byte[300]);

        Assert.Equal(new byte[] { 0, 0, 1, 44 }, frame.AsSpan(0, 4).ToArray());
    }

    [Fact]
    public void ControlFrame_SamePlaintextGivesDifferentCiphertext()
    {
        using var pair = new Pair();
        byte[] line = Encoding.ASCII.GetBytes("PING");

        Assert.NotEqual(Seal(pair.Initiator, line), Seal(pair.Initiator, line));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(-1)]
    public void ControlFrame_TamperedByteIsRejected(int index)
    {
        using var pair = new Pair();
        byte[] frame = Seal(pair.Initiator, Encoding.ASCII.GetBytes("FILE_OFFER:report.pdf"));
        int position = index < 0 ? frame.Length - 1 : index;
        frame[position] ^= 0x01;

        // 位置 0 = 長さ (AAD)、4 / 8 = 暗号文、末尾 = 認証タグ。どれを書き換えてもタグの検証で失敗する。
        Assert.Throws<InvalidDataException>(() => Open(pair.Responder, frame));
    }

    [Fact]
    public void ControlFrames_ReorderedFramesAreRejected()
    {
        using var pair = new Pair();
        Seal(pair.Initiator, Encoding.ASCII.GetBytes("first"));
        byte[] second = Seal(pair.Initiator, Encoding.ASCII.GetBytes("second"));

        Assert.Throws<InvalidDataException>(() => Open(pair.Responder, second));
    }

    [Fact]
    public void ControlFrames_ReplayedFrameIsRejected()
    {
        using var pair = new Pair();
        byte[] frame = Seal(pair.Initiator, Encoding.ASCII.GetBytes("DISCONNECT"));

        Open(pair.Responder, frame);
        Assert.Throws<InvalidDataException>(() => Open(pair.Responder, frame));
    }

    [Fact]
    public void ControlFrame_ReflectedBackToSenderIsRejected()
    {
        using var pair = new Pair();
        byte[] frame = Seal(pair.Initiator, Encoding.ASCII.GetBytes("APPROVE"));

        // 向きごとに鍵が違うため、自分が送ったフレームを跳ね返されても開けない。
        Assert.Throws<InvalidDataException>(() => Open(pair.Initiator, frame));
    }

    [Fact]
    public void ControlFrame_FromAnotherSessionIsRejected()
    {
        using var pair = new Pair();
        using var other = new Pair();
        byte[] frame = Seal(other.Initiator, Encoding.ASCII.GetBytes("CONNECT_REQ:intruder"));

        Assert.Throws<InvalidDataException>(() => Open(pair.Responder, frame));
    }

    [Fact]
    public void ControlFrame_FailedOpenDoesNotAdvanceCounter()
    {
        using var pair = new Pair();
        byte[] good = Seal(pair.Initiator, Encoding.ASCII.GetBytes("OK"));
        byte[] bad = (byte[])good.Clone();
        bad[E2ee.LengthPrefixSize] ^= 0x80;

        Assert.Throws<InvalidDataException>(() => Open(pair.Responder, bad));
        Assert.Equal(Encoding.ASCII.GetBytes("OK"), Open(pair.Responder, good));
    }

    // ---- データ転送 ----

    [Fact]
    public void DataCipher_ChunkRoundTripsWithSameSalt()
    {
        using var pair = new Pair();
        byte[] salt = RandomNumberGenerator.GetBytes(E2ee.DataSaltSize);
        byte[] chunk = RandomNumberGenerator.GetBytes(65536);
        using E2ee.DataCipher sender = E2ee.CreateDataCipher(pair.Initiator.DataMasterKey, salt);
        using E2ee.DataCipher receiver = E2ee.CreateDataCipher(pair.Responder.DataMasterKey, salt);

        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(chunk, Open(receiver, Seal(sender, chunk)));
        }

        byte[] digest = SHA256.HashData(chunk);
        Assert.Equal(digest, Open(receiver, Seal(sender, digest)));
    }

    [Fact]
    public void DataCipher_DifferentSaltIsRejected()
    {
        using var pair = new Pair();
        using E2ee.DataCipher sender = E2ee.CreateDataCipher(pair.Initiator.DataMasterKey, RandomNumberGenerator.GetBytes(E2ee.DataSaltSize));
        using E2ee.DataCipher receiver = E2ee.CreateDataCipher(pair.Responder.DataMasterKey, RandomNumberGenerator.GetBytes(E2ee.DataSaltSize));

        Assert.Throws<InvalidDataException>(() => Open(receiver, Seal(sender, new byte[1024])));
    }

    [Fact]
    public void DataCipher_TamperedChunkIsRejected()
    {
        using var pair = new Pair();
        byte[] salt = RandomNumberGenerator.GetBytes(E2ee.DataSaltSize);
        using E2ee.DataCipher sender = E2ee.CreateDataCipher(pair.Initiator.DataMasterKey, salt);
        using E2ee.DataCipher receiver = E2ee.CreateDataCipher(pair.Responder.DataMasterKey, salt);
        byte[] frame = Seal(sender, new byte[4096]);
        frame[2000] ^= 0xFF;

        Assert.Throws<InvalidDataException>(() => Open(receiver, frame));
    }

    [Fact]
    public void WriteNonce_UsesZeroPrefixAndBigEndianCounter()
    {
        byte[] nonce = new byte[E2ee.NonceSize];
        nonce.AsSpan().Fill(0xAA);

        E2ee.WriteNonce(nonce, 0x0102030405060708UL);

        Assert.Equal(new byte[] { 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 }, nonce);
    }

    // ---- RFCOMM ----

    private static (E2ee.RfcommCipher Initiator, E2ee.RfcommCipher Responder) CreateRfcommPair()
    {
        using E2ee.Hello initiator = E2ee.Hello.Create();
        using E2ee.Hello responder = E2ee.Hello.Create();
        return (
            E2ee.DeriveRfcomm(initiator, responder.PublicKey, responder.Nonce, initiator: true),
            E2ee.DeriveRfcomm(responder, initiator.PublicKey, initiator.Nonce, initiator: false));
    }

    [Fact]
    public void Rfcomm_BothEndsDeriveSameSessionToken()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            Assert.Equal(32, a.SessionToken.Length);
            Assert.Matches("^[0-9A-F]{32}$", a.SessionToken);
            Assert.Equal(a.SessionToken, b.SessionToken);
        }
    }

    [Fact]
    public void Rfcomm_TextRoundTripsInBothDirections()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            Assert.Equal("SSID:DIRECT-ab-PC", b.OpenText("WFD_READY", a.SealText("WFD_READY", "SSID:DIRECT-ab-PC")));
            Assert.Equal("こんにちは", a.OpenText("TEXT", b.SealText("TEXT", "こんにちは")));
        }
    }

    [Fact]
    public void Rfcomm_PurposeMismatchIsRejected()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            string sealedHeader = a.SealText("HDR", "secret");

            Assert.Throws<InvalidDataException>(() => b.OpenText("TEXT", sealedHeader));
        }
    }

    [Fact]
    public void Rfcomm_ReplayIsRejectedButOutOfOrderIsAccepted()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            byte[] first = a.Seal("HDR", Encoding.UTF8.GetBytes("one"));
            byte[] second = a.Seal("HDR", Encoding.UTF8.GetBytes("two"));

            Assert.Equal("two", Encoding.UTF8.GetString(b.Open("HDR", second)));
            Assert.Equal("one", Encoding.UTF8.GetString(b.Open("HDR", first)));
            Assert.Throws<InvalidDataException>(() => b.Open("HDR", first));
            Assert.Throws<InvalidDataException>(() => b.Open("HDR", second));
        }
    }

    [Fact]
    public void Rfcomm_TamperedMessageIsRejected()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            byte[] blob = a.Seal("IMAGE", new byte[64]);
            blob[sizeof(ulong) + 10] ^= 0x01;

            Assert.Throws<InvalidDataException>(() => b.Open("IMAGE", blob));
        }
    }

    [Fact]
    public void Rfcomm_TamperedSequenceIsRejected()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            byte[] blob = a.Seal("HDR", new byte[8]);
            blob[7] ^= 0x02;

            Assert.Throws<InvalidDataException>(() => b.Open("HDR", blob));
        }
    }

    [Fact]
    public void Rfcomm_ShortOrNonBase64InputIsRejected()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        using (a)
        using (b)
        {
            Assert.Throws<InvalidDataException>(() => b.Open("HDR", new byte[E2ee.RfcommSealOverhead - 1]));
            Assert.Throws<InvalidDataException>(() => b.OpenText("HDR", "*** not base64 ***"));
        }
    }

    [Fact]
    public void Rfcomm_MessageFromAnotherSessionIsRejected()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        (E2ee.RfcommCipher x, E2ee.RfcommCipher y) = CreateRfcommPair();
        using (a)
        using (b)
        using (x)
        using (y)
        {
            Assert.Throws<InvalidDataException>(() => b.OpenText("HDR", x.SealText("HDR", "forged")));
        }
    }

    [Fact]
    public void Rfcomm_DisposedCipherRefusesToSealOrOpen()
    {
        (E2ee.RfcommCipher a, E2ee.RfcommCipher b) = CreateRfcommPair();
        byte[] blob = a.Seal("HDR", new byte[4]);
        a.Dispose();
        b.Dispose();
        b.Dispose();

        Assert.Throws<InvalidDataException>(() => a.Seal("HDR", new byte[4]));
        Assert.Throws<InvalidDataException>(() => b.Open("HDR", blob));
    }
}
