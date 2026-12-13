using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// TCP 50055 (制御) リスナーのライフサイクル管理および TCP 50056 (データ) 一時リスナー生成を担うサービス。
/// </summary>
internal sealed class TcpTransferService : IDisposable
{
    private readonly int _controlPort;
    private readonly int _dataPort;
    private readonly int _dataListenBacklog;
    private readonly Func<int> _getSocketBufferSize;
    private readonly Action<string> _reportDiagnostic;
    private readonly Action<TcpClient, CancellationToken> _onControlClientAccepted;

    private readonly object _gate = new();
    private TcpListener? _controlListener;
    private CancellationTokenSource? _listenerCts;
    private Task? _controlAcceptTask;
    private int _disposed;

    public TcpTransferService(
        int controlPort,
        int dataPort,
        int dataListenBacklog,
        Func<int> getSocketBufferSize,
        Action<string> reportDiagnostic,
        Action<TcpClient, CancellationToken> onControlClientAccepted)
    {
        _controlPort = controlPort;
        _dataPort = dataPort;
        _dataListenBacklog = dataListenBacklog;
        _getSocketBufferSize = getSocketBufferSize;
        _reportDiagnostic = reportDiagnostic;
        _onControlClientAccepted = onControlClientAccepted;
    }

    /// <summary>TCP 制御リスナーが待ち受け中か。</summary>
    public bool IsControlListenerActive
    {
        get
        {
            lock (_gate)
            {
                return _controlListener != null;
            }
        }
    }

    /// <summary>TCP 制御ポートの待ち受けを開始する。</summary>
    internal void StartControlListener()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var listener = new TcpListener(IPAddress.Any, _controlPort) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            listener.Stop();
            _reportDiagnostic($"[ FAIL ] TCP control bind {_controlPort}: {ex.SocketErrorCode}");
            return;
        }

        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        bool aborted;
        lock (_gate)
        {
            aborted = Volatile.Read(ref _disposed) != 0 || _controlListener != null;
            if (!aborted)
            {
                _controlListener = listener;
                _listenerCts = cts;
                // AcceptTcpClientAsync はカーネル待機 (ポーリングなし)。
                _controlAcceptTask = Task.Run(() => AcceptControlLoopAsync(listener, token), token);
            }
        }

        if (aborted)
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
            return;
        }

        _reportDiagnostic($"[ OK ] TCP control listening on {_controlPort}");
    }

    /// <summary>
    /// TCP 制御ポートの待ち受けを停止する。
    /// 再起動できるよう _disposed は立てない (恒久破棄は Dispose() のみ)。
    /// </summary>
    internal void StopControlListener()
    {
        CancellationTokenSource? cts;
        TcpListener? listener;
        Task? acceptTask;
        lock (_gate)
        {
            cts = _listenerCts;
            _listenerCts = null;
            listener = _controlListener;
            _controlListener = null;
            acceptTask = _controlAcceptTask;
            _controlAcceptTask = null;
        }

        cts?.Cancel();
        listener?.Stop();

        try
        {
            acceptTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // キャンセル / 破棄による終了はループ内で処理済み。
        }

        cts?.Dispose();
    }

    /// <summary>
    /// TCP データポートの一時リスナーを生成して返す (転送ごとに生成し、呼び出し側で閉じるライフサイクルを維持)。
    /// </summary>
    internal TcpListener? StartDataListener()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var listener = new TcpListener(IPAddress.Any, _dataPort) { ExclusiveAddressUse = true };
        try
        {
            // Wi-Fi Direct では Windows の TCP Receive Window Auto-Tuning を有効維持するため、
            // リスナー側で SO_RCVBUF を手動固定しない (SendBufferSize のみ既定より広げる)。
            listener.Server.SendBufferSize = _getSocketBufferSize();
            listener.Start(_dataListenBacklog);
            return listener;
        }
        catch (SocketException ex)
        {
            listener.Stop();
            _reportDiagnostic($"[ FAIL ] TCP data bind {_dataPort}: {ex.SocketErrorCode}");
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopControlListener();
    }

    private async Task AcceptControlLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                // 待ち受けが停止済み (Stop() 後の AcceptTcpClientAsync は "Not listening" になる)。
                break;
            }
            catch (SocketException ex)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                _reportDiagnostic($"[ WARN ] TCP control accept: {ex.SocketErrorCode}");
                continue;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                client.Dispose();
                break;
            }

            _onControlClientAccepted(client, token);
        }
    }
}
