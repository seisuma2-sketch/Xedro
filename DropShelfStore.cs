using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media.Imaging;

namespace _1210M14R10;

public enum ShelfItemKind
{
    File,
    Image,
    Url,
    Text,
}

/// <summary>Drop Shelf (一時ストック棚) の 1 項目。</summary>
public sealed class ShelfItem
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public ShelfItemKind Kind { get; init; }
    public string DisplayName { get; init; } = "";
    /// <summary>ドラッグアウト (FileDrop) / THROW DECK 装填に使う実体ファイルまたはフォルダのパス。</summary>
    public string FilePath { get; init; } = "";
    /// <summary>URL / テキスト断片の元本文 (テキスト系のみ)。</summary>
    public string? TextContent { get; init; }
    /// <summary>テキスト・画像ドロップから生成した ShelfCache 内の一時ファイルか。</summary>
    public bool IsTemporaryFile { get; init; }
    public DateTime AddedUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Drop Shelf (一時ストック棚) のデータと一時キャッシュ管理 (提案 2)。
/// - 別々のフォルダにある複数ファイル、テキスト断片、URL、画像を一時ストックする。
/// - テキストや画像は ShelfCache へ実体ファイルとして書き出すことで、他アプリへの FileDrop ドラッグアウトを可能にする。
/// - 一時ファイルはドラッグアウト直後に消さず、起動時に 24 時間より古いものを掃除することで受け取り側アプリの非同期コピー失敗を防ぐ。
/// </summary>
internal sealed class DropShelfStore
{
    public const string CacheDirectoryName = "ShelfCache";
    private const int MaxItems = 100;

    private readonly string _cacheDirectory;
    private readonly List<ShelfItem> _items = new();

    public DropShelfStore(string cacheDirectory)
    {
        _cacheDirectory = cacheDirectory ?? throw new ArgumentNullException(nameof(cacheDirectory));
    }

    public event Action? Changed;

    public IReadOnlyList<ShelfItem> Items => _items;

    public int Count => _items.Count;

    /// <summary>24 時間より古い一時ファイルを起動時に裏で掃除する。</summary>
    public void PurgeExpiredCache()
    {
        if (!Directory.Exists(_cacheDirectory))
        {
            return;
        }

        DateTime cutoff = DateTime.UtcNow.AddHours(-24);
        try
        {
            foreach (string file in Directory.EnumerateFiles(_cacheDirectory))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 使用中の一時ファイルは次回起動時に片付ける。
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[ WARN ] ShelfCache purge failed: {ex.Message}");
        }
    }

    public int AddPaths(IReadOnlyList<string> paths)
    {
        int added = 0;
        for (int i = 0; i < paths.Count; i++)
        {
            string raw = paths[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string full;
            try
            {
                full = Path.GetFullPath(raw.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                continue;
            }

            if (!File.Exists(full) && !Directory.Exists(full))
            {
                continue;
            }

            RemoveByPath(full);
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
            if (name.Length == 0)
            {
                name = full;
            }

            ShelfItemKind kind = File.Exists(full) && AppPaths.IsPhotoFileName(full)
                ? ShelfItemKind.Image
                : ShelfItemKind.File;
            _items.Insert(0, new ShelfItem
            {
                Kind = kind,
                DisplayName = name,
                FilePath = full,
                IsTemporaryFile = false,
            });
            added++;
        }

        if (added > 0)
        {
            TrimOverflow();
            Changed?.Invoke();
        }

        return added;
    }

    public ShelfItem? AddTextOrUrl(string rawText, ShelfItemKind? forcedKind = null)
    {
        if (!HandoffValidator.TryClassify(rawText, out P2PHandoffKind classified, out string normalized))
        {
            return null;
        }

        // HandoffValidator で Url と判定された場合のみ .url ショートカット生成を許可する (.url インジェクション防止)。
        ShelfItemKind kind = classified == P2PHandoffKind.Url
            ? (forcedKind ?? ShelfItemKind.Url)
            : ShelfItemKind.Text;
        string ext = kind == ShelfItemKind.Url ? ".url" : ".txt";
        string? filePath = TryWriteTempTextFile(kind, normalized, ext);
        if (filePath == null)
        {
            return null;
        }

        var item = new ShelfItem
        {
            Kind = kind,
            DisplayName = HandoffValidator.FormatPreviewTitle(classified, normalized),
            FilePath = filePath,
            TextContent = normalized,
            IsTemporaryFile = true,
        };
        _items.Insert(0, item);
        TrimOverflow();
        Changed?.Invoke();
        return item;
    }

    public ShelfItem? AddBitmap(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            string fileName = "shelf_img_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..6] + ".png";
            string filePath = Path.Combine(_cacheDirectory, fileName);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
                stream.Flush(true);
            }

            var item = new ShelfItem
            {
                Kind = ShelfItemKind.Image,
                DisplayName = fileName,
                FilePath = filePath,
                IsTemporaryFile = true,
            };
            _items.Insert(0, item);
            TrimOverflow();
            Changed?.Invoke();
            return item;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Debug.WriteLine($"[ WARN ] Shelf bitmap save failed: {ex.Message}");
            return null;
        }
    }

    public bool Remove(string id)
    {
        for (int i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Id, id, StringComparison.Ordinal))
            {
                _items.RemoveAt(i);
                Changed?.Invoke();
                return true;
            }
        }

        return false;
    }

    public void Clear()
    {
        if (_items.Count == 0)
        {
            return;
        }

        _items.Clear();
        Changed?.Invoke();
    }

    /// <summary>現存する全項目の実体ファイル / フォルダパスを返す。</summary>
    public string[] GetExistingPaths()
    {
        var list = new List<string>(_items.Count);
        for (int i = 0; i < _items.Count; i++)
        {
            string p = _items[i].FilePath;
            if (!string.IsNullOrEmpty(p) && (File.Exists(p) || Directory.Exists(p)))
            {
                list.Add(p);
            }
        }

        return list.ToArray();
    }

    private void RemoveByPath(string fullPath)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_items[i].FilePath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                _items.RemoveAt(i);
            }
        }
    }

    private void TrimOverflow()
    {
        while (_items.Count > MaxItems)
        {
            _items.RemoveAt(_items.Count - 1);
        }
    }

    private string? TryWriteTempTextFile(ShelfItemKind kind, string content, string extension)
    {
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            string fileName = "shelf_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..6] + extension;
            string filePath = Path.Combine(_cacheDirectory, fileName);
            string body = kind == ShelfItemKind.Url
                ? "[InternetShortcut]\r\nURL=" + content + "\r\n"
                : content;
            File.WriteAllText(filePath, body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return filePath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[ WARN ] Shelf text save failed: {ex.Message}");
            return null;
        }
    }
}
