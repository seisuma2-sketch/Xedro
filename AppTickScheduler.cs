using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Threading;
using Microsoft.Win32;

namespace _1210M14R10;

/// <summary>
/// MainWindow 周辺の DispatcherTimer 群を集約し、Windows のモダンスタンバイ (画面 OFF / スリープ) と
/// 連動して一括制御する単一タイマースケジューラ。
/// - アクティブな登録タスクがゼロの時は内部 DispatcherTimer を完全停止する (無駄なポーリングなし)。
/// - 内部タイマーは最も早い次回発火時刻へ動的に合わせるため、固定周期の空打ちが発生しない。
/// - SystemEvents.PowerModeChanged と MainWindow.Power (GUID_CONSOLE_DISPLAY_STATE) の双方に連動し、
///   PauseOnSuspend == true のタスクをスリープ / 画面 OFF 中に停止して復帰時に安全に再開する。
/// </summary>
internal sealed class AppTickScheduler : IDisposable
{
    private sealed class ScheduledTask
    {
        public required string Id { get; init; }
        public required TimeSpan Interval { get; init; }
        public required Action Callback { get; init; }
        public required bool Repeating { get; init; }
        public required bool PauseOnSuspend { get; init; }
        public long NextDueTicks { get; set; }
    }

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, ScheduledTask> _tasks = new(StringComparer.Ordinal);
    private bool _suspended;
    private bool _disposed;

    public AppTickScheduler(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _timer.Tick += OnTimerTick;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    /// <summary>現在登録されているアクティブなタスク数。</summary>
    public int ActiveCount => _tasks.Count;

    /// <summary>指定 ID のタスクが登録中か。</summary>
    public bool IsActive(string id) => !_disposed && _tasks.ContainsKey(id);

    /// <summary>
    /// タスクを登録して開始する (既存の同 ID がある場合は上書きリセット)。
    /// </summary>
    public void Schedule(string id, TimeSpan interval, Action callback, bool repeating = false, bool pauseOnSuspend = true)
    {
        if (_disposed)
        {
            return;
        }

        TimeSpan safeInterval = interval < TimeSpan.FromMilliseconds(16) ? TimeSpan.FromMilliseconds(16) : interval;
        long now = Stopwatch.GetTimestamp();
        long due = now + ToStopwatchTicks(safeInterval);

        _tasks[id] = new ScheduledTask
        {
            Id = id,
            Interval = safeInterval,
            Callback = callback,
            Repeating = repeating,
            PauseOnSuspend = pauseOnSuspend,
            NextDueTicks = due,
        };

        ArmNextTick();
    }

    /// <summary>指定 ID のタスクを解除する。残タスクが 0 件になったら内部タイマーを完全停止する。</summary>
    public void Cancel(string id)
    {
        if (_disposed)
        {
            return;
        }

        if (_tasks.Remove(id))
        {
            ArmNextTick();
        }
    }

    /// <summary>
    /// スリープ / 画面 OFF (true) または復帰 (false) を通知する。
    /// true の間は PauseOnSuspend == true のタスクを停止し、false 復帰時に次回期限を再計算して再開する。
    /// </summary>
    public void SetSuspended(bool suspended)
    {
        if (_disposed || _suspended == suspended)
        {
            return;
        }

        _suspended = suspended;
        if (!suspended)
        {
            long now = Stopwatch.GetTimestamp();
            foreach (ScheduledTask task in _tasks.Values)
            {
                if (task.PauseOnSuspend && task.NextDueTicks <= now)
                {
                    task.NextDueTicks = now + ToStopwatchTicks(task.Interval);
                }
            }
        }

        ArmNextTick();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _tasks.Clear();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.Mode == PowerModes.Suspend)
        {
            _dispatcher.BeginInvoke(() => SetSuspended(true));
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _dispatcher.BeginInvoke(() => SetSuspended(false));
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (_disposed || _tasks.Count == 0)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        List<ScheduledTask>? dueTasks = null;

        foreach (ScheduledTask task in _tasks.Values)
        {
            if (_suspended && task.PauseOnSuspend)
            {
                continue;
            }

            if (task.NextDueTicks <= now)
            {
                dueTasks ??= new List<ScheduledTask>(4);
                dueTasks.Add(task);
            }
        }

        if (dueTasks != null)
        {
            foreach (ScheduledTask task in dueTasks)
            {
                if (!_tasks.TryGetValue(task.Id, out ScheduledTask? current) || !ReferenceEquals(current, task))
                {
                    continue;
                }

                if (task.Repeating)
                {
                    task.NextDueTicks = Stopwatch.GetTimestamp() + ToStopwatchTicks(task.Interval);
                }
                else
                {
                    _tasks.Remove(task.Id);
                }

                task.Callback();
            }
        }

        ArmNextTick();
    }

    private void ArmNextTick()
    {
        if (_disposed || _tasks.Count == 0)
        {
            _timer.Stop();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        long earliest = long.MaxValue;
        foreach (ScheduledTask task in _tasks.Values)
        {
            if (_suspended && task.PauseOnSuspend)
            {
                continue;
            }

            if (task.NextDueTicks < earliest)
            {
                earliest = task.NextDueTicks;
            }
        }

        if (earliest == long.MaxValue)
        {
            _timer.Stop();
            return;
        }

        long remainingSwTicks = Math.Max(0, earliest - now);
        double remainingMs = remainingSwTicks * 1000.0 / Stopwatch.Frequency;
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(16.0, remainingMs));
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    private static long ToStopwatchTicks(TimeSpan interval)
    {
        return (long)(interval.TotalSeconds * Stopwatch.Frequency);
    }
}
