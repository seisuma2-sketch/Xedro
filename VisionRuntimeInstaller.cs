using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// コア版 (Python 未同梱) 向けのジェスチャーパック (vision-runtime-win-x64.zip) オンデマンド導入エンジン。
/// - 導入先は UserData\python\ とし、Velopack のアプリ本体更新でも消えないようにする。
/// - ダウンロード後に SHA-256 照合 (指定時) と ZipSlip 対策を行ってから原子的に配置する。
/// </summary>
internal static class VisionRuntimeInstaller
{
    public const string RuntimePackAssetName = "vision-runtime-win-x64.zip";

    private static readonly HttpClient s_http = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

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
    /// 指定 URL からジェスチャーパック ZIP をダウンロードし、SHA-256 検証 (expectedSha256 指定時) ののち
    /// UserData\python\ へ安全に展開する。
    /// </summary>
    public static async Task<(bool Succeeded, string? Error)> DownloadAndInstallAsync(
        string zipUrl,
        string? expectedSha256,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!HandoffValidator.TryParseSafeHttpUrl(zipUrl, out Uri? uri) || uri == null)
        {
            return (false, "invalid runtime pack URL");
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
                await using Stream netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                byte[] buffer = new byte[65536];
                long readTotal = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    readTotal += read;
                    if (totalBytes is > 0)
                    {
                        progress?.Report(Math.Clamp((double)readTotal / totalBytes.Value, 0.0, 1.0));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                string actual = ComputeFileSha256(tempZip);
                if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "SHA-256 mismatch");
                }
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

    private static string ComputeFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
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
