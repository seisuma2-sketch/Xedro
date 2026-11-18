using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace _1210M14R10;

/// <summary>アプリの動作状態 (仕様書 3.1 の電力区分)。</summary>
public enum AppPowerState
{
    /// <summary>カメラ物理切断 + UI 非表示 (推定 0.02W)。</summary>
    Sleep,
    /// <summary>UI 表示中 (ミニカプセル等) でカメラ休止 (推定 0.03W)。</summary>
    MiniCapsule,
    /// <summary>カメラ稼働 + 推論中 (推定 0.47W - 0.70W)。</summary>
    Active,
    /// <summary>Full (THROW DECK) 表示中でカメラ休止 (仕様書 3.10: 約 0.03W)。</summary>
    Full,
    /// <summary>ThreeRingHud 表示中でカメラ休止 (仕様書 3.10: 約 0.02W)。</summary>
    ThreeRingHud,
    /// <summary>TopEdgeSensor 格納中でカメラ休止 (仕様書 3.10: 0.01W)。</summary>
    EdgeSensor,
}

/// <summary>電源状態の 1 回分の計測値。</summary>
public readonly record struct PowerSample(
    DateTime TimestampUtc,
    bool AcOnline,
    bool BatteryPresent,
    bool Charging,
    bool Discharging,
    int BatteryPercent,
    uint RemainingCapacityMWh,
    uint MaxCapacityMWh,
    int RateMilliwatts,
    bool RateKnown,
    double ProcessCpuPercent,
    double EngineCpuPercent,
    bool EngineCpuKnown,
    AppPowerState AppState,
    double Fps,
    double EstimatedAppWatts)
{
    /// <summary>放電中のバッテリー放電電力 (W)。放電していない、または不明の場合は 0。</summary>
    public double DischargeWatts => Discharging && RateKnown && RateMilliwatts < 0 ? -RateMilliwatts / 1000.0 : 0.0;
}

/// <summary>
/// バッテリー放電監視と省電力テレメトリ (仕様書 1.2 PowerMonitor / 3.1)。
/// - CallNtPowerInformation(SystemBatteryState) と GetSystemPowerStatus を直接呼び出し、PC 実測放電レート / 残量 / AC 状態を取得する。
/// - C# 自プロセスと Python エンジンの CPU 使用率 (前回計測からの区間平均、全論理 CPU 比) を算出する。
/// - アプリの動作状態と推論 FPS から、仕様書 3.1 の実測値に基づくアプリ推定消費 (W) を求める。
/// - UI 表示用の周期計測は Start している間だけ動き、Stop でタイマーを完全停止する (アイドル時ポーリング禁止)。
/// - power_consumption_log.csv へは log_interval_seconds ごとの定期記録に加え、動作状態の遷移時に即時記録する。
/// </summary>
public sealed class PowerMonitor : IDisposable
{
    private const string LogHeader =
        "timestamp,app_state,app_estimated_w,fps,csharp_cpu_percent,python_cpu_percent," +
        "ac_online,battery_present,battery_percent,remaining_mwh,max_mwh,pc_rate_w,charging,discharging";

    private readonly object _gate = new();
    private readonly object _logGate = new();
    private readonly PowerSettings _settings;
    private readonly int _logicalProcessorCount;
    private readonly string _logPath;
    private readonly string _rotatedLogPath;
    private readonly TimeSpan _logInterval;
    private readonly StringBuilder _lineBuilder = new(256);
    private Timer? _timer;
    private Timer? _logTimer;
    private TimeSpan _lastCpuTime;
    private long _lastTimestamp;

    private IntPtr _engineHandle;
    private int _engineProcessId;
    private long _lastEngineCpuTicks;
    private bool _engineBaselineValid;

    private AppPowerState _appState = AppPowerState.Sleep;
    private double _fps;
    private double _activeFps = 15.0;
    private bool _loggingStarted;
    private bool _logFailureReported;
    private bool _disposed;

    public PowerMonitor(PowerSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        uint count = NativeMethods.GetActiveProcessorCount(NativeMethods.ALL_PROCESSOR_GROUPS);
        _logicalProcessorCount = count > 0 ? (int)count : Environment.ProcessorCount;
        _lastCpuTime = Environment.CpuUsage.TotalTime;
        _lastTimestamp = Stopwatch.GetTimestamp();

        string fileName = Path.GetFileName(string.IsNullOrWhiteSpace(settings.LogFileName) ? "power_consumption_log.csv" : settings.LogFileName.Trim());
        _logPath = Path.Combine(AppPaths.DataDirectory, fileName);
        _rotatedLogPath = Path.Combine(AppPaths.DataDirectory, Path.GetFileNameWithoutExtension(fileName) + ".1" + Path.GetExtension(fileName));
        _logInterval = TimeSpan.FromSeconds(settings.LogIntervalSeconds >= 5.0 ? settings.LogIntervalSeconds : 60.0);
    }

    /// <summary>周期計測ごとにスレッドプールから発火する。</summary>
    public event Action<PowerSample>? SampleTaken;

    public bool IsRunning { get; private set; }

    public bool IsLogging => _loggingStarted;

    public string LogPath => _logPath;

    /// <summary>直近のログ書き込み失敗理由 (成功時は null)。</summary>
    public string? LastLogError { get; private set; }

    /// <summary>指定間隔で UI 用の周期計測を開始する。既に動作中なら間隔を変更する。</summary>
    public void Start(TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _timer ??= new Timer(OnTimerTick);
            _timer.Change(TimeSpan.Zero, interval);
            IsRunning = true;
        }
    }

    /// <summary>UI 用の周期計測を停止する。タイマーは破棄せず休止させる。</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            IsRunning = false;
        }
    }

    /// <summary>
    /// power_consumption_log.csv への記録を開始する (log_enabled が false なら何もしない)。
    /// 待機中も記録するため log_interval_seconds (既定 60 秒) の粗い周期で 1 行だけ書き込む。
    /// </summary>
    public void StartLogging()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_settings.LogEnabled || _loggingStarted)
            {
                return;
            }

            _loggingStarted = true;
            _logTimer ??= new Timer(OnLogTimerTick);
            _logTimer.Change(_logInterval, _logInterval);
        }

        ThreadPool.QueueUserWorkItem(static state => ((PowerMonitor)state!).WriteLogRow(), this);
    }

    public void StopLogging()
    {
        lock (_gate)
        {
            _loggingStarted = false;
            _logTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    /// <summary>
    /// アプリの動作状態と現在の推論 FPS を設定する (UI スレッドから呼ばれる。アロケーションなし)。
    /// 状態が変わった場合はログへ即時記録する。
    /// </summary>
    public void SetAppState(AppPowerState state, double fps)
    {
        bool changed;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            changed = state != _appState;
            _appState = state;
            _fps = fps > 0.0 ? fps : 0.0;
        }

        if (changed && _loggingStarted)
        {
            ThreadPool.QueueUserWorkItem(static s => ((PowerMonitor)s!).WriteLogRow(), this);
        }
    }

    /// <summary>推定モデルの上限 FPS (vision.active_fps)。</summary>
    public void SetActiveFps(double activeFps)
    {
        lock (_gate)
        {
            _activeFps = activeFps > 0.0 ? activeFps : 15.0;
        }
    }

    /// <summary>
    /// CPU 使用率を計測する Python エンジンのプロセスを設定する (null で解除)。
    /// PROCESS_QUERY_LIMITED_INFORMATION のハンドルを保持し、GetProcessTimes で累積 CPU 時間を読む。
    /// </summary>
    public void SetEngineProcess(int? processId)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            int id = processId ?? 0;
            if (id == _engineProcessId && (_engineHandle != IntPtr.Zero || id == 0))
            {
                return;
            }

            ReleaseEngineHandle();
            if (id == 0)
            {
                return;
            }

            IntPtr handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)id);
            if (handle == IntPtr.Zero)
            {
                Debug.WriteLine($"[ WARN ] PowerMonitor OpenProcess({id}) error={Marshal.GetLastWin32Error()}");
                return;
            }

            _engineHandle = handle;
            _engineProcessId = id;
            if (TryGetEngineCpuTicks(out long ticks))
            {
                _lastEngineCpuTicks = ticks;
                _engineBaselineValid = true;
            }
        }
    }

    /// <summary>現在の電源状態を即時計測する。CPU 使用率は前回計測からの区間平均。</summary>
    public PowerSample Sample()
    {
        lock (_gate)
        {
            bool acOnline = false;
            bool batteryPresent = false;
            int batteryPercent = -1;
            if (NativeMethods.GetSystemPowerStatus(out NativeMethods.SYSTEM_POWER_STATUS status))
            {
                acOnline = status.ACLineStatus == NativeMethods.AC_LINE_ONLINE;
                batteryPresent = (status.BatteryFlag & NativeMethods.BATTERY_FLAG_NO_BATTERY) == 0;
                batteryPercent = status.BatteryLifePercent == NativeMethods.BATTERY_PERCENTAGE_UNKNOWN ? -1 : status.BatteryLifePercent;
            }

            bool charging = false;
            bool discharging = false;
            uint remaining = 0;
            uint max = 0;
            int rate = 0;
            bool rateKnown = false;
            uint ntStatus = NativeMethods.CallNtPowerInformation(
                NativeMethods.SystemBatteryState,
                IntPtr.Zero,
                0,
                out NativeMethods.SYSTEM_BATTERY_STATE battery,
                (uint)Marshal.SizeOf<NativeMethods.SYSTEM_BATTERY_STATE>());
            if (ntStatus == 0)
            {
                acOnline = battery.AcOnLine != 0;
                batteryPresent = battery.BatteryPresent != 0;
                charging = battery.Charging != 0;
                discharging = battery.Discharging != 0;
                remaining = battery.RemainingCapacity;
                max = battery.MaxCapacity;
                rate = battery.Rate;
                rateKnown = battery.Rate != NativeMethods.BATTERY_UNKNOWN_RATE && batteryPresent;
            }

            TimeSpan cpuTime = Environment.CpuUsage.TotalTime;
            long now = Stopwatch.GetTimestamp();
            double elapsedSeconds = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
            double cpuPercent = 0.0;
            if (elapsedSeconds > 0.0)
            {
                cpuPercent = (cpuTime - _lastCpuTime).TotalSeconds / (elapsedSeconds * _logicalProcessorCount) * 100.0;
                cpuPercent = Math.Clamp(cpuPercent, 0.0, 100.0);
            }

            double engineCpuPercent = 0.0;
            bool engineCpuKnown = false;
            if (_engineHandle != IntPtr.Zero && TryGetEngineCpuTicks(out long engineTicks))
            {
                if (_engineBaselineValid && elapsedSeconds > 0.0 && engineTicks >= _lastEngineCpuTicks)
                {
                    double engineSeconds = (engineTicks - _lastEngineCpuTicks) / (double)TimeSpan.TicksPerSecond;
                    engineCpuPercent = Math.Clamp(engineSeconds / (elapsedSeconds * _logicalProcessorCount) * 100.0, 0.0, 100.0);
                    engineCpuKnown = true;
                }

                _lastEngineCpuTicks = engineTicks;
                _engineBaselineValid = true;
            }

            _lastCpuTime = cpuTime;
            _lastTimestamp = now;

            return new PowerSample(
                DateTime.UtcNow,
                acOnline,
                batteryPresent,
                charging,
                discharging,
                batteryPercent,
                remaining,
                max,
                rate,
                rateKnown,
                cpuPercent,
                engineCpuPercent,
                engineCpuKnown,
                _appState,
                _fps,
                EstimateAppWatts(_appState, _fps));
        }
    }

    /// <summary>
    /// 仕様書 3.1 の実測値に基づくアプリ推定消費 (W)。
    /// 稼働時は推論 FPS に比例して active_min_watts (0.47W) から active_max_watts (0.70W) まで線形補間する。
    /// </summary>
    public double EstimateAppWatts(AppPowerState state, double fps)
    {
        switch (state)
        {
            case AppPowerState.Active:
                double ratio = _activeFps > 0.0 ? Math.Clamp(fps / _activeFps, 0.0, 1.0) : 1.0;
                return _settings.ActiveMinWatts + (_settings.ActiveMaxWatts - _settings.ActiveMinWatts) * ratio;
            case AppPowerState.MiniCapsule:
                return _settings.MiniCapsuleWatts;
            case AppPowerState.Full:
                return _settings.FullWatts;
            case AppPowerState.ThreeRingHud:
                return _settings.ThreeRingHudWatts;
            case AppPowerState.EdgeSensor:
                return _settings.EdgeSensorWatts;
            default:
                return _settings.SleepWatts;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            IsRunning = false;
            _loggingStarted = false;
            _timer?.Dispose();
            _timer = null;
            _logTimer?.Dispose();
            _logTimer = null;
            ReleaseEngineHandle();
        }

        SampleTaken = null;
    }

    private void OnTimerTick(object? state)
    {
        lock (_gate)
        {
            if (_disposed || !IsRunning)
            {
                return;
            }
        }

        PowerSample sample = Sample();
        SampleTaken?.Invoke(sample);
    }

    private void OnLogTimerTick(object? state)
    {
        WriteLogRow();
    }

    /// <summary>1 行を CSV へ追記する (スレッドプールから呼ばれる)。サイズ上限を超えたら .1.csv へ退避する。</summary>
    private void WriteLogRow()
    {
        lock (_gate)
        {
            if (_disposed || !_loggingStarted)
            {
                return;
            }
        }

        PowerSample sample = Sample();
        lock (_logGate)
        {
            try
            {
                RotateIfNeeded();
                bool writeHeader = !File.Exists(_logPath) || new FileInfo(_logPath).Length == 0;
                _lineBuilder.Clear();
                if (writeHeader)
                {
                    _lineBuilder.Append(LogHeader).Append("\r\n");
                }

                AppendCsvRow(_lineBuilder, sample);
                using var stream = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.Read);
                byte[] bytes = Encoding.UTF8.GetBytes(_lineBuilder.ToString());
                stream.Write(bytes, 0, bytes.Length);
                LastLogError = null;
                _logFailureReported = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastLogError = ex.Message;
                if (!_logFailureReported)
                {
                    _logFailureReported = true;
                    Debug.WriteLine($"[ WARN ] Power log write failed: {ex.Message}");
                }
            }
        }
    }

    private void RotateIfNeeded()
    {
        if (_settings.LogMaxBytes <= 0 || !File.Exists(_logPath))
        {
            return;
        }

        if (new FileInfo(_logPath).Length < _settings.LogMaxBytes)
        {
            return;
        }

        File.Move(_logPath, _rotatedLogPath, overwrite: true);
    }

    private static void AppendCsvRow(StringBuilder builder, PowerSample sample)
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        builder.Append(sample.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", invariant)).Append(',')
               .Append(FormatState(sample.AppState)).Append(',')
               .Append(sample.EstimatedAppWatts.ToString("0.000", invariant)).Append(',')
               .Append(sample.Fps.ToString("0.0", invariant)).Append(',')
               .Append(sample.ProcessCpuPercent.ToString("0.00", invariant)).Append(',');
        if (sample.EngineCpuKnown)
        {
            builder.Append(sample.EngineCpuPercent.ToString("0.00", invariant));
        }

        builder.Append(',')
               .Append(sample.AcOnline ? '1' : '0').Append(',')
               .Append(sample.BatteryPresent ? '1' : '0').Append(',');
        if (sample.BatteryPercent >= 0)
        {
            builder.Append(sample.BatteryPercent.ToString(invariant));
        }

        builder.Append(',')
               .Append(sample.RemainingCapacityMWh.ToString(invariant)).Append(',')
               .Append(sample.MaxCapacityMWh.ToString(invariant)).Append(',');
        if (sample.RateKnown)
        {
            // 負値 = 放電、正値 = 充電 (CallNtPowerInformation の Rate をそのまま W 換算)。
            builder.Append((sample.RateMilliwatts / 1000.0).ToString("0.000", invariant));
        }

        builder.Append(',')
               .Append(sample.Charging ? '1' : '0').Append(',')
               .Append(sample.Discharging ? '1' : '0')
               .Append("\r\n");
    }

    private static string FormatState(AppPowerState state) => state switch
    {
        AppPowerState.Active => "ACTIVE",
        AppPowerState.MiniCapsule => "MINI_CAPSULE",
        AppPowerState.Full => "FULL",
        AppPowerState.ThreeRingHud => "THREE_RING_HUD",
        AppPowerState.EdgeSensor => "EDGE_SENSOR",
        _ => "SLEEP",
    };

    private bool TryGetEngineCpuTicks(out long ticks)
    {
        if (NativeMethods.GetProcessTimes(_engineHandle, out _, out _, out long kernel, out long user))
        {
            ticks = kernel + user;
            return true;
        }

        ticks = 0;
        return false;
    }

    private void ReleaseEngineHandle()
    {
        if (_engineHandle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_engineHandle);
            _engineHandle = IntPtr.Zero;
        }

        _engineProcessId = 0;
        _engineBaselineValid = false;
        _lastEngineCpuTicks = 0;
    }
}
