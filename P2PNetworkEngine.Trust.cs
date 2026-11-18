using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>
/// 信頼済みピア (Trusted Peers) と自動即時リンク (AUTO_CONNECT)。
/// - 一度でも接続 (承認) が成立した相手の PC 名と Public Bluetooth アドレスを trusted_peers.json (利用者のデータのフォルダ、AppPaths.DataDirectory) に保存する
/// - BLE / UDP で信頼済みピアを発見し、自分も相手も未接続 (IDLE) なら [ 接続 ] を押さなくても自動で接続要求を出す
/// - 信頼済みピアからの接続要求は [ 承認 ] を出さずに自動承認する (未知の PC だけ承認バーを出す)
/// - ユーザーが [ 切断 ] した相手 (または相手側ユーザーが切断した相手) は自動リンク / 自動承認を一時停止し、
///   手動の [ 接続 ] または手動の [ 承認 ] で再び接続が成立するまで再開しない (一時停止状態も保存する)
/// 自動リンクは発見イベントと Idle への遷移時だけ評価し、周期的な再試行 (ポーリング) は行わない。
/// </summary>
public sealed partial class P2PNetworkEngine
{
    public const string TrustedPeersFileName = "trusted_peers.json";

    /// <summary>同じ相手への自動接続を再試行するまでの最短間隔 (失敗した相手へ発見イベントのたびに要求を出さないため)。</summary>
    private static readonly TimeSpan AutoLinkRetryInterval = TimeSpan.FromSeconds(20);

    private readonly object _trustGate = new();
    private readonly List<TrustedPeerEntry> _trustedPeers = new();
    private readonly Dictionary<string, DateTime> _autoLinkAttempts = new(StringComparer.OrdinalIgnoreCase);
    private int _autoLinkPending;
    // ブロードキャスト送信モード (network.broadcast_mode_enabled) の間は自動リンクを行わない (1 台へ勝手に固定接続しない)。
    private volatile bool _autoLinkPaused;

    /// <summary>
    /// true の間は信頼済みピアへの自動リンク (AUTO_CONNECT) を行わない。ブロードキャスト送信モードで UI から設定する。
    /// 信頼済みピアからの接続要求の自動承認と、手動の [ 接続 ] はそのまま動く。
    /// </summary>
    public bool AutoLinkPaused
    {
        get => _autoLinkPaused;
        set => _autoLinkPaused = value;
    }

    /// <summary>trusted_peers.json の絶対パス。</summary>
    public string TrustedPeersPath => Path.Combine(_dataDirectory, TrustedPeersFileName);

    /// <summary>起動時に trusted_peers.json を読み込む。壊れている場合は空として扱い、上書き保存時に作り直す。</summary>
    private void LoadTrustedPeers()
    {
        string path = TrustedPeersPath;
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            TrustedPeersFile? file = JsonSerializer.Deserialize(stream, TrustedPeersJsonContext.Default.TrustedPeersFile);
            int count = 0;
            lock (_trustGate)
            {
                _trustedPeers.Clear();
                if (file?.Peers != null)
                {
                    foreach (TrustedPeerRecord record in file.Peers)
                    {
                        string name = P2PWireProtocol.SanitizePeerName((record.Name ?? "").AsSpan());
                        if (name.Length == 0)
                        {
                            continue;
                        }

                        ulong address = 0;
                        if (!string.IsNullOrEmpty(record.BluetoothAddress) &&
                            !ulong.TryParse(record.BluetoothAddress, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address))
                        {
                            address = 0;
                        }

                        _trustedPeers.Add(new TrustedPeerEntry(name, address, record.AutoLink, record.LastLinkedUtc));
                    }
                }

                count = _trustedPeers.Count;
            }

            ReportDiagnostic($"[ INFO ] TRUST {count} trusted peer(s) loaded ({TrustedPeersFileName})");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ReportDiagnostic($"[ WARN ] TRUST {TrustedPeersFileName} could not be read ({ex.Message}), starting empty");
        }
    }

    /// <summary>一時ファイルへ書いてから置き換える (書き込み途中の破損を防ぐ)。_trustGate を保持した状態で呼ぶこと。</summary>
    private void SaveTrustedPeersLocked()
    {
        var file = new TrustedPeersFile { Peers = new List<TrustedPeerRecord>(_trustedPeers.Count) };
        foreach (TrustedPeerEntry entry in _trustedPeers)
        {
            file.Peers.Add(new TrustedPeerRecord
            {
                Name = entry.Name,
                BluetoothAddress = entry.Address != 0 ? entry.Address.ToString("X12", CultureInfo.InvariantCulture) : "",
                AutoLink = entry.AutoLink,
                LastLinkedUtc = entry.LastLinkedUtc,
            });
        }

        string path = TrustedPeersPath;
        string temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, file, TrustedPeersJsonContext.Default.TrustedPeersFile);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportDiagnostic($"[ WARN ] TRUST {TrustedPeersFileName} could not be saved ({ex.Message})");
            P2PFileReceiver.TryDeleteFile(temp);
        }
    }

    /// <summary>
    /// 信頼済みエントリを探す。Public Bluetooth アドレスが分かっていればアドレスで照合し、
    /// アドレスが一致しない同名の PC (双方のアドレスが既知で異なる) は別の PC とみなす。_trustGate を保持した状態で呼ぶこと。
    /// strict = true (自動承認 / 自動リンクの判断) は、PC 名の一致だけでは信頼済みとしない (2026-11-09 セキュリティ修正:
    /// PC 名は誰でも同じ名前を名乗れるため)。相手のアドレスが未判明 (0)、または保存済みのエントリにアドレスが無い場合は null を返し、
    /// 手動の承認を求める。strict = false は記録の更新 (保存 / 一時停止 / 再開) 用で、従来どおり名前でも照合する。
    /// </summary>
    private TrustedPeerEntry? FindTrustedLocked(string name, ulong address, bool strict = true)
    {
        if (strict)
        {
            if (address == 0)
            {
                return null;
            }

            foreach (TrustedPeerEntry entry in _trustedPeers)
            {
                if (entry.Address != 0 && entry.Address == address && P2PWireProtocol.NamesMatch(entry.Name, name))
                {
                    return entry;
                }
            }

            return null;
        }

        if (address != 0)
        {
            foreach (TrustedPeerEntry entry in _trustedPeers)
            {
                if (entry.Address == address)
                {
                    return entry;
                }
            }
        }

        foreach (TrustedPeerEntry entry in _trustedPeers)
        {
            if (address != 0 && entry.Address != 0 && entry.Address != address)
            {
                continue;
            }

            if (P2PWireProtocol.NamesMatch(entry.Name, name))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>信頼済みかどうか (自動リンクの一時停止中も含む)。</summary>
    public bool IsTrustedPeer(string name, ulong bluetoothAddress)
    {
        ArgumentNullException.ThrowIfNull(name);
        lock (_trustGate)
        {
            return FindTrustedLocked(name, bluetoothAddress) != null;
        }
    }

    /// <summary>
    /// V-12: 今接続中 (Connected) の相手が信頼済みか (PC 名と Public Bluetooth アドレスの両方で照合する厳密な判定)。
    /// 接続していない / アドレスが分からなければ false。
    /// </summary>
    public bool IsSessionPeerTrusted()
    {
        string name;
        ulong address;
        lock (_sessionGate)
        {
            Session? session = _session;
            if (session == null || State != P2PConnectionState.Connected)
            {
                return false;
            }

            name = session.PeerName;
            address = session.PeerBluetoothAddress;
        }

        return IsTrustedPeer(name, address);
    }

    /// <summary>登録済みの信頼済みピアの件数 (自動リンクの一時停止中も含む)。設定画面の表示に使う。</summary>
    public int TrustedPeerCount
    {
        get
        {
            lock (_trustGate)
            {
                return _trustedPeers.Count;
            }
        }
    }

    /// <summary>
    /// 信頼済みピアをすべて消し、trusted_peers.json を空で保存し直す (設定画面の [ 信頼済み PC をリセット ])。
    /// 以後はどの PC からの接続要求にも承認バーを出し、自動リンクも行わない (次に承認して接続した時に改めて登録する)。
    /// 接続中のセッションは切らない。消した件数を返す。
    /// </summary>
    public int ClearTrustedPeers()
    {
        int removed;
        lock (_trustGate)
        {
            removed = _trustedPeers.Count;
            _trustedPeers.Clear();
            _autoLinkAttempts.Clear();
            SaveTrustedPeersLocked();
        }

        ReportDiagnostic($"[ OK ] TRUST reset: {removed.ToString(CultureInfo.InvariantCulture)} trusted peer(s) removed ({TrustedPeersFileName})");
        return removed;
    }

    /// <summary>接続が成立した相手を信頼済みとして保存し、自動リンクを有効にする (手動の [ 接続 ] / [ 承認 ] による成立を含む)。</summary>
    private void RecordTrustedPeer(string name, ulong address)
    {
        bool added = false;
        bool resumed = false;
        lock (_trustGate)
        {
            TrustedPeerEntry? entry = FindTrustedLocked(name, address, strict: false);
            if (entry == null)
            {
                _trustedPeers.Add(new TrustedPeerEntry(name, address, true, DateTime.UtcNow));
                added = true;
            }
            else
            {
                resumed = !entry.AutoLink;
                // BLE の切り詰め名より完全な PC 名を優先して保持する。
                if (name.Length > entry.Name.Length)
                {
                    entry.Name = name;
                }

                if (address != 0)
                {
                    entry.Address = address;
                }

                entry.AutoLink = true;
                entry.LastLinkedUtc = DateTime.UtcNow;
            }

            _autoLinkAttempts.Remove(name);
            SaveTrustedPeersLocked();
        }

        if (added)
        {
            ReportDiagnostic($"[ OK ] TRUST {name} saved (auto-link enabled{(address != 0 ? ", " + FormatBluetoothAddress(address) : "")})");
        }
        else if (resumed)
        {
            ReportDiagnostic($"[ OK ] TRUST {name} auto-link resumed");
        }
    }

    /// <summary>この相手への自動リンク / 自動承認を一時停止する (信頼済みでない相手には何もしない)。</summary>
    private void SuspendAutoLink(string name, ulong address, string reason)
    {
        bool changed = false;
        lock (_trustGate)
        {
            TrustedPeerEntry? entry = FindTrustedLocked(name, address, strict: false);
            if (entry != null && entry.AutoLink)
            {
                entry.AutoLink = false;
                changed = true;
                SaveTrustedPeersLocked();
            }
        }

        if (changed)
        {
            ReportDiagnostic($"[ INFO ] TRUST {name} auto-link paused ({reason}); press [ 接続 ] to resume");
        }
    }

    /// <summary>手動の [ 接続 ] で一時停止を解除する。</summary>
    private void ResumeAutoLink(string name, ulong address)
    {
        bool changed = false;
        lock (_trustGate)
        {
            _autoLinkAttempts.Remove(name);
            TrustedPeerEntry? entry = FindTrustedLocked(name, address, strict: false);
            if (entry != null && !entry.AutoLink)
            {
                entry.AutoLink = true;
                changed = true;
                SaveTrustedPeersLocked();
            }
        }

        if (changed)
        {
            ReportDiagnostic($"[ OK ] TRUST {name} auto-link resumed");
        }
    }

    /// <summary>信頼済み (自動リンク有効) の相手からの接続要求なら承認バーを出さずに即承認する。承認した場合 true。</summary>
    private bool TryAutoApprove(P2PApprovalRequest request, string name, ulong address)
    {
        bool trusted;
        lock (_trustGate)
        {
            TrustedPeerEntry? entry = FindTrustedLocked(name, address);
            trusted = entry != null && entry.AutoLink;
        }

        if (!trusted)
        {
            return false;
        }

        request.Accept();
        ReportDiagnostic($"[ OK ] LINK auto-approved trusted peer {name}");
        return true;
    }

    // ==================================================================
    // 発見イベント: RFCOMM エンドポイントのウォームアップと自動リンク
    // ==================================================================

    /// <summary>ピアを発見 / 更新した時に呼ぶ (BLE / UDP / ペアリング済み一覧)。</summary>
    private void OnPeerSeen(PeerInfo peer)
    {
        if ((peer.Sources & PeerSource.Ble) != 0)
        {
            // UDP 探索が無い構成では、BLE のピアが居る間だけタイムアウト確認を動かす。
            ArmPruneTimer();
        }

        if (peer.BluetoothAddress != 0)
        {
            // ペアリング済み一覧だけで見えている PC は近くにいるとは限らないため、電波を使わない Cached 解決に留める。
            WarmUpRfcommEndpoint(peer.BluetoothAddress, allowUncached: (peer.Sources & PeerSource.Ble) != 0);
        }

        TryAutoLink(peer);
    }

    /// <summary>RFCOMM の準備ができた時点で、既に一覧にいるピアのエンドポイントを解決し、自動リンクを評価する。</summary>
    private void WarmUpKnownPeers()
    {
        PeerInfo[] peers = GetPeers();
        for (int i = 0; i < peers.Length; i++)
        {
            OnPeerSeen(peers[i]);
        }
    }

    /// <summary>Idle に戻った時、近くにいる信頼済みピアへの自動リンクを評価する。</summary>
    private void TryAutoLinkKnownPeers()
    {
        PeerInfo[] peers = GetPeers();
        for (int i = 0; i < peers.Length; i++)
        {
            if (TryAutoLink(peers[i]))
            {
                return;
            }
        }
    }

    /// <summary>
    /// 信頼済み (自動リンク有効) のピアを BLE / UDP で発見し、自分も相手も未接続 (IDLE) なら自動で接続要求を出す (AUTO_CONNECT)。
    /// 相手側でも自動承認されるため、ボタン操作なしで LINKED になる。双方が同時に要求した場合は既存の同時要求の規則で片方が承認側へ回る。
    /// </summary>
    private bool TryAutoLink(PeerInfo peer)
    {
        // 接続は Bluetooth RFCOMM だけで行うため、相手の Public Bluetooth アドレスが分かっている時だけ自動接続する。
        if (!_started || _disposed || _autoLinkPaused || Volatile.Read(ref _systemSuspended) != 0 ||
            !_rfcommClientReady ||
            peer.BluetoothAddress == 0 ||
            (peer.Sources & (PeerSource.Ble | PeerSource.Udp)) == 0 ||
            peer.Status != (byte)P2PConnectionState.Idle)
        {
            return false;
        }

        lock (_sessionGate)
        {
            if (_session != null)
            {
                return false;
            }
        }

        DateTime now = DateTime.UtcNow;
        lock (_trustGate)
        {
            TrustedPeerEntry? entry = FindTrustedLocked(peer.MachineName, peer.BluetoothAddress);
            if (entry == null ||
                !entry.AutoLink ||
                (_autoLinkAttempts.TryGetValue(peer.MachineName, out DateTime last) && now - last < AutoLinkRetryInterval))
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _autoLinkPending, 1, 0) != 0)
            {
                return false;
            }

            _autoLinkAttempts[peer.MachineName] = now;
        }

        Observe(Task.Run(() => RunAutoLinkAsync(peer), CancellationToken.None));
        return true;
    }

    private async Task RunAutoLinkAsync(PeerInfo peer)
    {
        try
        {
            await RequestConnectionCoreAsync(peer, automatic: true, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _autoLinkPending, 0);
        }
    }

    /// <summary>信頼済みピアの内部表現 (_trustGate で保護)。</summary>
    private sealed class TrustedPeerEntry
    {
        public TrustedPeerEntry(string name, ulong address, bool autoLink, DateTime lastLinkedUtc)
        {
            Name = name;
            Address = address;
            AutoLink = autoLink;
            LastLinkedUtc = lastLinkedUtc;
        }

        public string Name { get; set; }
        public ulong Address { get; set; }
        public bool AutoLink { get; set; }
        public DateTime LastLinkedUtc { get; set; }
    }
}

/// <summary>trusted_peers.json のルート。</summary>
internal sealed class TrustedPeersFile
{
    public List<TrustedPeerRecord> Peers { get; set; } = new();
}

/// <summary>trusted_peers.json の 1 件 (Bluetooth アドレスは 12 桁 16 進、不明なら空)。</summary>
internal sealed class TrustedPeerRecord
{
    public string? Name { get; set; }
    public string? BluetoothAddress { get; set; }
    public bool AutoLink { get; set; } = true;
    public DateTime LastLinkedUtc { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(TrustedPeersFile))]
internal sealed partial class TrustedPeersJsonContext : JsonSerializerContext
{
}
