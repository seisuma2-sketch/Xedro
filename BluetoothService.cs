using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Radios;
using Windows.Networking;
using Windows.Networking.Sockets;

namespace _1210M14R10;

/// <summary>事前解決した RFCOMM エンドポイント。BluetoothDevice / RfcommDeviceService をキャッシュの寿命で保持する。</summary>
internal sealed class RfcommEndpoint : IDisposable
{
    private readonly BluetoothDevice _device;
    private readonly RfcommDeviceService _service;
    private int _disposed;

    public RfcommEndpoint(BluetoothDevice device, RfcommDeviceService service)
    {
        _device = device;
        _service = service;
        Host = service.ConnectionHostName;
        ServiceName = service.ConnectionServiceName;
        IsPaired = ReadIsPaired(device);
    }

    public HostName Host { get; }

    /// <summary>OS でペアリング済みの相手か (V-07: 認証付きの暗号化を先に試す)。解決した時点の値。</summary>
    public bool IsPaired { get; }

    public string ServiceName { get; }

    private static bool ReadIsPaired(BluetoothDevice device)
    {
        try
        {
            return device.DeviceInformation?.Pairing?.IsPaired == true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _service.Dispose();
        _device.Dispose();
    }
}

/// <summary>
/// 1 回の操作の RFCOMM 接続。ヘッダー行は 1 バイトずつ読んで本体を先読みしない。
/// クライアント側で取得した BluetoothDevice / RfcommDeviceService は接続と同じ寿命で保持し、Dispose で解放する。
/// </summary>
internal sealed class RfcommConnection : IDisposable
{
    private const int ChunkSize = 64 * 1024;
    private const int MaxRfcommHeaderBytes = 4096;

    private readonly StreamSocket _socket;
    private readonly BluetoothDevice? _device;
    private readonly RfcommDeviceService? _service;
    private readonly byte[] _lineBuffer = new byte[MaxRfcommHeaderBytes];
    private SemaphoreSlim? _releaseOnDispose;
    private int _disposed;

    public RfcommConnection(StreamSocket socket, BluetoothDevice? device, RfcommDeviceService? service, ulong remoteAddress)
    {
        _socket = socket;
        _device = device;
        _service = service;
        RemoteAddress = remoteAddress;
        Input = socket.InputStream.AsStreamForRead(ChunkSize);
        Output = socket.OutputStream.AsStreamForWrite(ChunkSize);
    }

    public Stream Input { get; }

    public Stream Output { get; }

    /// <summary>相手の Public Bluetooth アドレス (不明なら 0)。</summary>
    public ulong RemoteAddress { get; }

    /// <summary>UTF-8 の 1 行 (LF 区切り、CR は除去) を読む。行の前に切断された場合は null。</summary>
    public async Task<string?> ReadLineAsync(CancellationToken token)
    {
        int length = 0;
        while (true)
        {
            int read = await Input.ReadAsync(_lineBuffer.AsMemory(length, 1), token).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            if (_lineBuffer[length] == (byte)'\n')
            {
                int end = length > 0 && _lineBuffer[length - 1] == (byte)'\r' ? length - 1 : length;
                return Encoding.UTF8.GetString(_lineBuffer, 0, end);
            }

            length++;
            if (length >= _lineBuffer.Length)
            {
                throw new InvalidDataException("RFCOMM line too long.");
            }
        }
    }

    /// <summary>Dispose 時に 1 回だけ解放するゲート (送信側の接続を 1 本ずつにするため)。</summary>
    public void ReleaseOnDispose(SemaphoreSlim gate)
    {
        _releaseOnDispose = gate;
    }

    public async Task WriteLineAsync(string line, CancellationToken token)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        await Output.WriteAsync(bytes, token).ConfigureAwait(false);
        await Output.FlushAsync(token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            Output.Dispose();
        }
        catch (Exception ex) when (ex is IOException or COMException or ObjectDisposedException)
        {
            // 相手が先に切断しており未送信分を書き出せない。
        }

        try
        {
            Input.Dispose();
        }
        catch (Exception ex) when (ex is IOException or COMException or ObjectDisposedException)
        {
            // 既に切断済み。
        }

        _socket.Dispose();
        _service?.Dispose();
        _device?.Dispose();
        _releaseOnDispose?.Release();
    }
}

/// <summary>
/// Bluetooth の WinRT ラジオ確認、RFCOMM サーバー待ち受けライフサイクル、
/// および RFCOMM エンドポイント解決キャッシュを一元管理するサービス。
/// </summary>
internal sealed class BluetoothService : IDisposable
{
    private const int BluetoothDeviceLookupAttempts = 3;
    private const int HResultAddressInUse = unchecked((int)0x80072740);
    private static readonly TimeSpan RfcommRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RfcommConnectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RfcommAddressInUseRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly BluetoothCacheMode[] s_cachedFirstModes = { BluetoothCacheMode.Cached, BluetoothCacheMode.Uncached };
    private static readonly BluetoothCacheMode[] s_uncachedFirstModes = { BluetoothCacheMode.Uncached, BluetoothCacheMode.Cached };
    private static readonly BluetoothCacheMode[] s_cachedOnlyModes = { BluetoothCacheMode.Cached };

    private readonly Guid _serviceUuid;
    private readonly int _startAttempts;
    private readonly TimeSpan _serverRetryDelay;
    private readonly Func<bool> _isActive;
    private readonly Action<string> _setStatus;
    private readonly Action<string> _reportDiagnostic;
    private readonly Action<StreamSocketListener, StreamSocketListenerConnectionReceivedEventArgs> _onConnectionReceived;
    private readonly Func<ulong, Task?> _getWarmupTask;
    private readonly Action<ulong> _clearWarmupBackoff;
    private readonly Action<ulong> _markActivity;

    private readonly object _gate = new();
    private readonly Dictionary<ulong, RfcommEndpoint> _endpoints = new();
    // 送信側の RFCOMM 接続を 1 本ずつにするゲート (Stop() では破棄せず Dispose() のみで破棄)。
    private readonly SemaphoreSlim _rfcommSendGate = new(1, 1);
    private RfcommServiceProvider? _provider;
    private StreamSocketListener? _listener;
    // ulong の Public アドレスを Interlocked で読み書きするため long で保持する。
    private long _localAddress;
    private int _disposed;

    public BluetoothService(
        Guid serviceUuid,
        int startAttempts,
        TimeSpan serverRetryDelay,
        Func<bool> isActive,
        Action<string> setStatus,
        Action<string> reportDiagnostic,
        Action<StreamSocketListener, StreamSocketListenerConnectionReceivedEventArgs> onConnectionReceived,
        Func<ulong, Task?> getWarmupTask,
        Action<ulong> clearWarmupBackoff,
        Action<ulong> markActivity)
    {
        _serviceUuid = serviceUuid;
        _startAttempts = startAttempts;
        _serverRetryDelay = serverRetryDelay;
        _isActive = isActive;
        _setStatus = setStatus;
        _reportDiagnostic = reportDiagnostic;
        _onConnectionReceived = onConnectionReceived;
        _getWarmupTask = getWarmupTask;
        _clearWarmupBackoff = clearWarmupBackoff;
        _markActivity = markActivity;
    }

    /// <summary>自機の Public Bluetooth アドレス (取得前は 0)。</summary>
    public ulong LocalBluetoothAddress => unchecked((ulong)Interlocked.Read(ref _localAddress));

    /// <summary>自機の Public Bluetooth アドレスを更新する。</summary>
    internal void SetLocalAddress(ulong address)
    {
        Interlocked.Exchange(ref _localAddress, unchecked((long)address));
    }

    /// <summary>Bluetooth ラジオが OFF なら ON にする。切り替えた場合 true。</summary>
    internal async Task<bool> EnsureRadioOnAsync(CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        try
        {
            RadioAccessStatus access = await Radio.RequestAccessAsync().AsTask(token).ConfigureAwait(false);
            if (access != RadioAccessStatus.Allowed)
            {
                _reportDiagnostic($"[ WARN ] BLUETOOTH radio access {access}");
                return false;
            }

            IReadOnlyList<Radio> radios = await Radio.GetRadiosAsync().AsTask(token).ConfigureAwait(false);
            bool switched = false;
            for (int i = 0; i < radios.Count; i++)
            {
                Radio radio = radios[i];
                if (radio.Kind != RadioKind.Bluetooth || radio.State == RadioState.On)
                {
                    continue;
                }

                RadioAccessStatus result = await radio.SetStateAsync(RadioState.On).AsTask(token).ConfigureAwait(false);
                if (result == RadioAccessStatus.Allowed)
                {
                    switched = true;
                    _reportDiagnostic($"[ OK ] BLUETOOTH radio {radio.Name} switched on");
                }
                else
                {
                    _reportDiagnostic($"[ WARN ] BLUETOOTH radio {radio.Name} could not be switched on ({result})");
                }
            }

            return switched;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _reportDiagnostic($"[ WARN ] BLUETOOTH radio: {ex.Message}");
            return false;
        }
    }

    /// <summary>RFCOMM サーバーを開始して常時待ち受ける (失敗時は最大 _startAttempts 回まで再試行)。</summary>
    internal async Task StartRfcommServerAsync(ulong localAddress, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        string lastError = "";
        for (int attempt = 1; attempt <= _startAttempts; attempt++)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            RfcommServiceProvider? provider = null;
            StreamSocketListener? listener = null;
            try
            {
                provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(_serviceUuid)).AsTask(token).ConfigureAwait(false);
                listener = new StreamSocketListener();
                listener.ConnectionReceived += OnConnectionReceived;
                await listener.BindServiceNameAsync(
                        provider.ServiceId.AsString(),
                        SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)
                    .AsTask(token)
                    .ConfigureAwait(false);
                provider.StartAdvertising(listener, true);

                bool active = _isActive();
                bool aborted;
                lock (_gate)
                {
                    aborted = Volatile.Read(ref _disposed) != 0 || !active;
                    if (!aborted)
                    {
                        _provider = provider;
                        _listener = listener;
                    }
                }

                if (aborted)
                {
                    // 起動中に停止・破棄された場合はロック外で解放する。
                    ReleaseServer(provider, listener);
                    return;
                }

                _setStatus("[ OK ] RFCOMM  " + P2PNetworkEngine.FormatBluetoothAddress(localAddress));
                _reportDiagnostic($"[ OK ] RFCOMM server listening (service {_serviceUuid.ToString("D", CultureInfo.InvariantCulture).ToUpperInvariant()})");
                return;
            }
            catch (OperationCanceledException)
            {
                ReleaseServer(provider, listener);
                throw;
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                ReleaseServer(provider, listener);
                lastError = ex.Message;
                _reportDiagnostic($"[ WARN ] RFCOMM server start {attempt}/{_startAttempts}: {ex.Message}");
            }

            if (attempt < _startAttempts)
            {
                await Task.Delay(_serverRetryDelay, token).ConfigureAwait(false);
            }
        }

        _setStatus("[ FAIL ] RFCOMM SERVER  " + P2PNetworkEngine.FormatBluetoothAddress(localAddress));
        _reportDiagnostic($"[ FAIL ] RFCOMM server could not be started: {lastError}");
    }

    internal bool HasEndpoint(ulong address)
    {
        lock (_gate)
        {
            return _endpoints.ContainsKey(address);
        }
    }

    /// <summary>圏外へ去ったピア等のキャッシュ済みエンドポイントを解放する。</summary>
    internal void RemoveEndpoint(ulong address) => InvalidateEndpoint(address, null);

    /// <summary>
    /// 事前ウォームアップ用にエンドポイントを解決し、成功したらキャッシュへ登録する。
    /// キャッシュ操作は BluetoothService 内部の private メソッドに隠蔽する。
    /// </summary>
    internal async Task<bool> WarmUpEndpointAsync(ulong address, bool allowUncached, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        BluetoothCacheMode[] modes = allowUncached ? s_cachedFirstModes : s_cachedOnlyModes;
        RfcommEndpoint? endpoint = await ResolveRfcommEndpointAsync(address, modes, lookupAttempts: 1, quiet: true, token).ConfigureAwait(false);
        if (endpoint == null)
        {
            return false;
        }

        if (Volatile.Read(ref _disposed) != 0 || !_isActive())
        {
            endpoint.Dispose();
            return false;
        }

        StoreEndpoint(address, endpoint);
        return true;
    }

    /// <summary>
    /// 相手の RFCOMM サービスへ接続する (送信側は _rfcommSendGate で 1 本ずつに直列化)。
    /// 成功時は RfcommConnection.Dispose() で _rfcommSendGate を解放する。
    /// </summary>
    internal async Task<RfcommConnection?> ConnectRfcommAsync(ulong address, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        try
        {
            await _rfcommSendGate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        RfcommConnection? connection = null;
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            connection = await ConnectRfcommCoreAsync(address, token).ConfigureAwait(false);
            connection?.ReleaseOnDispose(_rfcommSendGate);
            return connection;
        }
        finally
        {
            if (connection == null)
            {
                try
                {
                    _rfcommSendGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Dispose と競合した場合は無視する。
                }
            }
        }
    }

    private async Task<RfcommConnection?> ConnectRfcommCoreAsync(ulong address, CancellationToken token)
    {
        Task? warmup = _getWarmupTask(address);
        if (warmup != null)
        {
            try
            {
                await warmup.WaitAsync(RfcommConnectTimeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // ウォームアップが長引いている場合は待たずに解決し直す。
            }
        }

        TryGetEndpoint(address, out RfcommEndpoint? cached);
        if (cached != null)
        {
            StreamSocket? socket = await TryConnectEndpointAsync(cached, address, quiet: true, token).ConfigureAwait(false);
            if (socket != null)
            {
                _markActivity(address);
                return new RfcommConnection(socket, null, null, address);
            }

            InvalidateEndpoint(address, cached);
            _reportDiagnostic($"[ INFO ] RFCOMM cached endpoint {P2PNetworkEngine.FormatBluetoothAddress(address)} failed, refreshing (Uncached)");
        }

        BluetoothCacheMode[] modes = cached != null ? s_uncachedFirstModes : s_cachedFirstModes;
        RfcommEndpoint? fresh = await ResolveRfcommEndpointAsync(address, modes, BluetoothDeviceLookupAttempts, quiet: false, token).ConfigureAwait(false);
        if (fresh == null)
        {
            return null;
        }

        if (Volatile.Read(ref _disposed) != 0 || !_isActive())
        {
            fresh.Dispose();
            return null;
        }

        StoreEndpoint(address, fresh);
        _clearWarmupBackoff(address);

        StreamSocket? freshSocket = await TryConnectEndpointAsync(fresh, address, quiet: false, token).ConfigureAwait(false);
        if (freshSocket == null)
        {
            InvalidateEndpoint(address, fresh);
            return null;
        }

        _markActivity(address);
        return new RfcommConnection(freshSocket, null, null, address);
    }

    private async Task<StreamSocket?> TryConnectEndpointAsync(RfcommEndpoint endpoint, ulong address, bool quiet, CancellationToken token)
    {
        RfcommConnectAttempt first = await TryConnectEndpointOnceAsync(endpoint, token).ConfigureAwait(false);
        if (first.Socket != null)
        {
            return first.Socket;
        }

        RfcommConnectAttempt result = first;
        if (first.AddressInUse)
        {
            _reportDiagnostic($"[ INFO ] RFCOMM connect {P2PNetworkEngine.FormatBluetoothAddress(address)}: address in use, retrying once");
            await Task.Delay(RfcommAddressInUseRetryDelay, token).ConfigureAwait(false);
            result = await TryConnectEndpointOnceAsync(endpoint, token).ConfigureAwait(false);
            if (result.Socket != null)
            {
                return result.Socket;
            }
        }

        if (!quiet)
        {
            _reportDiagnostic($"[ FAIL ] RFCOMM connect {P2PNetworkEngine.FormatBluetoothAddress(address)}{result.Error}");
        }

        return null;
    }

    private static async Task<RfcommConnectAttempt> TryConnectEndpointOnceAsync(RfcommEndpoint endpoint, CancellationToken token)
    {
        if (endpoint.IsPaired)
        {
            RfcommConnectAttempt authenticated = await TryConnectEndpointWithLevelAsync(endpoint, SocketProtectionLevel.BluetoothEncryptionWithAuthentication, token).ConfigureAwait(false);
            if (authenticated.Socket != null)
            {
                return authenticated;
            }
        }

        return await TryConnectEndpointWithLevelAsync(endpoint, SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication, token).ConfigureAwait(false);
    }

    private static async Task<RfcommConnectAttempt> TryConnectEndpointWithLevelAsync(RfcommEndpoint endpoint, SocketProtectionLevel level, CancellationToken token)
    {
        var socket = new StreamSocket();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectCts.CancelAfter(RfcommConnectTimeout);
            await socket.ConnectAsync(
                    endpoint.Host,
                    endpoint.ServiceName,
                    level)
                .AsTask(connectCts.Token)
                .ConfigureAwait(false);
            return new RfcommConnectAttempt(socket, "", false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            socket.Dispose();
            return new RfcommConnectAttempt(null, ": timeout", false);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            socket.Dispose();
            string message = ex.Message.Trim();
            string desc = string.IsNullOrEmpty(message) ? ex.GetType().Name : $"{ex.GetType().Name}: {message}";
            return new RfcommConnectAttempt(null, " (" + desc + ")", ex.HResult == HResultAddressInUse);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private readonly record struct RfcommConnectAttempt(StreamSocket? Socket, string Error, bool AddressInUse);

    private async Task<RfcommEndpoint?> ResolveRfcommEndpointAsync(ulong address, BluetoothCacheMode[] modes, int lookupAttempts, bool quiet, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        BluetoothDevice? device = null;
        for (int attempt = 1; attempt <= lookupAttempts && device == null; attempt++)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            try
            {
                device = await BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is COMException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                if (!quiet)
                {
                    _reportDiagnostic($"[ WARN ] RFCOMM device {P2PNetworkEngine.FormatBluetoothAddress(address)} lookup {attempt}/{lookupAttempts}: {ex.Message}");
                }
            }

            if (device == null && attempt < lookupAttempts)
            {
                await Task.Delay(RfcommRetryDelay, token).ConfigureAwait(false);
            }
        }

        if (device == null)
        {
            if (!quiet)
            {
                _reportDiagnostic($"[ FAIL ] RFCOMM device {P2PNetworkEngine.FormatBluetoothAddress(address)} not found");
            }

            return null;
        }

        RfcommDeviceService? service;
        try
        {
            service = await FindRfcommServiceAsync(device, modes, scanAll: !quiet, quiet, token).ConfigureAwait(false);
        }
        catch
        {
            device.Dispose();
            throw;
        }

        if (service == null)
        {
            device.Dispose();
            if (!quiet)
            {
                _reportDiagnostic($"[ FAIL ] RFCOMM service not found on {P2PNetworkEngine.FormatBluetoothAddress(address)} (Xedro not running?)");
            }

            return null;
        }

        return new RfcommEndpoint(device, service);
    }

    private async Task<RfcommDeviceService?> FindRfcommServiceAsync(BluetoothDevice device, BluetoothCacheMode[] modes, bool scanAll, bool quiet, CancellationToken token)
    {
        RfcommServiceId serviceId = RfcommServiceId.FromUuid(_serviceUuid);
        for (int m = 0; m < modes.Length; m++)
        {
            try
            {
                RfcommDeviceServicesResult result = await device.GetRfcommServicesForIdAsync(serviceId, modes[m]).AsTask(token).ConfigureAwait(false);
                RfcommDeviceService? found = TakeMatchingService(result);
                if (found != null)
                {
                    return found;
                }

                if (!quiet)
                {
                    _reportDiagnostic($"[ INFO ] RFCOMM service query ({modes[m]}): {result.Error}, {result.Services.Count} service(s)");
                }
            }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (!quiet)
                {
                    _reportDiagnostic($"[ WARN ] RFCOMM service query ({modes[m]}): {ex.Message}");
                }
            }
        }

        if (!scanAll)
        {
            return null;
        }

        try
        {
            RfcommDeviceServicesResult all = await device.GetRfcommServicesAsync(BluetoothCacheMode.Cached).AsTask(token).ConfigureAwait(false);
            return TakeMatchingService(all);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _reportDiagnostic($"[ WARN ] RFCOMM service scan: {ex.Message}");
            return null;
        }
    }

    private RfcommDeviceService? TakeMatchingService(RfcommDeviceServicesResult result)
    {
        if (result.Error != BluetoothError.Success)
        {
            return null;
        }

        RfcommDeviceService? match = null;
        IReadOnlyList<RfcommDeviceService> services = result.Services;
        for (int i = 0; i < services.Count; i++)
        {
            RfcommDeviceService service = services[i];
            if (match == null && service.ServiceId.Uuid == _serviceUuid)
            {
                match = service;
            }
            else
            {
                service.Dispose();
            }
        }

        return match;
    }

    private bool TryGetEndpoint(ulong address, out RfcommEndpoint? endpoint)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            endpoint = null;
            return false;
        }

        lock (_gate)
        {
            return _endpoints.TryGetValue(address, out endpoint);
        }
    }

    /// <summary>解決済みエンドポイントをキャッシュへ登録する (既存のエンドポイントはロック外で解放する)。</summary>
    private void StoreEndpoint(ulong address, RfcommEndpoint endpoint)
    {
        RfcommEndpoint? toDispose = null;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                toDispose = endpoint;
            }
            else
            {
                if (_endpoints.TryGetValue(address, out RfcommEndpoint? old) && !ReferenceEquals(old, endpoint))
                {
                    toDispose = old;
                }

                _endpoints[address] = endpoint;
            }
        }

        toDispose?.Dispose();
    }

    /// <summary>キャッシュから外してロック外で解放する。expected を指定した場合は同じインスタンスの時だけ外す。</summary>
    private void InvalidateEndpoint(ulong address, RfcommEndpoint? expected)
    {
        RfcommEndpoint? removed = null;
        lock (_gate)
        {
            if (_endpoints.TryGetValue(address, out RfcommEndpoint? current) &&
                (expected == null || ReferenceEquals(current, expected)))
            {
                _endpoints.Remove(address);
                removed = current;
            }
        }

        removed?.Dispose();
    }

    /// <summary>
    /// RFCOMM サーバーを停止し、キャッシュを解放する。
    /// スリープ復帰時 (StopBluetooth -> StartBluetooth) に再起動できるよう _disposed は立てない。
    /// </summary>
    internal void Stop()
    {
        RfcommServiceProvider? provider;
        StreamSocketListener? listener;
        RfcommEndpoint[] endpoints;
        lock (_gate)
        {
            provider = _provider;
            _provider = null;
            listener = _listener;
            _listener = null;
            endpoints = new RfcommEndpoint[_endpoints.Count];
            _endpoints.Values.CopyTo(endpoints, 0);
            _endpoints.Clear();
        }

        ReleaseServer(provider, listener);
        for (int i = 0; i < endpoints.Length; i++)
        {
            endpoints[i].Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        _rfcommSendGate.Dispose();
    }

    private void OnConnectionReceived(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _onConnectionReceived(sender, args);
    }

    private void ReleaseServer(RfcommServiceProvider? provider, StreamSocketListener? listener)
    {
        if (provider != null)
        {
            try
            {
                provider.StopAdvertising();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                // 広告を開始する前に失敗した / 既に停止している。
            }
        }

        if (listener != null)
        {
            try
            {
                listener.ConnectionReceived -= OnConnectionReceived;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
            {
                // 既に破棄されている。
            }

            listener.Dispose();
        }
    }
}
