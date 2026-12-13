using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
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
/// Bluetooth の WinRT ラジオ確認、RFCOMM サーバー待ち受けライフサイクル、
/// および RFCOMM エンドポイント解決キャッシュを一元管理するサービス。
/// </summary>
internal sealed class BluetoothService : IDisposable
{
    private readonly Guid _serviceUuid;
    private readonly int _startAttempts;
    private readonly TimeSpan _serverRetryDelay;
    private readonly Func<bool> _isActive;
    private readonly Action<string> _setStatus;
    private readonly Action<string> _reportDiagnostic;
    private readonly Action<StreamSocketListener, StreamSocketListenerConnectionReceivedEventArgs> _onConnectionReceived;

    private readonly object _gate = new();
    private readonly Dictionary<ulong, RfcommEndpoint> _endpoints = new();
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
        Action<StreamSocketListener, StreamSocketListenerConnectionReceivedEventArgs> onConnectionReceived)
    {
        _serviceUuid = serviceUuid;
        _startAttempts = startAttempts;
        _serverRetryDelay = serverRetryDelay;
        _isActive = isActive;
        _setStatus = setStatus;
        _reportDiagnostic = reportDiagnostic;
        _onConnectionReceived = onConnectionReceived;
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

    internal bool TryGetEndpoint(ulong address, out RfcommEndpoint? endpoint)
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
    internal void StoreEndpoint(ulong address, RfcommEndpoint endpoint)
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
    internal void InvalidateEndpoint(ulong address, RfcommEndpoint? expected)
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
