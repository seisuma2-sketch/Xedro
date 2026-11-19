using System;

namespace _1210M14R10;

/// <summary>瞬間ハンドオフのペイロード種別。</summary>
public enum P2PHandoffKind
{
    /// <summary>厳格な検証を通過した http / https URL。</summary>
    Url,

    /// <summary>通常のテキスト断片 (安全のためブラウザ起動対象にしない)。</summary>
    Text,
}

/// <summary>
/// ワンアクション・ハンドオフの入力検証および URL 判定。
/// セキュリティ上の理由から、URL として認めるのは制御文字を含まない単一の http / https 絶対 URI のみとする。
/// file:// / javascript: / ms-msdt: / UNC パス等はすべて通常のテキストとして扱い、シェルやブラウザへ渡さない。
/// </summary>
internal static class HandoffValidator
{
    public const int MaxUrlChars = 4096;
    public const int MaxTextChars = 65536;

    /// <summary>
    /// 送信・受信する文字列を検証し、安全な http/https URL か通常テキストかへ分類する。
    /// 空または上限超過の場合は false。
    /// </summary>
    public static bool TryClassify(string? raw, out P2PHandoffKind kind, out string normalized)
    {
        kind = P2PHandoffKind.Text;
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (TryParseSafeHttpUrl(trimmed, out Uri? uri) && uri != null)
        {
            kind = P2PHandoffKind.Url;
            normalized = uri.AbsoluteUri;
            return true;
        }

        if (trimmed.Length > MaxTextChars)
        {
            return false;
        }

        kind = P2PHandoffKind.Text;
        normalized = trimmed;
        return true;
    }

    /// <summary>
    /// ブラウザ起動 (Windows.System.Launcher.LaunchUriAsync) に渡してよい安全な http / https URL のみ true を返す。
    /// </summary>
    public static bool TryParseSafeHttpUrl(string? raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxUrlChars)
        {
            return false;
        }

        // 制御文字・空白・改行を含む文字列は単一 URL ではないため拒否する。
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed))
        {
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrEmpty(parsed.Host) || parsed.IsFile || parsed.IsUnc)
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>カード表示用の短い見出し (URL ならホスト名、テキストなら先頭 48 文字)。</summary>
    public static string FormatPreviewTitle(P2PHandoffKind kind, string content)
    {
        if (kind == P2PHandoffKind.Url && TryParseSafeHttpUrl(content, out Uri? uri) && uri != null)
        {
            return uri.Host;
        }

        string flat = content
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Replace('\t', ' ')
            .Trim();
        return flat.Length > 48 ? flat[..48] + "..." : flat;
    }
}
