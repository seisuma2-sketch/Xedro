using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace _1210M14R10;

/// <summary>
/// TCP 50056 の 1 MiB 以上のデータ送受信の間だけ、OS がシステムを省電力休止 (スリープ / モダンスタンバイの帯域制限) に
/// 入るのを防ぎ、あわせて Windows 電源モード (オーバーレイ) の診断と可能環境での一時昇格を行うガード。
/// - PowerCreateRequest (PowerRequestSystemRequired): 標準ユーザー権限でも動作し、画面の消灯は邪魔せず通信とシステムを維持する。
///   非同期の送受信でスレッドが切り替わっても、ハンドルを閉じる (またはプロセス終了) まで確実に維持・解除される。
/// - 電源オーバーレイ: 変更が許可されている環境なら一時的に「最適なパフォーマンス」へ引き上げ、終了後と異常終了後の次回起動時に
///   必ず元の値へ戻す (電源プラン全体を再適用する PowerSetActiveScheme とは異なり、通常の Wi-Fi 接続を切断しない)。
///   標準ユーザー権限でアクセス拒否 (ERROR_ACCESS_DENIED) になる Windows 11 環境では、現在の電源モードを診断ログへ記録するだけにして
///   警告スパムを出さず通常どおり転送を続ける。
/// </summary>
internal static class TransferPowerGuard
{
    public const string OverlayRestoreFileName = "power_overlay_restore.txt";
    private static readonly IntPtr InvalidHandle = new(-1);

    private static readonly object s_gate = new();
    private static int s_count;
    private static IntPtr s_requestHandle = IntPtr.Zero;
    private static bool s_requestActive;
    private static bool s_hasSavedOverlay;
    private static Guid s_originalOverlay;
    private static bool s_overlayDeniedLogged;
    private static Action<string>? s_log;

    private static string OverlayRestorePath => Path.Combine(AppPaths.DataDirectory, OverlayRestoreFileName);

    public static Scope Begin(Action<string> log, bool boostOverlay = true)
    {
        ArgumentNullException.ThrowIfNull(log);
        lock (s_gate)
        {
            if (s_count++ == 0)
            {
                s_log = log;
                AcquireLocked(log, boostOverlay);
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
            ReleaseLocked(log);
        }
    }

    private static void AcquireLocked(Action<string> log, bool boostOverlay)
    {
        // 1. PowerRequestSystemRequired でシステムスリープ / モダンスタンバイ移行を抑止する (標準ユーザー権限で有効)。
        var context = new NativeMethods.POWER_REQUEST_CONTEXT
        {
            Version = NativeMethods.POWER_REQUEST_CONTEXT_VERSION,
            Flags = NativeMethods.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
            SimpleReasonString = "Xedro P2P file transfer in progress",
        };
        IntPtr handle = NativeMethods.PowerCreateRequest(ref context);
        if (handle != IntPtr.Zero && handle != InvalidHandle)
        {
            s_requestHandle = handle;
            s_requestActive = NativeMethods.PowerSetRequest(handle, NativeMethods.PowerRequestSystemRequired);
            if (!s_requestActive)
            {
                int err = Marshal.GetLastWin32Error();
                log("[ INFO ] XFER power request unavailable (error " + err.ToString(CultureInfo.InvariantCulture) + ")");
                NativeMethods.CloseHandle(handle);
                s_requestHandle = IntPtr.Zero;
            }
        }

        // 2. 設定で有効な場合のみ、現在の電源状態と Windows 電源モード (オーバーレイ) の診断および一時昇格を行う。
        if (boostOverlay)
        {
            DiagnoseAndBoostOverlayLocked(log);
        }
    }

    private static void ReleaseLocked(Action<string>? log)
    {
        if (s_requestHandle != IntPtr.Zero)
        {
            if (s_requestActive)
            {
                NativeMethods.PowerClearRequest(s_requestHandle, NativeMethods.PowerRequestSystemRequired);
                s_requestActive = false;
            }

            NativeMethods.CloseHandle(s_requestHandle);
            s_requestHandle = IntPtr.Zero;
        }

        if (s_hasSavedOverlay)
        {
            Guid original = s_originalOverlay;
            s_hasSavedOverlay = false;
            s_originalOverlay = Guid.Empty;
            uint restoreError = TrySetOverlayScheme(original);
            DeleteOverlayRestoreFile();
            if (restoreError == 0)
            {
                log?.Invoke("[ OK ] XFER power mode overlay restored (" + DescribeOverlay(original) + ")");
            }
            else
            {
                log?.Invoke("[ WARN ] XFER power mode overlay could not be restored (error " + restoreError.ToString(CultureInfo.InvariantCulture) + ")");
            }
        }
    }

    private static void DiagnoseAndBoostOverlayLocked(Action<string> log)
    {
        bool powerKnown = NativeMethods.GetSystemPowerStatus(out NativeMethods.SYSTEM_POWER_STATUS status);
        bool onAc = powerKnown && status.ACLineStatus == NativeMethods.AC_LINE_ONLINE;
        bool batterySaver = powerKnown && status.SystemStatusFlag != 0;

        if (!TryGetOverlaySchemes(out Guid actual, out Guid effective))
        {
            if (powerKnown && (!onAc || batterySaver))
            {
                log("[ INFO ] XFER power state: " + (onAc ? "AC" : "battery") + (batterySaver ? " (battery saver ON)" : ""));
            }

            return;
        }

        Guid target = NativeMethods.GUID_POWER_OVERLAY_BEST_PERFORMANCE;
        bool alreadyBest = actual == target && effective == target;
        if (alreadyBest)
        {
            return;
        }

        if (batterySaver)
        {
            log("[ WARN ] XFER Windows Battery Saver is ON; Wi-Fi Direct throughput will be throttled");
        }

        // オーバーレイ GUID の一時昇格を試みる (控えを書けた場合のみ変更する)。
        if (actual != target && WriteOverlayRestoreFile(actual))
        {
            uint setError = TrySetOverlayScheme(target);
            if (setError == 0)
            {
                s_originalOverlay = actual;
                s_hasSavedOverlay = true;
                log("[ OK ] XFER power mode overlay -> best performance for the transfer (was " + DescribeOverlay(actual) + ")");
                return;
            }

            DeleteOverlayRestoreFile();
            if (!s_overlayDeniedLogged)
            {
                s_overlayDeniedLogged = true;
                if (!onAc || effective == NativeMethods.GUID_POWER_OVERLAY_BEST_EFFICIENCY)
                {
                    log("[ INFO ] XFER power mode: " + DescribeOverlay(effective) + " (" + (onAc ? "AC" : "battery") +
                        "; temporary elevation returned error " + setError.ToString(CultureInfo.InvariantCulture) +
                        " - set Windows Power Mode to Best Performance if battery speed drops)");
                }
            }
        }
        else if (!onAc && effective == NativeMethods.GUID_POWER_OVERLAY_BEST_EFFICIENCY && !s_overlayDeniedLogged)
        {
            s_overlayDeniedLogged = true;
            log("[ INFO ] XFER power mode on battery is Best Power Efficiency; Wi-Fi Direct speed may be lower than AC");
        }
    }

    /// <summary>起動時に 1 回呼ぶ。前回の異常終了で電源オーバーレイの控えが残っていれば元へ戻す。</summary>
    public static string? RestorePendingAtStartup()
    {
        string path = OverlayRestorePath;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            string text = File.ReadAllText(path, Encoding.ASCII).Trim();
            if (Guid.TryParse(text, out Guid original))
            {
                uint err = TrySetOverlayScheme(original);
                if (err == 0)
                {
                    // 復元成功時のみ控えを削除する（一時失敗時は次回起動時に再試行可能にする）。
                    DeleteOverlayRestoreFile();
                    return "[ OK ] XFER power mode overlay restored (" + DescribeOverlay(original) + ") (after an unexpected exit)";
                }

                return "[ WARN ] XFER power mode overlay could not be restored after an unexpected exit (error " + err.ToString(CultureInfo.InvariantCulture) + ")";
            }

            DeleteOverlayRestoreFile();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "[ WARN ] XFER power mode overlay restore file could not be read: " + ex.Message;
        }
    }

    private static bool TryGetOverlaySchemes(out Guid actual, out Guid effective)
    {
        actual = Guid.Empty;
        effective = Guid.Empty;
        try
        {
            if (NativeMethods.PowerGetActualOverlayScheme(out actual) != 0)
            {
                return false;
            }

            if (NativeMethods.PowerGetEffectiveOverlayScheme(out effective) != 0)
            {
                effective = actual;
            }

            return true;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static uint TrySetOverlayScheme(Guid guid)
    {
        try
        {
            return NativeMethods.PowerSetActiveOverlayScheme(in guid);
        }
        catch (EntryPointNotFoundException)
        {
            return 127;
        }
    }

    private static string DescribeOverlay(Guid guid)
    {
        if (guid == NativeMethods.GUID_POWER_OVERLAY_BEST_PERFORMANCE)
        {
            return "best performance";
        }

        if (guid == NativeMethods.GUID_POWER_OVERLAY_BEST_EFFICIENCY)
        {
            return "best power efficiency";
        }

        if (guid == NativeMethods.GUID_POWER_OVERLAY_BALANCED)
        {
            return "balanced";
        }

        return guid.ToString();
    }

    private static bool WriteOverlayRestoreFile(Guid original)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            File.WriteAllText(OverlayRestorePath, original.ToString("D", CultureInfo.InvariantCulture), Encoding.ASCII);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void DeleteOverlayRestoreFile()
    {
        try
        {
            File.Delete(OverlayRestorePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 次回起動時にも無害なため無視する。
        }
    }

    public sealed class Scope : IDisposable
    {
        private int _disposed;

        internal Scope()
        {
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                End();
            }
        }
    }
}
