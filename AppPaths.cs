using System;
using System.Diagnostics;
using System.IO;

namespace _1210M14R10;

/// <summary>
/// プログラムのファイルと利用者のデータの置き場所 (仕様書 8.2)。
/// - AppDirectory: 実行ファイルのフォルダ (1210M14R10.exe, vision_engine.py, hand_landmarker.task, python\)。
/// - DataDirectory: 利用者のデータ (settings.json, trusted_peers.json, received_files\, 各ログ)。
///   ZIP 版 (フォルダごと展開して使う) では AppDirectory と同じ。
///   Velopack でインストールした版 (Setup.exe / Portable.zip) は "&lt;ルート&gt;\current\" から起動され、更新のたびに current\ が
///   新しい版で置き換えられるため、その 1 つ上の "&lt;ルート&gt;\UserData\" に置いて更新で消えないようにする。
/// 判定はファイル配置 (current\ の親に Update.exe がある) だけで行い、外部プロセスや UpdateManager の生成は不要。
/// </summary>
internal static class AppPaths
{
    public const string SettingsFileName = "settings.json";
    private const string VelopackCurrentDirectoryName = "current";
    private const string VelopackUpdateExeName = "Update.exe";
    private const string UserDataDirectoryName = "UserData";

    /// <summary>実行ファイルのフォルダ (末尾の区切り文字付き)。</summary>
    public static string AppDirectory { get; } = AppContext.BaseDirectory;

    /// <summary>Velopack でインストールされた版 (current\ から起動) か。</summary>
    public static bool IsVelopackLayout { get; } = DetectVelopackLayout(out _);

    /// <summary>利用者のデータのフォルダ。初回のアクセスで作成する。</summary>
    public static string DataDirectory { get; } = ResolveDataDirectory();

    /// <summary>読み書きする settings.json (HotSync の対象も同じファイル)。</summary>
    public static string SettingsPath => Path.Combine(DataDirectory, SettingsFileName);

    /// <summary>
    /// インストール版で UserData\settings.json がまだ無ければ、同梱の既定 settings.json を複製する (初回起動時)。
    /// 以後の更新では利用者の settings.json を残し、新しい版で増えたキーは AppSettings の既定値で補う。
    /// </summary>
    public static void EnsureUserSettings()
    {
        if (!IsVelopackLayout)
        {
            return;
        }

        string target = SettingsPath;
        string source = Path.Combine(AppDirectory, SettingsFileName);
        // D-03: settings.json が消えていてもバックアップ (settings.json.bak) があれば、同梱の既定で上書きせず
        // AppSettings.Load にバックアップから復元させる。
        if (File.Exists(target) || File.Exists(AppSettings.BackupPathFor(target)) || !File.Exists(source))
        {
            return;
        }

        try
        {
            File.Copy(source, target, overwrite: false);
        }
        catch (IOException ex)
        {
            // 同時起動などで先に作られた場合も含む。読み込み側は既定値で動作する。
            Debug.WriteLine($"[ WARN ] settings.json could not be copied to {target}: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Debug.WriteLine($"[ WARN ] settings.json could not be copied to {target}: {ex.Message}");
        }
    }

    /// <summary>receive.save_directory で「ダウンロード フォルダ」を表すキーワード。</summary>
    public const string DownloadsKeyword = "downloads";

    private static readonly Guid s_folderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");
    // FOLDERID_Pictures (KnownFolders.h)。指示書の {33E28130-4C1E-464E-BAFA-531B48E7E033} は存在しない ID で
    // SHGetKnownFolderPath が失敗するため、Windows SDK の正しい値を使う (指示の意図「ピクチャ フォルダの実際の場所」を満たす)。
    private static readonly Guid s_folderIdPictures = new("33E28130-4E1E-4676-835A-98395C3BC3BB");

    /// <summary>receive.photo_save_directory_mode: ピクチャ フォルダの中のサブフォルダ (既定)。</summary>
    public const string PhotoModePictures = "pictures";
    /// <summary>receive.photo_save_directory_mode: 利用者が指定した絶対パス (receive.photo_custom_directory)。</summary>
    public const string PhotoModeCustom = "custom";
    /// <summary>receive.photo_save_directory_mode: 一般のファイルと同じ保存先 (receive.save_directory、従来の動作)。</summary>
    public const string PhotoModeSameAsFiles = "same_as_files";
    /// <summary>receive.photo_sub_folder の既定。</summary>
    public const string DefaultPhotoSubFolder = "1210M14R10";

    /// <summary>写真・画像として扱う拡張子 (受信の振り分け / クリップボードの画像コピー)。</summary>
    private static readonly string[] s_photoExtensions =
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".heic", ".heif", ".tif", ".tiff", ".ico",
    };

    /// <summary>名前 (パス) の拡張子が写真・画像か。</summary>
    public static bool IsPhotoFileName(string nameOrPath)
    {
        string extension = Path.GetExtension(nameOrPath);
        for (int i = 0; i < s_photoExtensions.Length; i++)
        {
            if (string.Equals(extension, s_photoExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// receive.save_directory を絶対パスへ解決する。"downloads" (既定) = この PC のダウンロード フォルダ (SHGetKnownFolderPath)、
    /// 空 = defaultDirectory (データフォルダの received_files)、それ以外は環境変数を展開した絶対パス。
    /// ダウンロード フォルダを取得できない / 作れない / 相対パスの場合だけ defaultDirectory を返し、理由を warning に入れる。
    /// </summary>
    public static string ResolveReceiveDirectory(string? setting, string defaultDirectory, out string? warning)
    {
        warning = null;
        string value = (setting ?? "").Trim();
        if (value.Length == 0)
        {
            return defaultDirectory;
        }

        string? candidate;
        if (string.Equals(value, DownloadsKeyword, StringComparison.OrdinalIgnoreCase))
        {
            candidate = GetDownloadsFolder();
            if (candidate == null)
            {
                warning = "Downloads folder could not be resolved";
                return defaultDirectory;
            }
        }
        else
        {
            string expanded = Environment.ExpandEnvironmentVariables(value);
            if (!Path.IsPathFullyQualified(expanded))
            {
                warning = "save_directory must be an absolute path: " + value;
                return defaultDirectory;
            }

            try
            {
                candidate = Path.GetFullPath(expanded);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                warning = "save_directory is invalid: " + ex.Message;
                return defaultDirectory;
            }
        }

        try
        {
            Directory.CreateDirectory(candidate);
            return candidate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            warning = "save_directory could not be created (" + ex.Message + ")";
            return defaultDirectory;
        }
    }

    /// <summary>この PC のダウンロード フォルダ (既知のフォルダ。利用者が移動していても実際の場所を返す)。取得できなければ null。</summary>
    public static string? GetDownloadsFolder() => GetKnownFolder(in s_folderIdDownloads);

    /// <summary>
    /// この PC のピクチャ フォルダ (FOLDERID_Pictures)。OneDrive のバックアップで OneDrive 側へ移っている / 利用者が D ドライブ等へ
    /// 移動している場合も、シェルが管理する実際の場所を返す。取得できなければ null。
    /// </summary>
    public static string? GetPicturesFolder() => GetKnownFolder(in s_folderIdPictures);

    /// <summary>receive.photo_save_directory_mode の表記ゆれ (大文字 / 空) を正規の値へ寄せる。知らない値はピクチャ扱い。</summary>
    public static string NormalizePhotoMode(string? mode)
    {
        string value = (mode ?? "").Trim();
        if (string.Equals(value, PhotoModeCustom, StringComparison.OrdinalIgnoreCase))
        {
            return PhotoModeCustom;
        }

        if (string.Equals(value, PhotoModeSameAsFiles, StringComparison.OrdinalIgnoreCase))
        {
            return PhotoModeSameAsFiles;
        }

        return PhotoModePictures;
    }

    /// <summary>
    /// 受信した写真・画像の保存先フォルダ (作成済み) を決める。null = 一般のファイルと同じ保存先のまま (same_as_files、または使えない時)。
    /// - pictures: ピクチャ フォルダ + サブフォルダ (receive.photo_sub_folder。"1210M14R10/旅行" のような階層も可。不正な部分は除く)
    /// - custom: receive.photo_custom_directory の絶対パス (環境変数を展開)
    /// - peerName を渡すと (receive.auto_sort_by_peer)、末尾に送信元 PC 名の (ファイル名に使えない文字を除いた) サブフォルダを足す。
    /// 取得 / 作成できなければ null を返し、理由を warning に入れる。
    /// </summary>
    public static string? ResolvePhotoDirectory(string? mode, string? subFolder, string? customDirectory, string? peerName, out string? warning)
    {
        warning = null;
        string normalized = NormalizePhotoMode(mode);
        if (normalized == PhotoModeSameAsFiles)
        {
            return null;
        }

        string? baseDirectory;
        if (normalized == PhotoModeCustom)
        {
            string value = Environment.ExpandEnvironmentVariables((customDirectory ?? "").Trim());
            if (value.Length == 0 || !Path.IsPathFullyQualified(value))
            {
                warning = "photo_custom_directory must be an absolute path";
                return null;
            }

            baseDirectory = value;
        }
        else
        {
            string? pictures = GetPicturesFolder();
            if (pictures == null)
            {
                warning = "Pictures folder could not be resolved";
                return null;
            }

            string sub = SanitizeRelativeFolder(subFolder);
            baseDirectory = sub.Length > 0 ? Path.Combine(pictures, sub) : pictures;
        }

        string target = baseDirectory;
        if (!string.IsNullOrWhiteSpace(peerName))
        {
            string peer = SanitizeFolderSegment(peerName);
            if (peer.Length > 0)
            {
                target = Path.Combine(target, peer);
            }
        }

        try
        {
            string full = Path.GetFullPath(target);
            Directory.CreateDirectory(full);
            return full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            warning = "photo folder could not be created (" + ex.Message + ")";
            return null;
        }
    }

    /// <summary>
    /// サブフォルダ名 ("1210M14R10/旅行" 等) を安全な相対パスにする: / と \ で区切り、空 / "." / ".." の部分は捨て、
    /// ファイル名に使えない文字は _ にする (ピクチャ フォルダの外へは出られない)。
    /// </summary>
    public static string SanitizeRelativeFolder(string? value)
    {
        string[] parts = (value ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        string result = "";
        foreach (string part in parts)
        {
            string segment = SanitizeFolderSegment(part);
            if (segment.Length == 0)
            {
                continue;
            }

            result = result.Length == 0 ? segment : Path.Combine(result, segment);
        }

        return result;
    }

    /// <summary>フォルダ名 1 つ分: 使えない文字と制御文字は _、前後の空白と末尾の . は除き、. / .. は空にする (最大 80 文字)。</summary>
    public static string SanitizeFolderSegment(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (char c in value)
        {
            builder.Append(char.IsControl(c) || Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        string segment = builder.ToString().Trim().TrimEnd('.', ' ');
        if (segment.Length == 0 || segment == "." || segment == "..")
        {
            return "";
        }

        segment = segment.Length > 80 ? segment[..80].TrimEnd('.', ' ') : segment;
        // V-11: Windows の予約デバイス名 (CON / NUL / COM1 等) のフォルダは作れない / デバイスを開いてしまうため、先頭に _ を付ける。
        return ProtectReservedDeviceName(segment);
    }

    /// <summary>
    /// V-11: Windows の予約デバイス名か。拡張子を除いた先頭要素 (最初の '.' / ':' より前、前後の空白を除く) が
    /// CON / PRN / AUX / NUL / CONIN$ / CONOUT$ / CLOCK$、または COM / LPT + 1 桁 (1 - 9 と上付きの 1 / 2 / 3) に
    /// 大文字小文字無視で一致すれば true ("con.txt" / "NUL .log" / "COM1:" / "LPT" + U+00B9 も含む)。
    /// </summary>
    internal static bool IsReservedDeviceName(ReadOnlySpan<char> name)
    {
        ReadOnlySpan<char> stem = name.Trim();
        int cut = stem.IndexOfAny('.', ':');
        if (cut >= 0)
        {
            stem = stem[..cut];
        }

        stem = stem.Trim();
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length != 4 ||
            !(stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        char digit = stem[3];
        return digit is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3';
    }

    /// <summary>V-11: 予約デバイス名なら先頭に _ を付けて返す (それ以外はそのまま)。</summary>
    internal static string ProtectReservedDeviceName(string name) => IsReservedDeviceName(name) ? "_" + name : name;

    private static string? GetKnownFolder(in Guid folderId)
    {
        int hr = NativeMethods.SHGetKnownFolderPath(in folderId, 0, IntPtr.Zero, out IntPtr pathPointer);
        try
        {
            return hr >= 0 && pathPointer != IntPtr.Zero ? System.Runtime.InteropServices.Marshal.PtrToStringUni(pathPointer) : null;
        }
        finally
        {
            if (pathPointer != IntPtr.Zero)
            {
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(pathPointer);
            }
        }
    }

    private static bool DetectVelopackLayout(out string rootDirectory)
    {
        rootDirectory = "";
        string app = Path.TrimEndingDirectorySeparator(AppDirectory);
        if (!string.Equals(Path.GetFileName(app), VelopackCurrentDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? root = Path.GetDirectoryName(app);
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, VelopackUpdateExeName)))
        {
            return false;
        }

        rootDirectory = root;
        return true;
    }

    private static string ResolveDataDirectory()
    {
        if (!DetectVelopackLayout(out string root))
        {
            return AppDirectory;
        }

        string data = Path.Combine(root, UserDataDirectoryName);
        try
        {
            Directory.CreateDirectory(data);
            return data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 作れない場合は従来どおり実行フォルダを使う (更新で消える可能性はあるが動作は続ける)。
            Debug.WriteLine($"[ WARN ] UserData could not be created ({ex.Message}); using {AppDirectory}");
            return AppDirectory;
        }
    }
}
