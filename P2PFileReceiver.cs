using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace _1210M14R10;

/// <summary>
/// 受信したファイルの保存 (2026-11-18 P2PNetworkEngine から分離、ステップ 4):
/// 保存先の解決 (通常の受信フォルダ / HotSync の置き換え先)、受信前の確認 (空き容量 / 承認が必要か / ファイル名の正規化)、
/// 一時ファイル (".&lt;Guid&gt;.part") の作成、SHA-256 の照合、Mark of the Web を付けての最終の名前への確定 (同名は " (n)" を付ける)、
/// 途中までの受信の再開位置と後始末。セッション / ソケット / 無線の状態を持たない。動作は分離前と同じ。
/// </summary>
internal static class P2PFileReceiver
{
    /// <summary>SHA-256 のバイト数。</summary>
    public const int Sha256Length = 32;
    /// <summary>受信して保存するファイル名の最大文字数。</summary>
    public const int MaxFileNameLength = 180;
    /// <summary>受信の前に確保しておく空き容量の余裕 (64 MiB)。</summary>
    public const long FreeSpaceMargin = 64L * 1024 * 1024;
    /// <summary>受信中の一時ファイルの拡張子 (名前は ".&lt;Guid&gt;.part" で、隠しファイルとして見分けられる)。</summary>
    public const string PartialFileExtension = ".part";
    /// <summary>承認なしで自動保存する大きさの上限 (100 MiB)。これより大きいファイルは拡張子に関係なく承認を求める。</summary>
    public const long AutoReceiveMaxBytes = 100L * 1024 * 1024;

    private static readonly char[] s_invalidFileNameChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// 自動で保存してよい (承認なしで受け取る) 拡張子のホワイトリスト (2026-11-09 セキュリティ修正 V-05)。開いてもコードが動かない
    /// 画像 / 動画・音声 / マクロの無い一般の文書とデータだけ。ここに無い拡張子 (将来の新しい実行形式を含む) はすべて承認を求める。
    /// </summary>
    private static readonly string[] s_safeAutoReceiveExtensions =
    {
        // 画像
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".heic", ".heif", ".tif", ".tiff", ".ico", ".avif",
        // 動画・音声
        ".mp4", ".mov", ".webm", ".mkv", ".avi", ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg",
        // 一般の文書・データ (マクロ無し)
        ".txt", ".md", ".csv", ".tsv", ".json", ".pdf", ".docx", ".xlsx", ".pptx", ".zip",
    };

    /// <summary>
    /// ホワイトリストにあっても必ず承認を求める拡張子 (圧縮ファイル / 実行 / スクリプト / ショートカット / レジストリ / 更新パッケージ等。
    /// 2026-11-09 の受信の承認の拡張で決めた一覧を保持する)。ZIP は中身を確かめられないため、ホワイトリストにあっても承認を求める。
    /// ファイル名の途中の拡張子 (photo.exe.jpg のような二重拡張子の偽装) の判定にも使う。
    /// </summary>
    private static readonly string[] s_approvalExtensions =
    {
        ".zip", ".7z", ".rar", ".tar", ".gz",
        ".exe", ".msi", ".msix", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".scr", ".pif", ".com", ".dll", ".cpl", ".hta", ".lnk", ".url", ".reg", ".py", ".nupkg",
        ".settingcontent-ms", ".library-ms", ".search-ms", ".ps1xml", ".psd1", ".psm1", ".docm", ".xlsm", ".pptm",
        ".iso", ".img", ".vhd", ".vhdx", ".jar", ".pyw", ".chm", ".appref-ms", ".application", ".theme", ".appx", ".appxbundle",
        ".msixbundle", ".msp", ".mst", ".scf", ".inf", ".sys", ".ocx", ".gadget", ".xll", ".wsc", ".sct",
    };

    // ------------------------------------------------------------------
    // 保存先の解決
    // ------------------------------------------------------------------

    /// <summary>
    /// HotSync 対象ファイルの実体のパス。settings.json は利用者のデータのフォルダ (起動時に読み込むファイル)、
    /// vision_engine.py は実行ファイルのフォルダ (VisionEngineHost が起動するスクリプト) にある。
    /// </summary>
    public static string GetHotSyncPath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 ||
            fileName == "." || fileName == ".." ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid HotSync file name.", nameof(fileName));
        }

        return string.Equals(fileName, AppPaths.SettingsFileName, StringComparison.OrdinalIgnoreCase)
            ? AppPaths.SettingsPath
            : Path.Combine(AppPaths.AppDirectory, fileName);
    }

    /// <summary>HotSync 対象ファイルのあるフォルダ (一時ファイルもここに作る。File.Replace は同じボリューム内でのみ使えるため)。</summary>
    public static string GetHotSyncDirectory(string fileName)
    {
        return Path.GetDirectoryName(GetHotSyncPath(fileName)) ?? AppPaths.DataDirectory;
    }

    /// <summary>受信の一時ファイルを作るフォルダ: HotSync は置き換え先のフォルダ、それ以外は受信フォルダ。</summary>
    public static string ResolveTargetDirectory(bool hotSync, string fileName, string receivedDirectory)
    {
        return hotSync ? GetHotSyncDirectory(fileName) : receivedDirectory;
    }

    /// <summary>フォルダの中の新しい一時ファイルのパス (".&lt;Guid&gt;.part")。</summary>
    public static string NewTempPath(string directory)
    {
        return Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + PartialFileExtension);
    }

    // ------------------------------------------------------------------
    // 受信前の確認
    // ------------------------------------------------------------------

    /// <summary>
    /// フォルダのあるドライブに size + FreeSpaceMargin を超える空きがあるか。UNC パス等で容量が取得できない場合は true
    /// (書き込み時のエラーに委ねる)。
    /// </summary>
    public static bool HasFreeSpace(string directory, long size)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root))
            {
                return true;
            }

            var drive = new DriveInfo(root);
            return drive.AvailableFreeSpace > size + FreeSpaceMargin;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // UNC パス等で容量が取得できない場合は書き込み時のエラーに委ねる。
            return true;
        }
    }

    /// <summary>
    /// 受信側ユーザーの承認が必要なファイルか (ホワイトリスト方式。2026-11-09 セキュリティ修正 V-05)。次をすべて満たす時だけ false
    /// (承認なしで自動保存。保存したファイルには Mark of the Web を付ける)。それ以外はすべて true (承認バーを出す)。
    /// 1. 大きさが AutoReceiveMaxBytes (100 MiB) 以下
    /// 2. 拡張子が空でなく s_safeAutoReceiveExtensions にあり、s_approvalExtensions に無い
    /// 3. 二重拡張子の偽装 (途中に危険な拡張子) / 文字の向きを変える制御文字 / 末尾の空白・点 が無い
    /// HotSync は別途常に承認を求める。
    /// </summary>
    public static bool RequiresReceiveApproval(string fileName, long fileSize)
    {
        if (fileSize < 0 || fileSize > AutoReceiveMaxBytes || string.IsNullOrEmpty(fileName))
        {
            return true;
        }

        // 右から左への上書き (U+202E 等) などの書式制御文字で拡張子を偽装した名前、末尾が空白 / 点の名前は承認を求める。
        foreach (char c in fileName)
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.Format || char.IsControl(c))
            {
                return true;
            }
        }

        if (fileName.EndsWith(' ') || fileName.EndsWith('.'))
        {
            return true;
        }

        string extension = Path.GetExtension(fileName);
        if (extension.Length == 0 || ContainsExtension(s_approvalExtensions, extension) || !ContainsExtension(s_safeAutoReceiveExtensions, extension))
        {
            return true;
        }

        // 二重拡張子: 途中の区切り (例: invoice.exe.pdf の ".exe") が危険な拡張子なら承認を求める。
        string stem = Path.GetFileNameWithoutExtension(fileName);
        int dot = stem.IndexOf('.');
        while (dot >= 0)
        {
            int next = stem.IndexOf('.', dot + 1);
            string inner = next >= 0 ? stem.Substring(dot, next - dot) : stem.Substring(dot);
            if (ContainsExtension(s_approvalExtensions, inner.TrimEnd(' ')))
            {
                return true;
            }

            dot = next;
        }

        return false;
    }

    private static bool ContainsExtension(string[] list, string extension)
    {
        for (int i = 0; i < list.Length; i++)
        {
            if (string.Equals(extension, list[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>ネットワーク経由のファイル名を安全な単一ファイル名に正規化する (パス区切り・予約名・制御文字を除去)。</summary>
    public static string SanitizeFileName(string raw)
    {
        string name = Path.GetFileName(raw.Replace('/', '\\'));
        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            builder.Append(char.IsControl(c) || c == ':' || Array.IndexOf(s_invalidFileNameChars, c) >= 0 ? '_' : c);
        }

        string result = builder.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length > MaxFileNameLength)
        {
            string extension = Path.GetExtension(result);
            if (extension.Length > 16)
            {
                extension = "";
            }

            result = result.Substring(0, MaxFileNameLength - extension.Length) + extension;
        }

        if (result.Length == 0 || result == "." || result == "..")
        {
            return "received.bin";
        }

        // V-11: 予約デバイス名の判定は AppPaths.IsReservedDeviceName に統一 (CONIN$ / CLOCK$ / 上付きの桁 / 拡張子の重なりも対象)。
        return AppPaths.ProtectReservedDeviceName(result);
    }

    // ------------------------------------------------------------------
    // 一時ファイルへの書き込みと確定
    // ------------------------------------------------------------------

    /// <summary>
    /// 受信の一時ファイルを新しく作る (既にあれば IOException)。非同期 / 順次読み取りの指定で、バッファは bufferSize。
    /// size が 0 より大きければ最初にファイル全体の領域を確保し、書き込みのたびに NTFS がクラスタを継ぎ足す待ちと断片化を避ける
    /// (途中で失敗した場合は呼び出し側が TryDeleteFile で一時ファイルごと消す)。
    /// </summary>
    public static FileStream CreateTempFile(string tempPath, long size, int bufferSize)
    {
        var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (size > 0)
            {
                target.SetLength(size);
            }

            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    /// <summary>計算した SHA-256 (digest) が、届いた値 (expected の先頭 32 バイト) と一定時間の比較で一致するか。</summary>
    public static bool DigestMatches(byte[] digest, byte[] expected)
    {
        return digest.Length == Sha256Length &&
               expected.Length >= Sha256Length &&
               CryptographicOperations.FixedTimeEquals(digest, expected.AsSpan(0, Sha256Length));
    }

    /// <summary>
    /// 一時ファイルを最終の名前へ確定する。同名ファイルがある場合は "名前 (1).拡張子", "名前 (2).拡張子" ... で保存する。
    /// 移す前に Mark of the Web を付ける (V-14)。10000 件試しても空きが無ければ IOException。
    /// </summary>
    public static string MoveToUniquePath(string tempPath, string directory, string fileName)
    {
        string safe = SanitizeFileName(fileName);
        string stem = Path.GetFileNameWithoutExtension(safe);
        string extension = Path.GetExtension(safe);
        // V-14: 外部 (P2P) から来たファイルとして、最終の名前へ移す前の一時ファイルの段階で Mark of the Web を付ける
        // (同じボリュームの File.Move は代替データ ストリームごと名前を変えるため、最終の名前が見えた時点で既に印が付いている)。
        MarkOfTheWeb.Apply(tempPath);
        for (int i = 0; i < 10000; i++)
        {
            string candidate = Path.Combine(
                directory,
                i == 0 ? safe : stem + " (" + i.ToString(CultureInfo.InvariantCulture) + ")" + extension);
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                continue;
            }

            try
            {
                File.Move(tempPath, candidate, overwrite: false);
                // 移動で印が失われる特殊なファイル システムの保険 (既に付いていれば何もしない。付けられなくても保存は維持する)。
                MarkOfTheWeb.EnsureApplied(candidate);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate))
            {
                // 確認後に同名ファイルが作られた。次の番号を試す。
            }
        }

        throw new IOException("No unique file name available.");
    }

    // ------------------------------------------------------------------
    // 再開と後始末
    // ------------------------------------------------------------------

    /// <summary>途中までの受信ファイルの長さ (再開位置)。無い / 読めない場合は 0、size を超える場合は size。</summary>
    public static long GetResumeOffset(string tempPath, long size)
    {
        try
        {
            var info = new FileInfo(tempPath);
            return info.Exists ? Math.Min(info.Length, size) : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>ファイルがあれば消す (消せなくても例外を出さない)。</summary>
    public static void TryDeleteFile(string path)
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
            Debug.WriteLine($"[ WARN ] Temp file not deleted: {path} ({ex.Message})");
        }
    }

    /// <summary>一覧のファイルをすべて TryDeleteFile で消す (null なら何もしない)。</summary>
    public static void DeleteFiles(List<string>? paths)
    {
        if (paths == null)
        {
            return;
        }

        for (int i = 0; i < paths.Count; i++)
        {
            TryDeleteFile(paths[i]);
        }
    }
}
