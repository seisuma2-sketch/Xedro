using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Windows.System;

namespace _1210M14R10;

/// <summary>
/// 受信した写真・画像の「ピクチャ」専用フォルダへの自動振り分け (receive.photo_save_directory_mode、既定 "pictures")。
/// - 対象は AppPaths.IsPhotoFileName の拡張子だけ。ZIP / PDF / テキスト / EXE などは receive.save_directory (既定 ダウンロード) のまま。
/// - 通信エンジン (P2PNetworkEngine の TCP 50056 / Bluetooth の受信ループ、SHA-256 の検証、保存先 SetReceivedDirectory) は変えない。
///   エンジンが受信を終えて最終の名前で保存し、FileReceived を出した後に、UI 側でそのファイルを写真フォルダへ移す。
///   - 同じドライブ: File.Move (名前の付け替えだけで一瞬)。
///   - 別のドライブ (ピクチャが D: / OneDrive 等): 写真フォルダに一時ファイル (.part) を作ってコピーし Flush(true) + Dispose の後に最終の名前へ移し、
///     その後で元を消す (途中で失敗しても元のファイルは残る)。
///   - 移せなければ元の保存先のまま受信カードを出し、理由をログに残す (受け取ったファイルは失わない)。
/// - 写真フォルダ: pictures = SHGetKnownFolderPath(FOLDERID_Pictures) + receive.photo_sub_folder (既定 1210M14R10、階層可)、
///   custom = receive.photo_custom_directory、receive.auto_sort_by_peer なら末尾に送信元 PC 名のサブフォルダ。無ければ作る。
/// - 同じ名前があれば「名前 (1).jpg」のように重ならない名前にする。
/// </summary>
public partial class MainWindow
{
    private const int PhotoCopyBufferSize = 1 << 16;

    /// <summary>起動時と設定の保存時: 写真フォルダ (送信元 PC 名のサブフォルダを除いた基点) を作っておき、使えなければ知らせる。</summary>
    private void ApplyPhotoDirectorySetting()
    {
        ReceiveSettings receive = _settings.Receive;
        string mode = AppPaths.NormalizePhotoMode(receive.PhotoSaveDirectoryMode);
        if (mode == AppPaths.PhotoModeSameAsFiles)
        {
            AppendEvent("[ INFO ] PHOTO folder = same as files (" + _p2p.ReceivedDirectory + ")");
            return;
        }

        string? directory = AppPaths.ResolvePhotoDirectory(mode, receive.PhotoSubFolder, receive.PhotoCustomDirectory, null, out string? warning);
        AppendEvent(directory != null
            ? "[ OK ] PHOTO folder -> " + directory + (receive.AutoSortByPeer ? " (by peer)" : "")
            : "[ WARN ] PHOTO folder: " + warning + " -> photos stay in " + _p2p.ReceivedDirectory);
    }

    private static bool IsSortablePhoto(string path) => AppPaths.IsPhotoFileName(path);

    /// <summary>
    /// 受信の完了後: 写真・画像なら写真フォルダへ移し、移した後のパスの FileReceivedEventArgs を返す (対象外 / 移せない時は元のまま)。
    /// </summary>
    private async Task<FileReceivedEventArgs> SortReceivedPhotoAsync(FileReceivedEventArgs args)
    {
        if (!IsSortablePhoto(args.FilePath))
        {
            return args;
        }

        ReceiveSettings receive = _settings.Receive;
        string mode = AppPaths.NormalizePhotoMode(receive.PhotoSaveDirectoryMode);
        if (mode == AppPaths.PhotoModeSameAsFiles)
        {
            return args;
        }

        string subFolder = receive.PhotoSubFolder;
        string custom = receive.PhotoCustomDirectory;
        string? peer = receive.AutoSortByPeer ? args.PeerName : null;
        string source = args.FilePath;
        string? moved = null;
        string? failure = null;
        try
        {
            moved = await Task.Run(() =>
            {
                string? directory = AppPaths.ResolvePhotoDirectory(mode, subFolder, custom, peer, out string? warning);
                if (directory == null)
                {
                    throw new IOException(warning ?? "photo folder unavailable");
                }

                return MovePhoto(source, directory);
            }).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            failure = ex.Message;
        }

        if (moved == null)
        {
            AppendEvent("[ WARN ] PHOTO SORT kept " + Path.GetFileName(source) + " in " + Path.GetDirectoryName(source) + " (" + failure + ")");
            return args;
        }

        AppendEvent("[ OK ] PHOTO SORT " + Path.GetFileName(source) + " -> " + moved);
        return new FileReceivedEventArgs(args.PeerName, moved, args.OriginalName, args.Size, args.WakeCamera, args.Route);
    }

    /// <summary>
    /// source を directory へ移す (同じ名前があれば「名前 (1).拡張子」)。同じドライブは File.Move、別のドライブは
    /// 一時ファイルへコピー -> Flush(true) + Dispose -> 最終の名前 -> 元を削除。移した先のフルパスを返す。
    /// </summary>
    private static string MovePhoto(string source, string directory)
    {
        string name = Path.GetFileName(source);
        string sourceDirectory = Path.GetFullPath(Path.GetDirectoryName(source) ?? "");
        if (string.Equals(Path.TrimEndingDirectorySeparator(sourceDirectory), Path.TrimEndingDirectorySeparator(directory), StringComparison.OrdinalIgnoreCase))
        {
            // 写真フォルダが一般のファイルの保存先と同じ: 動かさない。
            return source;
        }

        string target = UniquePhotoPath(directory, name);
        bool sameVolume = string.Equals(Path.GetPathRoot(sourceDirectory), Path.GetPathRoot(directory), StringComparison.OrdinalIgnoreCase);
        if (sameVolume)
        {
            File.Move(source, target);
            return target;
        }

        string temp = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, PhotoCopyBufferSize, FileOptions.SequentialScan))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, PhotoCopyBufferSize))
            {
                input.CopyTo(output, PhotoCopyBufferSize);
                output.Flush(flushToDisk: true);
            }

            File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(source));
            // V-14: 別のドライブへのコピーでは代替データ ストリーム (Mark of the Web) が移らないため、最終の名前へ移す前の
            // 一時ファイルに付け直す (最終の名前が見えた時点で既に印が付いている)。
            MarkOfTheWeb.Apply(temp);
            target = UniquePhotoPath(directory, name);
            File.Move(temp, target);
            MarkOfTheWeb.EnsureApplied(target);
        }
        catch
        {
            TryDeletePhotoTemp(temp);
            throw;
        }

        try
        {
            File.Delete(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // コピーは完了済み: 元が消せなくても写真フォルダ側を正とする (元は保存先に残る)。
        }

        return target;
    }

    private static string UniquePhotoPath(string directory, string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        string candidate = Path.Combine(directory, name);
        for (int i = 1; File.Exists(candidate); i++)
        {
            candidate = Path.Combine(directory, stem + " (" + i.ToString(CultureInfo.InvariantCulture) + ")" + extension);
        }

        return candidate;
    }

    private static void TryDeletePhotoTemp(string path)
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
            // 残った一時ファイル (.part) は写真として表示されない (先頭が . で拡張子も別)。
        }
    }

    /// <summary>
    /// 受信カード / 完了カード / ステータス欄に出す保存先の名前: ピクチャ フォルダの中なら「ピクチャ (1210M14R10\旅行)」、
    /// それ以外はフォルダ名 (Downloads 等)。
    /// </summary>
    private string ReceivedFolderLabelFor(string filePath)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(directory))
        {
            return ReceivedFolderLabel;
        }

        string? pictures = AppPaths.GetPicturesFolder();
        if (pictures != null)
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pictures));
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                return "ピクチャ";
            }

            if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return "ピクチャ (" + full[(root.Length + 1)..] + ")";
            }
        }

        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        return name.Length > 0 ? name : directory;
    }

    /// <summary>右クリックの「受信ファイルフォルダを開く」: 一般のファイルの保存先 (receive.save_directory) を WinRT の Launcher で開く。</summary>
    private async Task OpenReceiveFolderAsync()
    {
        string target = _p2p.ReceivedDirectory;
        try
        {
            Directory.CreateDirectory(target);
            bool launched = await Launcher.LaunchFolderPathAsync(target);
            AppendEvent(launched ? "[ OK ] RECEIVE folder opened " + target : "[ WARN ] RECEIVE folder could not be opened: " + target);
            if (!launched)
            {
                StatusBarText.Text = "[ WARN ] 受信ファイルフォルダを開けませんでした: " + target;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            StatusBarText.Text = "[ WARN ] 受信ファイルフォルダを開けませんでした (" + ex.Message + ")";
            AppendEvent("[ WARN ] RECEIVE folder open failed: " + ex.Message);
        }
    }

    /// <summary>右クリックの「写真フォルダを開く」: 写真フォルダ (無ければ作る) を WinRT の Launcher で開く (外部プロセスは起動しない)。</summary>
    private async Task OpenPhotoFolderAsync()
    {
        ReceiveSettings receive = _settings.Receive;
        string mode = AppPaths.NormalizePhotoMode(receive.PhotoSaveDirectoryMode);
        string? directory = mode == AppPaths.PhotoModeSameAsFiles
            ? null
            : AppPaths.ResolvePhotoDirectory(mode, receive.PhotoSubFolder, receive.PhotoCustomDirectory, null, out _);
        string target = directory ?? _p2p.ReceivedDirectory;
        try
        {
            Directory.CreateDirectory(target);
            bool launched = await Launcher.LaunchFolderPathAsync(target);
            AppendEvent(launched ? "[ OK ] PHOTO folder opened " + target : "[ WARN ] PHOTO folder could not be opened: " + target);
            if (!launched)
            {
                StatusBarText.Text = "[ WARN ] 写真フォルダを開けませんでした: " + target;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            StatusBarText.Text = "[ WARN ] 写真フォルダを開けませんでした (" + ex.Message + ")";
            AppendEvent("[ WARN ] PHOTO folder open failed: " + ex.Message);
        }
    }
}
