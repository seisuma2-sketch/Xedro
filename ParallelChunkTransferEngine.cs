using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace _1210M14R10;

/// <summary>
/// ネットワーク環境ごとの AP 分離 / ファイアウォール遮断キャッシュ。
/// 学校・大学・公衆 Wi-Fi などで一度でも LAN TCP 到達性確認または並列データ転送が遮断された場合、
/// ネットワーク識別子 (アダプタ ID | IPv4/マスク | ゲートウェイ) ごとに記憶し、同一ネットワーク接続中は
/// 次回以降の LAN 試行を 0ms でスキップして即座に Wi-Fi Direct へ進める。
/// 自宅など別ネットワークへ切り替わった際はキャッシュをクリアし、高速 LAN を即座に復活させる。
/// </summary>
internal sealed class LanIsolationCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(60);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _utcNow;

    public LanIsolationCache(TimeSpan? ttl = null, Func<DateTime>? utcNow = null)
    {
        _ttl = ttl is { Ticks: > 0 } value ? value : DefaultTtl;
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                PurgeExpiredLocked(_utcNow());
                return _entries.Count;
            }
        }
    }

    /// <summary>現在のネットワーク識別子を組み立てる。</summary>
    public static string BuildNetworkKey(string adapterId, IPAddress address, IPAddress mask, string? gateway)
    {
        string gw = string.IsNullOrWhiteSpace(gateway) ? "-" : gateway.Trim();
        return adapterId + "|" + address + "/" + mask + "|" + gw;
    }

    /// <summary>2 つの IPv4 アドレスが同一サブネット上にあるか判定する。</summary>
    public static bool AreOnSameSubnet(IPAddress localAddress, IPAddress peerAddress, IPAddress subnetMask)
    {
        if (localAddress.AddressFamily != AddressFamily.InterNetwork ||
            peerAddress.AddressFamily != AddressFamily.InterNetwork ||
            subnetMask.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        Span<byte> a = stackalloc byte[4];
        Span<byte> b = stackalloc byte[4];
        Span<byte> m = stackalloc byte[4];
        if (!localAddress.TryWriteBytes(a, out _) ||
            !peerAddress.TryWriteBytes(b, out _) ||
            !subnetMask.TryWriteBytes(m, out _))
        {
            return false;
        }

        uint mask = BinaryPrimitives.ReadUInt32BigEndian(m);
        return (BinaryPrimitives.ReadUInt32BigEndian(a) & mask) == (BinaryPrimitives.ReadUInt32BigEndian(b) & mask);
    }

    /// <summary>指定したネットワークが AP 分離環境としてキャッシュされているか (0ms 判定)。</summary>
    public bool TryGetIsolation(string? networkKey, out string detail)
    {
        detail = "";
        if (string.IsNullOrWhiteSpace(networkKey))
        {
            return false;
        }

        DateTime now = _utcNow();
        lock (_gate)
        {
            if (_entries.TryGetValue(networkKey, out Entry entry))
            {
                if (now < entry.ExpiresUtc)
                {
                    detail = entry.Detail;
                    return true;
                }

                _entries.Remove(networkKey);
            }
        }

        return false;
    }

    /// <summary>指定したネットワークを AP 分離 / LAN 遮断環境として記憶する。</summary>
    public void MarkIsolated(string? networkKey, string detail)
    {
        if (string.IsNullOrWhiteSpace(networkKey))
        {
            return;
        }

        DateTime now = _utcNow();
        lock (_gate)
        {
            PurgeExpiredLocked(now);
            _entries[networkKey] = new Entry(string.IsNullOrWhiteSpace(detail) ? "TCP unreachable" : detail, now + _ttl);
        }
    }

    /// <summary>ネットワーク切り替え時 (自宅 Wi-Fi や有線 LAN への移動時) にキャッシュを全消去する。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    private void PurgeExpiredLocked(DateTime now)
    {
        if (_entries.Count == 0)
        {
            return;
        }

        List<string>? expired = null;
        foreach (KeyValuePair<string, Entry> pair in _entries)
        {
            if (pair.Value.ExpiresUtc <= now)
            {
                (expired ??= new List<string>(2)).Add(pair.Key);
            }
        }

        if (expired != null)
        {
            for (int i = 0; i < expired.Count; i++)
            {
                _entries.Remove(expired[i]);
            }
        }
    }

    private readonly record struct Entry(string Detail, DateTime ExpiresUtc);
}

/// <summary>
/// 並列受信時および途中切断からのレジューム時に、256 KiB セグメント単位の完了状態を追跡するビットマップ管理クラス。
/// 複数ストリームから順不同でセグメントが到着しても、先頭から連続して書き込み完了した確定バイト位置 (ContiguousVerifiedBytes) を
/// O(1) 償却で算出し、瞬断後の再開オフセットとして安全に利用できる。
/// </summary>
internal sealed class SegmentTracker
{
    private readonly object _gate = new();
    private readonly bool[] _completed;
    private int _contiguousDone;
    private int _completedCount;
    private long _completedBytes;

    public SegmentTracker(long totalBytes, int chunkSize = ParallelChunkTransferEngine.DefaultChunkSize)
    {
        if (totalBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalBytes));
        }

        if (chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        }

        TotalBytes = totalBytes;
        ChunkSize = chunkSize;
        TotalSegments = totalBytes == 0 ? 0 : (int)((totalBytes + chunkSize - 1) / chunkSize);
        _completed = TotalSegments == 0 ? Array.Empty<bool>() : new bool[TotalSegments];
    }

    public long TotalBytes { get; }
    public int ChunkSize { get; }
    public int TotalSegments { get; }

    /// <summary>先頭から隙間なく書き込みが完了している連続バイト数 (FILE_ACK_RESUME で返す再開位置)。</summary>
    public long ContiguousVerifiedBytes
    {
        get
        {
            lock (_gate)
            {
                if (_contiguousDone >= TotalSegments)
                {
                    return TotalBytes;
                }

                return (long)_contiguousDone * ChunkSize;
            }
        }
    }

    /// <summary>完了済みセグメントの合計バイト数 (順不同到着分を含む進捗表示用)。</summary>
    public long CompletedBytes
    {
        get
        {
            lock (_gate)
            {
                return _completedBytes;
            }
        }
    }

    /// <summary>全セグメントの書き込みが完了したか。</summary>
    public bool IsAllCompleted
    {
        get
        {
            lock (_gate)
            {
                return _completedCount == TotalSegments;
            }
        }
    }

    public bool IsSegmentCompleted(int segmentIndex)
    {
        if ((uint)segmentIndex >= (uint)TotalSegments)
        {
            return false;
        }

        lock (_gate)
        {
            return _completed[segmentIndex];
        }
    }

    /// <summary>セグメント完了を記録し、更新後の合計完了バイト数を返す (重複到着時は二重加算しない)。</summary>
    public long MarkCompleted(int segmentIndex, int plainLength)
    {
        if ((uint)segmentIndex >= (uint)TotalSegments)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentIndex));
        }

        lock (_gate)
        {
            if (!_completed[segmentIndex])
            {
                _completed[segmentIndex] = true;
                _completedCount++;
                _completedBytes += plainLength;
                while (_contiguousDone < TotalSegments && _completed[_contiguousDone])
                {
                    _contiguousDone++;
                }
            }

            return _completedBytes;
        }
    }
}

/// <summary>
/// 4 本並列マルチストリーム TCP + 256 KiB チャンク + RandomAccess ゼロコピー読み書き + インプレース AES-256-GCM 転送エンジン。
/// - 各ストリームは動的に次の未送信セグメント番号を取得 (ワークスティーリング) するため、1 本の TCP コネクションで無線再送が起きても
///   他の 3 本が止まらずに帯域を埋め続け、Wi-Fi Direct 単体でも 10MB/s 以上を安定して維持する。
/// - 受信側は RandomAccess.WriteAsync でファイル内の正確なオフセットへ直接書き込むため、メモリコピーや並び替え待ちが発生しない。
/// - 瞬断や LAN -> Wi-Fi Direct フォールバック時は SegmentTracker の連続完了位置から未完了分だけを再送できる。
/// </summary>
internal static class ParallelChunkTransferEngine
{
    public const int DefaultStreamCount = 4;
    /// <summary>Wi-Fi Direct (安定モード) での推奨ストリーム本数 (半二重無線・MCC 下での再送競合と Bufferbloat を防ぐため 1 本)。</summary>
    public const int WifiDirectStableStreamCount = 1;
    /// <summary>Wi-Fi Direct (ターボモード) での最大ストリーム本数 (最大 2 本に制限)。</summary>
    public const int WifiDirectTurboStreamCount = 2;
    public const int DefaultChunkSize = 262144; // 256 KiB
    public const long MinParallelFileBytes = 2L * 1024 * 1024; // 2 MiB 以上で並列化対象
    public const int ParallelStableSocketBufferBytes = 1024 * 1024; // LAN 並列: 1 MiB / 本 (4 本合計 4 MiB)
    public const int ParallelTurboSocketBufferBytes = 2 * 1024 * 1024; // LAN 並列 Turbo: 2 MiB / 本 (4 本合計 8 MiB)
    /// <summary>Wi-Fi Direct (安定モード) の送信ソケットバッファ (512 KiB。過剰な滞留による Bufferbloat と終盤失速を抑える)。</summary>
    public const int WifiDirectStableSendBufferBytes = 512 * 1024;
    /// <summary>Wi-Fi Direct (ターボモード) の送信ソケットバッファ (1 MiB)。</summary>
    public const int WifiDirectTurboSendBufferBytes = 1024 * 1024;

    /// <summary>セグメントヘッダー長: [8B BE fileOffset][4B BE plainLen] (そのまま AES-GCM の AAD として使用する)。</summary>
    public const int SegmentHeaderBytes = sizeof(ulong) + sizeof(int);
    public const int SegmentFrameOverhead = SegmentHeaderBytes + E2ee.TagSize;
    private const ulong EofOffsetMarker = ulong.MaxValue;

    /// <summary>並列データ接続の認証フレーム識別子 ("DATA2" 5B + TransferId 16B + FileSize 8B BE + StreamIndex 4B BE = 33B)。</summary>
    public static ReadOnlySpan<byte> Data2AuthMagic => "DATA2"u8;
    public const int TransferIdByteLength = 16;
    public const int Data2AuthPlainSize = 5 + TransferIdByteLength + sizeof(long) + sizeof(int);

    private static readonly byte[] s_streamKeyInfoPrefix = Encoding.ASCII.GetBytes("1210M14R10 DATA2 stream v1:");

    /// <summary>ファイルサイズと再開位置から最適なストリーム本数 (1 - 4) を決める (LAN 向けの既定上限)。</summary>
    public static int RecommendStreamCount(long totalBytes, long resumeOffset = 0, int chunkSize = DefaultChunkSize)
    {
        return RecommendStreamCountForLink(totalBytes, isWiFiDirect: false, isTurbo: false, resumeOffset, chunkSize);
    }

    /// <summary>
    /// 経路種別 (Wi-Fi Direct / LAN) と転送モードに応じた最適なストリーム本数を決める。
    /// Wi-Fi Direct では半二重無線・MCC 時の再送競合と Bufferbloat を避けるため安定 1 本・ターボ最大 2 本に制限し、
    /// LAN TCP では従来どおり最大 4 本まで並列化する。
    /// </summary>
    public static int RecommendStreamCountForLink(long totalBytes, bool isWiFiDirect, bool isTurbo, long resumeOffset = 0, int chunkSize = DefaultChunkSize)
    {
        long remaining = Math.Max(0, totalBytes - Math.Max(0, resumeOffset));
        if (remaining <= 0)
        {
            return 0;
        }

        if (remaining < MinParallelFileBytes)
        {
            return 1;
        }

        int maxStreams = isWiFiDirect
            ? (isTurbo ? WifiDirectTurboStreamCount : WifiDirectStableStreamCount)
            : DefaultStreamCount;
        long segments = (remaining + chunkSize - 1) / chunkSize;
        return (int)Math.Clamp(segments, 1, maxStreams);
    }

    /// <summary>DATA2 認証フレームの平文 (33 バイト) を組み立てる。</summary>
    public static void WriteData2AuthPlain(string transferIdHex, long fileSize, int streamIndex, Span<byte> destination)
    {
        if (destination.Length < Data2AuthPlainSize)
        {
            throw new ArgumentException("Destination buffer is too small.", nameof(destination));
        }

        byte[] idBytes = Convert.FromHexString(transferIdHex);
        if (idBytes.Length != TransferIdByteLength)
        {
            throw new ArgumentException("TransferId must be 32 hex chars (16 bytes).", nameof(transferIdHex));
        }

        Data2AuthMagic.CopyTo(destination);
        idBytes.CopyTo(destination.Slice(5, TransferIdByteLength));
        BinaryPrimitives.WriteInt64BigEndian(destination.Slice(5 + TransferIdByteLength, sizeof(long)), fileSize);
        BinaryPrimitives.WriteInt32BigEndian(destination.Slice(5 + TransferIdByteLength + sizeof(long), sizeof(int)), streamIndex);
    }

    /// <summary>DATA2 認証フレームの平文を解析する。</summary>
    public static bool TryParseData2AuthPlain(ReadOnlySpan<byte> plain, out string transferIdHex, out long fileSize, out int streamIndex)
    {
        transferIdHex = "";
        fileSize = 0;
        streamIndex = -1;
        if (plain.Length != Data2AuthPlainSize || !plain.Slice(0, Data2AuthMagic.Length).SequenceEqual(Data2AuthMagic))
        {
            return false;
        }

        transferIdHex = Convert.ToHexString(plain.Slice(5, TransferIdByteLength));
        fileSize = BinaryPrimitives.ReadInt64BigEndian(plain.Slice(5 + TransferIdByteLength, sizeof(long)));
        streamIndex = BinaryPrimitives.ReadInt32BigEndian(plain.Slice(5 + TransferIdByteLength + sizeof(long), sizeof(int)));
        return fileSize >= 0 && streamIndex is >= 0 and < DefaultStreamCount * 2;
    }

    /// <summary>ストリーム番号とソルトから並列ストリーム固有の AES-256-GCM 鍵を導出する。</summary>
    public static byte[] DeriveStreamKey(ReadOnlySpan<byte> dataMasterKey, ReadOnlySpan<byte> streamSalt, int streamIndex)
    {
        string suffix = streamIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        byte[] info = new byte[s_streamKeyInfoPrefix.Length + suffix.Length];
        s_streamKeyInfoPrefix.CopyTo(info, 0);
        Encoding.ASCII.GetBytes(suffix, 0, suffix.Length, info, s_streamKeyInfoPrefix.Length);
        byte[] key = new byte[E2ee.KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, dataMasterKey, key, streamSalt, info);
        return key;
    }

    /// <summary>
    /// 確立済みの 1 - N 本のストリーム群に対して、resumeOffset 以降のファイルセグメントをゼロコピー + インプレース暗号化で並列送信する。
    /// 各ストリームの要素は (Stream, StreamKey, StreamIndex)。
    /// </summary>
    public static async Task SendAcrossStreamsAsync(
        string filePath,
        long fileSize,
        long resumeOffset,
        int chunkSize,
        IReadOnlyList<(Stream Stream, byte[] Key, int StreamIndex)> streams,
        Action<long>? onProgressBytes,
        TransferStats? stats,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(streams);
        if (chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        }

        if (resumeOffset < 0 || resumeOffset > fileSize || (resumeOffset < fileSize && resumeOffset % chunkSize != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(resumeOffset), "Resume offset must align to chunk size.");
        }

        if (streams.Count == 0)
        {
            if (resumeOffset < fileSize)
            {
                throw new InvalidOperationException("At least one stream is required when remaining bytes > 0.");
            }

            onProgressBytes?.Invoke(fileSize);
            return;
        }

        using SafeFileHandle handle = File.OpenHandle(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        int totalSegments = fileSize == 0 ? 0 : (int)((fileSize + chunkSize - 1) / chunkSize);
        int startSegment = fileSize == 0 ? 0 : (int)(resumeOffset / chunkSize);
        var sharedState = new SenderSharedState(startSegment, resumeOffset);
        stats?.Start();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken workerToken = linkedCts.Token;
        var tasks = new Task[streams.Count];
        for (int i = 0; i < streams.Count; i++)
        {
            (Stream stream, byte[] key, int streamIndex) = streams[i];
            tasks[i] = Task.Run(async () =>
            {
                try
                {
                    await RunSendWorkerAsync(
                        handle,
                        fileSize,
                        chunkSize,
                        totalSegments,
                        stream,
                        key,
                        streamIndex,
                        sharedState,
                        onProgressBytes,
                        stats,
                        workerToken).ConfigureAwait(false);
                }
                catch
                {
                    linkedCts.Cancel();
                    throw;
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        if (fileSize == 0 || resumeOffset == fileSize)
        {
            onProgressBytes?.Invoke(fileSize);
        }
    }

    private sealed class SenderSharedState
    {
        public int NextSegment;
        public long SentBytes;

        public SenderSharedState(int startSegment, long initialSentBytes)
        {
            NextSegment = startSegment - 1;
            SentBytes = initialSentBytes;
        }
    }

    private static async Task RunSendWorkerAsync(
        SafeFileHandle handle,
        long fileSize,
        int chunkSize,
        int totalSegments,
        Stream stream,
        byte[] key,
        int streamIndex,
        SenderSharedState state,
        Action<long>? onProgressBytes,
        TransferStats? stats,
        CancellationToken ct)
    {
        byte[] workBuf = ArrayPool<byte>.Shared.Rent(chunkSize + SegmentFrameOverhead);
        byte[] nonce = new byte[E2ee.NonceSize];
        ulong frameSeq = 0;
        try
        {
            using var aes = new AesGcm(key, E2ee.TagSize);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int seg = Interlocked.Increment(ref state.NextSegment);
                if (seg >= totalSegments)
                {
                    break;
                }

                long fileOffset = (long)seg * chunkSize;
                int plainLen = (int)Math.Min(chunkSize, fileSize - fileOffset);

                long diskStart = Stopwatch.GetTimestamp();
                await ReadRandomAccessExactAsync(handle, workBuf.AsMemory(SegmentHeaderBytes, plainLen), fileOffset, ct).ConfigureAwait(false);
                if (stats != null)
                {
                    Interlocked.Add(ref stats.DiskReadWaitTicks, Stopwatch.GetTimestamp() - diskStart);
                }

                // ヘッダー兼 AAD: [8B BE fileOffset][4B BE plainLen]
                BinaryPrimitives.WriteUInt64BigEndian(workBuf.AsSpan(0, sizeof(ulong)), (ulong)fileOffset);
                BinaryPrimitives.WriteInt32BigEndian(workBuf.AsSpan(sizeof(ulong), sizeof(int)), plainLen);
                WriteStreamNonce(nonce, streamIndex, frameSeq++);

                // インプレース暗号化 (平文バッファと暗号文バッファのコピーをゼロ化)
                Span<byte> payloadSpan = workBuf.AsSpan(SegmentHeaderBytes, plainLen);
                aes.Encrypt(
                    nonce,
                    payloadSpan,
                    payloadSpan,
                    workBuf.AsSpan(SegmentHeaderBytes + plainLen, E2ee.TagSize),
                    workBuf.AsSpan(0, SegmentHeaderBytes));

                int totalFrameBytes = SegmentHeaderBytes + plainLen + E2ee.TagSize;
                long netStart = Stopwatch.GetTimestamp();
                await stream.WriteAsync(workBuf.AsMemory(0, totalFrameBytes), ct).ConfigureAwait(false);
                if (stats != null)
                {
                    Interlocked.Add(ref stats.SocketWriteWaitTicks, Stopwatch.GetTimestamp() - netStart);
                }

                long sentTotal = Interlocked.Add(ref state.SentBytes, plainLen);
                stats?.Sample(sentTotal);
                onProgressBytes?.Invoke(sentTotal);
            }

            // 正常終端フレーム (EOF マーカー: offset = ulong.MaxValue, plainLen = 0)
            BinaryPrimitives.WriteUInt64BigEndian(workBuf.AsSpan(0, sizeof(ulong)), EofOffsetMarker);
            BinaryPrimitives.WriteInt32BigEndian(workBuf.AsSpan(sizeof(ulong), sizeof(int)), 0);
            WriteStreamNonce(nonce, streamIndex, frameSeq);
            aes.Encrypt(
                nonce,
                ReadOnlySpan<byte>.Empty,
                Span<byte>.Empty,
                workBuf.AsSpan(SegmentHeaderBytes, E2ee.TagSize),
                workBuf.AsSpan(0, SegmentHeaderBytes));
            await stream.WriteAsync(workBuf.AsMemory(0, SegmentFrameOverhead), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(workBuf);
        }
    }

    /// <summary>
    /// 確立済みの 1 - N 本のストリーム群から並列にセグメントを受信し、インプレース復号後に RandomAccess.WriteAsync で一時ファイルへ直接書き込む。
    /// 途中で切断された場合も書き終えたセグメントは tracker と tempPath に残り、次回の再接続で ContiguousVerifiedBytes から再開できる。
    /// </summary>
    public static async Task ReceiveAcrossStreamsAsync(
        string tempPath,
        long fileSize,
        int chunkSize,
        SegmentTracker tracker,
        IReadOnlyList<(Stream Stream, byte[] Key, int StreamIndex)> streams,
        TimeSpan stallTimeout,
        Action<long>? onProgressBytes,
        TransferStats? stats,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(tempPath);
        ArgumentNullException.ThrowIfNull(tracker);
        ArgumentNullException.ThrowIfNull(streams);

        string? dir = Path.GetDirectoryName(tempPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        bool existed = File.Exists(tempPath);
        FileMode mode = existed ? FileMode.Open : FileMode.CreateNew;
        using SafeFileHandle handle = File.OpenHandle(
            tempPath,
            mode,
            FileAccess.ReadWrite,
            FileShare.None,
            FileOptions.Asynchronous | FileOptions.RandomAccess,
            preallocationSize: !existed && fileSize > 0 ? fileSize : 0);

        if (RandomAccess.GetLength(handle) != fileSize)
        {
            RandomAccess.SetLength(handle, fileSize);
        }

        if (streams.Count == 0)
        {
            if (!tracker.IsAllCompleted)
            {
                throw new EndOfStreamException("No streams provided for incomplete transfer.");
            }

            onProgressBytes?.Invoke(fileSize);
            return;
        }

        stats?.Start();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken workerToken = linkedCts.Token;
        var tasks = new Task[streams.Count];
        for (int i = 0; i < streams.Count; i++)
        {
            (Stream stream, byte[] key, int streamIndex) = streams[i];
            tasks[i] = Task.Run(async () =>
            {
                try
                {
                    await RunReceiveWorkerAsync(
                        handle,
                        fileSize,
                        chunkSize,
                        tracker,
                        stream,
                        key,
                        streamIndex,
                        stallTimeout,
                        onProgressBytes,
                        stats,
                        workerToken).ConfigureAwait(false);
                }
                catch
                {
                    linkedCts.Cancel();
                    throw;
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        RandomAccess.FlushToDisk(handle);

        if (!tracker.IsAllCompleted)
        {
            throw new EndOfStreamException(
                $"Parallel transfer ended before all segments arrived ({tracker.CompletedBytes} / {fileSize} bytes).");
        }

        if (fileSize == 0)
        {
            onProgressBytes?.Invoke(0);
        }
    }

    private static async Task RunReceiveWorkerAsync(
        SafeFileHandle handle,
        long fileSize,
        int chunkSize,
        SegmentTracker tracker,
        Stream stream,
        byte[] key,
        int streamIndex,
        TimeSpan stallTimeout,
        Action<long>? onProgressBytes,
        TransferStats? stats,
        CancellationToken ct)
    {
        byte[] workBuf = ArrayPool<byte>.Shared.Rent(chunkSize + SegmentFrameOverhead);
        byte[] nonce = new byte[E2ee.NonceSize];
        ulong frameSeq = 0;
        using var reader = new BufferedFrameReader(stream, stallTimeout);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            using var aes = new AesGcm(key, E2ee.TagSize);
            while (true)
            {
                long netStart = Stopwatch.GetTimestamp();
                await reader.ReadExactAsync(workBuf.AsMemory(0, SegmentHeaderBytes), stall).ConfigureAwait(false);
                ulong rawOffset = BinaryPrimitives.ReadUInt64BigEndian(workBuf.AsSpan(0, sizeof(ulong)));
                int plainLen = BinaryPrimitives.ReadInt32BigEndian(workBuf.AsSpan(sizeof(ulong), sizeof(int)));

                if (rawOffset == EofOffsetMarker && plainLen == 0)
                {
                    await reader.ReadExactAsync(workBuf.AsMemory(SegmentHeaderBytes, E2ee.TagSize), stall).ConfigureAwait(false);
                    if (stats != null)
                    {
                        Interlocked.Add(ref stats.SocketReadWaitTicks, Stopwatch.GetTimestamp() - netStart);
                    }

                    WriteStreamNonce(nonce, streamIndex, frameSeq);
                    try
                    {
                        aes.Decrypt(
                            nonce,
                            ReadOnlySpan<byte>.Empty,
                            workBuf.AsSpan(SegmentHeaderBytes, E2ee.TagSize),
                            Span<byte>.Empty,
                            workBuf.AsSpan(0, SegmentHeaderBytes));
                    }
                    catch (CryptographicException ex)
                    {
                        throw new InvalidDataException("E2EE DATA2 EOF authentication failed.", ex);
                    }

                    break;
                }

                if (plainLen <= 0 || plainLen > chunkSize ||
                    rawOffset % (ulong)chunkSize != 0 ||
                    rawOffset > (ulong)fileSize ||
                    (long)rawOffset + plainLen > fileSize)
                {
                    throw new InvalidDataException("E2EE DATA2 segment header has invalid offset or length.");
                }

                int expectedLen = (long)rawOffset + plainLen == fileSize
                    ? (int)(fileSize - (long)rawOffset)
                    : chunkSize;
                if (plainLen != expectedLen)
                {
                    throw new InvalidDataException("E2EE DATA2 non-final segment size mismatch.");
                }

                await reader.ReadExactAsync(workBuf.AsMemory(SegmentHeaderBytes, plainLen + E2ee.TagSize), stall).ConfigureAwait(false);
                if (stats != null)
                {
                    Interlocked.Add(ref stats.SocketReadWaitTicks, Stopwatch.GetTimestamp() - netStart);
                }

                WriteStreamNonce(nonce, streamIndex, frameSeq++);
                Span<byte> payloadSpan = workBuf.AsSpan(SegmentHeaderBytes, plainLen);
                try
                {
                    // インプレース復号 (復号済み平文をそのまま RandomAccess.WriteAsync へ渡す)
                    aes.Decrypt(
                        nonce,
                        payloadSpan,
                        workBuf.AsSpan(SegmentHeaderBytes + plainLen, E2ee.TagSize),
                        payloadSpan,
                        workBuf.AsSpan(0, SegmentHeaderBytes));
                }
                catch (CryptographicException ex)
                {
                    throw new InvalidDataException("E2EE DATA2 segment authentication failed.", ex);
                }

                long diskStart = Stopwatch.GetTimestamp();
                await RandomAccess.WriteAsync(handle, workBuf.AsMemory(SegmentHeaderBytes, plainLen), (long)rawOffset, ct).ConfigureAwait(false);
                if (stats != null)
                {
                    Interlocked.Add(ref stats.DiskWriteWaitTicks, Stopwatch.GetTimestamp() - diskStart);
                }

                int segIndex = (int)(rawOffset / (ulong)chunkSize);
                long completedBytes = tracker.MarkCompleted(segIndex, plainLen);
                stats?.Sample(completedBytes);
                onProgressBytes?.Invoke(completedBytes);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(workBuf);
        }
    }

    private static async ValueTask ReadRandomAccessExactAsync(SafeFileHandle handle, Memory<byte> destination, long fileOffset, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = await RandomAccess.ReadAsync(handle, destination.Slice(totalRead), fileOffset + totalRead, ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("Source file was truncated during parallel read.");
            }

            totalRead += read;
        }
    }

    private static void WriteStreamNonce(Span<byte> nonce, int streamIndex, ulong frameSequence)
    {
        BinaryPrimitives.WriteInt32BigEndian(nonce.Slice(0, sizeof(int)), streamIndex);
        BinaryPrimitives.WriteUInt64BigEndian(nonce.Slice(sizeof(int), sizeof(ulong)), frameSequence);
    }
}
