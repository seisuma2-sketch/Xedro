using System;
using System.Collections.Generic;

namespace _1210M14R10;

/// <summary>直近の履歴の種類。</summary>
public enum RecentItemKind
{
    /// <summary>装填したファイル / フォルダ (複数可)。</summary>
    File,
    /// <summary>スクショ即装填などで装填した画像。</summary>
    Image,
    /// <summary>コピーしたテキスト (メモリの中だけ。ファイルにはしない)。</summary>
    Text,
}

/// <summary>直近の履歴の 1 件。Paths は File / Image のフルパス (1 件以上)、Text はテキストの時の本文。</summary>
public readonly record struct RecentItem(
    RecentItemKind Kind,
    string DisplayName,
    string? FilePath,
    string[]? Paths,
    string? Text,
    DateTime Timestamp);

/// <summary>
/// クリップボード / ファイル装填の「3連スマート・スタック」: 最新 Capacity (3) 件の固定長の循環バッファ (メモリの中だけ。ディスクへは書かない)。
/// - Push は同じ内容 (同じパスの組 / 同じテキスト) が既にあれば先頭へ移し、無ければ先頭に入れて最も古いものを押し出す。
/// - 配列は最初に 1 回だけ確保し、件の入れ替えは要素のコピーだけ (毎回の確保はしない)。
/// - UI スレッドだけで使う (同期はしない)。
/// </summary>
public sealed class RecentItemsStack
{
    public const int Capacity = 3;

    // _items[0] が最新。_count 件だけ有効。
    private readonly RecentItem[] _items = new RecentItem[Capacity];
    private int _count;

    public int Count => _count;

    /// <summary>index 番目 (0 = 最新) の項目。</summary>
    public RecentItem this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return _items[index];
        }
    }

    /// <summary>先頭 (最新) に入れる。同じ内容が既にあれば、その件を先頭へ移す (内容は新しい方で置き換える)。</summary>
    public void Push(RecentItem item)
    {
        int existing = IndexOf(item);
        int shiftFrom = existing >= 0 ? existing : Math.Min(_count, Capacity - 1);
        for (int i = shiftFrom; i > 0; i--)
        {
            _items[i] = _items[i - 1];
        }

        _items[0] = item;
        if (existing < 0 && _count < Capacity)
        {
            _count++;
        }
    }

    /// <summary>index 番目を消す (再装填しようとしてファイルが無かった時)。</summary>
    public void RemoveAt(int index)
    {
        if ((uint)index >= (uint)_count)
        {
            return;
        }

        for (int i = index; i < _count - 1; i++)
        {
            _items[i] = _items[i + 1];
        }

        _count--;
        _items[_count] = default;
    }

    private int IndexOf(RecentItem item)
    {
        for (int i = 0; i < _count; i++)
        {
            if (SameContent(_items[i], item))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool SameContent(RecentItem a, RecentItem b)
    {
        if (a.Kind == RecentItemKind.Text || b.Kind == RecentItemKind.Text)
        {
            return a.Kind == b.Kind && string.Equals(a.Text, b.Text, StringComparison.Ordinal);
        }

        string[]? x = a.Paths;
        string[]? y = b.Paths;
        if (x == null || y == null || x.Length != y.Length)
        {
            return false;
        }

        for (int i = 0; i < x.Length; i++)
        {
            if (!string.Equals(x[i], y[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>File / Image の項目を作る (表示名は 1 件ならファイル名、複数なら「N 件 (先頭の名前 ...)」)。</summary>
    public static RecentItem ForPaths(RecentItemKind kind, IReadOnlyList<string> paths, DateTime timestamp)
    {
        string[] copy = new string[paths.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = paths[i];
        }

        string first = copy.Length > 0 ? copy[0] : "";
        string name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(first));
        if (name.Length == 0)
        {
            name = first;
        }

        string display = copy.Length > 1 ? copy.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 件 (" + name + " ...)" : name;
        return new RecentItem(kind, display, first, copy, null, timestamp);
    }

    /// <summary>Text の項目を作る (表示名は改行を空白にした先頭の 40 文字)。</summary>
    public static RecentItem ForText(string text, DateTime timestamp)
    {
        string flat = text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
        string display = flat.Length > 40 ? flat[..40] + "..." : flat;
        return new RecentItem(RecentItemKind.Text, display, null, null, text, timestamp);
    }
}
