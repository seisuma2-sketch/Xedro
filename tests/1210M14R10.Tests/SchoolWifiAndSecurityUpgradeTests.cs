using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>
/// 学校 Wi-Fi 対策 (AP 分離キャッシュ・超高速プローブ)、4 本並列ゼロコピー TCP 転送、TCP レジューム、
/// 6 桁 SAS 確認コード、長期認証トークンハッシュ偽装防止、DPAPI 合言葉保護、SharedBox AAD / 承認ガード、
/// RFCOMM ファイル E2EE、Python SHA-256 強制検証、および既定設定 (CpuAmbientAura / PhotoAutoLoad OFF) の総合単体テスト。
/// </summary>
public sealed class SchoolWifiAndSecurityUpgradeTests : IDisposable
{
    private readonly string _tempRoot;

    public SchoolWifiAndSecurityUpgradeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "1210_upgrade_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // 一時フォルダ削除失敗は無視する。
        }
    }

    // ==================================================================
    // 1. 4本並列マルチストリーム TCP + RandomAccess ゼロコピー整合性テスト
    // ==================================================================

    [Fact]
    public async Task ParallelTransfer_4StreamsWithJitter_RoundTripsAndMatchesSha256()
    {
        int chunkSize = ParallelChunkTransferEngine.DefaultChunkSize; // 256 KiB
        byte[] payload = RandomNumberGenerator.GetBytes((chunkSize * 14) + 34567); // 約 3.6 MiB (15 セグメント)
        byte[] expectedSha256 = SHA256.HashData(payload);

        string srcFile = Path.Combine(_tempRoot, "parallel_src.bin");
        string dstTemp = Path.Combine(_tempRoot, "parallel_dst.part");
        await File.WriteAllBytesAsync(srcFile, payload);

        byte[] masterKey = RandomNumberGenerator.GetBytes(E2ee.KeySize);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(8);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        const int streamCount = ParallelChunkTransferEngine.DefaultStreamCount;
        var senderClients = new List<TcpClient>(streamCount);
        var receiverClients = new List<TcpClient>(streamCount);
        var delayedWrappers = new List<DelayedWriteStream>(1);
        try
        {
            var senderStreams = new List<(Stream Stream, byte[] Key, int StreamIndex)>(streamCount);
            var receiverStreams = new List<(Stream Stream, byte[] Key, int StreamIndex)>(streamCount);

            for (int i = 0; i < streamCount; i++)
            {
                Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync();
                var client = new TcpClient { NoDelay = true };
                client.SendBufferSize = ParallelChunkTransferEngine.ParallelStableSocketBufferBytes;
                client.ReceiveBufferSize = ParallelChunkTransferEngine.ParallelStableSocketBufferBytes;
                await client.ConnectAsync(IPAddress.Loopback, port);
                TcpClient serverClient = await acceptTask;
                serverClient.NoDelay = true;

                senderClients.Add(client);
                receiverClients.Add(serverClient);

                byte[] salt = RandomNumberGenerator.GetBytes(E2ee.DataSaltSize);
                byte[] sendKey = ParallelChunkTransferEngine.DeriveStreamKey(masterKey, salt, i);
                byte[] recvKey = ParallelChunkTransferEngine.DeriveStreamKey(masterKey, salt, i);

                // ストリーム 0 だけに書き込み遅延を入れてセグメント到着順を意図的に入れ替え、ワークスティーリングと RandomAccess 配置を検証する。
                Stream sendStream = client.GetStream();
                if (i == 0)
                {
                    var delayed = new DelayedWriteStream(sendStream, TimeSpan.FromMilliseconds(12));
                    delayedWrappers.Add(delayed);
                    sendStream = delayed;
                }

                senderStreams.Add((sendStream, sendKey, i));
                receiverStreams.Add((serverClient.GetStream(), recvKey, i));
            }

            var tracker = new SegmentTracker(payload.Length, chunkSize);
            var sendStats = new TransferStats();
            var recvStats = new TransferStats();

            using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Task recvTask = ParallelChunkTransferEngine.ReceiveAcrossStreamsAsync(
                dstTemp,
                payload.Length,
                chunkSize,
                tracker,
                receiverStreams,
                TimeSpan.FromSeconds(2),
                null,
                recvStats,
                testCts.Token);

            Task sendTask = ParallelChunkTransferEngine.SendAcrossStreamsAsync(
                srcFile,
                payload.Length,
                resumeOffset: 0,
                chunkSize,
                senderStreams,
                null,
                sendStats,
                testCts.Token);

            await Task.WhenAll(sendTask, recvTask);

            Assert.True(tracker.IsAllCompleted);
            Assert.Equal(payload.Length, tracker.ContiguousVerifiedBytes);
            Assert.Equal(payload.Length, tracker.CompletedBytes);

            byte[] reconstructed = await File.ReadAllBytesAsync(dstTemp);
            Assert.Equal(payload.Length, reconstructed.Length);
            Assert.Equal(expectedSha256, SHA256.HashData(reconstructed));
        }
        finally
        {
            foreach (TcpClient c in senderClients) c.Dispose();
            foreach (TcpClient c in receiverClients) c.Dispose();
            listener.Stop();
        }
    }

    // ==================================================================
    // 2. TCP レジュームテスト (50% 切断 -> 残りバイトのみ再送 -> SHA-256 完全一致)
    // ==================================================================

    [Fact]
    public async Task ParallelTransfer_DisconnectMidway_ResumesFromVerifiedOffsetAndSendsOnlyRemainingBytes()
    {
        int chunkSize = ParallelChunkTransferEngine.DefaultChunkSize; // 256 KiB
        // 12 セグメント (3 MiB + 端数)
        byte[] payload = RandomNumberGenerator.GetBytes((chunkSize * 12) + 8192);
        byte[] expectedSha256 = SHA256.HashData(payload);

        string srcFile = Path.Combine(_tempRoot, "resume_src.bin");
        string dstTemp = Path.Combine(_tempRoot, "resume_dst.part");
        await File.WriteAllBytesAsync(srcFile, payload);

        byte[] masterKey = RandomNumberGenerator.GetBytes(E2ee.KeySize);
        var tracker = new SegmentTracker(payload.Length, chunkSize);

        // 第 1 回試行: 6 セグメント分を送った直後にソケット切断を発生させる (学校 Wi-Fi の途中遮断を模擬)。
        var listener1 = new TcpListener(IPAddress.Loopback, 0);
        listener1.Start(4);
        int port1 = ((IPEndPoint)listener1.LocalEndpoint).Port;
        try
        {
            Task<TcpClient> acceptTask = listener1.AcceptTcpClientAsync();
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, port1);
            using TcpClient server = await acceptTask;

            byte[] salt = RandomNumberGenerator.GetBytes(E2ee.DataSaltSize);
            byte[] key1 = ParallelChunkTransferEngine.DeriveStreamKey(masterKey, salt, 0);
            byte[] key2 = ParallelChunkTransferEngine.DeriveStreamKey(masterKey, salt, 0);

            int frameBytes = chunkSize + ParallelChunkTransferEngine.SegmentFrameOverhead;
            var faultStream = new ByteLimitWriteStream(client.GetStream(), maxBytesBeforeDrop: frameBytes * 6, onDrop: () => client.Dispose());

            Task recvAttempt1 = ParallelChunkTransferEngine.ReceiveAcrossStreamsAsync(
                dstTemp,
                payload.Length,
                chunkSize,
                tracker,
                new (Stream, byte[], int)[] { (server.GetStream(), key2, 0) },
                TimeSpan.FromSeconds(5),
                null,
                null,
                CancellationToken.None);

            await Assert.ThrowsAnyAsync<Exception>(() =>
                ParallelChunkTransferEngine.SendAcrossStreamsAsync(
                    srcFile,
                    payload.Length,
                    resumeOffset: 0,
                    chunkSize,
                    new (Stream, byte[], int)[] { (faultStream, key1, 0) },
                    null,
                    null,
                    CancellationToken.None));

            await Assert.ThrowsAnyAsync<Exception>(() => recvAttempt1);
        }
        finally
        {
            listener1.Stop();
        }

        // 途中までの連続完了セグメントが保持されていること (約 50% = 6 チャンク分)。
        long resumeOffset = tracker.ContiguousVerifiedBytes;
        Assert.Equal(chunkSize * 6L, resumeOffset);
        Assert.False(tracker.IsAllCompleted);
        Assert.True(File.Exists(dstTemp));

        // 第 2 回試行 (Wi-Fi Direct 切り替え後のレジュームを模擬): 4 本並列で resumeOffset から再開し、残りのバイトだけが流れることを確認する。
        var listener2 = new TcpListener(IPAddress.Loopback, 0);
        listener2.Start(8);
        int port2 = ((IPEndPoint)listener2.LocalEndpoint).Port;
        const int resumeStreams = 4;
        var clients2 = new List<TcpClient>(resumeStreams);
        var servers2 = new List<TcpClient>(resumeStreams);
        var counters = new List<CountingWriteStream>(resumeStreams);
        try
        {
            var sendList = new List<(Stream Stream, byte[] Key, int StreamIndex)>(resumeStreams);
            var recvList = new List<(Stream Stream, byte[] Key, int StreamIndex)>(resumeStreams);

            for (int i = 0; i < resumeStreams; i++)
            {
                Task<TcpClient> acceptTask = listener2.AcceptTcpClientAsync();
                var c = new TcpClient { NoDelay = true };
                await c.ConnectAsync(IPAddress.Loopback, port2);
                TcpClient s = await acceptTask;
                clients2.Add(c);
                servers2.Add(s);

                byte[] salt = RandomNumberGenerator.GetBytes(E2ee.DataSaltSize);
                var counter = new CountingWriteStream(c.GetStream());
                counters.Add(counter);
                sendList.Add((counter, ParallelChunkTransferEngine.DeriveStreamKey(masterKey, salt, i), i));
                recvList.Add((s.GetStream(), ParallelChunkTransferEngine.DeriveStreamKey(masterKey, salt, i), i));
            }

            Task recvAttempt2 = ParallelChunkTransferEngine.ReceiveAcrossStreamsAsync(
                dstTemp,
                payload.Length,
                chunkSize,
                tracker,
                recvList,
                TimeSpan.FromSeconds(10),
                null,
                null,
                CancellationToken.None);

            Task sendAttempt2 = ParallelChunkTransferEngine.SendAcrossStreamsAsync(
                srcFile,
                payload.Length,
                resumeOffset,
                chunkSize,
                sendList,
                null,
                null,
                CancellationToken.None);

            await Task.WhenAll(sendAttempt2, recvAttempt2);

            Assert.True(tracker.IsAllCompleted);
            Assert.Equal(payload.Length, tracker.ContiguousVerifiedBytes);

            // 第 2 回目で送信された総バイト数が「残り 50% + フレームヘッダー/タグ」だけであり、前半の 1.5 MiB を再送していないこと。
            long remainingPlain = payload.Length - resumeOffset;
            long wireSentInResume = 0;
            foreach (CountingWriteStream cs in counters)
            {
                wireSentInResume += cs.BytesWritten;
            }

            Assert.True(wireSentInResume < remainingPlain + 4096, $"Expected only remaining ~{remainingPlain} B on wire, got {wireSentInResume} B");
            Assert.Equal(expectedSha256, SHA256.HashData(await File.ReadAllBytesAsync(dstTemp)));
        }
        finally
        {
            foreach (TcpClient c in clients2) c.Dispose();
            foreach (TcpClient s in servers2) s.Dispose();
            listener2.Stop();
        }
    }

    // ==================================================================
    // 3. 学校 Wi-Fi 対策: AP 分離キャッシュによる 0ms 即時スキップと自宅復帰クリア
    // ==================================================================

    [Fact]
    public void LanIsolationCache_SkipsSchoolNetworkInZeroMs_AndClearsOnNetworkChange()
    {
        DateTime now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var cache = new LanIsolationCache(TimeSpan.FromMinutes(30), () => now);

        string schoolKey = LanIsolationCache.BuildNetworkKey(
            "{ADAPTER-WIFI}",
            IPAddress.Parse("10.24.18.92"),
            IPAddress.Parse("255.255.0.0"),
            "10.24.0.1");
        string homeKey = LanIsolationCache.BuildNetworkKey(
            "{ADAPTER-WIFI}",
            IPAddress.Parse("192.168.1.25"),
            IPAddress.Parse("255.255.255.0"),
            "192.168.1.1");

        Assert.False(cache.TryGetIsolation(schoolKey, out _));

        // 1 回目のプローブ失敗で学校 Wi-Fi を AP 分離環境として登録
        cache.MarkIsolated(schoolKey, "TCP 50055 timeout at 650 ms");

        // 2 回目以降は TCP 接続待ちを行わず即座 (0ms 相当) にキャッシュヒットすること
        long sw = Stopwatch.GetTimestamp();
        bool isolated = cache.TryGetIsolation(schoolKey, out string detail);
        TimeSpan lookupElapsed = Stopwatch.GetElapsedTime(sw);

        Assert.True(isolated);
        Assert.Contains("650 ms", detail, StringComparison.Ordinal);
        Assert.True(lookupElapsed < TimeSpan.FromMilliseconds(5));

        // 別のネットワーク (自宅 Wi-Fi) のキーには影響しないこと
        Assert.False(cache.TryGetIsolation(homeKey, out _));

        // ネットワーク切り替え時 (RefreshNics の lanChanged 相当) の Clear で学校キャッシュも即座に解除されること
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGetIsolation(schoolKey, out _));

        // 再登録後、TTL 経過で自動失効すること
        cache.MarkIsolated(schoolKey, "mid-transfer firewall reset");
        now = now.AddMinutes(31);
        Assert.False(cache.TryGetIsolation(schoolKey, out _));
    }

    [Fact]
    public void SmartLanSettings_ClampsProbeTimeoutTo500Through800Ms_AndChecksSubnets()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.Network.AllowLanPath); // アイドル時の UDP 50057 探索は完全 OFF 維持
        Assert.True(defaults.Network.SmartLanProbeEnabled);
        Assert.Equal(650, defaults.Network.LanProbeTimeoutMs);
        Assert.Equal(TimeSpan.FromMilliseconds(650), P2PNetworkEngine.ResolveLanProbeTimeout(defaults.Network));

        var tooLow = new NetworkSettings { LanProbeTimeoutMs = 100 };
        var tooHigh = new NetworkSettings { LanProbeTimeoutMs = 2500 };
        Assert.Equal(TimeSpan.FromMilliseconds(500), P2PNetworkEngine.ResolveLanProbeTimeout(tooLow));
        Assert.Equal(TimeSpan.FromMilliseconds(800), P2PNetworkEngine.ResolveLanProbeTimeout(tooHigh));

        Assert.True(LanIsolationCache.AreOnSameSubnet(
            IPAddress.Parse("192.168.10.12"),
            IPAddress.Parse("192.168.10.99"),
            IPAddress.Parse("255.255.255.0")));
        Assert.False(LanIsolationCache.AreOnSameSubnet(
            IPAddress.Parse("10.10.1.15"),
            IPAddress.Parse("10.10.2.15"),
            IPAddress.Parse("255.255.255.0")));
    }

    [Fact]
    public void FileResumeWireProtocol_ParsesAndValidatesAllFields()
    {
        string id = Guid.NewGuid().ToString("N").ToUpperInvariant();
        string sha = Convert.ToHexString(SHA256.HashData("hello"u8));
        string offer = P2PWireProtocol.FormatFileResumeOffer(id, 4, 10_485_760L, sha, "lecture:notes.pdf");

        Assert.True(P2PWireProtocol.TryParseFileResumeOffer(
            offer, out string parsedId, out int streams, out long size, out string parsedSha, out string safeName));
        Assert.Equal(id, parsedId);
        Assert.Equal(4, streams);
        Assert.Equal(10_485_760L, size);
        Assert.Equal(sha, parsedSha);
        Assert.Equal("lecture_notes.pdf", safeName);

        string ack = P2PWireProtocol.FormatFileResumeAck(524_288L, 4);
        Assert.True(P2PWireProtocol.TryParseFileResumeAck(ack, 10_485_760L, out long offset, out int accepted));
        Assert.Equal(524_288L, offset);
        Assert.Equal(4, accepted);

        // 全完了済み応答 (offset == size, streams == 0) は有効、未完了で streams == 0 は無効
        Assert.True(P2PWireProtocol.TryParseFileResumeAck("1000:0", 1000, out _, out _));
        Assert.False(P2PWireProtocol.TryParseFileResumeAck("500:0", 1000, out _, out _));
    }

    // ==================================================================
    // 4. 6桁 SAS 確認コード & 長期認証トークンハッシュによる偽装防止テスト
    // ==================================================================

    [Fact]
    public void Sas6DigitCode_AgreesOnHonestExchange_AndDiffersUnderMitm()
    {
        using E2ee.Hello alice = E2ee.Hello.Create();
        using E2ee.Hello bob = E2ee.Hello.Create();

        using E2ee.RfcommCipher aliceRfcomm = E2ee.DeriveRfcomm(alice, bob.PublicKey, bob.Nonce, initiator: true);
        using E2ee.RfcommCipher bobRfcomm = E2ee.DeriveRfcomm(bob, alice.PublicKey, alice.Nonce, initiator: false);

        Assert.Matches(@"^\d{3}-\d{3}$", aliceRfcomm.SasCode);
        Assert.Equal(aliceRfcomm.SasCode, bobRfcomm.SasCode);

        using E2ee.ControlCipher aliceTcp = E2ee.Derive(alice, bob.PublicKey, bob.Nonce, initiator: true);
        using E2ee.ControlCipher bobTcp = E2ee.Derive(bob, alice.PublicKey, alice.Nonce, initiator: false);
        Assert.Equal(aliceTcp.SasCode, bobTcp.SasCode);

        // 中間者 Mallory が公開鍵を差し替えた場合、Alice 側と Bob 側のトランスクリプトが食い違い SAS が不一致になること。
        using E2ee.Hello mallory = E2ee.Hello.Create();
        using E2ee.RfcommCipher aliceToMallory = E2ee.DeriveRfcomm(alice, mallory.PublicKey, mallory.Nonce, initiator: true);
        using E2ee.RfcommCipher bobToMallory = E2ee.DeriveRfcomm(bob, mallory.PublicKey, mallory.Nonce, initiator: false);
        Assert.NotEqual(aliceToMallory.SasCode, bobToMallory.SasCode);
    }

    [Fact]
    public void TrustedPeerAuthHash_PreventsBluetoothMacAndNameSpoofing()
    {
        using var responderEngine = new P2PNetworkEngine(new NetworkSettings());
        using var honestPeerEngine = new P2PNetworkEngine(new NetworkSettings());
        using var attackerEngine = new P2PNetworkEngine(new NetworkSettings());

        const string peerName = "CLASSMATE-PC";
        const ulong peerMac = 0x112233445566UL;

        using E2ee.Hello firstHello = E2ee.Hello.Create();
        (string honestPub, string honestSig) = honestPeerEngine.CreateConnectIdentityProof(firstHello.Line);
        Assert.True(P2PNetworkEngine.VerifyConnectIdentityProof(honestPub, honestSig, firstHello.Line, out string honestAuthHash));
        Assert.Equal(64, honestAuthHash.Length);

        // 初回接続承認後に正規ピアの長期認証ハッシュを登録
        responderEngine.RecordTrustedPeer(peerName, peerMac, honestAuthHash);

        // 正規ピアの再接続: 新しいエフェメラル鍵に対する正規の ECDSA 署名があるため自動承認されること
        using E2ee.Hello reconnectHello = E2ee.Hello.Create();
        (string reconPub, string reconSig) = honestPeerEngine.CreateConnectIdentityProof(reconnectHello.Line);
        Assert.True(P2PNetworkEngine.VerifyConnectIdentityProof(reconPub, reconSig, reconnectHello.Line, out string reconHash));
        var req1 = new P2PApprovalRequest(P2PApprovalKind.Connection, peerName, null, 0, TimeSpan.FromSeconds(10));
        Assert.True(responderEngine.TryAutoApprove(req1, peerName, peerMac, reconHash));
        Assert.True(req1.IsCompleted);

        // 攻撃者が同じ PC 名と Bluetooth MAC を偽装しても、長期秘密鍵を持たない (署名なし / 別鍵署名) 場合は自動承認を拒否すること
        using E2ee.Hello spoofHello = E2ee.Hello.Create();
        (string attackerPub, string attackerSig) = attackerEngine.CreateConnectIdentityProof(spoofHello.Line);
        Assert.True(P2PNetworkEngine.VerifyConnectIdentityProof(attackerPub, attackerSig, spoofHello.Line, out string attackerHash));

        var reqSpoofKey = new P2PApprovalRequest(P2PApprovalKind.Connection, peerName, null, 0, TimeSpan.FromSeconds(10));
        Assert.False(responderEngine.TryAutoApprove(reqSpoofKey, peerName, peerMac, attackerHash));
        Assert.False(reqSpoofKey.IsCompleted);

        var reqNoProof = new P2PApprovalRequest(P2PApprovalKind.Connection, peerName, null, 0, TimeSpan.FromSeconds(10));
        Assert.False(responderEngine.TryAutoApprove(reqNoProof, peerName, peerMac, verifiedPeerAuthHash: null));
        Assert.False(reqNoProof.IsCompleted);
    }

    // ==================================================================
    // 5. DPAPI 合言葉保護 & 旧平文マイグレーション & 既定 OFF 設定テスト
    // ==================================================================

    [Fact]
    public void SharedBoxPassphrase_ProtectedByDpapi_NoPlaintextInJson_AndMigratesLegacy()
    {
        string settingsPath = Path.Combine(_tempRoot, "settings_dpapi.json");
        const string secret = "Campus-SharedBox-Passphrase#2026";

        var settings = new AppSettings();
        // コンポーネント 3 の既定値確認
        Assert.False(settings.Ui.CpuAmbientAura);
        Assert.False(settings.Hook.PhotoAutoLoadEnabled);

        settings.SharedBox.Enabled = true;
        settings.SharedBox.Passphrase = secret;
        Assert.True(settings.TrySave(settingsPath, out string? saveError), saveError);

        string rawJson = File.ReadAllText(settingsPath);
        Assert.DoesNotContain(secret, rawJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"passphrase\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"encrypted_passphrase\"", rawJson, StringComparison.Ordinal);

        AppSettings reloaded = AppSettings.Load(settingsPath);
        Assert.Equal(secret, reloaded.SharedBox.Passphrase);

        // 旧版の平文 passphrase を含む settings.json を読み込んだ際、自動で DPAPI 形式へ移行してディスク上の平文を消去すること
        string legacyPath = Path.Combine(_tempRoot, "settings_legacy.json");
        const string legacySecret = "OldPlaintextPass123!";
        File.WriteAllText(legacyPath, "{\"shared_box\":{\"enabled\":true,\"passphrase\":\"" + legacySecret + "\"}}");

        AppSettings migrated = AppSettings.Load(legacyPath);
        Assert.Equal(legacySecret, migrated.SharedBox.Passphrase);

        string migratedJson = File.ReadAllText(legacyPath);
        Assert.DoesNotContain(legacySecret, migratedJson, StringComparison.Ordinal);
        Assert.Contains("\"encrypted_passphrase\"", migratedJson, StringComparison.Ordinal);
    }

    // ==================================================================
    // 6. SharedBox 危険ファイル承認ガード & AAD (チャンク改ざん・末尾切断検知)
    // ==================================================================

    [Fact]
    public async Task SharedBox_EnforcesApprovalOnExecutableAndZip_AndAllowsSafeImage()
    {
        string srcDir = Path.Combine(_tempRoot, "sb_src");
        string boxDir = Path.Combine(_tempRoot, "sb_box");
        string recvDir = Path.Combine(_tempRoot, "sb_recv");
        Directory.CreateDirectory(srcDir);

        string exeFile = Path.Combine(srcDir, "installer.exe");
        string pngFile = Path.Combine(srcDir, "slide.png");
        await File.WriteAllBytesAsync(exeFile, new byte[] { 0x4D, 0x5A, 1, 2, 3 });
        await File.WriteAllBytesAsync(pngFile, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

        string exeBox = await SharedBoxEngine.EncryptFileToBoxAsync(exeFile, boxDir, "pw123", "PC-SENDER", "1111aaaa");
        string pngBox = await SharedBoxEngine.EncryptFileToBoxAsync(pngFile, boxDir, "pw123", "PC-SENDER", "1111aaaa");

        // 1. 承認コールバック未設定 (または拒否) の場合、.exe は保存されずブロックされること
        SharedBoxEngine.BoxReceiveResult blocked = await SharedBoxEngine.DecryptFileAsync(
            exeBox, recvDir, "pw123", "2222bbbb", CancellationToken.None, approvalGate: null, enforceRiskyFileApproval: true);
        Assert.True(blocked.DeclinedByApproval);
        Assert.Empty(Directory.GetFiles(recvDir));

        SharedBoxEngine.BoxReceiveResult declined = await SharedBoxEngine.DecryptFileAsync(
            exeBox,
            recvDir,
            "pw123",
            "2222bbbb",
            CancellationToken.None,
            approvalGate: (_, _) => Task.FromResult(false),
            enforceRiskyFileApproval: true);
        Assert.True(declined.DeclinedByApproval);
        Assert.Empty(Directory.GetFiles(recvDir));

        // 2. 安全な画像 (.png, <= 100MB) は承認プロンプトなしで自動受信できること
        bool promptCalledForPng = false;
        SharedBoxEngine.BoxReceiveResult safeResult = await SharedBoxEngine.DecryptFileAsync(
            pngBox,
            recvDir,
            "pw123",
            "2222bbbb",
            CancellationToken.None,
            approvalGate: (_, _) =>
            {
                promptCalledForPng = true;
                return Task.FromResult(false);
            },
            enforceRiskyFileApproval: true);
        Assert.False(promptCalledForPng);
        Assert.False(safeResult.DeclinedByApproval);
        Assert.True(File.Exists(safeResult.SavedPath));

        // 3. ユーザーが明示承認した時は .exe も復号・保存されること
        SharedBoxEngine.BoxReceiveResult approved = await SharedBoxEngine.DecryptFileAsync(
            exeBox,
            recvDir,
            "pw123",
            "2222bbbb",
            CancellationToken.None,
            approvalGate: (req, _) =>
            {
                Assert.Equal("installer.exe", req.FileName);
                return Task.FromResult(true);
            },
            enforceRiskyFileApproval: true);
        Assert.False(approved.DeclinedByApproval);
        Assert.True(File.Exists(approved.SavedPath));
    }

    [Fact]
    public async Task SharedBox_ChunkAad_DetectsFlagTamperAndTruncation()
    {
        string srcDir = Path.Combine(_tempRoot, "aad_src");
        string boxDir = Path.Combine(_tempRoot, "aad_box");
        string recvDir = Path.Combine(_tempRoot, "aad_recv");
        Directory.CreateDirectory(srcDir);

        string srcFile = Path.Combine(srcDir, "archive.dat");
        byte[] data = RandomNumberGenerator.GetBytes(150 * 1024); // 3 チャンク
        await File.WriteAllBytesAsync(srcFile, data);

        string boxPath = await SharedBoxEngine.EncryptFileToBoxAsync(srcFile, boxDir, "aad-pass", "PC-A", "aaaa1111");
        byte[] rawBox = await File.ReadAllBytesAsync(boxPath);

        // 末尾のタグやチャンク終端を改ざん / 切断したファイルを拒否すること
        string tamperedPath = Path.Combine(boxDir, "tampered.1210box");
        byte[] tampered = (byte[])rawBox.Clone();
        tampered[^20] ^= 0xFF;
        await File.WriteAllBytesAsync(tamperedPath, tampered);

        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            SharedBoxEngine.DecryptFileAsync(tamperedPath, recvDir, "aad-pass", "bbbb2222"));

        string truncatedPath = Path.Combine(boxDir, "truncated.1210box");
        await File.WriteAllBytesAsync(truncatedPath, rawBox.AsSpan(0, rawBox.Length - 1024).ToArray());

        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            SharedBoxEngine.DecryptFileAsync(truncatedPath, recvDir, "aad-pass", "bbbb2222"));
    }

    // ==================================================================
    // 7. RFCOMM ファイル本体 E2EE (RfcommFileCipher) & 途中オフセット再開テスト
    // ==================================================================

    [Fact]
    public void RfcommFileCipher_SupportsArbitraryResumeOffset_AndRejectsWrongOffsetOrTamper()
    {
        using E2ee.Hello initHello = E2ee.Hello.Create();
        using E2ee.Hello respHello = E2ee.Hello.Create();
        using E2ee.RfcommCipher senderSession = E2ee.DeriveRfcomm(initHello, respHello.PublicKey, respHello.Nonce, initiator: true);
        using E2ee.RfcommCipher receiverSession = E2ee.DeriveRfcomm(respHello, initHello.PublicKey, initHello.Nonce, initiator: false);

        string transferId = Guid.NewGuid().ToString("N");
        byte[] fullPlain = RandomNumberGenerator.GetBytes(180_000);
        const int resumeAt = 70_000;

        byte[] attemptSalt = RandomNumberGenerator.GetBytes(E2ee.RfcommFileSaltSize);
        using E2ee.RfcommFileCipher sender = senderSession.CreateFileSender(transferId, attemptSalt);
        using E2ee.RfcommFileCipher receiver = receiverSession.CreateFileReceiver(transferId, attemptSalt);

        // READY:70000 からの再開送信を模擬
        byte[] slice = fullPlain.AsSpan(resumeAt, 65536).ToArray();
        byte[] frame = new byte[slice.Length + E2ee.RfcommFileChunkOverhead];
        int written = sender.SealChunk((ulong)resumeAt, slice, frame);
        Assert.Equal(frame.Length, written);

        byte[] opened = new byte[slice.Length];
        receiver.OpenChunk(
            (ulong)resumeAt,
            frame.AsSpan(0, E2ee.LengthPrefixSize),
            frame.AsSpan(E2ee.LengthPrefixSize),
            opened);
        Assert.Equal(slice, opened);

        // 異なるファイルオフセットへの差し込み (リプレイ / スプライス攻撃) は AAD & Nonce 不一致で拒否されること
        Assert.Throws<InvalidDataException>(() =>
            receiver.OpenChunk(
                plainOffset: 0,
                frame.AsSpan(0, E2ee.LengthPrefixSize),
                frame.AsSpan(E2ee.LengthPrefixSize),
                opened));
    }

    // ==================================================================
    // 8. Python ランタイム導入の SHA-256 強制検証テスト
    // ==================================================================

    [Fact]
    public async Task VisionRuntimeInstaller_RejectsNullOrWrongSha256_AndVerifiesChecksumParsing()
    {
        // 1. expectedSha256 が null または空の場合はネットワーク通信前に即座に拒否すること
        (bool okNull, string? errNull) = await VisionRuntimeInstaller.DownloadAndInstallAsync(
            "https://github.com/seisuma2-sketch/1210M14R10/releases/latest/download/vision-runtime-win-x64.zip",
            expectedSha256: null,
            progress: null,
            CancellationToken.None);
        Assert.False(okNull);
        Assert.Contains("SHA-256", errNull ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. ローカルテスト用 HTTP サーバーから ZIP を配信し、ハッシュ不一致が確実に拒否されることを検証する
        string zipPath = Path.Combine(_tempRoot, "fake_runtime.zip");
        using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = zip.CreateEntry("python/python.exe");
            await using Stream s = entry.Open();
            await s.WriteAsync("stub-python"u8.ToArray());
        }

        byte[] zipBytes = await File.ReadAllBytesAsync(zipPath);
        string realSha = Convert.ToHexString(SHA256.HashData(zipBytes));
        string wrongSha = new('0', 64);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task serverTask = ServeSingleHttpResponseAsync(listener, zipBytes);
        try
        {
            (bool okWrong, string? errWrong) = await VisionRuntimeInstaller.DownloadAndInstallAsync(
                $"http://127.0.0.1:{port}/vision-runtime-win-x64.zip",
                expectedSha256: wrongSha,
                progress: null,
                CancellationToken.None);
            await serverTask;

            Assert.False(okWrong);
            Assert.Equal("SHA-256 mismatch", errWrong);
        }
        finally
        {
            listener.Stop();
        }

        // 3. SHA256SUMS.txt 形式の解析テスト
        string sumsText = realSha.ToLowerInvariant() + " *vision-runtime-win-x64.zip\n";
        Assert.Equal(realSha, VisionRuntimeInstaller.ExtractSha256FromChecksumText(sumsText, VisionRuntimeInstaller.RuntimePackAssetName));
    }

    private static async Task ServeSingleHttpResponseAsync(TcpListener listener, byte[] body)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync();
        await using NetworkStream stream = client.GetStream();
        byte[] reqBuf = new byte[1024];
        _ = await stream.ReadAsync(reqBuf);

        string header = "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: application/zip\r\n" +
                        "Content-Length: " + body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\r\n" +
                        "Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    // ==================================================================
    // テスト用ストリームラッパー
    // ==================================================================

    private sealed class DelayedWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly TimeSpan _delay;

        public DelayedWriteStream(Stream inner, TimeSpan delay)
        {
            _inner = inner;
            _delay = delay;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(_delay, cancellationToken).ConfigureAwait(false);
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    }

    private sealed class ByteLimitWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        private readonly Action? _onDrop;
        private long _written;

        public ByteLimitWriteStream(Stream inner, long maxBytesBeforeDrop, Action? onDrop)
        {
            _inner = inner;
            _limit = maxBytesBeforeDrop;
            _onDrop = onDrop;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_written + buffer.Length > _limit)
            {
                int allowed = (int)Math.Max(0, _limit - _written);
                if (allowed > 0)
                {
                    await _inner.WriteAsync(buffer.Slice(0, allowed), cancellationToken).ConfigureAwait(false);
                    await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                _onDrop?.Invoke();
                throw new IOException("Simulated mid-transfer network drop.");
            }

            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            _written += buffer.Length;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CountingWriteStream : Stream
    {
        private readonly Stream _inner;
        public long BytesWritten { get; private set; }

        public CountingWriteStream(Stream inner)
        {
            _inner = inner;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            BytesWritten += buffer.Length;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count);
            BytesWritten += count;
        }
    }

    [Fact]
    public void RecommendStreamCountForLink_LimitsWifiDirectAndKeepsLanParallel()
    {
        const long size100MiB = 100L * 1024 * 1024;
        const long size1MiB = 1L * 1024 * 1024;

        Assert.Equal(1, ParallelChunkTransferEngine.RecommendStreamCountForLink(size100MiB, isWiFiDirect: true, isTurbo: false));
        Assert.Equal(2, ParallelChunkTransferEngine.RecommendStreamCountForLink(size100MiB, isWiFiDirect: true, isTurbo: true));
        Assert.Equal(4, ParallelChunkTransferEngine.RecommendStreamCountForLink(size100MiB, isWiFiDirect: false, isTurbo: false));
        Assert.Equal(1, ParallelChunkTransferEngine.RecommendStreamCountForLink(size1MiB, isWiFiDirect: false, isTurbo: true));
        Assert.Equal(0, ParallelChunkTransferEngine.RecommendStreamCountForLink(0, isWiFiDirect: true, isTurbo: false));
    }

    [Fact]
    public void TransferWlanGuard_UpfrontThreshold_700MiB()
    {
        const long size699MiB = 699L * 1024 * 1024;
        const long size700MiB = 700L * 1024 * 1024;

        Assert.False(TransferWlanGuard.ShouldSuspendUpfront(size699MiB, enabled: true));
        Assert.True(TransferWlanGuard.ShouldSuspendUpfront(size700MiB, enabled: true));
        Assert.False(TransferWlanGuard.ShouldSuspendUpfront(size700MiB, enabled: false));
    }

    [Fact]
    public void TransferWlanGuard_DynamicEtaThreshold_10Minutes()
    {
        const long total600MiB = 600L * 1024 * 1024;
        const long sent5MiB = 5L * 1024 * 1024;
        const long sent50MiB = 50L * 1024 * 1024;

        // 8 秒未満は判定しない
        Assert.False(TransferWlanGuard.ShouldSuspendDynamically(total600MiB, sent5MiB, TimeSpan.FromSeconds(5), enabled: true));
        // 10 秒で 5 MiB (0.5 MiB/s) -> 残り 595 MiB ≒ 19.8 分 >= 10 分 -> 発動
        Assert.True(TransferWlanGuard.ShouldSuspendDynamically(total600MiB, sent5MiB, TimeSpan.FromSeconds(10), enabled: true));
        // 10 秒で 50 MiB (5.0 MiB/s) -> 残り 550 MiB ≒ 1.8 分 < 10 分 -> 発動しない
        Assert.False(TransferWlanGuard.ShouldSuspendDynamically(total600MiB, sent50MiB, TimeSpan.FromSeconds(10), enabled: true));
        // 無効時は発動しない
        Assert.False(TransferWlanGuard.ShouldSuspendDynamically(total600MiB, sent5MiB, TimeSpan.FromSeconds(10), enabled: false));
    }

    [Fact]
    public void FormatEtaRemaining_FormatsSecondsMinutesAndHours()
    {
        Assert.Equal("まもなく完了", MainWindow.FormatEtaRemaining(0.4));
        Assert.Equal("残り 15秒", MainWindow.FormatEtaRemaining(14.2));
        Assert.Equal("残り 2分10秒", MainWindow.FormatEtaRemaining(130.0));
        Assert.Equal("残り 1時間05分", MainWindow.FormatEtaRemaining(3900.0));
        Assert.Equal("", MainWindow.FormatEtaRemaining(-1.0));
    }
}
