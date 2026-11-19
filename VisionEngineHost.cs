using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace _1210M14R10;

public enum VisionEngineState
{
    Stopped,
    Starting,
    Sleeping,
    Awake,
    Error,
}

/// <summary>
/// Python ビジョンエンジン (vision_engine.py) のホスト。
/// - 起動直後に EcoQoS + E コア固定を適用し、ジョブオブジェクトでホスト終了時の道連れ終了を保証する。
/// - UDP 50060 のフレームを再利用バッファで解析し、UI スレッドへは最新 1 件だけを合流 (coalesce) させて渡す。
/// - UDP 50061 へ WAKE / SLEEP / QUIT を送る。
/// - オートウェイク: RequestAutoWake から指定秒数だけカメラを起こし、期限時に手が無ければ SLEEP を送る。
/// すべてのイベントは UI スレッドで発火する。UI スレッドで生成すること。
/// </summary>
public sealed class VisionEngineHost : IDisposable
{
    private const string ScriptFileName = "vision_engine.py";
    private const int MaxPacketSize = 16384;
    private const int MaxRestarts = 3;
    private static readonly TimeSpan RestartWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan QuitGracePeriod = TimeSpan.FromSeconds(2);

    /// <summary>
    /// IPC のセッション トークンの長さ (16 バイト = 32 文字の 16 進数)。起動ごとに RandomNumberGenerator で作り、環境変数 AGY_IPC_TOKEN で
    /// Python へ渡す。UDP 50060 / 50061 のどちらのパケットも先頭 32 バイトがトークンでなければ捨てる (2026-11-09 セキュリティ修正:
    /// 同じ PC の他のプロセスが偽のジェスチャー (THROW_RELEASE 等) / コマンドをループバックへ注入できないようにする)。
    /// </summary>
    internal const int IpcTokenLength = 32;
    internal const string IpcTokenEnvironmentVariable = "AGY_IPC_TOKEN";

    private readonly byte[] _ipcToken;
    private readonly string _ipcTokenText;
    private readonly byte[] _cmdWake;
    private readonly byte[] _cmdSleep;
    private readonly byte[] _cmdQuit;
    // トークンが一致しないパケットを捨てた数 (最初の 1 回だけ記録する)。
    private int _rejectedPackets;

    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _autoSleepTimer;
    private readonly Action _deliverFrameAction;
    private readonly object _frameGate = new();
    private readonly Queue<DateTime> _recentExits = new();

    // 受信スレッドが書き込む解析用 / 受け渡し用 / UI 表示用の 3 面バッファ
    private VisionFrame _parseFrame = new();
    private VisionFrame _readyFrame = new();
    private VisionFrame _uiFrame = new();
    private bool _hasReadyFrame;
    private int _deliveryPosted;

    private Socket? _receiveSocket;
    private Socket? _commandSocket;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Process? _process;
    private IntPtr _job;
    private bool _wakePending;
    // 画面 OFF / スリープ中: カメラを強制的に休止させ、オートウェイクを受け付けない。
    private bool _wakeSuppressed;
    // プレゼン・メディア操作モード中: 12 秒オートスリープを抑止してカメラを継続稼働させる。
    private bool _continuousMode;
    private bool _handVisible;
    private bool _started;
    private bool _stopping;
    private bool _restarting;
    private bool _disposed;
    // D-05: 復帰後の応答確認 (PING) の待ち。
    private static readonly TimeSpan ResumeProbeTimeout = TimeSpan.FromSeconds(5);
    private readonly byte[] _cmdPing;
    private readonly DispatcherTimer _resumeProbeTimer;
    private bool _resumeProbePending;

    public VisionEngineHost(AppSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _dispatcher = Dispatcher.CurrentDispatcher;
        _autoSleepTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _autoSleepTimer.Tick += OnAutoSleepTimerTick;
        _deliverFrameAction = DeliverFrame;
        _ipcTokenText = Convert.ToHexString(RandomNumberGenerator.GetBytes(IpcTokenLength / 2));
        _ipcToken = Encoding.ASCII.GetBytes(_ipcTokenText);
        _cmdWake = WithToken("WAKE");
        _cmdSleep = WithToken("SLEEP");
        _cmdQuit = WithToken("QUIT");
        _cmdPing = WithToken("PING");
        _resumeProbeTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = ResumeProbeTimeout };
        _resumeProbeTimer.Tick += OnResumeProbeTimeout;
    }

    /// <summary>
    /// D-05: スリープからの復帰後に 1 回だけ呼ぶ (UI スレッド)。異常終了の繰り返しで Error のまま / プロセスが終わっている場合は
    /// RestartAsync で起動し直す。動いている場合は PING を 1 回送り、ResumeProbeTimeout 以内に応答 (状態 / フレーム) が
    /// 無ければ応答不能とみなして RestartAsync する。待つのはこの 1 回のワンショット タイマーだけ (周期的な確認はしない)。
    /// </summary>
    public void ProbeAfterResume()
    {
        _dispatcher.VerifyAccess();
        if (_disposed || !_started || _restarting)
        {
            return;
        }

        bool exited;
        try
        {
            exited = _process == null || _process.HasExited;
        }
        catch (InvalidOperationException)
        {
            exited = true;
        }

        if (State == VisionEngineState.Error || exited)
        {
            RaiseDiagnostic("[ WARN ] VISION engine " + (State == VisionEngineState.Error ? "in error state" : "not running") + " after resume, restarting");
            _ = RestartAfterResumeAsync("RESUME");
            return;
        }

        _resumeProbePending = true;
        _resumeProbeTimer.Stop();
        _resumeProbeTimer.Start();
        SendCommand(_cmdPing);
    }

    /// <summary>D-05: 復帰の確認への応答が届いた (状態 / フレーム)。受信の度に呼ばれるため、確認中でなければ何もしない。</summary>
    private void CompleteResumeProbe()
    {
        if (!_resumeProbePending)
        {
            return;
        }

        _resumeProbePending = false;
        _resumeProbeTimer.Stop();
    }

    private void OnResumeProbeTimeout(object? sender, EventArgs e)
    {
        _resumeProbeTimer.Stop();
        if (!_resumeProbePending || _disposed)
        {
            return;
        }

        _resumeProbePending = false;
        RaiseDiagnostic("[ WARN ] VISION engine did not answer PING after resume, restarting");
        _ = RestartAfterResumeAsync("RESUME_NO_RESPONSE");
    }

    private async Task RestartAfterResumeAsync(string reason)
    {
        try
        {
            await RestartAsync(reason).ConfigureAwait(true);
        }
        catch (ObjectDisposedException)
        {
            // 終了処理と重なった。
        }
    }

    /// <summary>警告 (Python の実行ファイルの指定を拒否した / トークンの合わないパケットを捨てた等)。UI スレッドで発火する。</summary>
    public event Action<string>? Diagnostic;

    /// <summary>コマンドの先頭にトークンを付けたバイト列 (起動時に 1 回だけ作る)。</summary>
    private byte[] WithToken(string command)
    {
        byte[] body = Encoding.ASCII.GetBytes(command);
        byte[] packet = new byte[_ipcToken.Length + body.Length];
        Buffer.BlockCopy(_ipcToken, 0, packet, 0, _ipcToken.Length);
        Buffer.BlockCopy(body, 0, packet, _ipcToken.Length, body.Length);
        return packet;
    }

    private void RaiseDiagnostic(string message)
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Diagnostic?.Invoke(message)));
    }

    /// <summary>最新フレーム (UI スレッドで発火。引数のインスタンスは次の発火で再利用される)。</summary>
    public event Action<VisionFrame>? FrameReceived;

    /// <summary>THROW_RELEASE / SWIPE / RIGHT_CLICK_POSE / PUSH の 1 回発火イベント (取りこぼしなし)。</summary>
    public event Action<VisionGesture>? GestureTriggered;

    /// <summary>エンジン状態の変化。第 2 引数は理由 (エラー理由など、無ければ null)。</summary>
    public event Action<VisionEngineState, string?>? StateChanged;

    /// <summary>手が認識されにくい理由が変わった (エンジンからの変化通知、またはスリープ / 停止での解除)。</summary>
    public event Action<VisionQuality>? QualityChanged;

    /// <summary>現在の認識しにくい理由 (カメラ稼働中のみ。休止中は Ok)。</summary>
    public VisionQuality Quality { get; private set; }

    public VisionEngineState State { get; private set; } = VisionEngineState.Stopped;

    public string? PythonPath { get; private set; }

    public EcoQosResult EngineEcoQos { get; private set; }

    public bool IsHandVisible => _handVisible;

    /// <summary>画面 OFF / スリープ中でカメラの起床を止めているか。</summary>
    public bool IsWakeSuppressed => _wakeSuppressed;

    /// <summary>
    /// 画面 OFF / カバー閉じ / スリープ移行の間、カメラを強制的に休止させて起床要求を無視する (true)。
    /// 画面が戻ったら false で通常に戻す (自動では起こさない。次の操作 / 装填で起こす)。
    /// </summary>
    public void SetWakeSuppressed(bool suppressed)
    {
        _dispatcher.VerifyAccess();
        if (_wakeSuppressed == suppressed)
        {
            return;
        }

        _wakeSuppressed = suppressed;
        if (suppressed && !_disposed)
        {
            bool active = State == VisionEngineState.Awake || _wakePending || _autoSleepTimer.IsEnabled;
            _autoSleepTimer.Stop();
            _wakePending = false;
            if (active)
            {
                SendCommand(_cmdSleep);
            }
        }
    }

    /// <summary>稼働中の Python プロセス ID (電力テレメトリの CPU 計測用)。未起動なら null。</summary>
    public int? EngineProcessId
    {
        get
        {
            try
            {
                return _process?.Id;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    /// <summary>受信ソケットを開き、Python エンジンを起動する (起動直後はスリープ状態)。</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _dispatcher.VerifyAccess();
        if (_started)
        {
            return;
        }

        _started = true;
        try
        {
            var receive = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            receive.Bind(new IPEndPoint(IPAddress.Loopback, _settings.Network.UdpVisionPort));
            _receiveSocket = receive;

            var command = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            command.Connect(new IPEndPoint(IPAddress.Loopback, _settings.Network.UdpCommandPort));
            _commandSocket = command;
        }
        catch (SocketException ex)
        {
            SetState(VisionEngineState.Error, "UDP_BIND_" + ex.SocketErrorCode.ToString().ToUpperInvariant());
            return;
        }

        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;
        Socket socket = _receiveSocket;
        _receiveTask = Task.Run(() => ReceiveLoopAsync(socket, token), token);
        _job = CreateKillOnCloseJob();
        LaunchProcess();
    }

    /// <summary>
    /// カメラを指定秒数だけ起床させる (仕様書 1.1 オートウェイク)。期限が来た時点で手が写っていれば延長する。
    /// エンジン起動中に呼ばれた場合は、準備完了の通知を受けた時点で WAKE を送る。
    /// </summary>
    public void RequestAutoWake(TimeSpan duration)
    {
        _dispatcher.VerifyAccess();
        if (_disposed || _wakeSuppressed || duration <= TimeSpan.Zero)
        {
            return;
        }

        _autoSleepTimer.Stop();
        _autoSleepTimer.Interval = duration;
        _autoSleepTimer.Start();
        if (State is VisionEngineState.Sleeping or VisionEngineState.Awake)
        {
            SendCommand(_cmdWake);
        }
        else
        {
            _wakePending = true;
        }
    }

    /// <summary>
    /// Python エンジンを安全に停止して再起動する (HotSync で vision_engine.py / settings.json が更新された時など)。
    /// QUIT を送って猶予時間だけ自発終了を待ち、応答が無ければ強制終了する。新プロセスにも EcoQoS / E コア固定を再適用する。
    /// オートウェイク期限中だった場合は、再起動後の準備完了時に WAKE を送り直す。
    /// 未起動なら通常の Start と同じ。UI スレッドから呼ぶこと。
    /// </summary>
    public async Task RestartAsync(string reason)
    {
        _dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_started)
        {
            Start();
            return;
        }

        if (_restarting)
        {
            return;
        }

        _restarting = true;
        bool resumeWake = _wakePending || _autoSleepTimer.IsEnabled;
        _stopping = true;
        try
        {
            Process? process = _process;
            _process = null;
            if (process != null)
            {
                process.Exited -= OnProcessExited;
                SendCommand(_cmdQuit);
                try
                {
                    if (!await WaitForExitAsync(process, QuitGracePeriod).ConfigureAwait(true))
                    {
                        process.Kill();
                        await WaitForExitAsync(process, QuitGracePeriod).ConfigureAwait(true);
                    }
                }
                catch (InvalidOperationException)
                {
                    // 既に終了済み。
                }
                catch (Win32Exception ex)
                {
                    Debug.WriteLine($"[ WARN ] Vision engine kill failed: {ex.Message}");
                }
                finally
                {
                    process.Dispose();
                }
            }

            _handVisible = false;
            _recentExits.Clear();
            if (_disposed)
            {
                return;
            }

            SetState(VisionEngineState.Stopped, "RESTART_" + reason);
            _stopping = false;
            _wakePending = resumeWake && !_wakeSuppressed;
            LaunchProcess();
        }
        finally
        {
            if (!_disposed)
            {
                _stopping = false;
            }

            _restarting = false;
        }
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(true);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>プレゼン・メディア操作モード用の継続稼働フラグを切り替える。</summary>
    public void SetContinuousMode(bool continuous)
    {
        _dispatcher.VerifyAccess();
        if (_continuousMode == continuous)
        {
            return;
        }

        _continuousMode = continuous;
        if (_disposed || !_started)
        {
            return;
        }

        if (continuous)
        {
            _autoSleepTimer.Stop();
            if (!_wakeSuppressed)
            {
                if (State is VisionEngineState.Sleeping or VisionEngineState.Awake)
                {
                    SendCommand(_cmdWake);
                }
                else
                {
                    _wakePending = true;
                }
            }
        }
        else
        {
            RequestSleep();
        }
    }

    /// <summary>即座にカメラを解放させる。</summary>
    public void RequestSleep()
    {
        _dispatcher.VerifyAccess();
        _autoSleepTimer.Stop();
        _wakePending = false;
        SendCommand(_cmdSleep);
    }

    /// <summary>
    /// Python エンジンと UDP ソケットを安全に停止し、未起動状態へ戻す (設定でジェスチャー機能を OFF にした時など)。
    /// 停止後に再度 Start() を呼ぶことで再起動できる。UI スレッドから呼ぶこと。
    /// </summary>
    public async Task StopAsync(string reason = "DISABLED")
    {
        _dispatcher.VerifyAccess();
        if (_disposed || !_started)
        {
            return;
        }

        _stopping = true;
        _autoSleepTimer.Stop();
        _resumeProbeTimer.Stop();
        _resumeProbePending = false;
        _wakePending = false;
        try
        {
            Process? process = _process;
            _process = null;
            if (process != null)
            {
                process.Exited -= OnProcessExited;
                SendCommand(_cmdQuit);
                try
                {
                    if (!await WaitForExitAsync(process, QuitGracePeriod).ConfigureAwait(true))
                    {
                        process.Kill();
                        await WaitForExitAsync(process, QuitGracePeriod).ConfigureAwait(true);
                    }
                }
                catch (InvalidOperationException)
                {
                    // 既に終了済み。
                }
                catch (Win32Exception ex)
                {
                    Debug.WriteLine($"[ WARN ] Vision engine kill failed: {ex.Message}");
                }
                finally
                {
                    process.Dispose();
                }
            }

            if (_job != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_job);
                _job = IntPtr.Zero;
            }

            _cts?.Cancel();
            _receiveSocket?.Dispose();
            _receiveSocket = null;
            _commandSocket?.Dispose();
            _commandSocket = null;
            Task? receiveTask = _receiveTask;
            _receiveTask = null;
            if (receiveTask != null)
            {
                try
                {
                    await Task.WhenAny(receiveTask, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    // キャンセルによる終了。
                }
            }

            _cts?.Dispose();
            _cts = null;
            _handVisible = false;
            _recentExits.Clear();
            _started = false;
            if (!_disposed)
            {
                SetState(VisionEngineState.Stopped, reason);
            }
        }
        finally
        {
            if (!_disposed)
            {
                _stopping = false;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping = true;
        _autoSleepTimer.Stop();
        _autoSleepTimer.Tick -= OnAutoSleepTimerTick;
        _resumeProbeTimer.Stop();
        _resumeProbeTimer.Tick -= OnResumeProbeTimeout;
        _resumeProbePending = false;

        Process? process = _process;
        _process = null;
        if (process != null)
        {
            process.Exited -= OnProcessExited;
            SendCommand(_cmdQuit);
            try
            {
                if (!process.WaitForExit(QuitGracePeriod))
                {
                    process.Kill();
                    process.WaitForExit(QuitGracePeriod);
                }
            }
            catch (InvalidOperationException)
            {
                // 既に終了済み。
            }
            catch (Win32Exception ex)
            {
                Debug.WriteLine($"[ WARN ] Vision engine kill failed: {ex.Message}");
            }

            process.Dispose();
        }

        if (_job != IntPtr.Zero)
        {
            // KILL_ON_JOB_CLOSE: 万一残っていてもここで確実に終了する。
            NativeMethods.CloseHandle(_job);
            _job = IntPtr.Zero;
        }

        _cts?.Cancel();
        _receiveSocket?.Dispose();
        _commandSocket?.Dispose();
        try
        {
            _receiveTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // キャンセルによる終了。
        }

        _cts?.Dispose();
        FrameReceived = null;
        GestureTriggered = null;
        StateChanged = null;
        QualityChanged = null;
    }

    // ==================================================================
    // プロセス管理
    // ==================================================================

    private void LaunchProcess()
    {
        PythonPath = PythonLocator.Find(_settings.Vision.PythonExecutable, out string? locatorWarning);
        if (locatorWarning != null)
        {
            RaiseDiagnostic(locatorWarning);
        }

        if (PythonPath == null)
        {
            SetState(VisionEngineState.Error, "PYTHON_NOT_FOUND");
            return;
        }

        string baseDirectory = AppContext.BaseDirectory;
        string script = Path.Combine(baseDirectory, ScriptFileName);
        if (!File.Exists(script))
        {
            SetState(VisionEngineState.Error, "SCRIPT_NOT_FOUND");
            return;
        }

        var startInfo = new ProcessStartInfo(PythonPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = baseDirectory,
        };
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add("--settings");
        startInfo.ArgumentList.Add(AppPaths.SettingsPath);
        // vision_engine.log は利用者のデータのフォルダに書く (インストール版の current\ は更新で置き換わるため)。
        startInfo.ArgumentList.Add("--log-dir");
        startInfo.ArgumentList.Add(Path.TrimEndingDirectorySeparator(AppPaths.DataDirectory));
        startInfo.ArgumentList.Add("--parent-pid");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        // IPC のセッション トークン (コマンド ラインではなく環境変数で渡す)。
        startInfo.Environment[IpcTokenEnvironmentVariable] = _ipcTokenText;

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Exited += OnProcessExited;
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            process.Exited -= OnProcessExited;
            process.Dispose();
            Debug.WriteLine($"[ FAIL ] Vision engine start failed: {ex.Message}");
            SetState(VisionEngineState.Error, "START_FAILED");
            return;
        }

        if (_job != IntPtr.Zero && !NativeMethods.AssignProcessToJobObject(_job, process.Handle))
        {
            Debug.WriteLine($"[ WARN ] AssignProcessToJobObject error={Marshal.GetLastWin32Error()}");
        }

        // 仕様書 3.2 / 3.3: C# 側からもプロセスハンドルへ EcoQoS + E コア固定を強制適用する。
        EngineEcoQos = EcoQos.ApplyToHandle(process.Handle, true);
        _process = process;
        SetState(VisionEngineState.Starting, null);
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => HandleProcessExit(sender as Process)));
    }

    private void HandleProcessExit(Process? process)
    {
        if (_stopping || process == null || !ReferenceEquals(process, _process))
        {
            return;
        }

        int exitCode = process.ExitCode;
        process.Exited -= OnProcessExited;
        process.Dispose();
        _process = null;
        _handVisible = false;
        SetState(VisionEngineState.Stopped, "EXIT_CODE_" + exitCode.ToString(CultureInfo.InvariantCulture));

        DateTime now = DateTime.UtcNow;
        while (_recentExits.Count > 0 && now - _recentExits.Peek() > RestartWindow)
        {
            _recentExits.Dequeue();
        }

        _recentExits.Enqueue(now);
        if (_recentExits.Count > MaxRestarts)
        {
            SetState(VisionEngineState.Error, "CRASH_LOOP");
            return;
        }

        _ = RestartAfterDelayAsync();
    }

    private async Task RestartAfterDelayAsync()
    {
        await Task.Delay(RestartDelay).ConfigureAwait(true);
        if (!_stopping && !_disposed && _process == null)
        {
            LaunchProcess();
        }
    }

    private static IntPtr CreateKillOnCloseJob()
    {
        IntPtr job = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!NativeMethods.SetInformationJobObject(
                job,
                NativeMethods.JobObjectExtendedLimitInformation,
                ref info,
                (uint)Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            Debug.WriteLine($"[ WARN ] SetInformationJobObject error={Marshal.GetLastWin32Error()}");
            NativeMethods.CloseHandle(job);
            return IntPtr.Zero;
        }

        return job;
    }

    // ==================================================================
    // IPC
    // ==================================================================

    private void SendCommand(byte[] command)
    {
        Socket? socket = _commandSocket;
        if (socket == null)
        {
            return;
        }

        try
        {
            socket.Send(command);
        }
        catch (SocketException ex)
        {
            // エンジン未起動時の ICMP 到達不能 (WSAECONNRESET / ECONNREFUSED) は次回送信で回復する。
            Debug.WriteLine($"[ WARN ] Vision command send failed: {ex.SocketErrorCode}");
        }
        catch (ObjectDisposedException)
        {
            // 終了処理中。
        }
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxPacketSize);
        try
        {
            while (!token.IsCancellationRequested)
            {
                int length;
                try
                {
                    length = await socket.ReceiveAsync(buffer.AsMemory(0, MaxPacketSize), SocketFlags.None, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    Debug.WriteLine($"[ WARN ] Vision receive: {ex.SocketErrorCode}");
                    continue;
                }

                HandlePacket(buffer.AsSpan(0, length));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>受信スレッドで呼ばれる。先頭 32 バイトがセッション トークンと一致しないパケットは捨てる。</summary>
    private void HandlePacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length <= _ipcToken.Length ||
            !CryptographicOperations.FixedTimeEquals(packet.Slice(0, _ipcToken.Length), _ipcToken))
        {
            if (Interlocked.Increment(ref _rejectedPackets) == 1)
            {
                RaiseDiagnostic("[ WARN ] VISION IPC packet without a valid session token was dropped (UDP " +
                                _settings.Network.UdpVisionPort.ToString(CultureInfo.InvariantCulture) + ")");
            }

            return;
        }

        packet = packet.Slice(_ipcToken.Length);
        VisionPacketKind kind = VisionPacketParser.Parse(packet, _parseFrame, out VisionStatus status, out string? reason);
        if (kind == VisionPacketKind.Status)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => HandleStatus(status, reason)));
            return;
        }

        if (kind != VisionPacketKind.Frame)
        {
            return;
        }

        VisionGesture gesture = _parseFrame.Gesture;
        if (VisionFrame.IsOneShot(gesture))
        {
            // 合流で上書きされても失われないよう、1 回発火イベントは個別に UI へ送る。
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => GestureTriggered?.Invoke(gesture)));
        }

        lock (_frameGate)
        {
            (_parseFrame, _readyFrame) = (_readyFrame, _parseFrame);
            _hasReadyFrame = true;
        }

        if (Interlocked.Exchange(ref _deliveryPosted, 1) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, _deliverFrameAction);
        }
    }

    /// <summary>UI スレッドで最新フレームを 1 件だけ取り出して通知する。</summary>
    private void DeliverFrame()
    {
        Volatile.Write(ref _deliveryPosted, 0);
        lock (_frameGate)
        {
            if (!_hasReadyFrame)
            {
                return;
            }

            (_readyFrame, _uiFrame) = (_uiFrame, _readyFrame);
            _hasReadyFrame = false;
        }

        _handVisible = _uiFrame.Hand;
        CompleteResumeProbe();
        FrameReceived?.Invoke(_uiFrame);
    }

    private void HandleStatus(VisionStatus status, string? reason)
    {
        if (_disposed)
        {
            return;
        }

        CompleteResumeProbe();
        if (reason == "PONG")
        {
            // D-05: 復帰後の応答確認 (PING) への返事。状態の表示は変えない。
            return;
        }

        switch (status)
        {
            case VisionStatus.Awake:
                if (_wakeSuppressed)
                {
                    // 画面 OFF の直前に送った WAKE で起きてしまった: すぐに休止へ戻す。
                    SendCommand(_cmdSleep);
                }
                else if (_autoSleepTimer.IsEnabled)
                {
                    // カメラ初期化 (初回はモデル読み込みを含め数秒) を期限に含めないよう、起床完了から数え直す。
                    _autoSleepTimer.Stop();
                    _autoSleepTimer.Start();
                }

                SetState(VisionEngineState.Awake, reason);
                break;
            case VisionStatus.Sleep:
                _handVisible = false;
                SetState(VisionEngineState.Sleeping, reason);
                if (_wakePending)
                {
                    _wakePending = false;
                    SendCommand(_cmdWake);
                }
                else if (reason is "TIMEOUT" or "CAMERA_LOST")
                {
                    // エンジン側が自発的にスリープした場合はオートウェイク期限も終了させる。
                    // プレゼン・メディア継続モード中で画面 ON の時は再起床させる。
                    _autoSleepTimer.Stop();
                    if (_continuousMode && !_wakeSuppressed && reason == "TIMEOUT")
                    {
                        SendCommand(_cmdWake);
                    }
                }

                break;
            case VisionStatus.Error:
                SetState(VisionEngineState.Error, reason);
                break;
            case VisionStatus.Exit:
                SetState(VisionEngineState.Stopped, reason);
                break;
            case VisionStatus.Quality:
                if (State == VisionEngineState.Awake)
                {
                    SetQuality(reason switch
                    {
                        "DARK" => VisionQuality.Dark,
                        "FAR" => VisionQuality.Far,
                        "LOW_CONFIDENCE" => VisionQuality.LowConfidence,
                        _ => VisionQuality.Ok,
                    });
                }

                break;
        }
    }

    private void SetQuality(VisionQuality quality)
    {
        if (Quality == quality)
        {
            return;
        }

        Quality = quality;
        QualityChanged?.Invoke(quality);
    }

    private void OnAutoSleepTimerTick(object? sender, EventArgs e)
    {
        if (_handVisible)
        {
            // 操作中は延長する (タイマーは同じ間隔で継続)。
            return;
        }

        _autoSleepTimer.Stop();
        if (State == VisionEngineState.Awake)
        {
            SendCommand(_cmdSleep);
        }
    }

    private void SetState(VisionEngineState state, string? reason)
    {
        State = state;
        if (state != VisionEngineState.Awake)
        {
            // カメラが止まったら理由の表示を消す (エンジン側もスリープで判定をやり直す)。
            SetQuality(VisionQuality.Ok);
        }

        StateChanged?.Invoke(state, reason);
    }
}

/// <summary>
/// Python 実行ファイルの探索。外部プロセス (where / py -0p 等) を使わずファイルシステムのみで解決する。
/// 優先順: settings.json の python_executable / 同梱ランタイム (実行フォルダの python\python.exe) / PATH /
/// %LocalAppData%\Programs\Python / %ProgramFiles%。
/// 同梱ランタイムは配布 ZIP に入る埋め込み版 Python + 固定版のパッケージ (仕様書 8.2) で、配布先に Python が無くても動き、
/// 配布先に別の版の Python / cv2 / mediapipe が入っていても影響を受けない (._pth により PYTHONPATH とユーザー site を無視する)。
/// PATH 上の WindowsApps (Microsoft Store のエイリアス) は実体ではないため除外する。
/// </summary>
internal static class PythonLocator
{
    private const string PythonExe = "python.exe";
    private const string BundledRuntimeDirectory = "python";

    /// <summary>
    /// Python の実行ファイルを探す。vision.python_executable が指定されていても、ファイル名が python.exe でないもの
    /// (cmd.exe や任意の .exe) は拒否し (2026-11-09 セキュリティ修正)、warning に理由を入れて同梱 / 標準の Python の検出へ進む。
    /// </summary>
    public static string? Find(string? configuredPath, out string? warning)
    {
        warning = null;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string expanded = Environment.ExpandEnvironmentVariables(configuredPath.Trim().Trim('"'));
            string fileName;
            try
            {
                fileName = Path.GetFileName(expanded);
            }
            catch (ArgumentException)
            {
                fileName = "";
            }

            if (!string.Equals(fileName, PythonExe, StringComparison.OrdinalIgnoreCase))
            {
                warning = "[ WARN ] VISION vision.python_executable rejected (only python.exe is allowed): " + configuredPath.Trim() +
                          " - using the bundled / installed Python instead";
            }
            else if (File.Exists(expanded))
            {
                return Path.GetFullPath(expanded);
            }
            else
            {
                warning = "[ WARN ] VISION vision.python_executable not found: " + expanded + " - using the bundled / installed Python instead";
            }
        }

        string bundled = Path.Combine(AppContext.BaseDirectory, BundledRuntimeDirectory, PythonExe);
        if (File.Exists(bundled))
        {
            return bundled;
        }

        // オンデマンド導入 (VisionRuntimeInstaller) されたランタイムは UserData\python に配置される。
        string userBundled = Path.Combine(AppPaths.DataDirectory, BundledRuntimeDirectory, PythonExe);
        if (File.Exists(userBundled))
        {
            return userBundled;
        }

        string? path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            foreach (string rawEntry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string entry = rawEntry.Trim().Trim('"');
                if (entry.Length == 0 || entry.Contains(@"\WindowsApps", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    string candidate = Path.Combine(Environment.ExpandEnvironmentVariables(entry), PythonExe);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // 不正な PATH 要素は無視する。
                }
            }
        }

        return FindInstalled(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python"))
            ?? FindInstalled(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
    }

    private static string? FindInstalled(string root)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            return null;
        }

        string? best = null;
        int bestVersion = -1;
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(root, "Python3*"))
            {
                // "Python312" -> 312 (末尾の数字部分で比較する)
                ReadOnlySpan<char> name = Path.GetFileName(directory.AsSpan());
                ReadOnlySpan<char> digits = name["Python".Length..];
                int end = 0;
                while (end < digits.Length && char.IsAsciiDigit(digits[end]))
                {
                    end++;
                }

                if (!int.TryParse(digits[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int version))
                {
                    continue;
                }

                string candidate = Path.Combine(directory, PythonExe);
                if (version > bestVersion && File.Exists(candidate))
                {
                    best = candidate;
                    bestVersion = version;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return best;
        }

        return best;
    }
}
