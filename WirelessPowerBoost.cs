using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace _1210M14R10;

/// <summary>
/// TCP 50056 のファイル送受信 (LAN / Wi-Fi Direct) の間だけ、今の電源プランの「ワイヤレス アダプターの設定 - 省電力モード」を
/// 最大パフォーマンスにする (2026-11-11 ユーザー指示)。
/// 理由: バッテリー駆動の時、Windows の既定の電源プランは Wi-Fi を「省電力 (中)」にし、Wi-Fi Direct の転送が 1 MB/s 前後まで落ちていた
/// (同じ 116.9 MB が AC 接続では 4 - 5 MB/s、バッテリーでは純速度 1.1 MB/s。2026-11-11 の実機ログ)。
/// - 書き換えるのは今の電源プランのこの 1 項目の AC / DC の値だけ。最初の転送で外し、最後の転送の終了で元の値へ戻す (参照カウント)。
///   戻す時、利用者がその間に値を変えていれば (最大パフォーマンス以外になっていれば) 上書きしない。
/// - 書き換える前に元の値を DataDirectory の RestoreFileName へ書き、戻した後に消す。転送中にアプリが異常終了した場合は、
///   次の起動時の <see cref="RestorePendingAtStartup"/> で元へ戻す (最大パフォーマンスのまま残さない)。
/// - 外部プロセス (powercfg) は使わず powrprof の API で直接行う (CLAUDE.md 5)。管理者権限は要らない (標準ユーザーも電源プランの値を変えられる)。
/// - 変えられなかった場合は [ WARN ] を記録して、そのまま転送を続ける。
/// </summary>
internal static class WirelessPowerBoost
{
    /// <summary>元の値の控え (異常終了からの復旧用)。1 行目 = 電源プランの GUID、2 行目 = AC の元の値、3 行目 = DC の元の値 (-1 = 変えていない)。</summary>
    public const string RestoreFileName = "wifi_power_restore.txt";

    private static readonly object s_gate = new();
    private static int s_count;
    // 最初の転送で書き換えた電源プランと、書き換える前の値 (-1 = その側は変えていない)。s_gate で保護する。
    private static Guid s_scheme;
    private static long s_originalAc = -1;
    private static long s_originalDc = -1;
    private static Action<string>? s_log;

    private static string RestorePath => Path.Combine(AppPaths.DataDirectory, RestoreFileName);

    /// <summary>
    /// 転送の開始。最初の 1 件なら、今の電源プランのワイヤレス アダプターの省電力モードを AC / DC とも最大パフォーマンスにする。
    /// log は診断ログへの出力 (このスコープの終了時の「元に戻した」も同じ log へ出す)。戻り値は using で囲み、必ず Dispose すること。
    /// </summary>
    public static Scope Begin(Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        lock (s_gate)
        {
            if (s_count++ == 0)
            {
                s_log = log;
                ApplyMaxPerformanceLocked(log);
            }
        }

        return new Scope();
    }

    private static void End()
    {
        lock (s_gate)
        {
            if (s_count <= 0 || --s_count != 0)
            {
                return;
            }

            Action<string>? log = s_log;
            s_log = null;
            if (s_originalAc < 0 && s_originalDc < 0)
            {
                return;
            }

            string? message = RestoreValues(s_scheme, s_originalAc, s_originalDc);
            s_originalAc = -1;
            s_originalDc = -1;
            DeleteRestoreFile();
            if (message != null)
            {
                log?.Invoke(message);
            }
        }
    }

    /// <summary>s_gate の内側で呼ぶ。今の値を読み、最大パフォーマンス以外の側だけを書き換えて、同じプランを有効にし直す (ドライバへ反映させる)。</summary>
    private static void ApplyMaxPerformanceLocked(Action<string> log)
    {
        s_originalAc = -1;
        s_originalDc = -1;
        if (!TryGetActiveScheme(out Guid scheme, out uint error))
        {
            log("[ WARN ] XFER Wi-Fi power saving unchanged (active power plan unavailable, error " + FormatError(error) + "), transfer continues");
            return;
        }

        uint readAc = NativeMethods.PowerReadACValueIndex(IntPtr.Zero, in scheme, in NativeMethods.GUID_WIRELESS_ADAPTER_SUBGROUP, in NativeMethods.GUID_WIRELESS_POWER_SAVING_MODE, out uint ac);
        uint readDc = NativeMethods.PowerReadDCValueIndex(IntPtr.Zero, in scheme, in NativeMethods.GUID_WIRELESS_ADAPTER_SUBGROUP, in NativeMethods.GUID_WIRELESS_POWER_SAVING_MODE, out uint dc);
        if (readAc != 0 || readDc != 0)
        {
            log("[ WARN ] XFER Wi-Fi power saving unchanged (could not read the power plan, error " + FormatError(readAc != 0 ? readAc : readDc) + "), transfer continues");
            return;
        }

        // 現在使用中の電源側 (AC かバッテリーか) だけを対象にする (AC 接続中に DC 側を書き換えて不要な PowerSetActiveScheme を呼ばない)。
        bool onAc = NativeMethods.GetSystemPowerStatus(out NativeMethods.SYSTEM_POWER_STATUS status) &&
                    status.ACLineStatus == NativeMethods.AC_LINE_ONLINE;
        bool changeAc = onAc && ac != NativeMethods.WIRELESS_POWER_MAX_PERFORMANCE;
        bool changeDc = !onAc && dc != NativeMethods.WIRELESS_POWER_MAX_PERFORMANCE;
        if (!changeAc && !changeDc)
        {
            log("[ INFO ] XFER Wi-Fi power saving already at max performance (" + (onAc ? "AC" : "battery") + ")");
            return;
        }

        // 書き換える前に元の値を控える (異常終了しても次の起動時に戻せるように)。控えを書けなければ書き換えない。
        if (!WriteRestoreFile(scheme, changeAc ? ac : -1, changeDc ? dc : -1, out string? fileError))
        {
            log("[ WARN ] XFER Wi-Fi power saving unchanged (restore file could not be written: " + fileError + "), transfer continues");
            return;
        }

        uint writeAc = changeAc
            ? NativeMethods.PowerWriteACValueIndex(IntPtr.Zero, in scheme, in NativeMethods.GUID_WIRELESS_ADAPTER_SUBGROUP, in NativeMethods.GUID_WIRELESS_POWER_SAVING_MODE, NativeMethods.WIRELESS_POWER_MAX_PERFORMANCE)
            : 0;
        uint writeDc = changeDc
            ? NativeMethods.PowerWriteDCValueIndex(IntPtr.Zero, in scheme, in NativeMethods.GUID_WIRELESS_ADAPTER_SUBGROUP, in NativeMethods.GUID_WIRELESS_POWER_SAVING_MODE, NativeMethods.WIRELESS_POWER_MAX_PERFORMANCE)
            : 0;
        if (writeAc == 0 && changeAc)
        {
            s_originalAc = ac;
        }

        if (writeDc == 0 && changeDc)
        {
            s_originalDc = dc;
        }

        if (s_originalAc < 0 && s_originalDc < 0)
        {
            DeleteRestoreFile();
            log("[ WARN ] XFER Wi-Fi power saving unchanged (power plan write failed, error " + FormatError(writeAc != 0 ? writeAc : writeDc) + "), transfer continues");
            return;
        }

        s_scheme = scheme;
        uint activate = NativeMethods.PowerSetActiveScheme(IntPtr.Zero, in scheme);
        log("[ OK ] XFER Wi-Fi power saving -> max performance for the transfer (was AC " + DescribeMode(ac) + " / battery " + DescribeMode(dc) + ")" +
            (activate != 0 ? " [ WARN ] plan re-activation error " + FormatError(activate) : ""));
    }

    /// <summary>
    /// 書き換えた値を元へ戻す。今の値が最大パフォーマンスのままの側だけを戻す (その間に利用者が変えた値は上書きしない)。
    /// 書き換えた電源プランが今も有効なら有効にし直してドライバへ反映させる。ログ用の文言を返す (戻すものが無ければ null)。
    /// </summary>
    private static string? RestoreValues(Guid scheme, long originalAc, long originalDc)
    {
        bool restoredAc = false;
        bool restoredDc = false;
        uint failure = 0;
        if (originalAc >= 0 &&
            NativeMethods.PowerReadACValueIndex(IntPtr.Zero, in scheme, in NativeMethods.GUID_WIRELESS_ADAPTER_SUBGROUP, in NativeMethods.GUID_WIRELESS_POWER_SAVING_MODE, out uint ac) == 0 &&
            ac == NativeMethods.WIRELESS_POWER_MAX_PERFORMANCE)
        {
            uint result = NativeMethods.PowerWriteACValueIndex(IntPtr.Zero, in scheme, in NativeMethods.GUID_WIRELESS_ADAPTER_SUBGROUP, in NativeMethods.GUID_WIRELESS_POWER_SAVING_MODE, (uint)originalAc);
            restoredAc = result == 0;
            failure = result != 0 ? result : failure;
        }

        if (originalDc >= 0 &&
            NativeMethods.PowerReadDCValueIndex(IntPtr.Zero, in scheme, in NativeMethods.GUID_WIRELESS_ADAPTER_SUBGROUP, in NativeMethods.GUID_WIRELESS_POWER_SAVING_MODE, out uint dc) == 0 &&
            dc == NativeMethods.WIRELESS_POWER_MAX_PERFORMANCE)
        {
            uint result = NativeMethods.PowerWriteDCValueIndex(IntPtr.Zero, in scheme, in NativeMethods.GUID_WIRELESS_ADAPTER_SUBGROUP, in NativeMethods.GUID_WIRELESS_POWER_SAVING_MODE, (uint)originalDc);
            restoredDc = result == 0;
            failure = result != 0 ? result : failure;
        }

        if (restoredAc || restoredDc)
        {
            if (TryGetActiveScheme(out Guid active, out _) && active == scheme)
            {
                NativeMethods.PowerSetActiveScheme(IntPtr.Zero, in scheme);
            }
        }

        if (failure != 0)
        {
            return "[ WARN ] XFER Wi-Fi power saving could not be restored (error " + FormatError(failure) + "); check Power Options -> Wireless Adapter Settings";
        }

        if (!restoredAc && !restoredDc)
        {
            return "[ INFO ] XFER Wi-Fi power saving left as is (changed by the user during the transfer)";
        }

        return "[ OK ] XFER Wi-Fi power saving restored (AC " + (originalAc >= 0 ? DescribeMode((uint)originalAc) : "unchanged") +
               " / battery " + (originalDc >= 0 ? DescribeMode((uint)originalDc) : "unchanged") + ")";
    }

    /// <summary>
    /// 起動時に 1 回呼ぶ。前回の転送中にアプリが異常終了して控えのファイルが残っていれば、元の値へ戻して控えを消す。
    /// ログ用の文言を返す (控えが無ければ null)。
    /// </summary>
    public static string? RestorePendingAtStartup()
    {
        string path = RestorePath;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            string[] lines = File.ReadAllLines(path, Encoding.ASCII);
            if (lines.Length >= 3 &&
                Guid.TryParse(lines[0], out Guid scheme) &&
                long.TryParse(lines[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ac) &&
                long.TryParse(lines[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long dc) &&
                ac is >= -1 and <= 3 && dc is >= -1 and <= 3)
            {
                lock (s_gate)
                {
                    string? message = RestoreValues(scheme, ac, dc);
                    DeleteRestoreFile();
                    return message == null ? null : message + " (after an unexpected exit)";
                }
            }

            DeleteRestoreFile();
            return "[ WARN ] XFER Wi-Fi power restore file was unreadable and has been removed";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "[ WARN ] XFER Wi-Fi power restore file could not be read: " + ex.Message;
        }
    }

    private static bool TryGetActiveScheme(out Guid scheme, out uint error)
    {
        scheme = Guid.Empty;
        error = NativeMethods.PowerGetActiveScheme(IntPtr.Zero, out IntPtr pointer);
        if (error != 0 || pointer == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            scheme = Marshal.PtrToStructure<Guid>(pointer);
            return true;
        }
        finally
        {
            NativeMethods.LocalFree(pointer);
        }
    }

    private static bool WriteRestoreFile(Guid scheme, long ac, long dc, out string? error)
    {
        error = null;
        string path = RestorePath;
        string temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            string content = scheme.ToString("D", CultureInfo.InvariantCulture) + "\r\n" +
                             ac.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                             dc.ToString(CultureInfo.InvariantCulture) + "\r\n";
            File.WriteAllText(temp, content, Encoding.ASCII);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // 一時ファイルが消せなくても、次に書く時に上書きする。
            }

            return false;
        }
    }

    private static void DeleteRestoreFile()
    {
        try
        {
            File.Delete(RestorePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 消せなくても、次の起動時の復旧は「最大パフォーマンスのままの側だけを戻す」ため、利用者の値を壊さない。
        }
    }

    private static string DescribeMode(uint value) => value switch
    {
        0 => "max performance",
        1 => "low power saving",
        2 => "medium power saving",
        3 => "maximum power saving",
        _ => value.ToString(CultureInfo.InvariantCulture),
    };

    private static string FormatError(uint error) => error.ToString(CultureInfo.InvariantCulture);

    /// <summary><see cref="Begin"/> のスコープ。Dispose で元の値へ戻す (二重に Dispose しても 1 回だけ数える)。</summary>
    public sealed class Scope : IDisposable
    {
        private int _ended;

        internal Scope()
        {
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                End();
            }
        }
    }
}
