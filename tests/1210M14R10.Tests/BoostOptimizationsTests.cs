using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>
/// 転送パイプライン最適化 (BufferedFrameReader)、オーブサイズプリセット、LAN既定設定・旧設定互換、
/// およびジェスチャーパック展開パス解決のエッジケース検証。
/// </summary>
public sealed class BoostOptimizationsTests
{
    [Fact]
    public async Task BufferedFrameReader_ReadsMultiChunkPayloadAndPrefetchedTrailer()
    {
        byte[] masterKey = RandomNumberGenerator.GetBytes(E2ee.KeySize);
        byte[] salt = RandomNumberGenerator.GetBytes(E2ee.DataSaltSize);
        using E2ee.DataCipher sender = E2ee.CreateDataCipher(masterKey, salt);
        using E2ee.DataCipher receiver = E2ee.CreateDataCipher(masterKey, salt);

        // 64KB x 10 + 端数 123 バイト + 末尾 SHA-256 (32B) を一括ストリームに並べる (先読みでトレーラーまで読み込まれる状況)。
        const int chunkSize = P2PNetworkEngine.ChunkSize;
        byte[] original = RandomNumberGenerator.GetBytes((chunkSize * 10) + 123);
        byte[] expectedDigest = SHA256.HashData(original);

        using var wire = new MemoryStream();
        byte[] sealedBuf = new byte[chunkSize + E2ee.FrameOverhead];
        int offset = 0;
        while (offset < original.Length)
        {
            int take = Math.Min(chunkSize, original.Length - offset);
            int written = sender.Seal(original.AsSpan(offset, take), sealedBuf);
            wire.Write(sealedBuf, 0, written);
            offset += take;
        }

        int trailerWritten = sender.Seal(expectedDigest, sealedBuf);
        wire.Write(sealedBuf, 0, trailerWritten);
        wire.Position = 0;

        using var reader = new BufferedFrameReader(wire, TimeSpan.FromSeconds(5));
        using var stall = new CancellationTokenSource();
        byte[] frame = new byte[chunkSize + E2ee.FrameOverhead];
        using var reconstructed = new MemoryStream(original.Length);
        byte[] plain = new byte[chunkSize];
        int remaining = original.Length;

        while (remaining > 0)
        {
            int length = await reader.ReadSealedFrameAsync(frame, Math.Min(chunkSize, remaining), stall);
            receiver.Open(frame.AsSpan(0, E2ee.LengthPrefixSize), frame.AsSpan(E2ee.LengthPrefixSize, length + E2ee.TagSize), plain.AsSpan(0, length));
            reconstructed.Write(plain, 0, length);
            remaining -= length;
        }

        // 先読みバッファに残っている末尾 SHA-256 トレーラーを取りこぼさずに読めること。
        byte[] trailerFrame = new byte[P2PFileReceiver.Sha256Length + E2ee.FrameOverhead];
        int trailerLen = await reader.ReadSealedFrameAsync(trailerFrame, P2PFileReceiver.Sha256Length, stall);
        Assert.Equal(P2PFileReceiver.Sha256Length, trailerLen);
        byte[] receivedDigest = new byte[P2PFileReceiver.Sha256Length];
        receiver.Open(trailerFrame.AsSpan(0, E2ee.LengthPrefixSize), trailerFrame.AsSpan(E2ee.LengthPrefixSize, trailerLen + E2ee.TagSize), receivedDigest);

        Assert.Equal(original, reconstructed.ToArray());
        Assert.Equal(expectedDigest, receivedDigest);
    }

    [Fact]
    public async Task BufferedFrameReader_HandlesFragmentedStreamReads()
    {
        byte[] masterKey = RandomNumberGenerator.GetBytes(E2ee.KeySize);
        byte[] salt = RandomNumberGenerator.GetBytes(E2ee.DataSaltSize);
        using E2ee.DataCipher sender = E2ee.CreateDataCipher(masterKey, salt);
        using E2ee.DataCipher receiver = E2ee.CreateDataCipher(masterKey, salt);

        byte[] payload1 = RandomNumberGenerator.GetBytes(100);
        byte[] payload2 = RandomNumberGenerator.GetBytes(250);
        using var wire = new MemoryStream();
        byte[] sealedBuf = new byte[512];
        wire.Write(sealedBuf, 0, sender.Seal(payload1, sealedBuf));
        wire.Write(sealedBuf, 0, sender.Seal(payload2, sealedBuf));

        // 1 回の Read で最大 7 バイトしか返さない断片化ストリーム (長さプレフィックス 4 バイト境界をまたぐ)。
        using var trickle = new TrickleStream(wire.ToArray(), maxBytesPerRead: 7);
        using var reader = new BufferedFrameReader(trickle, TimeSpan.FromSeconds(5), bufferSize: 16);
        using var stall = new CancellationTokenSource();
        byte[] frame = new byte[512];
        byte[] plain = new byte[512];

        int len1 = await reader.ReadSealedFrameAsync(frame, 512, stall);
        Assert.Equal(payload1.Length, len1);
        receiver.Open(frame.AsSpan(0, E2ee.LengthPrefixSize), frame.AsSpan(E2ee.LengthPrefixSize, len1 + E2ee.TagSize), plain.AsSpan(0, len1));
        Assert.Equal(payload1, plain.AsSpan(0, len1).ToArray());

        int len2 = await reader.ReadSealedFrameAsync(frame, 512, stall);
        Assert.Equal(payload2.Length, len2);
        receiver.Open(frame.AsSpan(0, E2ee.LengthPrefixSize), frame.AsSpan(E2ee.LengthPrefixSize, len2 + E2ee.TagSize), plain.AsSpan(0, len2));
        Assert.Equal(payload2, plain.AsSpan(0, len2).ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1025)]
    public async Task BufferedFrameReader_RejectsInvalidFrameLength(int invalidLength)
    {
        byte[] raw = new byte[64];
        BinaryPrimitives.WriteInt32BigEndian(raw, invalidLength);
        using var wire = new MemoryStream(raw);
        using var reader = new BufferedFrameReader(wire, TimeSpan.FromSeconds(5));
        using var stall = new CancellationTokenSource();
        byte[] frame = new byte[1024 + E2ee.FrameOverhead];

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await reader.ReadSealedFrameAsync(frame, maxLength: 1024, stall));
    }

    [Fact]
    public async Task BufferedFrameReader_ThrowsEndOfStreamOnTruncatedFrame()
    {
        byte[] raw = new byte[10];
        BinaryPrimitives.WriteInt32BigEndian(raw, 64);
        using var wire = new MemoryStream(raw);
        using var reader = new BufferedFrameReader(wire, TimeSpan.FromSeconds(5));
        using var stall = new CancellationTokenSource();
        byte[] frame = new byte[128 + E2ee.FrameOverhead];

        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await reader.ReadSealedFrameAsync(frame, maxLength: 128, stall));
    }

    [Fact]
    public async Task BufferedFrameReader_CancelsOnStallTimeout()
    {
        using var stalledStream = new HangingStream();
        using var reader = new BufferedFrameReader(stalledStream, TimeSpan.FromMilliseconds(50));
        using var stall = new CancellationTokenSource();
        byte[] frame = new byte[128];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.ReadSealedFrameAsync(frame, maxLength: 64, stall));
    }

    [Theory]
    [InlineData("Small", OrbSizePresets.Small, OrbSizePresets.SmallDiameter)]
    [InlineData("small", OrbSizePresets.Small, OrbSizePresets.SmallDiameter)]
    [InlineData("Medium", OrbSizePresets.Medium, OrbSizePresets.MediumDiameter)]
    [InlineData("Large", OrbSizePresets.Large, OrbSizePresets.LargeDiameter)]
    [InlineData(" LARGE ", OrbSizePresets.Large, OrbSizePresets.LargeDiameter)]
    [InlineData("", OrbSizePresets.Medium, OrbSizePresets.MediumDiameter)]
    [InlineData(null, OrbSizePresets.Medium, OrbSizePresets.MediumDiameter)]
    [InlineData("Giant", OrbSizePresets.Medium, OrbSizePresets.MediumDiameter)]
    public void OrbSizePresets_NormalizeAndGetDiameter(string? raw, string expectedPreset, double expectedDiameter)
    {
        Assert.Equal(expectedPreset, OrbSizePresets.Normalize(raw));
        Assert.Equal(expectedDiameter, OrbSizePresets.GetDiameter(raw));
    }

    [Fact]
    public void HotSyncMerge_KeepsLocalOrbSizePreset()
    {
        var local = new AppSettings();
        local.Ui.OrbSizePreset = OrbSizePresets.Large;
        var incoming = new AppSettings();
        incoming.Ui.OrbSizePreset = OrbSizePresets.Small;

        AppSettings merged = AppSettings.MergeSafeHotSyncSettings(local, incoming);

        Assert.Equal(OrbSizePresets.Large, merged.Ui.OrbSizePreset);
    }

    [Fact]
    public void AppSettings_DefaultsKeepWiFiDirectPrimaryAndIgnoreRemovedWifiPowerBoostKey()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.Network.AllowLanPath);
        Assert.True(defaults.Network.WifiDirectEnabled);
        Assert.Equal(OrbSizePresets.Medium, defaults.Ui.OrbSizePreset);

        // 旧 settings.json に撤去済みの wifi_power_boost_enabled が残っていても安全に読み込めること。
        string temp = Path.Combine(Path.GetTempPath(), "m14_settings_compat_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(temp, """
                {
                  "network": {
                    "allow_lan_path": true,
                    "wifi_power_boost_enabled": true
                  },
                  "ui": {
                    "orb_size_preset": "Large"
                  }
                }
                """);
            AppSettings loaded = AppSettings.Load(temp);
            Assert.True(loaded.Network.AllowLanPath);
            Assert.Equal(OrbSizePresets.Large, loaded.Ui.OrbSizePreset);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    [Theory]
    [InlineData("python")]
    [InlineData("python_runtime")]
    [InlineData("")]
    public void VisionRuntimeInstaller_ResolvesExtractedPythonRoot(string subFolder)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "m14_vision_root_" + Guid.NewGuid().ToString("N"));
        try
        {
            string expectedDir = string.IsNullOrEmpty(subFolder) ? tempDir : Path.Combine(tempDir, subFolder);
            Directory.CreateDirectory(expectedDir);
            File.WriteAllText(Path.Combine(expectedDir, "python.exe"), "stub");

            string resolved = VisionRuntimeInstaller.ResolveExtractedPythonRoot(tempDir);

            Assert.Equal(expectedDir, resolved);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BufferedFrameReader_RespectsAlreadyCancelledTokenEvenOnBufferHit()
    {
        byte[] masterKey = RandomNumberGenerator.GetBytes(E2ee.KeySize);
        byte[] salt = RandomNumberGenerator.GetBytes(E2ee.DataSaltSize);
        using E2ee.DataCipher sender = E2ee.CreateDataCipher(masterKey, salt);

        byte[] p1 = RandomNumberGenerator.GetBytes(32);
        byte[] p2 = RandomNumberGenerator.GetBytes(32);
        using var wire = new MemoryStream();
        byte[] sealedBuf = new byte[128];
        wire.Write(sealedBuf, 0, sender.Seal(p1, sealedBuf));
        wire.Write(sealedBuf, 0, sender.Seal(p2, sealedBuf));
        wire.Position = 0;

        using var reader = new BufferedFrameReader(wire, TimeSpan.FromSeconds(5));
        using var stall = new CancellationTokenSource();
        byte[] frame = new byte[128];

        // 1 フレーム目を読むと 2 フレーム目も先読みバッファに入る。
        int len1 = await reader.ReadSealedFrameAsync(frame, 64, stall);
        Assert.Equal(p1.Length, len1);

        // キャンセル済みトークンなら先読みヒット時でも即座にキャンセルされること。
        stall.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.ReadSealedFrameAsync(frame, 64, stall));
    }

    [Fact]
    public void VisionRuntimeInstaller_ReplaceDirectorySafely_ReplacesExistingAndRestoresOnFailure()
    {
        string root = Path.Combine(Path.GetTempPath(), "m14_vision_replace_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            string target = Path.Combine(root, "python");
            string source1 = Path.Combine(root, "stage1");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "marker.txt"), "old");
            Directory.CreateDirectory(source1);
            File.WriteAllText(Path.Combine(source1, "marker.txt"), "new");

            // 既存の target を source1 で安全に置換できること。
            VisionRuntimeInstaller.ReplaceDirectorySafely(source1, target);
            Assert.Equal("new", File.ReadAllText(Path.Combine(target, "marker.txt")));
            Assert.False(Directory.Exists(source1));

            // 存在しない source で失敗した場合、既存の target が復元されること。
            string missingSource = Path.Combine(root, "does_not_exist");
            Assert.Throws<DirectoryNotFoundException>(() =>
                VisionRuntimeInstaller.ReplaceDirectorySafely(missingSource, target));
            Assert.True(Directory.Exists(target));
            Assert.Equal("new", File.ReadAllText(Path.Combine(target, "marker.txt")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>1 回の ReadAsync で最大 maxBytesPerRead バイトしか返さないテスト用ストリーム。</summary>
    private sealed class TrickleStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxBytesPerRead;
        private int _pos;

        public TrickleStream(byte[] data, int maxBytesPerRead)
        {
            _data = data;
            _maxBytesPerRead = maxBytesPerRead;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int remaining = _data.Length - _pos;
            if (remaining <= 0)
            {
                return ValueTask.FromResult(0);
            }

            int take = Math.Min(remaining, Math.Min(buffer.Length, _maxBytesPerRead));
            _data.AsSpan(_pos, take).CopyTo(buffer.Span);
            _pos += take;
            return ValueTask.FromResult(take);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>キャンセルされるまで永遠に返らない無通信テスト用ストリーム。</summary>
    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
