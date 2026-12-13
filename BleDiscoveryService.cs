using System;
using System.Runtime.InteropServices;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace _1210M14R10;

/// <summary>
/// BLE Advertisement の発信 (Publisher) とパッシブ受信 (Watcher) のライフサイクルを管理するサービス。
/// P2PNetworkEngine から BLE 探索責務を分離したもの (挙動・例外処理は分離前と完全等価)。
/// </summary>
internal sealed class BleDiscoveryService : IDisposable
{
    private readonly ushort _companyId;
    private readonly string _pausedForWfdStatus;
    private readonly string _pausedForTransferStatus;
    private readonly Func<bool> _isWfdRadioFocused;
    private readonly Func<bool> _isTransferRadioFocused;
    private readonly Func<bool> _isDiscoveryPaused;
    private readonly Func<IBuffer> _buildPayload;
    private readonly Action<BluetoothLEAdvertisementWatcher, BluetoothLEAdvertisementReceivedEventArgs> _onAdvertisementReceived;
    private readonly Action<string> _reportDiagnostic;
    private readonly Action<string> _onStatusChanged;

    private readonly object _bleGate = new();
    private BluetoothLEAdvertisementPublisher? _publisher;
    private BluetoothLEAdvertisementWatcher? _watcher;
    private string _publisherStatus = "OFF";
    private string _watcherStatus = "OFF";
    private bool _disposed;

    public BleDiscoveryService(
        ushort companyId,
        string pausedForWfdStatus,
        string pausedForTransferStatus,
        Func<bool> isWfdRadioFocused,
        Func<bool> isTransferRadioFocused,
        Func<bool> isDiscoveryPaused,
        Func<IBuffer> buildPayload,
        Action<BluetoothLEAdvertisementWatcher, BluetoothLEAdvertisementReceivedEventArgs> onAdvertisementReceived,
        Action<string> reportDiagnostic,
        Action<string> onStatusChanged)
    {
        _companyId = companyId;
        _pausedForWfdStatus = pausedForWfdStatus;
        _pausedForTransferStatus = pausedForTransferStatus;
        _isWfdRadioFocused = isWfdRadioFocused;
        _isTransferRadioFocused = isTransferRadioFocused;
        _isDiscoveryPaused = isDiscoveryPaused;
        _buildPayload = buildPayload;
        _onAdvertisementReceived = onAdvertisementReceived;
        _reportDiagnostic = reportDiagnostic;
        _onStatusChanged = onStatusChanged;
    }

    /// <summary>現在の BLE 発信 / 受信ステータス文字列。</summary>
    public string Status
    {
        get
        {
            lock (_bleGate)
            {
                return $"ADV {_publisherStatus} / SCAN {_watcherStatus}";
            }
        }
    }

    /// <summary>BLE 受信 (Watcher) と発信 (Publisher) を開始する。</summary>
    public void Start()
    {
        lock (_bleGate)
        {
            StartWatcherLocked();
        }

        RestartPublisher();
    }

    /// <summary>BLE 発信 (Publisher) と受信 (Watcher) を停止する。</summary>
    public void Stop()
    {
        lock (_bleGate)
        {
            if (_publisher != null)
            {
                _publisher.StatusChanged -= OnPublisherStatusChanged;
                try
                {
                    _publisher.Stop();
                }
                catch (COMException)
                {
                    // 既に停止済み / アダプタ消失。
                }

                _publisher = null;
            }

            StopWatcherLocked();
            _publisherStatus = "OFF";
            _watcherStatus = "OFF";
        }
    }

    /// <summary>BLE 発信 (Publisher) を最新ペイロードで再起動する。</summary>
    public void RestartPublisher()
    {
        if (_isDiscoveryPaused())
        {
            // 画面 OFF で発信を止めている間は、状態 nibble の更新でも再開しない (再開時に最新の状態で発信する)。
            return;
        }

        if (_isTransferRadioFocused())
        {
            // TCP のデータ転送で発信を止めている間も再開しない (EndTransferRadioFocus が最新の状態で発信し直す)。
            return;
        }

        lock (_bleGate)
        {
            if (_publisher != null)
            {
                _publisher.StatusChanged -= OnPublisherStatusChanged;
                if (_publisher.Status is BluetoothLEAdvertisementPublisherStatus.Started or BluetoothLEAdvertisementPublisherStatus.Waiting)
                {
                    _publisher.Stop();
                }

                _publisher = null;
            }

            try
            {
                var advertisement = new BluetoothLEAdvertisement();
                advertisement.ManufacturerData.Add(new BluetoothLEManufacturerData
                {
                    CompanyId = _companyId,
                    Data = _buildPayload(),
                });
                _publisher = new BluetoothLEAdvertisementPublisher(advertisement);
                _publisher.StatusChanged += OnPublisherStatusChanged;
                _publisher.Start();
                _publisherStatus = _publisher.Status.ToString().ToUpperInvariant();
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                _publisherStatus = "UNAVAILABLE";
                _reportDiagnostic($"[ FAIL ] BLE publisher: {ex.Message}");
            }
        }

        _onStatusChanged(Status);
    }

    /// <summary>Wi-Fi Direct 集中時に BLE 受信 (Watcher) のみを一時停止する。止めた場合 true。</summary>
    public bool PauseScanForWiFiDirect()
    {
        lock (_bleGate)
        {
            bool stopped = StopWatcherLocked();
            if (stopped)
            {
                _watcherStatus = _pausedForWfdStatus;
            }

            return stopped;
        }
    }

    /// <summary>Wi-Fi Direct 集中終了後に BLE 受信 (Watcher) を再開する。開始した場合 true。</summary>
    public bool ResumeScanAfterWiFiDirect()
    {
        lock (_bleGate)
        {
            // 集中の間に無線チップの切り替えで止まった (Stopped / Aborted) Watcher は作り直す。
            if (_watcher != null &&
                _watcher.Status is BluetoothLEAdvertisementWatcherStatus.Stopped or BluetoothLEAdvertisementWatcherStatus.Aborted)
            {
                StopWatcherLocked();
            }

            if (_watcher == null)
            {
                StartWatcherLocked();
                return _watcher != null;
            }

            return false;
        }
    }

    /// <summary>Wi-Fi Direct 集中終了後に BLE 発信 (Publisher) が止まっていれば作り直す。作り直した場合 true。</summary>
    public bool EnsurePublisherAfterWiFiDirect()
    {
        bool restart;
        lock (_bleGate)
        {
            restart = _publisher == null ||
                      _publisher.Status is BluetoothLEAdvertisementPublisherStatus.Stopped or BluetoothLEAdvertisementPublisherStatus.Aborted;
        }

        if (restart)
        {
            RestartPublisher();
        }

        return restart;
    }

    /// <summary>TCP データ転送中に BLE 発信 (Publisher) を一時停止する。止めた場合 true。</summary>
    public bool PausePublisherForTransfer()
    {
        lock (_bleGate)
        {
            if (_publisher == null)
            {
                return false;
            }

            _publisher.StatusChanged -= OnPublisherStatusChanged;
            try
            {
                if (_publisher.Status is BluetoothLEAdvertisementPublisherStatus.Started or BluetoothLEAdvertisementPublisherStatus.Waiting)
                {
                    _publisher.Stop();
                }
            }
            catch (COMException)
            {
                // 既に停止済み / アダプタ消失。
            }

            _publisher = null;
            _publisherStatus = _pausedForTransferStatus;
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private void StartWatcherLocked()
    {
        if (_watcher != null)
        {
            return;
        }

        if (_isWfdRadioFocused())
        {
            _watcherStatus = _pausedForWfdStatus;
            return;
        }

        try
        {
            _watcher = new BluetoothLEAdvertisementWatcher
            {
                // Passive: スキャン要求を送信しない (送信電力を使わない)。
                ScanningMode = BluetoothLEScanningMode.Passive,
            };
            _watcher.AdvertisementFilter.Advertisement.ManufacturerData.Add(
                new BluetoothLEManufacturerData { CompanyId = _companyId });
            _watcher.Received += OnAdvertisementReceived;
            _watcher.Stopped += OnWatcherStopped;
            _watcher.Start();
            // Start() 直後の Status は非同期の遷移前で Created のままのことがある。例外が出なければ受信は開始済みとして表示する。
            BluetoothLEAdvertisementWatcherStatus watcherStatus = _watcher.Status;
            _watcherStatus = watcherStatus == BluetoothLEAdvertisementWatcherStatus.Created
                ? "STARTED"
                : watcherStatus.ToString().ToUpperInvariant();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (_watcher != null)
            {
                _watcher.Received -= OnAdvertisementReceived;
                _watcher.Stopped -= OnWatcherStopped;
                _watcher = null;
            }

            _watcherStatus = "UNAVAILABLE";
            _reportDiagnostic($"[ FAIL ] BLE watcher: {ex.Message}");
        }
    }

    private bool StopWatcherLocked()
    {
        if (_watcher == null)
        {
            return false;
        }

        _watcher.Received -= OnAdvertisementReceived;
        _watcher.Stopped -= OnWatcherStopped;
        try
        {
            _watcher.Stop();
        }
        catch (COMException)
        {
            // 既に停止済み / アダプタ消失。
        }

        _watcher = null;
        return true;
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        _onAdvertisementReceived(sender, args);
    }

    private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        lock (_bleGate)
        {
            _watcherStatus = args.Error == BluetoothError.Success
                ? "STOPPED"
                : "ERR:" + args.Error.ToString().ToUpperInvariant();
        }

        _onStatusChanged(Status);
    }

    private void OnPublisherStatusChanged(BluetoothLEAdvertisementPublisher sender, BluetoothLEAdvertisementPublisherStatusChangedEventArgs args)
    {
        lock (_bleGate)
        {
            _publisherStatus = args.Error == BluetoothError.Success
                ? args.Status.ToString().ToUpperInvariant()
                : "ERR:" + args.Error.ToString().ToUpperInvariant();
        }

        _onStatusChanged(Status);
    }
}
