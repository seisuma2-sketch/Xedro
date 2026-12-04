using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// 共有フォルダ (Google Drive for Desktop / OneDrive 等) を介した暗号化遠隔送受信エンジン。
/// - 送信: 指定ファイルを 64KB チャンクの AES-256-GCM で暗号化し、".1210box" として共有フォルダへ書き出す。
/// - 受信: 共有フォルダを FileSystemWatcher で監視し、他の PC が置いた ".1210box" を復号・SHA-256 検証して保存する。
/// - 待機時省電力: 有効化時のみ OS のファイル監視を使い、定期ポーリングは行わない。
/// </summary>
internal sealed class SharedBoxEngine : IDisposable
{
    public const string BoxExtension = ".1210box";
    private const string MagicHeaderV1 = "1210BOX1"; // 旧形式互換 (8 bytes)
    private const string MagicHeaderV2 = "1210BOX2"; // AAD 強化形式 (8 bytes)
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int KeySize = 32;
    private const int TagSize = 16;
    private const int ChunkSize = 65536;
    private const int ChunkAadSize = sizeof(ulong) + sizeof(int) + 1; // chunkIndex(8) + plainLen(4) + isFinal(1)
    private const int Pbkdf2Iterations = 100_000;
    private const int MaxMetaBytes = 64 * 1024;
    private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromSeconds(60);

    private static readonly byte[] s_magicBytesV1 = Encoding.ASCII.GetBytes(MagicHeaderV1);
    private static readonly byte[] s_magicBytesV2 = Encoding.ASCII.GetBytes(MagicHeaderV2);
    private static readonly byte[] s_metaAadV2 = Encoding.ASCII.GetBytes("1210BOX2-META");
    private static readonly byte[] s_hkdfInfo = Encoding.ASCII.GetBytes("1210M14R10 SharedBox v1");

    private readonly string _localSenderTag;
    private readonly ConcurrentDictionary<string, byte> _processingFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _watcherGate = new();

    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _cts;
    private SharedBoxSettings _settings = new();
    private string _receiveDirectory = "";

    public event Action<FileReceivedEventArgs>? FileReceived;
    public event Action<string>? Diagnostic;

    /// <summary>
    /// 危険な拡張子 (.exe, .zip 等) または 100MB 超のファイルを復号・保存する前にユーザー承認を求めるコールバック。
    /// 未設定のまま危険なファイルが届いた場合は安全のため保存を拒否する。
    /// </summary>
    public Func<P2PApprovalRequest, CancellationToken, Task<bool>>? ApprovalRequested { get; set; }

    public SharedBoxEngine(string? customSenderTag = null)
    {
        _localSenderTag = string.IsNullOrWhiteSpace(customSenderTag)
            ? ComputeLocalSenderTag()
            : customSenderTag;
    }

    /// <summary>設定と受信保存先を更新し、必要に応じて監視を開始・停止する。</summary>
    public void ApplySettings(SharedBoxSettings settings, string receiveDirectory)
    {
        _settings = settings ?? new SharedBoxSettings();
        _receiveDirectory = string.IsNullOrWhiteSpace(receiveDirectory)
            ? Path.Combine(AppPaths.DataDirectory, "received_files")
            : receiveDirectory;

        RestartWatcher();
    }

    public void Dispose()
    {
        StopWatcher();
    }

    private void RestartWatcher()
    {
        StopWatcher();

        if (!_settings.Enabled ||
            string.IsNullOrWhiteSpace(_settings.FolderPath) ||
            string.IsNullOrWhiteSpace(_settings.Passphrase) ||
            !Directory.Exists(_settings.FolderPath))
        {
            return;
        }

        CancellationTokenSource cts = new();
        FileSystemWatcher watcher;
        try
        {
            watcher = new FileSystemWatcher(_settings.FolderPath, "*" + BoxExtension)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            cts.Dispose();
            Diagnostic?.Invoke("[ WARN ] SHARED BOX watcher failed: " + ex.Message);
            return;
        }

        watcher.Created += (_, e) => EnqueueIncomingFile(e.FullPath, cts.Token);
        watcher.Changed += (_, e) => EnqueueIncomingFile(e.FullPath, cts.Token);
        watcher.Renamed += (_, e) => EnqueueIncomingFile(e.FullPath, cts.Token);

        lock (_watcherGate)
        {
            _cts = cts;
            _watcher = watcher;
        }

        Diagnostic?.Invoke("[ OK ] SHARED BOX watching: " + _settings.FolderPath);

        // スリープ中やアプリ停止中に相手が置いたファイルを起動直後に 1 回だけ拾う
        _ = Task.Run(() => ScanExistingFilesAsync(cts.Token), cts.Token);
    }

    private void StopWatcher()
    {
        FileSystemWatcher? watcher;
        CancellationTokenSource? cts;
        lock (_watcherGate)
        {
            watcher = _watcher;
            cts = _cts;
            _watcher = null;
            _cts = null;
        }

        if (watcher != null)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // 終了時の破棄エラーは無視
            }
        }

        if (cts != null)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch
            {
                // 破棄時のエラーは無視
            }
        }
    }

    private async Task ScanExistingFilesAsync(CancellationToken ct)
    {
        string folder = _settings.FolderPath;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*" + BoxExtension, SearchOption.TopDirectoryOnly))
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                await ProcessIncomingFileAsync(file, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // 一時的なアクセス失敗は次回通知時に任せる
        }
    }

    private void EnqueueIncomingFile(string fullPath, CancellationToken ct)
    {
        _ = Task.Run(() => ProcessIncomingFileAsync(fullPath, ct), ct);
    }

    private async Task ProcessIncomingFileAsync(string boxFilePath, CancellationToken ct)
    {
        string fileName = Path.GetFileName(boxFilePath);
        if (IsOwnBoxFileName(fileName))
        {
            return;
        }

        if (!_processingFiles.TryAdd(boxFilePath, 0))
        {
            return;
        }

        try
        {
            // Google Drive 同期完了でロックが外れるまで最大数回待つ
            if (!await WaitForFileReadyAsync(boxFilePath, ct).ConfigureAwait(false))
            {
                return;
            }

            string passphrase = _settings.Passphrase;
            if (string.IsNullOrWhiteSpace(passphrase))
            {
                return;
            }

            Directory.CreateDirectory(_receiveDirectory);
            BoxReceiveResult result = await DecryptFileAsync(
                boxFilePath,
                _receiveDirectory,
                passphrase,
                _localSenderTag,
                ct,
                ApprovalRequested,
                enforceRiskyFileApproval: true).ConfigureAwait(false);

            if (result.SkippedOwnFile)
            {
                return;
            }

            if (result.DeclinedByApproval)
            {
                Diagnostic?.Invoke($"[ WARN ] SHARED BOX blocked or declined: {result.OriginalName} ({result.Size:N0} B from {result.SenderName})");
                return;
            }

            if (_settings.DeleteAfterReceive)
            {
                P2PFileReceiver.TryDeleteFile(boxFilePath);
            }

            Diagnostic?.Invoke($"[ OK ] SHARED BOX received: {Path.GetFileName(result.SavedPath)} ({result.Size:N0} B from {result.SenderName})");
            FileReceived?.Invoke(new FileReceivedEventArgs(
                result.SenderName,
                result.SavedPath,
                result.OriginalName,
                result.Size,
                wakeCamera: false,
                route: P2PLinkKind.SharedBox));
        }
        catch (CryptographicException)
        {
            Diagnostic?.Invoke("[ WARN ] SHARED BOX decrypt failed (passphrase mismatch or corrupted): " + fileName);
        }
        catch (OperationCanceledException)
        {
            // キャンセル時は静かに終了
        }
        catch (Exception ex)
        {
            Diagnostic?.Invoke("[ WARN ] SHARED BOX receive error: " + ex.Message);
        }
        finally
        {
            _processingFiles.TryRemove(boxFilePath, out _);
        }
    }

    /// <summary>送信ファイルを暗号化して共有フォルダへ書き出す。</summary>
    public Task<string> SendFileAsync(string sourceFilePath, CancellationToken ct = default)
    {
        if (!_settings.Enabled)
        {
            throw new InvalidOperationException("共有フォルダ連携が無効になっています。設定画面で有効にしてください。");
        }

        if (string.IsNullOrWhiteSpace(_settings.FolderPath) || !Directory.Exists(_settings.FolderPath))
        {
            throw new DirectoryNotFoundException("共有フォルダが見つかりません。設定画面でフォルダを確認してください。");
        }

        if (string.IsNullOrWhiteSpace(_settings.Passphrase))
        {
            throw new InvalidOperationException("共有フォルダの合言葉 (パスフレーズ) が設定されていません。");
        }

        return EncryptFileToBoxAsync(
            sourceFilePath,
            _settings.FolderPath,
            _settings.Passphrase,
            Environment.MachineName,
            _localSenderTag,
            ct);
    }

    // ------------------------------------------------------------------
    // 暗号化・復号の純粋ロジック (単体テスト可能)
    // ------------------------------------------------------------------

    /// <summary>
    /// 元ファイルを 64KB チャンクの AES-256-GCM で暗号化し、指定フォルダに ".1210box" ファイルを出力する。
    /// 書き込み中は ".part" に書き出し、完了後にリネームして同期途中の不完全読み込みを防ぐ。
    /// </summary>
    internal static async Task<string> EncryptFileToBoxAsync(
        string sourceFilePath,
        string boxDirectory,
        string passphrase,
        string senderName,
        string senderTag,
        CancellationToken ct = default)
    {
        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("送信対象のファイルが見つかりません。", sourceFilePath);
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            throw new ArgumentException("パスフレーズが空です。", nameof(passphrase));
        }

        Directory.CreateDirectory(boxDirectory);

        FileInfo info = new(sourceFilePath);
        long fileSize = info.Length;
        string originalName = Path.GetFileName(sourceFilePath);

        // 平文の SHA-256 を先に計算する
        byte[] sha256Bytes;
        using (FileStream hashStream = new(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true))
        {
            sha256Bytes = await SHA256.HashDataAsync(hashStream, ct).ConfigureAwait(false);
        }

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] baseNonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] key = DeriveKey(passphrase, salt);

        var meta = new SharedBoxMetadata
        {
            Name = originalName,
            Sender = string.IsNullOrWhiteSpace(senderName) ? "Unknown" : senderName,
            SenderTag = senderTag,
            Size = fileSize,
            Sha256Hex = Convert.ToHexString(sha256Bytes),
            CreatedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        byte[] metaPlain = JsonSerializer.SerializeToUtf8Bytes(meta, SharedBoxJsonContext.Default.SharedBoxMetadata);

        string uniqueId = $"{DateTimeOffset.UtcNow.UtcTicks}_{RandomNumberGenerator.GetHexString(6, lowercase: true)}";
        string finalName = $"1210_{senderTag}_{uniqueId}{BoxExtension}";
        string finalPath = Path.Combine(boxDirectory, finalName);
        string tempPath = Path.Combine(boxDirectory, $".{Guid.NewGuid():N}{P2PFileReceiver.PartialFileExtension}");

        try
        {
            using AesGcm aes = new(key, TagSize);
            byte[] metaCipher = new byte[metaPlain.Length];
            byte[] metaTag = new byte[TagSize];
            byte[] chunkNonce = new byte[NonceSize];
            BuildChunkNonce(baseNonce, 0, chunkNonce);
            aes.Encrypt(chunkNonce, metaPlain, metaCipher, metaTag, s_metaAadV2);

            await using (FileStream output = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, ChunkSize, useAsync: true))
            {
                await output.WriteAsync(s_magicBytesV2, ct).ConfigureAwait(false);
                await output.WriteAsync(salt, ct).ConfigureAwait(false);
                await output.WriteAsync(baseNonce, ct).ConfigureAwait(false);

                byte[] lenBuf = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, metaCipher.Length);
                await output.WriteAsync(lenBuf, ct).ConfigureAwait(false);
                await output.WriteAsync(metaCipher, ct).ConfigureAwait(false);
                await output.WriteAsync(metaTag, ct).ConfigureAwait(false);

                byte[] plainBuf = ArrayPool<byte>.Shared.Rent(ChunkSize);
                byte[] cipherBuf = ArrayPool<byte>.Shared.Rent(ChunkSize);
                byte[] tagBuf = new byte[TagSize];
                byte[] chunkHeader = new byte[5]; // [4B LE plainLen][1B isFinal]
                byte[] aadBuf = new byte[ChunkAadSize];
                try
                {
                    await using FileStream input = new(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true);
                    ulong chunkIndex = 1;
                    long totalRead = 0;
                    while (true)
                    {
                        int read = await input.ReadAsync(plainBuf.AsMemory(0, ChunkSize), ct).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        totalRead += read;
                        bool isFinal = totalRead >= fileSize;
                        ulong currentIndex = chunkIndex++;
                        BuildChunkNonce(baseNonce, currentIndex, chunkNonce);
                        BuildChunkAad(currentIndex, read, isFinal, aadBuf);
                        aes.Encrypt(
                            chunkNonce,
                            plainBuf.AsSpan(0, read),
                            cipherBuf.AsSpan(0, read),
                            tagBuf,
                            aadBuf);

                        BinaryPrimitives.WriteInt32LittleEndian(chunkHeader.AsSpan(0, 4), read);
                        chunkHeader[4] = isFinal ? (byte)1 : (byte)0;
                        await output.WriteAsync(chunkHeader, ct).ConfigureAwait(false);
                        await output.WriteAsync(cipherBuf.AsMemory(0, read), ct).ConfigureAwait(false);
                        await output.WriteAsync(tagBuf, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(plainBuf);
                    ArrayPool<byte>.Shared.Return(cipherBuf);
                }

                await output.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch
        {
            P2PFileReceiver.TryDeleteFile(tempPath);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// ".1210box" ファイルを復号・SHA-256 検証し、一時ファイルから安全な最終パスへ確定保存する。
    /// enforceRiskyFileApproval が true の場合、P2PFileReceiver.RequiresReceiveApproval に該当する危険ファイル (.exe / .zip / 100MB 超等) は
    /// approvalGate の承認が得られない限り保存しない。
    /// </summary>
    internal static async Task<BoxReceiveResult> DecryptFileAsync(
        string boxFilePath,
        string receiveDirectory,
        string passphrase,
        string localSenderTag,
        CancellationToken ct = default,
        Func<P2PApprovalRequest, CancellationToken, Task<bool>>? approvalGate = null,
        bool enforceRiskyFileApproval = false)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new CryptographicException("パスフレーズが空です。");
        }

        Directory.CreateDirectory(receiveDirectory);

        await using FileStream input = new(boxFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true);

        byte[] header = new byte[s_magicBytesV2.Length + SaltSize + NonceSize + 4];
        await ReadExactlyAsync(input, header, ct).ConfigureAwait(false);

        ReadOnlySpan<byte> magicSpan = header.AsSpan(0, s_magicBytesV2.Length);
        bool isV2 = magicSpan.SequenceEqual(s_magicBytesV2);
        bool isV1 = !isV2 && magicSpan.SequenceEqual(s_magicBytesV1);
        if (!isV2 && !isV1)
        {
            throw new CryptographicException("不正なファイル形式です。");
        }

        byte[] salt = header.AsSpan(s_magicBytesV2.Length, SaltSize).ToArray();
        byte[] baseNonce = header.AsSpan(s_magicBytesV2.Length + SaltSize, NonceSize).ToArray();
        int metaLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(s_magicBytesV2.Length + SaltSize + NonceSize, 4));
        if (metaLen <= 0 || metaLen > MaxMetaBytes)
        {
            throw new CryptographicException("メタデータ長が不正です。");
        }

        byte[] metaCipher = new byte[metaLen];
        byte[] metaTag = new byte[TagSize];
        await ReadExactlyAsync(input, metaCipher, ct).ConfigureAwait(false);
        await ReadExactlyAsync(input, metaTag, ct).ConfigureAwait(false);

        byte[] key = DeriveKey(passphrase, salt);
        string tempPath = P2PFileReceiver.NewTempPath(receiveDirectory);
        try
        {
            using AesGcm aes = new(key, TagSize);
            byte[] metaPlain = new byte[metaLen];
            byte[] chunkNonce = new byte[NonceSize];
            BuildChunkNonce(baseNonce, 0, chunkNonce);
            if (isV2)
            {
                aes.Decrypt(chunkNonce, metaCipher, metaTag, metaPlain, s_metaAadV2);
            }
            else
            {
                aes.Decrypt(chunkNonce, metaCipher, metaTag, metaPlain);
            }

            SharedBoxMetadata? meta = JsonSerializer.Deserialize(metaPlain, SharedBoxJsonContext.Default.SharedBoxMetadata);
            if (meta == null || meta.Size < 0)
            {
                throw new CryptographicException("メタデータの解析に失敗しました。");
            }

            if (!string.IsNullOrEmpty(localSenderTag) &&
                string.Equals(meta.SenderTag, localSenderTag, StringComparison.OrdinalIgnoreCase))
            {
                return new BoxReceiveResult(true, "", meta.Name, meta.Sender, meta.Size);
            }

            string senderName = meta.Sender ?? "SharedBox";
            string safeName = P2PFileReceiver.SanitizeFileName(meta.Name);
            if ((enforceRiskyFileApproval || approvalGate != null) &&
                P2PFileReceiver.RequiresReceiveApproval(safeName, meta.Size))
            {
                if (approvalGate == null)
                {
                    return new BoxReceiveResult(false, "", safeName, senderName, meta.Size, DeclinedByApproval: true);
                }

                string senderLabel = P2PWireProtocol.SanitizePeerName(senderName.AsSpan());
                if (senderLabel.Length == 0)
                {
                    senderLabel = "SharedBox";
                }

                var request = new P2PApprovalRequest(P2PApprovalKind.File, senderLabel + " (共有BOX)", safeName, meta.Size, ApprovalTimeout);
                bool approved = await approvalGate(request, ct).ConfigureAwait(false);
                if (!approved)
                {
                    return new BoxReceiveResult(false, "", safeName, senderName, meta.Size, DeclinedByApproval: true);
                }
            }

            long totalWritten = 0;

            using IncrementalHash sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] chunkHeader = new byte[isV2 ? 5 : 4];
            byte[] aadBuf = new byte[ChunkAadSize];
            byte[] cipherBuf = ArrayPool<byte>.Shared.Rent(ChunkSize);
            byte[] plainBuf = ArrayPool<byte>.Shared.Rent(ChunkSize);
            byte[] tagBuf = new byte[TagSize];
            try
            {
                await using FileStream output = P2PFileReceiver.CreateTempFile(tempPath, meta.Size, ChunkSize);
                ulong chunkIndex = 1;
                while (totalWritten < meta.Size)
                {
                    await ReadExactlyAsync(input, chunkHeader, ct).ConfigureAwait(false);
                    int plainLen = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader.AsSpan(0, 4));
                    if (plainLen <= 0 || plainLen > ChunkSize || totalWritten + plainLen > meta.Size)
                    {
                        throw new CryptographicException("チャンクサイズが不正です。");
                    }

                    bool isFinalFlag = isV2 && chunkHeader[4] != 0;
                    if (isV2 && chunkHeader[4] > 1)
                    {
                        throw new CryptographicException("チャンク終端フラグが不正です。");
                    }

                    await ReadExactlyAsync(input, cipherBuf.AsMemory(0, plainLen), ct).ConfigureAwait(false);
                    await ReadExactlyAsync(input, tagBuf, ct).ConfigureAwait(false);

                    ulong currentIndex = chunkIndex++;
                    BuildChunkNonce(baseNonce, currentIndex, chunkNonce);
                    if (isV2)
                    {
                        BuildChunkAad(currentIndex, plainLen, isFinalFlag, aadBuf);
                        aes.Decrypt(
                            chunkNonce,
                            cipherBuf.AsSpan(0, plainLen),
                            tagBuf,
                            plainBuf.AsSpan(0, plainLen),
                            aadBuf);

                        bool expectedFinal = totalWritten + plainLen == meta.Size;
                        if (isFinalFlag != expectedFinal)
                        {
                            throw new CryptographicException("チャンク終端フラグがファイルサイズと一致しません (切断・改ざんの検知)。");
                        }
                    }
                    else
                    {
                        aes.Decrypt(
                            chunkNonce,
                            cipherBuf.AsSpan(0, plainLen),
                            tagBuf,
                            plainBuf.AsSpan(0, plainLen));
                    }

                    await output.WriteAsync(plainBuf.AsMemory(0, plainLen), ct).ConfigureAwait(false);
                    sha256.AppendData(plainBuf, 0, plainLen);
                    totalWritten += plainLen;
                }

                // 末尾に余分なデータが継ぎ足されていないことも確かめる。
                if (isV2 && await input.ReadAsync(chunkHeader.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                {
                    throw new CryptographicException("暗号化ファイルの末尾に不正な余剰データがあります。");
                }

                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(cipherBuf);
                ArrayPool<byte>.Shared.Return(plainBuf);
            }

            byte[] actualHash = sha256.GetHashAndReset();
            byte[] expectedHash = Convert.FromHexString(meta.Sha256Hex);
            if (!P2PFileReceiver.DigestMatches(actualHash, expectedHash))
            {
                throw new CryptographicException("SHA-256 完全性チェックに失敗しました。");
            }

            string savedPath = P2PFileReceiver.MoveToUniquePath(tempPath, receiveDirectory, safeName);
            return new BoxReceiveResult(false, savedPath, safeName, senderName, meta.Size);
        }
        catch
        {
            P2PFileReceiver.TryDeleteFile(tempPath);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt)
    {
        byte[] master = Rfc2898DeriveBytes.Pbkdf2(
            passphrase,
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySize, salt, s_hkdfInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(master);
        }
    }

    private static void BuildChunkNonce(ReadOnlySpan<byte> baseNonce, ulong chunkIndex, Span<byte> destination)
    {
        baseNonce.CopyTo(destination);
        ulong tail = BinaryPrimitives.ReadUInt64LittleEndian(destination[4..]);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[4..], tail ^ chunkIndex);
    }

    private static void BuildChunkAad(ulong chunkIndex, int plainLen, bool isFinal, Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(0, sizeof(ulong)), chunkIndex);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(sizeof(ulong), sizeof(int)), plainLen);
        destination[sizeof(ulong) + sizeof(int)] = isFinal ? (byte)1 : (byte)0;
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new CryptographicException("ファイルが途中で切れています。");
            }

            offset += read;
        }
    }

    private bool IsOwnBoxFileName(string fileName)
    {
        return fileName.StartsWith("1210_" + _localSenderTag + "_", StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeLocalSenderTag()
    {
        string seed = Environment.MachineName + "|" + Environment.UserName;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
    }

    private static async Task<bool> WaitForFileReadyAsync(string path, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(path))
                {
                    return false;
                }

                await using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return fs.Length > s_magicBytesV2.Length + SaltSize + NonceSize + 4;
            }
            catch (IOException)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        return false;
    }

    internal readonly record struct BoxReceiveResult(
        bool SkippedOwnFile,
        string SavedPath,
        string OriginalName,
        string SenderName,
        long Size,
        bool DeclinedByApproval = false);
}

internal sealed class SharedBoxMetadata
{
    public string Name { get; set; } = "";
    public string Sender { get; set; } = "";
    public string SenderTag { get; set; } = "";
    public long Size { get; set; }
    public string Sha256Hex { get; set; } = "";
    public long CreatedUtc { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(SharedBoxMetadata))]
internal sealed partial class SharedBoxJsonContext : JsonSerializerContext
{
}
