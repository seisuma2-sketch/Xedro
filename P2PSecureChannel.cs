using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// TCP 50055 (制御) / 50056 (データ) のエンドツーエンド暗号化 (E2EE、2026-11-09)。
/// - 鍵交換: TCP の制御チャネルを開いた直後に、両端がその場で作るエフェメラルな ECDH (NIST P-256) の公開鍵 (SubjectPublicKeyInfo) と
///   32 バイトの乱数を 1 行ずつ交換し (E2EE1:&lt;公開鍵&gt;:&lt;乱数&gt;)、共有シークレットから HKDF-SHA256 で 96 バイトを導出する:
///   [0, 32) 要求側 -> 受付側の制御の鍵 / [32, 64) 受付側 -> 要求側の制御の鍵 / [64, 96) データ転送の親鍵。
///   ソルトは両方の公開鍵と乱数の SHA-256 (やり取りした内容に鍵を結び付ける)。鍵は TCP の制御チャネルごとに作り直す
///   (切断・再接続・Wi-Fi Direct への再昇格のたびに新しい鍵 = 前方秘匿性)。ECDH の秘密鍵と共有シークレットは導出後すぐに消す。
/// - 制御チャネル: 1 行 = 1 フレーム [平文の長さ 4 バイト (ビッグエンディアン)][AES-256-GCM の暗号文][認証タグ 16 バイト]。
///   長さは追加認証データ (AAD)、Nonce は向きごとの 64 ビットの連番 (同じ鍵で Nonce を使い回さない)。順序の入れ替え / 改ざん / 再送は
///   タグの検証で失敗し、その場でチャネルを閉じる。
/// - データ転送: 転送ごとに 16 バイトのソルトを先に送り、親鍵から HKDF で転送ごとの鍵を作る (転送ごとに鍵が変わるため連番の Nonce が衝突しない)。
///   64KB のチャンクごとに上と同じ形式のフレームで送り、最後に SHA-256 (32 バイト) も同じ形式で送る (従来の完全性の二重確認を維持)。
/// - AES-GCM は .NET 標準 (Windows CNG。AES-NI が使える CPU ではハードウェアで処理される)。外部プロセス / ライブラリは使わない。
/// - Bluetooth RFCOMM 経路 (V-07、2026-11-09): CONNECT_REQ のヘッダーに同じ形式の鍵交換の行 (KeyExchange) を入れ、承認側は
///   "APPROVED:SECURE:&lt;自分の鍵交換の行&gt;" で答える。共有シークレットから HKDF-SHA256 (別の用途ラベル) で向きごとの鍵 2 本と
///   RFCOMM セッション トークン (16 バイト) を導出する (RfcommCipher)。以後の RFCOMM の要求のヘッダーの機密 (セッション トークン /
///   昇格トークン / 昇格の IPv4 / ファイル名など) と WFD_READY の応答 (SSID / パスフレーズ)、TEXT / IMAGE の本体を
///   AES-256-GCM で封じる ([連番 8][暗号文][タグ 16]。連番が Nonce、用途が AAD。受け取る側は連番の再利用 = 再送を断る)。
///   E2EE は必須であり、鍵交換 (KeyExchange) を送らない / "APPROVED:SECURE" で答えない相手への平文フォールバックは拒否して接続しない。
///   RFCOMM の FILE 本体も暗号化対象として保護される。
/// </summary>
internal static class E2ee
{
    /// <summary>鍵交換の行の接頭辞 (プロトコルの版を含む)。</summary>
    public const string HelloPrefix = "E2EE1:";
    /// <summary>鍵交換の後に、暗号化した状態で交わす確認の行 (両端が同じ鍵を導出できたかを確かめる)。</summary>
    public const string ConfirmLine = "E2EE_OK";
    public const int KeySize = 32;
    public const int TagSize = 16;
    public const int NonceSize = 12;
    public const int LengthPrefixSize = 4;
    /// <summary>フレームの暗号文以外の大きさ (長さ 4 + タグ 16)。</summary>
    public const int FrameOverhead = LengthPrefixSize + TagSize;
    public const int DataSaltSize = 16;
    private const int HelloNonceSize = 32;
    private const int MaxPublicKeyBytes = 512;
    private static readonly byte[] s_sessionInfo = Encoding.ASCII.GetBytes("1210M14R10 E2EE v1 session");
    private static readonly byte[] s_dataInfo = Encoding.ASCII.GetBytes("1210M14R10 E2EE v1 data");
    private static readonly byte[] s_rfcommInfo = Encoding.ASCII.GetBytes("1210M14R10 RFCOMM v1 session");
    private static readonly byte[] s_sasInfo = Encoding.ASCII.GetBytes("1210M14R10 SAS v1");
    private static readonly byte[] s_rfcommFilePrefix = Encoding.ASCII.GetBytes("1210M14R10 RFCOMM FILE v1:");
    /// <summary>RFCOMM の封じたメッセージの暗号文以外の大きさ (連番 8 + タグ 16)。</summary>
    public const int RfcommSealOverhead = sizeof(ulong) + TagSize;
    /// <summary>RFCOMM ファイル本体の 1 試行ごとの鍵導出ソルト長 (16 バイト)。</summary>
    public const int RfcommFileSaltSize = 16;
    /// <summary>RFCOMM ファイル本体の 1 チャンクあたりのフレームオーバーヘッド (平文長 4 + タグ 16)。</summary>
    public const int RfcommFileChunkOverhead = LengthPrefixSize + TagSize;
    private const int RfcommFileAadSize = sizeof(ulong) + sizeof(int);
    private const int RfcommTokenBytes = 16;

    /// <summary>自分側の鍵交換の材料 (ECDH の鍵 / 公開鍵 / 乱数 / 送る行)。導出したら Dispose する。</summary>
    internal sealed class Hello : IDisposable
    {
        private Hello(ECDiffieHellman key, byte[] publicKey, byte[] nonce)
        {
            Key = key;
            PublicKey = publicKey;
            Nonce = nonce;
            Line = HelloPrefix + Convert.ToBase64String(publicKey) + ":" + Convert.ToBase64String(nonce);
        }

        public ECDiffieHellman Key { get; }
        public byte[] PublicKey { get; }
        public byte[] Nonce { get; }
        public string Line { get; }

        public static Hello Create()
        {
            ECDiffieHellman key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            return new Hello(key, key.ExportSubjectPublicKeyInfo(), RandomNumberGenerator.GetBytes(HelloNonceSize));
        }

        public void Dispose()
        {
            Key.Dispose();
        }
    }

    /// <summary>相手の鍵交換の行を読む。形式が違えば false (古い版の相手 / 不正な行)。</summary>
    public static bool TryParseHello(string? line, out byte[] publicKey, out byte[] nonce)
    {
        publicKey = Array.Empty<byte>();
        nonce = Array.Empty<byte>();
        if (line == null || !line.StartsWith(HelloPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string[] parts = line.Substring(HelloPrefix.Length).Split(':');
        if (parts.Length != 2)
        {
            return false;
        }

        try
        {
            publicKey = Convert.FromBase64String(parts[0]);
            nonce = Convert.FromBase64String(parts[1]);
        }
        catch (FormatException)
        {
            return false;
        }

        return publicKey.Length is > 0 and <= MaxPublicKeyBytes && nonce.Length == HelloNonceSize;
    }

    /// <summary>
    /// 自分と相手の材料から、制御チャネルの暗号 (向きごとの鍵) とデータ転送の親鍵を導出する。
    /// 相手の公開鍵が P-256 でない / 読めなければ CryptographicException。
    /// </summary>
    public static ControlCipher Derive(Hello local, byte[] remotePublicKey, byte[] remoteNonce, bool initiator)
    {
        using ECDiffieHellman remote = ECDiffieHellman.Create();
        remote.ImportSubjectPublicKeyInfo(remotePublicKey, out _);
        if (remote.KeySize != 256)
        {
            throw new CryptographicException("Peer key is not NIST P-256.");
        }

        byte[] shared = local.Key.DeriveRawSecretAgreement(remote.PublicKey);
        byte[] material = new byte[KeySize * 3];
        try
        {
            byte[] initiatorKey = initiator ? local.PublicKey : remotePublicKey;
            byte[] responderKey = initiator ? remotePublicKey : local.PublicKey;
            byte[] initiatorNonce = initiator ? local.Nonce : remoteNonce;
            byte[] responderNonce = initiator ? remoteNonce : local.Nonce;
            using var transcript = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            transcript.AppendData(initiatorKey);
            transcript.AppendData(responderKey);
            transcript.AppendData(initiatorNonce);
            transcript.AppendData(responderNonce);
            byte[] salt = transcript.GetHashAndReset();
            HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, material, salt, s_sessionInfo);
            string sasCode = DeriveSasCode(shared, salt);
            ReadOnlySpan<byte> toResponder = material.AsSpan(0, KeySize);
            ReadOnlySpan<byte> toInitiator = material.AsSpan(KeySize, KeySize);
            return new ControlCipher(
                initiator ? toResponder : toInitiator,
                initiator ? toInitiator : toResponder,
                material.AsSpan(KeySize * 2, KeySize),
                salt,
                sasCode);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
            CryptographicOperations.ZeroMemory(material);
        }
    }

    /// <summary>
    /// RFCOMM 用の鍵を導出する (V-07): 向きごとの鍵 (要求側 -> 承認側 / 承認側 -> 要求側) と RFCOMM セッション トークン。
    /// 鍵交換の形式は TCP と同じ (P-256 の ECDH、ソルトは両方の公開鍵と乱数の SHA-256) で、HKDF の用途ラベルだけが違う。
    /// 相手の公開鍵が P-256 でない / 読めなければ CryptographicException。
    /// </summary>
    public static RfcommCipher DeriveRfcomm(Hello local, byte[] remotePublicKey, byte[] remoteNonce, bool initiator)
    {
        using ECDiffieHellman remote = ECDiffieHellman.Create();
        remote.ImportSubjectPublicKeyInfo(remotePublicKey, out _);
        if (remote.KeySize != 256)
        {
            throw new CryptographicException("Peer key is not NIST P-256.");
        }

        byte[] shared = local.Key.DeriveRawSecretAgreement(remote.PublicKey);
        byte[] material = new byte[KeySize * 2 + RfcommTokenBytes];
        try
        {
            using var transcript = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            transcript.AppendData(initiator ? local.PublicKey : remotePublicKey);
            transcript.AppendData(initiator ? remotePublicKey : local.PublicKey);
            transcript.AppendData(initiator ? local.Nonce : remoteNonce);
            transcript.AppendData(initiator ? remoteNonce : local.Nonce);
            byte[] salt = transcript.GetHashAndReset();
            HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, material, salt, s_rfcommInfo);
            string sasCode = DeriveSasCode(shared, salt);
            ReadOnlySpan<byte> toResponder = material.AsSpan(0, KeySize);
            ReadOnlySpan<byte> toInitiator = material.AsSpan(KeySize, KeySize);
            return new RfcommCipher(
                initiator ? toResponder : toInitiator,
                initiator ? toInitiator : toResponder,
                Convert.ToHexString(material, KeySize * 2, RfcommTokenBytes),
                salt,
                sasCode);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
            CryptographicOperations.ZeroMemory(material);
        }
    }

    /// <summary>
    /// 鍵交換トランスクリプトハッシュから人間が目視照合しやすい 6 桁の SAS 確認コード ("000-000") を導出する。
    /// 中間者攻撃で公開鍵が差し替えられると両端のトランスクリプトハッシュが食い違うため、別の番号になる。
    /// </summary>
    public static string DeriveSasCode(ReadOnlySpan<byte> transcriptHash)
    {
        return DeriveSasCode(transcriptHash, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>共有シークレットとトランスクリプトハッシュの双方を束縛して 6 桁の SAS 確認コード ("000-000") を導出する。</summary>
    public static string DeriveSasCode(ReadOnlySpan<byte> ikm, ReadOnlySpan<byte> salt)
    {
        if (ikm.IsEmpty)
        {
            throw new ArgumentException("SAS input key material must not be empty.", nameof(ikm));
        }

        Span<byte> derived = stackalloc byte[sizeof(ulong)];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, derived, salt, s_sasInfo);
            ulong raw = BinaryPrimitives.ReadUInt64BigEndian(derived);
            uint code = (uint)(raw % 1_000_000UL);
            return (code / 1000U).ToString("D3", CultureInfo.InvariantCulture) + "-" +
                   (code % 1000U).ToString("D3", CultureInfo.InvariantCulture);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    /// <summary>連番から 12 バイトの Nonce を作る (先頭 4 バイトは 0、後ろ 8 バイトがビッグエンディアンの連番)。</summary>
    public static void WriteNonce(Span<byte> nonce, ulong counter)
    {
        nonce.Slice(0, 4).Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce.Slice(4), counter);
    }

    /// <summary>データ転送 1 回分の暗号 (送る側はソルトを作って先に送り、受け取る側は届いたソルトで同じ鍵を作る)。</summary>
    public static DataCipher CreateDataCipher(ReadOnlySpan<byte> dataMasterKey, ReadOnlySpan<byte> salt)
    {
        Span<byte> key = stackalloc byte[KeySize];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, dataMasterKey, key, salt, s_dataInfo);
            return new DataCipher(key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// 1 フレームを暗号化する: frame = [長さ 4][暗号文][タグ 16] (frame は plaintext.Length + FrameOverhead 以上)。
    /// 書いたバイト数を返す。plaintext と frame は重ならないこと。
    /// </summary>
    public static int SealFrame(AesGcm aes, ref ulong counter, ReadOnlySpan<byte> plaintext, Span<byte> frame)
    {
        int length = plaintext.Length;
        BinaryPrimitives.WriteInt32BigEndian(frame, length);
        Span<byte> nonce = stackalloc byte[NonceSize];
        WriteNonce(nonce, counter);
        counter++;
        aes.Encrypt(nonce, plaintext, frame.Slice(LengthPrefixSize, length), frame.Slice(LengthPrefixSize + length, TagSize), frame.Slice(0, LengthPrefixSize));
        return length + FrameOverhead;
    }

    /// <summary>
    /// 1 フレームを復号する (lengthPrefix は届いた長さ 4 バイト、sealed は暗号文 + タグ)。改ざん / 順序の入れ替え / 鍵の不一致は
    /// InvalidDataException (呼び出し側はその場で接続を閉じる)。
    /// </summary>
    public static void OpenFrame(AesGcm aes, ref ulong counter, ReadOnlySpan<byte> lengthPrefix, ReadOnlySpan<byte> sealedData, Span<byte> plaintext)
    {
        int length = sealedData.Length - TagSize;
        Span<byte> nonce = stackalloc byte[NonceSize];
        WriteNonce(nonce, counter);
        try
        {
            aes.Decrypt(nonce, sealedData.Slice(0, length), sealedData.Slice(length, TagSize), plaintext.Slice(0, length), lengthPrefix);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("E2EE authentication failed (tampered, reordered or wrong key).", ex);
        }

        counter++;
    }

    /// <summary>制御チャネルの暗号 (送信 / 受信の鍵と連番) とデータ転送の親鍵。</summary>
    internal sealed class ControlCipher : IDisposable
    {
        private readonly AesGcm _send;
        private readonly AesGcm _receive;
        private readonly byte[] _dataMasterKey;
        private ulong _sendCounter;
        private ulong _receiveCounter;

        public ControlCipher(ReadOnlySpan<byte> sendKey, ReadOnlySpan<byte> receiveKey, ReadOnlySpan<byte> dataMasterKey, byte[] transcriptHash, string? sasCode = null)
        {
            _send = new AesGcm(sendKey, TagSize);
            _receive = new AesGcm(receiveKey, TagSize);
            _dataMasterKey = dataMasterKey.ToArray();
            TranscriptHash = transcriptHash;
            SasCode = sasCode ?? DeriveSasCode(transcriptHash);
        }

        /// <summary>
        /// 鍵交換のトランスクリプトのハッシュ (両端の公開鍵と乱数の SHA-256)。両端で同じ値になる。中間者が入ると両側で違う値になるため、
        /// Bluetooth で共有した昇格トークンでこの値に HMAC を付けて交わし、中間者がいないことを確かめる (V-01 / V-03)。秘密ではない。
        /// </summary>
        public byte[] TranscriptHash { get; }

        /// <summary>初回ペアリング時の目視照合に使う 6 桁の確認コード ("000-000")。</summary>
        public string SasCode { get; }

        /// <summary>データ転送の親鍵 (転送ごとの鍵はここからソルトで導出する)。</summary>
        public ReadOnlySpan<byte> DataMasterKey => _dataMasterKey;

        /// <summary>送る 1 行を暗号化する (書き込みの排他の中で呼ぶ)。</summary>
        public int Seal(ReadOnlySpan<byte> plaintext, Span<byte> frame) => SealFrame(_send, ref _sendCounter, plaintext, frame);

        /// <summary>届いた 1 行を復号する (単一の読み手から呼ぶ)。</summary>
        public void Open(ReadOnlySpan<byte> lengthPrefix, ReadOnlySpan<byte> sealedData, Span<byte> plaintext) =>
            OpenFrame(_receive, ref _receiveCounter, lengthPrefix, sealedData, plaintext);

        public void Dispose()
        {
            _send.Dispose();
            _receive.Dispose();
            CryptographicOperations.ZeroMemory(_dataMasterKey);
        }
    }

    /// <summary>データ転送 1 回分の暗号 (送信か受信のどちらか一方だけに使う)。</summary>
    internal sealed class DataCipher : IDisposable
    {
        private readonly AesGcm _aes;
        private ulong _counter;

        public DataCipher(ReadOnlySpan<byte> key)
        {
            _aes = new AesGcm(key, TagSize);
        }

        public int Seal(ReadOnlySpan<byte> plaintext, Span<byte> frame) => SealFrame(_aes, ref _counter, plaintext, frame);

        public void Open(ReadOnlySpan<byte> lengthPrefix, ReadOnlySpan<byte> sealedData, Span<byte> plaintext) =>
            OpenFrame(_aes, ref _counter, lengthPrefix, sealedData, plaintext);

        public void Dispose()
        {
            _aes.Dispose();
        }
    }

    /// <summary>
    /// RFCOMM のメッセージの暗号 (V-07)。1 接続 = 1 操作のため、メッセージごとに [連番 8 (ビッグエンディアン)][暗号文][タグ 16] で封じる。
    /// 連番は向きごとに 1 から増やし、Nonce に使う (向きごとに鍵が違うため衝突しない)。用途の文字列 (HDR / WFD_READY / TEXT / IMAGE) を
    /// AAD にして、別の用途への流用を防ぐ。受け取る側は届いた連番を記録し、同じ連番 (再送) と古すぎる連番を断る。
    /// 複数のスレッドから同時に使ってよい (AesGcm は呼び出しごとに作る)。鍵は Session の寿命で保持する。
    /// </summary>
    internal sealed class RfcommCipher : IDisposable
    {
        /// <summary>記録する受信済みの連番の上限 (超えたら古い半分を捨てて下限を上げる)。</summary>
        private const int ReplayWindow = 1024;
        private readonly byte[] _sendKey;
        private readonly byte[] _receiveKey;
        private readonly object _replayGate = new();
        private readonly HashSet<ulong> _seen = new();
        private long _sendSequence;
        private ulong _floor = 1;
        private ulong _highest;
        private int _disposed;

        public RfcommCipher(ReadOnlySpan<byte> sendKey, ReadOnlySpan<byte> receiveKey, string sessionToken, byte[]? transcriptHash = null, string? sasCode = null)
        {
            _sendKey = sendKey.ToArray();
            _receiveKey = receiveKey.ToArray();
            SessionToken = sessionToken;
            TranscriptHash = transcriptHash ?? Array.Empty<byte>();
            SasCode = sasCode ?? (TranscriptHash.Length > 0 ? DeriveSasCode(TranscriptHash) : "000-000");
        }

        /// <summary>鍵交換から導出した RFCOMM セッション トークン (32 桁の 16 進数。平文の CONNECT_REQ のトークンの代わりに使う)。</summary>
        public string SessionToken { get; }

        /// <summary>RFCOMM 鍵交換のトランスクリプトハッシュ。</summary>
        public byte[] TranscriptHash { get; }

        /// <summary>初回接続承認時に両端の画面へ表示する 6 桁の SAS 確認コード ("000-000")。</summary>
        public string SasCode { get; }

        /// <summary>RFCOMM ファイル送信用のチャンク暗号器を導出する (試行ごとの 16B ソルトと TransferId を束縛)。</summary>
        public RfcommFileCipher CreateFileSender(string? transferId, ReadOnlySpan<byte> attemptSalt)
        {
            ThrowIfClosed();
            return RfcommFileCipher.Create(_sendKey, transferId, attemptSalt);
        }

        /// <summary>RFCOMM ファイル受信用のチャンク復号器を導出する (試行ごとの 16B ソルトと TransferId を束縛)。</summary>
        private readonly object _keyGate = new();

        public RfcommFileCipher CreateFileReceiver(string? transferId, ReadOnlySpan<byte> attemptSalt)
        {
            lock (_keyGate)
            {
                ThrowIfClosed();
                return RfcommFileCipher.Create(_receiveKey, transferId, attemptSalt);
            }
        }

        /// <summary>plaintext を封じる ([連番 8][暗号文][タグ 16])。</summary>
        public byte[] Seal(string purpose, ReadOnlySpan<byte> plaintext)
        {
            byte[] blob = new byte[sizeof(ulong) + plaintext.Length + TagSize];
            Span<byte> nonce = stackalloc byte[NonceSize];
            byte[] aad = Encoding.ASCII.GetBytes(purpose);
            lock (_keyGate)
            {
                ThrowIfClosed();
                ulong sequence = (ulong)Interlocked.Increment(ref _sendSequence);
                BinaryPrimitives.WriteUInt64BigEndian(blob, sequence);
                WriteNonce(nonce, sequence);
                using var aes = new AesGcm(_sendKey, TagSize);
                aes.Encrypt(nonce, plaintext, blob.AsSpan(sizeof(ulong), plaintext.Length), blob.AsSpan(sizeof(ulong) + plaintext.Length, TagSize), aad);
            }
            return blob;
        }

        /// <summary>封じたメッセージを開く。改ざん / 鍵の不一致 / 用途の違い / 再送は InvalidDataException。</summary>
        public byte[] Open(string purpose, ReadOnlySpan<byte> blob)
        {
            if (blob.Length < RfcommSealOverhead)
            {
                throw new InvalidDataException("E2EE RFCOMM message is too short.");
            }

            ulong sequence = BinaryPrimitives.ReadUInt64BigEndian(blob);
            int length = blob.Length - RfcommSealOverhead;
            byte[] plaintext = new byte[length];
            Span<byte> nonce = stackalloc byte[NonceSize];
            WriteNonce(nonce, sequence);
            byte[] aad = Encoding.ASCII.GetBytes(purpose);
            try
            {
                lock (_keyGate)
                {
                    ThrowIfClosed();
                    using var aes = new AesGcm(_receiveKey, TagSize);
                    aes.Decrypt(nonce, blob.Slice(sizeof(ulong), length), blob.Slice(sizeof(ulong) + length, TagSize), plaintext, aad);
                }
            }
            catch (CryptographicException ex)
            {
                throw new InvalidDataException("E2EE RFCOMM authentication failed (tampered or wrong key).", ex);
            }

            lock (_replayGate)
            {
                if (sequence < _floor || !_seen.Add(sequence))
                {
                    CryptographicOperations.ZeroMemory(plaintext);
                    throw new InvalidDataException("E2EE RFCOMM message was replayed.");
                }

                if (sequence > _highest)
                {
                    _highest = sequence;
                }

                if (_seen.Count > ReplayWindow)
                {
                    ulong floor = _highest - ReplayWindow / 2;
                    _seen.RemoveWhere(value => value < floor);
                    _floor = floor;
                }
            }

            return plaintext;
        }

        /// <summary>文字列を封じて Base64 にする (ヘッダーの Sealed / WFD_READY の応答用)。</summary>
        public string SealText(string purpose, string text) => Convert.ToBase64String(Seal(purpose, Encoding.UTF8.GetBytes(text)));

        /// <summary>SealText の逆。Base64 として読めない / 開けなければ InvalidDataException。</summary>
        public string OpenText(string purpose, string sealedText)
        {
            byte[] blob;
            try
            {
                blob = Convert.FromBase64String(sealedText);
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException("E2EE RFCOMM message is not Base64.", ex);
            }

            return Encoding.UTF8.GetString(Open(purpose, blob));
        }

        /// <summary>D-01: 鍵を消す (セッションの終了時 / 引き渡せなかった時)。以後の Seal / Open は InvalidDataException。</summary>
        public void Dispose()
        {
            lock (_keyGate)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                CryptographicOperations.ZeroMemory(_sendKey);
                CryptographicOperations.ZeroMemory(_receiveKey);
            }
            lock (_replayGate)
            {
                _seen.Clear();
            }
        }

        /// <summary>鍵を消した後の使用は失敗させる (消した鍵 = 0 埋めの鍵で暗号化しない)。</summary>
        private void ThrowIfClosed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new InvalidDataException("E2EE RFCOMM session is closed.");
            }
        }
    }

    /// <summary>
    /// Bluetooth RFCOMM ファイル転送本体のチャンク E2EE 暗号器。
    /// READY:&lt;offset&gt; による途中バイトからの再開に対応するため、ファイル先頭からのバイトオフセット (plainOffset) を Nonce と AAD に束縛し、
    /// 試行ごとに 16 バイトのランダムソルトで新しい鍵を導出する (再送時にも同一鍵・同一 Nonce を再利用しない)。
    /// </summary>
    internal sealed class RfcommFileCipher : IDisposable
    {
        private readonly AesGcm _aes;

        private RfcommFileCipher(ReadOnlySpan<byte> key)
        {
            _aes = new AesGcm(key, TagSize);
        }

        public static RfcommFileCipher Create(ReadOnlySpan<byte> directionalKey, string? transferId, ReadOnlySpan<byte> attemptSalt)
        {
            if (attemptSalt.Length != RfcommFileSaltSize)
            {
                throw new ArgumentException("RFCOMM file salt must be 16 bytes.", nameof(attemptSalt));
            }

            string id = string.IsNullOrEmpty(transferId) ? "NONE" : transferId;
            byte[] info = new byte[s_rfcommFilePrefix.Length + Encoding.ASCII.GetByteCount(id)];
            s_rfcommFilePrefix.CopyTo(info, 0);
            Encoding.ASCII.GetBytes(id, 0, id.Length, info, s_rfcommFilePrefix.Length);

            Span<byte> derived = stackalloc byte[KeySize];
            try
            {
                HKDF.DeriveKey(HashAlgorithmName.SHA256, directionalKey, derived, attemptSalt, info);
                return new RfcommFileCipher(derived);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(derived);
            }
        }

        /// <summary>
        /// plainOffset からのチャンクを暗号化し、[平文長 4B BE][暗号文][タグ 16B] を frame に書き込む。書いた総バイト数を返す。
        /// </summary>
        public int SealChunk(ulong plainOffset, ReadOnlySpan<byte> plaintext, Span<byte> frame)
        {
            int length = plaintext.Length;
            BinaryPrimitives.WriteInt32BigEndian(frame, length);
            Span<byte> nonce = stackalloc byte[NonceSize];
            WriteNonce(nonce, plainOffset);
            Span<byte> aad = stackalloc byte[RfcommFileAadSize];
            BinaryPrimitives.WriteUInt64BigEndian(aad, plainOffset);
            BinaryPrimitives.WriteInt32BigEndian(aad.Slice(sizeof(ulong)), length);
            _aes.Encrypt(
                nonce,
                plaintext,
                frame.Slice(LengthPrefixSize, length),
                frame.Slice(LengthPrefixSize + length, TagSize),
                aad);
            return length + RfcommFileChunkOverhead;
        }

        /// <summary>
        /// plainOffset に対応する暗号化チャンクを復号する。オフセットずれ・改ざん・長さ不一致は InvalidDataException。
        /// </summary>
        public void OpenChunk(ulong plainOffset, ReadOnlySpan<byte> lengthPrefix, ReadOnlySpan<byte> sealedBodyAndTag, Span<byte> plaintext)
        {
            int length = sealedBodyAndTag.Length - TagSize;
            int prefixLen = BinaryPrimitives.ReadInt32BigEndian(lengthPrefix);
            if (length < 0 || prefixLen != length)
            {
                throw new InvalidDataException("E2EE RFCOMM file chunk length mismatch.");
            }

            Span<byte> nonce = stackalloc byte[NonceSize];
            WriteNonce(nonce, plainOffset);
            Span<byte> aad = stackalloc byte[RfcommFileAadSize];
            BinaryPrimitives.WriteUInt64BigEndian(aad, plainOffset);
            BinaryPrimitives.WriteInt32BigEndian(aad.Slice(sizeof(ulong)), length);
            try
            {
                _aes.Decrypt(
                    nonce,
                    sealedBodyAndTag.Slice(0, length),
                    sealedBodyAndTag.Slice(length, TagSize),
                    plaintext.Slice(0, length),
                    aad);
            }
            catch (CryptographicException ex)
            {
                throw new InvalidDataException("E2EE RFCOMM file chunk authentication failed.", ex);
            }
        }

        public void Dispose()
        {
            _aes.Dispose();
        }
    }
}

/// <summary>
/// E2EE データフレーム ([長さ 4][暗号文][タグ 16]) を大きな読み出しバッファ (既定 512 KiB) 経由で一括先読みして切り出すリーダー。
/// 未バッファの 2 回 ReadAsync (4 バイト + 本体) とチャンクごとの 4 回の stall.CancelAfter 登録 / 解除を排除し、
/// バッファ内に必要バイト数がある間はカーネル遷移とタイマー操作を一切行わずにフレームを返す。
/// ReceivePayloadAsync で本体と末尾の SHA-256 トレーラーの読み出しに同一インスタンスを共有することで、
/// 先読み済みのトレーラーを取りこぼさずに復号できる。
/// </summary>
internal sealed class BufferedFrameReader : IDisposable
{
    /// <summary>既定の先読みバッファサイズ (1 MiB = 256 KiB チャンク約 4 個分 + トレーラー)。</summary>
    public const int DefaultBufferSize = 1024 * 1024;

    private readonly Stream _stream;
    private readonly TimeSpan _stallTimeout;
    private byte[]? _buffer;
    private int _offset;
    private int _count;

    public BufferedFrameReader(Stream stream, TimeSpan stallTimeout, int bufferSize = DefaultBufferSize)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _stallTimeout = stallTimeout;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(bufferSize, E2ee.FrameOverhead + 1024));
    }

    /// <summary>
    /// E2EE のフレームを 1 つ読む (frame の先頭へ [長さ 4][暗号文][タグ 16])。暗号文の長さを返す。
    /// 長さが 1 - maxLength の範囲外なら InvalidDataException。途中で切れたら EndOfStreamException。
    /// </summary>
    public async ValueTask<int> ReadSealedFrameAsync(byte[] frame, int maxLength, CancellationTokenSource stall)
    {
        await ReadExactAsync(frame.AsMemory(0, E2ee.LengthPrefixSize), stall).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(0, E2ee.LengthPrefixSize));
        if (length <= 0 || length > maxLength || length + E2ee.FrameOverhead > frame.Length)
        {
            throw new InvalidDataException("E2EE data frame has an invalid length.");
        }

        await ReadExactAsync(frame.AsMemory(E2ee.LengthPrefixSize, length + E2ee.TagSize), stall).ConfigureAwait(false);
        return length;
    }

    /// <summary>
    /// destination がいっぱいになるまで読む。バッファ内に必要分が揃っていればシステムコールもタイマー操作も呼ばない。
    /// ネットワーク待ちが発生した間だけ stall に無通信タイムアウトを掛ける。
    /// </summary>
    public async ValueTask ReadExactAsync(Memory<byte> destination, CancellationTokenSource stall)
    {
        byte[] buffer = _buffer ?? throw new ObjectDisposedException(nameof(BufferedFrameReader));
        int filled = 0;
        int needed = destination.Length;
        if (needed == 0)
        {
            return;
        }

        // 先読み済みのバッファから先に渡す (カーネル遷移・タイマー操作なし)。
        stall.Token.ThrowIfCancellationRequested();
        if (_count > 0)
        {
            int take = Math.Min(_count, needed);
            buffer.AsSpan(_offset, take).CopyTo(destination.Span);
            _offset += take;
            _count -= take;
            filled += take;
            if (filled == needed)
            {
                return;
            }
        }

        _offset = 0;
        bool timerArmed = false;
        try
        {
            while (filled < needed)
            {
                stall.CancelAfter(_stallTimeout);
                timerArmed = true;
                int read = await _stream.ReadAsync(buffer.AsMemory(0, buffer.Length), stall.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("Sender closed the data connection early.");
                }

                int take = Math.Min(read, needed - filled);
                buffer.AsSpan(0, take).CopyTo(destination.Span.Slice(filled, take));
                filled += take;
                if (read > take)
                {
                    _offset = take;
                    _count = read - take;
                }
            }
        }
        finally
        {
            if (timerArmed)
            {
                try
                {
                    stall.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                    // 呼び出し側で既に破棄されている場合は無視する。
                }
            }
        }
    }

    public void Dispose()
    {
        byte[]? buf = Interlocked.Exchange(ref _buffer, null);
        if (buf != null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
