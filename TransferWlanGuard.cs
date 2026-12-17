using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace _1210M14R10;

/// <summary>
/// Wi-Fi Direct 転送時に既存 Wi-Fi (AP 接続) との異バンド時分割 (MCC) を回避するため、
/// 大容量ファイル (既定 700 MiB 以上) または転送速度の低下により残り所要時間が長い (既定 10 分以上) 場合だけ
/// 既存 Wi-Fi を一時切断して無線チップを Wi-Fi Direct へ専有させ、転送完了 (FILE_DONE 確認後) に元の Wi-Fi へ自動再接続するガード。
/// - Windows Native Wifi API (wlanapi.dll) を使用し、標準ユーザー権限のまま Wi-Fi ラジオを OFF にせず AP 接続だけを一時切断・再接続する。
/// - 異常終了時の保険として AppPaths.DataDirectory\wlan_restore.txt に接続先を控え、次回起動時に自動再接続する。
/// </summary>
internal static class TransferWlanGuard
{
    public const string RestoreFileName = "wlan_restore.txt";
    /// <summary>転送開始と同時に既存 Wi-Fi を一時退避するファイルサイズの下限 (既定 700 MiB)。</summary>
    public const long DefaultMinFileBytes = 700L * 1024 * 1024;
    /// <summary>転送中に実測ペースから予測した残り時間がこの分数以上になったら動的退避する (既定 10 分)。</summary>
    public const double DefaultSlowEtaMinutes = 10.0;
    /// <summary>動的退避の判定を始めるまでの最小経過時間 (開始直後のバッファ吸い込みバーストによる誤判定を避ける)。</summary>
    public const double DynamicTriggerMinElapsedSeconds = 8.0;

    private const uint WlanApiVersion = 2;
    private const uint WlanInterfaceStateConnected = 1;
    private const uint WlanIntfOpcodeCurrentConnection = 7;
    private const uint WlanConnectionModeProfile = 0;
    private const uint Dot11BssTypeInfrastructure = 1;

    private static readonly object s_gate = new();
    private static int s_count;
    private static List<SavedConnection>? s_savedConnections;
    private static Action<string>? s_log;

    private static string RestoreFilePath => Path.Combine(AppPaths.DataDirectory, RestoreFileName);

    /// <summary>転送開始前に即座に既存 Wi-Fi を一時退避すべきか (700 MiB 以上など)。</summary>
    public static bool ShouldSuspendUpfront(long fileSize, bool enabled, long minFileBytes = DefaultMinFileBytes)
    {
        return enabled && minFileBytes > 0 && fileSize >= minFileBytes;
    }

    /// <summary>
    /// 転送中の実測ペースから予測した残り時間が閾値 (既定 10 分) 以上になりそうか。
    /// 開始直後 (DynamicTriggerMinElapsedSeconds 未満) はバーストや立ち上がりの誤差が大きいため判定しない。
    /// </summary>
    public static bool ShouldSuspendDynamically(
        long totalBytes,
        long transferredBytes,
        TimeSpan elapsed,
        bool enabled,
        double slowEtaMinutes = DefaultSlowEtaMinutes)
    {
        if (!enabled || slowEtaMinutes <= 0.0 || totalBytes <= 0 || transferredBytes >= totalBytes)
        {
            return false;
        }

        double elapsedSec = elapsed.TotalSeconds;
        if (elapsedSec < DynamicTriggerMinElapsedSeconds)
        {
            return false;
        }

        long remaining = totalBytes - Math.Max(0, transferredBytes);
        double thresholdSec = slowEtaMinutes * 60.0;
        if (transferredBytes <= 0)
        {
            return elapsedSec >= DynamicTriggerMinElapsedSeconds;
        }

        double bytesPerSecond = transferredBytes / elapsedSec;
        if (bytesPerSecond <= 0.0)
        {
            return true;
        }

        double estimatedRemainingSeconds = remaining / bytesPerSecond;
        return estimatedRemainingSeconds >= thresholdSec;
    }

    /// <summary>
    /// 既存 Wi-Fi 接続を一時切断し、Dispose で元のプロファイルへ自動再接続するスコープを開始する。
    /// すでに切断されている / 接続中 Wi-Fi が無い場合は何もせずスコープを返す。
    /// </summary>
    public static Scope Begin(Action<string> log, string reason)
    {
        ArgumentNullException.ThrowIfNull(log);
        lock (s_gate)
        {
            if (s_count++ == 0)
            {
                s_log = log;
                AcquireLocked(log, reason);
            }
        }

        return new Scope();
    }

    /// <summary>
    /// 前回の転送中に異常終了して wlan_restore.txt が残っていた場合、元の Wi-Fi へ再接続して控えを削除する。
    /// </summary>
    public static string? RestorePendingAtStartup()
    {
        string path = RestoreFilePath;
        if (!File.Exists(path))
        {
            return null;
        }

        List<SavedConnection> saved = ReadRestoreFile(path);
        if (saved.Count == 0)
        {
            DeleteRestoreFile();
            return null;
        }

        int restored = ReconnectConnections(saved, out string? lastError);
        if (restored > 0)
        {
            // 再接続要求が成功した場合のみ復元ファイルを削除する（起動直後のアダプタ未準備時に再試行可能にする）。
            DeleteRestoreFile();
            return "[ OK ] XFER Wi-Fi auto-reconnected at startup (" + string.Join(", ", saved.ConvertAll(static c => c.ProfileName)) + ")";
        }

        return "[ WARN ] XFER Wi-Fi startup reconnect skipped (" + (lastError ?? "unavailable") + ")";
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

    private static void AcquireLocked(Action<string> log, string reason)
    {
        List<SavedConnection> active;
        try
        {
            active = EnumerateConnectedProfiles();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            log("[ INFO ] XFER Wi-Fi suspend unavailable (" + ex.Message + ")");
            return;
        }

        if (active.Count == 0)
        {
            return;
        }

        if (!WriteRestoreFile(active))
        {
            log("[ WARN ] XFER Wi-Fi suspend skipped (could not write restore file)");
            return;
        }

        var disconnected = new List<SavedConnection>(active.Count);
        IntPtr handle = IntPtr.Zero;
        try
        {
            uint openErr = WlanOpenHandle(WlanApiVersion, IntPtr.Zero, out _, out handle);
            if (openErr != 0)
            {
                DeleteRestoreFile();
                log("[ INFO ] XFER Wi-Fi suspend unavailable (WlanOpenHandle error " + openErr.ToString(CultureInfo.InvariantCulture) + ")");
                return;
            }

            for (int i = 0; i < active.Count; i++)
            {
                SavedConnection conn = active[i];
                Guid guid = conn.InterfaceGuid;
                uint discErr = WlanDisconnect(handle, ref guid, IntPtr.Zero);
                if (discErr == 0)
                {
                    disconnected.Add(conn);
                }
                else
                {
                    log("[ WARN ] XFER Wi-Fi disconnect failed for " + conn.ProfileName + " (error " + discErr.ToString(CultureInfo.InvariantCulture) + ")");
                }
            }
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        if (disconnected.Count > 0)
        {
            s_savedConnections = disconnected;
            WriteRestoreFile(disconnected);
            string names = string.Join(", ", disconnected.ConvertAll(static c => c.ProfileName));
            log("[ OK ] XFER Wi-Fi temporarily suspended (" + names + "; " + reason + ") -> will auto-reconnect after transfer");
        }
        else
        {
            DeleteRestoreFile();
        }
    }

    private static void ReleaseLocked(Action<string>? log)
    {
        List<SavedConnection>? saved = s_savedConnections;
        s_savedConnections = null;
        if (saved == null || saved.Count == 0)
        {
            DeleteRestoreFile();
            return;
        }

        int restored = ReconnectConnections(saved, out string? lastError);
        string names = string.Join(", ", saved.ConvertAll(static c => c.ProfileName));
        if (restored > 0)
        {
            DeleteRestoreFile();
            log?.Invoke("[ OK ] XFER Wi-Fi auto-reconnect requested (" + names + ")");
        }
        else
        {
            log?.Invoke("[ WARN ] XFER Wi-Fi auto-reconnect failed for " + names + " (" + (lastError ?? "unknown") + ")");
        }
    }

    private static List<SavedConnection> EnumerateConnectedProfiles()
    {
        var result = new List<SavedConnection>();
        uint openErr = WlanOpenHandle(WlanApiVersion, IntPtr.Zero, out _, out IntPtr handle);
        if (openErr != 0)
        {
            return result;
        }

        IntPtr listPtr = IntPtr.Zero;
        try
        {
            if (WlanEnumInterfaces(handle, IntPtr.Zero, out listPtr) != 0 || listPtr == IntPtr.Zero)
            {
                return result;
            }

            int count = Marshal.ReadInt32(listPtr, 0);
            IntPtr itemPtr = IntPtr.Add(listPtr, 8);
            int infoSize = Marshal.SizeOf<WLAN_INTERFACE_INFO>();

            for (int i = 0; i < count; i++)
            {
                WLAN_INTERFACE_INFO info = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(IntPtr.Add(itemPtr, i * infoSize));
                if (info.isState != WlanInterfaceStateConnected)
                {
                    continue;
                }

                Guid guid = info.InterfaceGuid;
                IntPtr dataPtr = IntPtr.Zero;
                try
                {
                    uint queryErr = WlanQueryInterface(
                        handle,
                        ref guid,
                        WlanIntfOpcodeCurrentConnection,
                        IntPtr.Zero,
                        out uint dataSize,
                        out dataPtr,
                        out _);
                    if (queryErr != 0 || dataPtr == IntPtr.Zero || dataSize < 520)
                    {
                        continue;
                    }

                    // WLAN_CONNECTION_ATTRIBUTES: [isState 4B][wlanConnectionMode 4B][strProfileName 256 WCHAR = 512B]
                    string? profile = Marshal.PtrToStringUni(IntPtr.Add(dataPtr, 8), 256);
                    if (profile == null)
                    {
                        continue;
                    }

                    int nul = profile.IndexOf('\0');
                    if (nul >= 0)
                    {
                        profile = profile[..nul];
                    }

                    profile = profile.Trim();
                    // Wi-Fi Direct 仮想プロファイル (DIRECT-*) は対象外。
                    if (profile.Length == 0 || profile.StartsWith("DIRECT-", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    result.Add(new SavedConnection(guid, profile));
                }
                finally
                {
                    if (dataPtr != IntPtr.Zero)
                    {
                        WlanFreeMemory(dataPtr);
                    }
                }
            }
        }
        finally
        {
            if (listPtr != IntPtr.Zero)
            {
                WlanFreeMemory(listPtr);
            }

            WlanCloseHandle(handle, IntPtr.Zero);
        }

        return result;
    }

    private static int ReconnectConnections(List<SavedConnection> saved, out string? lastError)
    {
        lastError = null;
        int restored = 0;
        IntPtr handle = IntPtr.Zero;
        try
        {
            uint openErr = WlanOpenHandle(WlanApiVersion, IntPtr.Zero, out _, out handle);
            if (openErr != 0)
            {
                lastError = "WlanOpenHandle error " + openErr.ToString(CultureInfo.InvariantCulture);
                return 0;
            }

            for (int i = 0; i < saved.Count; i++)
            {
                SavedConnection conn = saved[i];
                Guid guid = conn.InterfaceGuid;
                var parameters = new WLAN_CONNECTION_PARAMETERS
                {
                    wlanConnectionMode = WlanConnectionModeProfile,
                    strProfile = conn.ProfileName,
                    pDot11Ssid = IntPtr.Zero,
                    pDesiredBssidList = IntPtr.Zero,
                    dot11BssType = Dot11BssTypeInfrastructure,
                    dwFlags = 0,
                };

                uint err = WlanConnect(handle, ref guid, ref parameters, IntPtr.Zero);
                if (err == 0)
                {
                    restored++;
                }
                else
                {
                    lastError = "WlanConnect error " + err.ToString(CultureInfo.InvariantCulture);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            lastError = ex.Message;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        return restored;
    }

    private static bool WriteRestoreFile(List<SavedConnection> connections)
    {
        try
        {
            var sb = new StringBuilder();
            for (int i = 0; i < connections.Count; i++)
            {
                sb.Append(connections[i].InterfaceGuid.ToString("D", CultureInfo.InvariantCulture));
                sb.Append('|');
                sb.AppendLine(connections[i].ProfileName);
            }

            File.WriteAllText(RestoreFilePath, sb.ToString(), Encoding.UTF8);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<SavedConnection> ReadRestoreFile(string path)
    {
        var list = new List<SavedConnection>();
        try
        {
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                int sep = line.IndexOf('|');
                if (sep <= 0 || sep >= line.Length - 1)
                {
                    continue;
                }

                if (Guid.TryParse(line[..sep], out Guid guid))
                {
                    string profile = line[(sep + 1)..].Trim();
                    if (profile.Length > 0)
                    {
                        list.Add(new SavedConnection(guid, profile));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 読めない場合は空のまま返す。
        }

        return list;
    }

    private static void DeleteRestoreFile()
    {
        try
        {
            string path = RestoreFilePath;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 無視。
        }
    }

    private readonly record struct SavedConnection(Guid InterfaceGuid, string ProfileName);

    public sealed class Scope : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                End();
            }
        }
    }

    /// <summary>
    /// 1 回の Wi-Fi Direct 転送に紐づく退避コントローラー。
    /// 開始時 (700 MiB 以上) の即時退避と、転送中 (残り 10 分超予測) の動的退避の両方を扱い、
    /// Dispose (FILE_DONE 確認後の finally) で必ず元の Wi-Fi へ自動再接続する。
    /// </summary>
    public sealed class TransferController : IDisposable
    {
        private readonly bool _enabled;
        private readonly double _slowEtaMinutes;
        private readonly long _totalBytes;
        private readonly Action<string> _log;
        private Scope? _scope;
        private int _triggered;
        private int _disposed;

        public TransferController(bool enabled, long minFileBytes, double slowEtaMinutes, long totalBytes, Action<string> log)
        {
            _enabled = enabled;
            _slowEtaMinutes = slowEtaMinutes;
            _totalBytes = totalBytes;
            _log = log;

            if (ShouldSuspendUpfront(totalBytes, enabled, minFileBytes))
            {
                _triggered = 1;
                double mb = totalBytes / (1024.0 * 1024.0);
                _scope = Begin(log, $"size {mb.ToString("0.0", CultureInfo.InvariantCulture)} MiB >= threshold");
            }
        }

        /// <summary>転送中の進捗に合わせて、残り所要時間が閾値 (既定 10 分) 以上なら既存 Wi-Fi を動的に退避する。</summary>
        public void EvaluateProgress(long transferredBytes, TimeSpan elapsed)
        {
            if (!_enabled || Volatile.Read(ref _triggered) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (!ShouldSuspendDynamically(_totalBytes, transferredBytes, elapsed, _enabled, _slowEtaMinutes))
            {
                return;
            }

            if (Interlocked.Exchange(ref _triggered, 1) != 0)
            {
                return;
            }

            double rateMbps = elapsed.TotalSeconds > 0 ? (transferredBytes / elapsed.TotalSeconds) / (1024.0 * 1024.0) : 0.0;
            double etaMin = rateMbps > 0 ? ((_totalBytes - transferredBytes) / (1024.0 * 1024.0)) / rateMbps / 60.0 : _slowEtaMinutes;
            Scope scope = Begin(_log, $"estimated remaining {etaMin.ToString("0.0", CultureInfo.InvariantCulture)} min >= {_slowEtaMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min (pace {rateMbps.ToString("0.1", CultureInfo.InvariantCulture)} MB/s)");
            bool shouldDisposeImmediately = false;
            lock (_scopeGate)
            {
                if (_disposed != 0)
                {
                    shouldDisposeImmediately = true;
                }
                else
                {
                    _scope = scope;
                }
            }
            if (shouldDisposeImmediately)
            {
                scope.Dispose();
            }
        }

        private readonly object _scopeGate = new();

        public void Dispose()
        {
            Scope? toDispose = null;
            lock (_scopeGate)
            {
                if (_disposed == 0)
                {
                    _disposed = 1;
                    toDispose = _scope;
                    _scope = null;
                }
            }
            toDispose?.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_INTERFACE_INFO
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strInterfaceDescription;
        public uint isState;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_CONNECTION_PARAMETERS
    {
        public uint wlanConnectionMode;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string strProfile;
        public IntPtr pDot11Ssid;
        public IntPtr pDesiredBssidList;
        public uint dot11BssType;
        public uint dwFlags;
    }

    [DllImport("wlanapi.dll", SetLastError = true)]
    private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

    [DllImport("wlanapi.dll", SetLastError = true)]
    private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll", SetLastError = true)]
    private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll", SetLastError = true)]
    private static extern uint WlanQueryInterface(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        uint OpCode,
        IntPtr pReserved,
        out uint pdwDataSize,
        out IntPtr ppData,
        out uint pWlanOpcodeValueType);

    [DllImport("wlanapi.dll", SetLastError = true)]
    private static extern uint WlanDisconnect(IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pReserved);

    [DllImport("wlanapi.dll", SetLastError = true)]
    private static extern uint WlanConnect(IntPtr hClientHandle, ref Guid pInterfaceGuid, ref WLAN_CONNECTION_PARAMETERS pConnectionParameters, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr pMemory);
}
