using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace _1210M14R10;

/// <summary>相手 PC から受け取った更新パッケージ (P2P 配布) の受け入れ結果。</summary>
internal readonly record struct PeerPackageResult(bool Accepted, string? Version, string Detail);

/// <summary>
/// P2P による新しい版の配布 (インターネットに出られない相手へ、Wi-Fi Direct / Bluetooth で版を渡す)。
/// - 送る側: インストール済みの版が Velopack の packages フォルダに持っている完全パッケージ (ID-版-full.nupkg) を、
///   通常のファイルとして送る (通信の命令は増やさない。古い版の相手にもファイルとしては届く)。
/// - 受ける側: 届いた .nupkg の中の .nuspec から ID と版を読み、このアプリと同じ ID で今より新しい版の時だけ、
///   受け渡し用フォルダ (データフォルダの p2p_update) へ移して [ 更新 vX (受信) ] を出す。
/// - 適用は利用者が [ 更新 ] を押した時だけ: その時に初めて受け渡し用フォルダを更新元 (SimpleFileSource) として
///   Velopack に渡し、packages フォルダへ取り込んで再起動・適用する。押さずに終了しても適用しない
///   (Velopack は packages フォルダの新しい版を次の起動時に自動適用するため、押されるまで packages フォルダへ入れない)。
/// - 受け入れの条件 (2026-11-09 セキュリティ修正 V-04。EvaluatePeerPackageTrust):
///   1. GitHub Releases の公式の完全パッケージの SHA-256 (この PC が確認で取得したもの) と全桁一致する、または
///   2. この PC の 1210M14R10.exe が Authenticode 署名されていて、パッケージ内の 1210M14R10.exe も有効な署名を持ち、署名者
///      (主体者 + 公開鍵) が一致する、または
///   3. この PC が未署名で、settings.json の update.allow_unsigned_peer_update が明示的に true。
///   どれにも当たらなければ更新として取り込まず、通常の受信ファイル (承認済み / Mark of the Web 付き) として残す。
///   適用の前にも同じ条件を確かめ直し、確認のダイアログでは SHA-256 の全 64 桁と、受け入れた根拠を見せる。
/// </summary>
internal sealed partial class AppUpdater
{
    private const string PeerStagingFolderName = "p2p_update";
    private const string FullPackageSuffix = "-full.nupkg";

    private static string PeerStagingDirectory => Path.Combine(AppPaths.DataDirectory, PeerStagingFolderName);

    /// <summary>受け渡し用フォルダにある、相手から受け取って未適用の版 (無ければ null)。</summary>
    public string? PeerPendingVersion { get; private set; }

    /// <summary>適用待ちの受信パッケージの SHA-256 の全 64 桁 (確認の表示用。無ければ null)。</summary>
    public string? PeerPendingSha256 { get; private set; }

    /// <summary>適用待ちの受信パッケージを受け入れた根拠 (公式のダイジェスト一致 / 署名者一致 / 未署名を設定で許可)。</summary>
    public string? PeerPendingTrust { get; private set; }

    /// <summary>適用待ちの受信パッケージの送信元の PC 名 (確認の表示用。分からなければ null)。</summary>
    public string? PeerPendingSource { get; private set; }

    /// <summary>受け渡し用フォルダに、受信パッケージの送信元の PC 名を残すファイル。</summary>
    private const string PeerSourceFileName = "source.txt";

    /// <summary>パッケージの SHA-256 の全 64 桁 (16 進数大文字)。</summary>
    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>パッケージ内のメインの実行ファイルを、署名の検証のために取り出す上限の大きさ。</summary>
    private const long MaxInspectedExecutableBytes = 512L * 1024 * 1024;

    /// <summary>
    /// 受け取ったパッケージを更新として受け入れてよいか (クラスの説明の 1 - 3)。sha256 は全 64 桁、detail は受け入れた根拠 / 断った理由。
    /// ファイルの読み取りと署名の検証があるためスレッドプールで呼ぶ。
    /// </summary>
    private bool EvaluatePeerPackageTrust(string package, string version, out string sha256, out string detail)
    {
        sha256 = ComputeSha256(package);
        string? official = GetOfficialDigest(version);
        if (official != null && CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(official), System.Text.Encoding.ASCII.GetBytes(sha256)))
        {
            detail = "GitHub Releases の公式の SHA-256 と一致";
            return true;
        }

        string? self = Environment.ProcessPath;
        AuthenticodeResult selfSignature = self != null ? AuthenticodeVerifier.Verify(self) : new AuthenticodeResult(false, null, -1);
        if (selfSignature.Valid && selfSignature.Certificate != null)
        {
            using System.Security.Cryptography.X509Certificates.X509Certificate2 selfCertificate = selfSignature.Certificate;
            string? extracted = ExtractMainExecutable(package, Path.GetFileName(self!), out string extractError);
            if (extracted == null)
            {
                detail = "パッケージ内の実行ファイルを確認できません (" + extractError + ")";
                return false;
            }

            try
            {
                AuthenticodeResult packageSignature = AuthenticodeVerifier.Verify(extracted);
                using System.Security.Cryptography.X509Certificates.X509Certificate2? packageCertificate = packageSignature.Certificate;
                if (!packageSignature.Valid || packageCertificate == null)
                {
                    detail = "パッケージ内の実行ファイルに有効な署名がありません (0x" + packageSignature.Error.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) + ")";
                    return false;
                }

                if (!AuthenticodeVerifier.SameSigner(selfCertificate, packageCertificate))
                {
                    detail = "署名者がこの PC の Xedro と違います (" + packageCertificate.Subject + ")";
                    return false;
                }

                detail = "Authenticode 署名の発行者が一致 (" + packageCertificate.Subject + ")";
                return true;
            }
            finally
            {
                TryDeleteVerificationFile(extracted);
            }
        }

#if DEBUG
        if (_allowUnsignedPeerUpdate)
        {
            detail = "署名なし (DEBUG ビルドかつ update.allow_unsigned_peer_update = true で許可)";
            return true;
        }
#endif

        detail = "この版は署名されていないため、P2P で受け取った更新は GitHub Releases の公式の SHA-256 と一致する時だけ受け入れます " +
                 "(この PC で更新を確認してその版を見つけてから受け取るか、settings.json の update.allow_unsigned_peer_update を true にしてください)";
        return false;
    }

    /// <summary>パッケージ (ZIP) の lib/ の下のメインの実行ファイルを一時ファイルへ取り出す (署名の検証用)。無ければ null と理由。</summary>
    private static string? ExtractMainExecutable(string package, string executableName, out string error)
    {
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(package);
            // ZIP 重複エントリ (parser differential 攻撃) を検出して拒否する。
            var seenEntries = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ZipArchiveEntry? matched = null;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string normalizedName = entry.FullName.Replace('\\', '/');
                if (!seenEntries.Add(normalizedName))
                {
                    error = "duplicate zip entry detected: " + normalizedName;
                    return null;
                }

                if (matched == null &&
                    normalizedName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(entry.Name, executableName, StringComparison.OrdinalIgnoreCase))
                {
                    matched = entry;
                }
            }

            if (matched != null)
            {
                if (matched.Length <= 0 || matched.Length > MaxInspectedExecutableBytes)
                {
                    error = "unexpected size " + matched.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return null;
                }

                string directory = Path.Combine(Path.GetTempPath(), "Xedro");
                Directory.CreateDirectory(directory);
                string target = Path.Combine(directory, "verify_" + Guid.NewGuid().ToString("N") + ".exe");
                matched.ExtractToFile(target, overwrite: false);
                error = "";
                return target;
            }

            error = executableName + " not found under lib/";
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    private static void TryDeleteVerificationFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppEventLog.Write(DateTime.Now, "[ WARN ] UPDATE verification file could not be removed: " + path + " (" + ex.Message + ")");
        }
    }

    /// <summary>受け渡し用フォルダに残した送信元の PC 名 (無ければ null)。</summary>
    private string? ReadPeerSource()
    {
        try
        {
            string path = Path.Combine(PeerStagingDirectory, PeerSourceFileName);
            if (!File.Exists(path))
            {
                return null;
            }

            string text = File.ReadAllText(path).Trim();
            return text.Length is > 0 and <= 64 ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>受信したファイル名が Velopack の完全パッケージの形 (ID-版-full.nupkg、同名回避の " (1)" 付きを含む) か。</summary>
    public static bool LooksLikeFullPackage(string fileName)
    {
        string name = Path.GetFileName(fileName);
        return name.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) &&
               name.Contains("-full", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 相手へ送る完全パッケージ (この PC にインストールされている版、または取り込み済みの新しい版)。
    /// インストール版でない / パッケージが残っていなければ false と理由。
    /// </summary>
    public static bool TryGetLocalFullPackage(out string path, out string version, out string error)
    {
        path = "";
        version = "";
        if (!AppPaths.IsVelopackLayout)
        {
            error = "インストール版 (Setup.exe / Portable.zip) ではないため、配れる更新パッケージがありません";
            return false;
        }

        try
        {
            IVelopackLocator locator = VelopackLocator.Current;
            VelopackAsset? asset = locator.GetLatestLocalFullPackage();
            string? packagesDir = locator.PackagesDir;
            if (asset == null || string.IsNullOrEmpty(packagesDir))
            {
                error = "この PC に完全パッケージ (-full.nupkg) が残っていません";
                return false;
            }

            string candidate = Path.Combine(packagesDir, asset.FileName);
            if (!File.Exists(candidate))
            {
                error = "完全パッケージが見つかりません: " + candidate;
                return false;
            }

            path = candidate;
            version = asset.Version?.ToString() ?? "";
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 起動時: 受け渡し用フォルダに前回受け取った版が残っていれば、今より新しい時だけ適用待ちとして復元する。
    /// 適用済み / 古くなった版は消す。ファイルの読み取りがあるためスレッドプールで呼ぶ。
    /// </summary>
    public PeerPackageResult RestorePeerPackage()
    {
        string directory = PeerStagingDirectory;
        if (!AppPaths.IsVelopackLayout || !Directory.Exists(directory))
        {
            return new PeerPackageResult(false, null, "no staged package");
        }

        foreach (string file in Directory.EnumerateFiles(directory, "*" + FullPackageSuffix))
        {
            if (AppEdition.IsPeerPackageCompatibleWithEdition(AppEdition.Current, Path.GetFileName(file)) &&
                TryReadPackageIdentity(file, out string id, out SemanticVersion? version, out _) &&
                IsAcceptablePeerPackage(id, version, out _))
            {
                // 起動時の復元でも受け入れの条件を確かめ直す (当たらなければ受け渡し用フォルダごと消す)。
                if (!EvaluatePeerPackageTrust(file, version!.ToString(), out string sha256, out string trust))
                {
                    DeleteStagingDirectory();
                    return new PeerPackageResult(false, version.ToString(), trust);
                }

                PeerPendingVersion = version.ToString();
                PeerPendingSha256 = sha256;
                PeerPendingTrust = trust;
                PeerPendingSource = ReadPeerSource();
                return new PeerPackageResult(true, PeerPendingVersion, "staged earlier");
            }
        }

        DeleteStagingDirectory();
        return new PeerPackageResult(false, null, "staged package is not newer, removed");
    }

    /// <summary>
    /// 相手から受け取った .nupkg を確かめ、このアプリの新しい版なら受け渡し用フォルダへ移して適用待ちにする。
    /// 受け入れなかった場合はファイルを受信フォルダにそのまま残す (通常の受信ファイルとして扱う)。スレッドプールで呼ぶ。
    /// </summary>
    public async Task<PeerPackageResult> StagePeerPackageAsync(string receivedPath, string? peerName, CancellationToken token)
    {
        if (!AppPaths.IsVelopackLayout)
        {
            return new PeerPackageResult(false, null, "not installed with Setup.exe / Portable.zip");
        }

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!AppEdition.IsPeerPackageCompatibleWithEdition(AppEdition.Current, Path.GetFileName(receivedPath)))
            {
                return new PeerPackageResult(false, null, "package channel does not match " + AppEdition.DisplayName + " edition (" + AppEdition.UpdateChannel + ")");
            }

            if (!TryReadPackageIdentity(receivedPath, out string id, out SemanticVersion? version, out string readError))
            {
                return new PeerPackageResult(false, null, readError);
            }

            if (!IsAcceptablePeerPackage(id, version, out string reason))
            {
                return new PeerPackageResult(false, version?.ToString(), reason);
            }

            string versionText = version!.ToString();
            // 署名 / 公式のダイジェストで確かめられなければ更新として取り込まない (通常の受信ファイルとして残す)。
            if (!EvaluatePeerPackageTrust(receivedPath, versionText, out string sha256, out string trust))
            {
                return new PeerPackageResult(false, versionText, trust);
            }

            string directory = PeerStagingDirectory;
            DeleteStagingDirectory();
            Directory.CreateDirectory(directory);
            string channelPart = AppEdition.IsGestureEdition ? "-" + AppEdition.GestureChannel : "";
            string target = Path.Combine(directory, id + "-" + versionText + channelPart + FullPackageSuffix);
            File.Move(receivedPath, target, overwrite: true);
            if (!string.IsNullOrWhiteSpace(peerName))
            {
                File.WriteAllText(Path.Combine(directory, PeerSourceFileName), peerName.Trim());
            }

            PeerPendingVersion = versionText;
            PeerPendingSha256 = sha256;
            PeerPendingTrust = trust;
            PeerPendingSource = string.IsNullOrWhiteSpace(peerName) ? null : peerName.Trim();
            return new PeerPackageResult(true, versionText, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PeerPackageResult(false, null, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// [ 更新 ] が押された時だけ呼ぶ: 受け渡し用フォルダを更新元にして Velopack へ取り込み、このプロセスの終了後に適用・再起動するよう依頼する。
    /// 呼び出し側はこの後アプリを通常どおり終了させる。失敗したら false と理由。
    /// </summary>
    public async Task<(bool Ok, string Detail)> ApplyPeerPackageAsync(CancellationToken token)
    {
        if (PeerPendingVersion == null)
        {
            return (false, "no package received from a peer");
        }

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string directory = PeerStagingDirectory;
            string? package = null;
            foreach (string file in Directory.EnumerateFiles(directory, "*" + FullPackageSuffix))
            {
                package = file;
                break;
            }

            if (package == null ||
                !AppEdition.IsPeerPackageCompatibleWithEdition(AppEdition.Current, Path.GetFileName(package)) ||
                !TryReadPackageIdentity(package, out string id, out SemanticVersion? version, out string readError))
            {
                PeerPendingVersion = null;
                DeleteStagingDirectory();
                return (false, "received package is missing or does not match edition");
            }

            if (!IsAcceptablePeerPackage(id, version, out string reason))
            {
                PeerPendingVersion = null;
                DeleteStagingDirectory();
                return (false, reason);
            }

            // 適用の直前にも受け入れの条件と SHA-256 を確かめ直す (受け渡し用フォルダの中身が差し替えられていないか)。
            if (!EvaluatePeerPackageTrust(package, version!.ToString(), out string sha256, out string trust) ||
                (PeerPendingSha256 != null && !string.Equals(sha256, PeerPendingSha256, StringComparison.Ordinal)))
            {
                PeerPendingVersion = null;
                DeleteStagingDirectory();
                return (false, "received package failed verification before applying (" + trust + ")");
            }

            // 受け渡し用フォルダの中身から更新一覧 (releases.<channel>.json) を作る。検証済み SHA-256 を引き継ぎ TOCTOU を防ぐ。
            await Task.Run(() => WritePeerFeed(package, id, version!, sha256), token).ConfigureAwait(false);
            var manager = new UpdateManager(new SimpleFileSource(new DirectoryInfo(directory)), CreateUpdateOptions(AppEdition.Current));
            UpdateInfo? info = await Task.Run(() => manager.CheckForUpdatesAsync(), token).ConfigureAwait(false);
            if (info == null)
            {
                PeerPendingVersion = null;
                DeleteStagingDirectory();
                return (false, "received package is not newer than the installed version");
            }

            await Task.Run(() => manager.DownloadUpdatesAsync(info, null, token), token).ConfigureAwait(false);
            if (Interlocked.Exchange(ref _applyRequested, 1) != 0)
            {
                return (false, "an update is already scheduled");
            }

            try
            {
                manager.WaitExitThenApplyUpdates(info.TargetFullRelease, silent: false, restart: true, restartArgs: Array.Empty<string>());
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Volatile.Write(ref _applyRequested, 0);
                return (false, ex.Message);
            }

            // 取り込み済み (packages フォルダへ入った) なので、受け渡し用フォルダは次の起動を待たずに片付ける。
            DeleteStagingDirectory();
            return (true, info.TargetFullRelease.Version?.ToString() ?? PeerPendingVersion);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException)
        {
            return (false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>このアプリと同じ ID で、インストール済みの版より新しいパッケージか。</summary>
    private static bool IsAcceptablePeerPackage(string id, SemanticVersion? version, out string reason)
    {
        IVelopackLocator locator;
        try
        {
            locator = VelopackLocator.Current;
        }
        catch (InvalidOperationException ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!string.Equals(id, locator.AppId, StringComparison.OrdinalIgnoreCase))
        {
            reason = "package id " + id + " is not " + locator.AppId;
            return false;
        }

        SemanticVersion? installed = locator.CurrentlyInstalledVersion;
        if (version == null || (installed != null && version <= installed))
        {
            reason = "v" + (version?.ToString() ?? "?") + " is not newer than the installed v" + (installed?.ToString() ?? "?");
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>.nupkg (ZIP) の直下の .nuspec から ID と版を読む。ZIP / XML として読めなければ false。</summary>
    private static bool TryReadPackageIdentity(string path, out string id, out SemanticVersion? version, out string error)
    {
        id = "";
        version = null;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(path);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (entry.FullName.Contains('/', StringComparison.Ordinal) ||
                    !entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using Stream stream = entry.Open();
                XDocument document = XDocument.Load(stream);
                string? idText = null;
                string? versionText = null;
                foreach (XElement element in document.Descendants())
                {
                    if (idText == null && element.Name.LocalName == "id")
                    {
                        idText = element.Value.Trim();
                    }
                    else if (versionText == null && element.Name.LocalName == "version")
                    {
                        versionText = element.Value.Trim();
                    }
                }

                if (string.IsNullOrEmpty(idText) || versionText == null || !SemanticVersion.TryParse(versionText, out SemanticVersion? parsed))
                {
                    error = "nuspec has no valid id / version";
                    return false;
                }

                id = idText;
                version = parsed;
                error = "";
                return true;
            }

            error = "no .nuspec in the package";
            return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or XmlException)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    /// <summary>受け渡し用フォルダに、そのパッケージ 1 つだけを載せた Velopack の更新一覧 (releases.win.json) を書く。</summary>
    private static void WritePeerFeed(string package, string id, SemanticVersion version, string verifiedSha256)
    {
        string sha1;
        long size;
        using (var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
        {
            size = stream.Length;
            string currentSha256 = Convert.ToHexString(SHA256.HashData(stream));
            if (!string.Equals(currentSha256, verifiedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Peer package was modified after verification (TOCTOU detected).");
            }
            stream.Position = 0;
            sha1 = Convert.ToHexString(SHA1.HashData(stream));
        }

        string feedPath = Path.Combine(Path.GetDirectoryName(package)!, AppEdition.PeerFeedFileName);
        using var output = new FileStream(feedPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WriteStartArray("Assets");
        writer.WriteStartObject();
        writer.WriteString("PackageId", id);
        writer.WriteString("Version", version.ToString());
        writer.WriteString("Type", "Full");
        writer.WriteString("FileName", Path.GetFileName(package));
        writer.WriteString("SHA1", sha1);
        writer.WriteString("SHA256", verifiedSha256);
        writer.WriteNumber("Size", size);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
    }

    private static void DeleteStagingDirectory()
    {
        string directory = PeerStagingDirectory;
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 片付けに失敗しても次の起動で消し直す (古い版は受け入れない)。
            AppEventLog.Write(DateTime.Now, "[ WARN ] UPDATE could not remove " + directory + " (" + ex.Message + ")");
        }
    }
}
