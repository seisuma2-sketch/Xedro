using System;
using System.Reflection;

namespace _1210M14R10;

/// <summary>
/// 実行中のアプリの版 (csproj の Version がビルド時にアセンブリへ埋め込まれた値)。
/// 画面の版表示はこれを使う。settings.json の application.version は利用者のデータフォルダに残り続け、
/// 更新しても書き換わらないため、表示に使うと再起動後も古い版のままになる。
/// </summary>
internal static class AppVersion
{
    private static readonly Lazy<string> s_current = new(Resolve);

    /// <summary>"1.2.6" の形の版 (ビルド メタデータ "+..." は除く)。</summary>
    public static string Current => s_current.Value;

    private static string Resolve()
    {
        Assembly assembly = typeof(AppVersion).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            int plus = informational.IndexOf('+', StringComparison.Ordinal);
            return (plus >= 0 ? informational[..plus] : informational).Trim();
        }

        Version? version = assembly.GetName().Version;
        return version != null ? version.ToString(3) : "0.0.0";
    }
}
