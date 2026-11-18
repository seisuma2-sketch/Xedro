using System;
using System.IO;
using System.Security;
using System.Text;

namespace _1210M14R10;

/// <summary>
/// 受信したファイルに「インターネットから来た」印 (Mark of the Web) を付ける (2026-11-09 セキュリティ修正)。
/// NTFS の代替データ ストリーム &lt;パス&gt;:Zone.Identifier に [ZoneTransfer] ZoneId=3 を書くと、実行時に Windows SmartScreen /
/// Office の保護ビューが確認を出す。ネットワーク (P2P / スマホ瞬間転送) から受け取ったファイルはすべて外部由来として扱う。
/// FAT32 / exFAT など代替データ ストリームの無いボリュームや、書き込めない場合は印を付けずに本体の保存をそのまま維持する (例外は外へ出さない)。
/// </summary>
internal static class MarkOfTheWeb
{
    private const string StreamSuffix = ":Zone.Identifier";
    private static readonly byte[] s_internetZone = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");

    /// <summary>
    /// ファイルに ZoneId=3 (インターネット) の印を付ける。付けられれば true。V-14: 最終の名前へ移す前の一時ファイル (.part) に付ける
    /// (同じボリュームの File.Move は代替データ ストリームを保ったまま名前を変える)。書き込み中も他のプロセスの読み取りは妨げない。
    /// </summary>
    public static bool Apply(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(filePath + StreamSuffix, FileMode.Create, FileAccess.Write, FileShare.Read);
            stream.Write(s_internetZone, 0, s_internetZone.Length);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or SecurityException)
        {
            return false;
        }
    }

    /// <summary>印が付いているか (Zone.Identifier の代替データ ストリームがあるか)。</summary>
    public static bool IsApplied(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return false;
        }

        try
        {
            return File.Exists(filePath + StreamSuffix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// V-14: 移動の後の保険。既に印が付いていれば何もせず true、無ければ付ける (移動で代替データ ストリームが失われる
    /// 特殊なファイル システム向け)。
    /// </summary>
    public static bool EnsureApplied(string filePath) => IsApplied(filePath) || Apply(filePath);
}
