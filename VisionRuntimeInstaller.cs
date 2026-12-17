using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// コア版 (Python 未同梱) 向けのジェスチャーパック (vision-runtime-win-x64.zip) オンデマンド導入エンジン。
/// - 導入先は UserData\python\ とし、Velopack のアプリ本体更新でも消えないようにする。
/// - ダウンロード後に必須の SHA-256 定数時間照合と ZipSlip 対策を行ってから原子的に配置する (未検証展開を禁止)。
/// </summary>
internal static class VisionRuntimeInstaller
{
    public const string RuntimePackAssetName = "vision-runtime-win-x64.zip";
    private const string Sha256DigestPrefix = "sha256:";

    private static readonly HttpClient s_http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = ResilientDns.ConnectAsync,
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Xedro/1.7");
        return client;
    }

    /// <summary>同梱またはオンデマンド導入済みの Python ランタイムが存在するか。</summary>
    public static bool IsBundledRuntimePresent()
    {
        string appPy = Path.Combine(AppPaths.AppDirectory, "python", "python.exe");
        if (File.Exists(appPy))
        {
            return true;
        }

        string userPy = Path.Combine(AppPaths.DataDirectory, "python", "python.exe");
        return File.Exists(userPy);
    }

    /// <summary>
    /// GitHub リポジトリの最新リリース API (HTTPS) からジェスチャーパックのダウンロード URL と公式 SHA-256 ダイジェストを取得する。
    /// アセットの digest フィールド ("sha256:...") または同梱の .sha256 ファイルから 64 桁 16 進ハッシュを解決できない場合は失敗させる。
    /// </summary>
    public static async Task<(string? DownloadUrl, string? Sha256Hex, string? Error)> ResolveLatestReleaseRuntimeAsync(
        string githubRepositoryUrl,
        CancellationToken cancellationToken)
    {
        if (!TryExtractGithubOwnerRepo(githubRepositoryUrl, out string ownerRepo))
        {
            return (null, null, "invalid GitHub repository URL");
        }

        string apiUrl = "https://api.github.com/repos/" + ownerRepo + "/releases/latest";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using HttpResponseMessage response = await s_http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (null, null, "GitHub API HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            GithubReleaseDto? release = await JsonSerializer.DeserializeAsync(body, VisionReleaseJsonContext.Default.GithubReleaseDto, cancellationToken).ConfigureAwait(false);
            if (release?.Assets == null || release.Assets.Count == 0)
            {
                return (null, null, "no release assets found");
            }

            GithubReleaseAssetDto? packAsset = null;
            GithubReleaseAssetDto? shaAsset = null;
            foreach (GithubReleaseAssetDto asset in release.Assets)
            {
                if (string.Equals(asset.Name, RuntimePackAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    packAsset = asset;
                }
                else if (string.Equals(asset.Name, RuntimePackAssetName + ".sha256", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(asset.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    shaAsset = asset;
                }
            }

            if (packAsset == null || string.IsNullOrWhiteSpace(packAsset.BrowserDownloadUrl))
            {
                return (null, null, RuntimePackAssetName + " not found in latest release");
            }

            if (!Uri.TryCreate(packAsset.BrowserDownloadUrl, UriKind.Absolute, out Uri? downloadUri) ||
                downloadUri.Scheme != Uri.UriSchemeHttps)
            {
                return (null, null, "release asset URL must use HTTPS");
            }

            string? sha256 = ExtractSha256FromDigestField(packAsset.Digest);
            if (sha256 == null && shaAsset != null && !string.IsNullOrWhiteSpace(shaAsset.BrowserDownloadUrl) &&
                Uri.TryCreate(shaAsset.BrowserDownloadUrl, UriKind.Absolute, out Uri? shaUri) &&
                shaUri.Scheme == Uri.UriSchemeHttps)
            {
                string shaText = await s_http.GetStringAsync(shaUri, cancellationToken).ConfigureAwait(false);
                sha256 = ExtractSha256FromChecksumText(shaText, RuntimePackAssetName);
            }

            if (sha256 == null)
            {
                return (null, null, "SHA-256 digest is missing on release asset");
            }

            return (packAsset.BrowserDownloadUrl, sha256, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            return (null, null, ex.Message);
        }
    }

    internal static bool TryParseSha256Hex(string? hex, out byte[] digest)
    {
        digest = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        string trimmed = hex.Trim();
        if (trimmed.StartsWith(Sha256DigestPrefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(Sha256DigestPrefix.Length).Trim();
        }

        if (trimmed.Length != 64 || !P2PWireProtocol.IsHex(trimmed))
        {
            return false;
        }

        digest = Convert.FromHexString(trimmed);
        return digest.Length == P2PFileReceiver.Sha256Length;
    }

    /// <summary>
    /// 指定 URL からジェスチャーパック ZIP をダウンロードし、必須の SHA-256 定数時間検証ののち
    /// UserData\python\ へ安全に展開する。expectedSha256 が未指定または不正な場合はダウンロード・展開を拒否する。
    /// </summary>
    private const long MaxRuntimePackBytes = 1024L * 1024L * 1024L; // 1 GiB 上限

    public static async Task<(bool Succeeded, string? Error)> DownloadAndInstallAsync(
        string zipUrl,
        string? expectedSha256,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!TryParseSha256Hex(expectedSha256, out byte[] expectedBytes))
        {
            return (false, "SHA-256 digest is required");
        }

        if (!HandoffValidator.TryParseSafeHttpUrl(zipUrl, out Uri? uri) || uri == null ||
            (!uri.IsLoopback && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, "invalid runtime pack URL (HTTPS required)");
        }

        string dataDir = AppPaths.DataDirectory;
        string tempZip = Path.Combine(dataDir, "vision_pack_" + Guid.NewGuid().ToString("N") + ".zip");
        string stagingDir = Path.Combine(dataDir, "python_staging_" + Guid.NewGuid().ToString("N"));
        string targetDir = Path.Combine(dataDir, "python");

        try
        {
            Directory.CreateDirectory(dataDir);
            using (HttpResponseMessage response = await s_http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    return (false, "HTTP " + ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                long? totalBytes = response.Content.Headers.ContentLength;
                if (totalBytes is > MaxRuntimePackBytes)
                {
                    return (false, "runtime pack exceeds size limit (1 GiB)");
                }

                await using Stream netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                byte[] buffer = new byte[65536];
                long readTotal = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    readTotal += read;
                    if (readTotal > MaxRuntimePackBytes)
                    {
                        return (false, "runtime pack exceeds size limit (1 GiB)");
                    }

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    if (totalBytes is > 0)
                    {
                        progress?.Report(Math.Clamp((double)readTotal / totalBytes.Value, 0.0, 1.0));
                    }
                }
            }

            byte[] actualBytes = ComputeFileSha256Bytes(tempZip);
            if (!CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
            {
                return (false, "SHA-256 mismatch");
            }

            Directory.CreateDirectory(stagingDir);
            ExtractZipSafely(tempZip, stagingDir);

            // パック内に python\ または python_runtime\ サブフォルダがある場合はその中身を、無ければ直下を配置する。
            string sourceRoot = ResolveExtractedPythonRoot(stagingDir);
            if (!File.Exists(Path.Combine(sourceRoot, "python.exe")))
            {
                return (false, "python.exe not found in archive");
            }

            ReplaceDirectorySafely(sourceRoot, targetDir);
            return (true, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            return (false, ex.Message);
        }
        finally
        {
            TryDeleteFile(tempZip);
            TryDeleteDirectory(stagingDir);
        }
    }

    /// <summary>
    /// 既存の targetDir がある場合は一時バックアップへ退避してから sourceRoot を配置し、
    /// 配置に失敗した場合はバックアップを復元する。
    /// </summary>
    internal static void ReplaceDirectorySafely(string sourceRoot, string targetDir)
    {
        string? backupDir = null;
        if (Directory.Exists(targetDir))
        {
            backupDir = targetDir + "_backup_" + Guid.NewGuid().ToString("N");
            Directory.Move(targetDir, backupDir);
        }

        try
        {
            Directory.Move(sourceRoot, targetDir);
        }
        catch
        {
            if (backupDir != null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
            {
                try
                {
                    Directory.Move(backupDir, targetDir);
                }
                catch
                {
                    // 復元も失敗した場合は元の例外を優先して送出する。
                }
            }

            throw;
        }

        if (backupDir != null)
        {
            TryDeleteDirectory(backupDir);
        }
    }

    /// <summary>展開先ステージング内の python.exe の親フォルダを特定する (python\ / python_runtime\ / 直下に対応)。</summary>
    internal static string ResolveExtractedPythonRoot(string stagingDir)
    {
        string pythonSub = Path.Combine(stagingDir, "python");
        if (File.Exists(Path.Combine(pythonSub, "python.exe")))
        {
            return pythonSub;
        }

        string runtimeSub = Path.Combine(stagingDir, "python_runtime");
        if (File.Exists(Path.Combine(runtimeSub, "python.exe")))
        {
            return runtimeSub;
        }

        return stagingDir;
    }

    private static void ExtractZipSafely(string zipPath, string destinationRoot)
    {
        string fullRoot = Path.GetFullPath(destinationRoot);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRoot += Path.DirectorySeparatorChar;
        }

        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string destPath = Path.GetFullPath(Path.Combine(fullRoot, entry.FullName));
            if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Zip entry escapes target directory: " + entry.FullName);
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            string? parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            entry.ExtractToFile(destPath, overwrite: true);
        }
    }

    private static byte[] ComputeFileSha256Bytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return SHA256.HashData(stream);
    }

    private static bool TryExtractGithubOwnerRepo(string? repoUrl, out string ownerRepo)
    {
        ownerRepo = "";
        if (string.IsNullOrWhiteSpace(repoUrl) ||
            !Uri.TryCreate(repoUrl.Trim(), UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return false;
        }

        string owner = segments[0];
        string repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];
        if (owner.Length == 0 || repo.Length == 0)
        {
            return false;
        }

        ownerRepo = owner + "/" + repo;
        return true;
    }

    private static string? ExtractSha256FromDigestField(string? digest)
    {
        return TryParseSha256Hex(digest, out byte[] bytes) ? Convert.ToHexString(bytes) : null;
    }

    internal static string? ExtractSha256FromChecksumText(string? checksumText, string targetFileName)
    {
        if (string.IsNullOrWhiteSpace(checksumText))
        {
            return null;
        }

        string[] lines = checksumText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length >= 64)
            {
                string candidate = line.Substring(0, 64);
                if (P2PWireProtocol.IsHex(candidate))
                {
                    string rest = line.Substring(64).Trim().TrimStart('*');
                    if (rest.Length == 0 || rest.Equals(targetFileName, StringComparison.OrdinalIgnoreCase) ||
                        rest.EndsWith("/" + targetFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate.ToUpperInvariant();
                    }
                }
            }
        }

        return null;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 無視する。
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 無視する。
        }
    }
}

internal sealed class GithubReleaseDto
{
    [JsonPropertyName("assets")]
    public List<GithubReleaseAssetDto>? Assets { get; set; }
}

internal sealed class GithubReleaseAssetDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }

    [JsonPropertyName("digest")]
    public string? Digest { get; set; }
}

[JsonSerializable(typeof(GithubReleaseDto))]
internal sealed partial class VisionReleaseJsonContext : JsonSerializerContext
{
}
