using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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
    private static readonly byte[] s_connectProofPrefix = Encoding.ASCII.GetBytes("1210M14R10-CONNECT-V1:");
    private static readonly byte[] s_approveProofPrefix = Encoding.ASCII.GetBytes("1210M14R10-APPROVE-V1:");

    private readonly object _trustGate = new();
    private readonly List<TrustedPeerEntry> _trustedPeers = new();
    private readonly Dictionary<string, DateTime> _autoLinkAttempts = new(StringComparer.OrdinalIgnoreCase);
    private string _encryptedLocalIdentityKey = "";
    private string _localIdentityPublicKeyBase64 = "";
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
            TrustedPeersFile? file;
            // SaveTrustedPeersLocked の File.Move(overwrite: true) が失敗しないよう、読み込み直後にストリームを閉じる
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                file = JsonSerializer.Deserialize(stream, TrustedPeersJsonContext.Default.TrustedPeersFile);
            }

            int count = 0;
            lock (_trustGate)
            {
                _trustedPeers.Clear();
                if (!string.IsNullOrWhiteSpace(file?.EncryptedLocalIdentityKey))
                {
                    TryRestoreLocalIdentityLocked(file.EncryptedLocalIdentityKey);
                }

                bool needSaveIdentity = string.IsNullOrEmpty(_localIdentityPublicKeyBase64);
                EnsureLocalIdentityLocked(saveIfCreated: false);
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

                        string? authHash = NormalizeAuthTokenHash(record.AuthTokenHash);
                        _trustedPeers.Add(new TrustedPeerEntry(name, address, record.AutoLink, record.LastLinkedUtc, authHash));
                    }
                }

                if (needSaveIdentity)
                {
                    // 全ピアを読み終えてからローカル秘密鍵と一緒に書き戻す
                    SaveTrustedPeersLocked();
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
        EnsureLocalIdentityLocked(saveIfCreated: false);
        var file = new TrustedPeersFile
        {
            EncryptedLocalIdentityKey = _encryptedLocalIdentityKey,
            Peers = new List<TrustedPeerRecord>(_trustedPeers.Count),
        };
        foreach (TrustedPeerEntry entry in _trustedPeers)
        {
            file.Peers.Add(new TrustedPeerRecord
            {
                Name = entry.Name,
                BluetoothAddress = entry.Address != 0 ? entry.Address.ToString("X12", CultureInfo.InvariantCulture) : "",
                AutoLink = entry.AutoLink,
                LastLinkedUtc = entry.LastLinkedUtc,
                AuthTokenHash = entry.AuthTokenHash,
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
    internal void RecordTrustedPeer(string name, ulong address, string? authTokenHash = null)
    {
        string? normalizedHash = NormalizeAuthTokenHash(authTokenHash);
        bool added = false;
        bool resumed = false;
        lock (_trustGate)
        {
            TrustedPeerEntry? entry = FindTrustedLocked(name, address, strict: false);
            if (entry == null)
            {
                _trustedPeers.Add(new TrustedPeerEntry(name, address, true, DateTime.UtcNow, normalizedHash));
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

                if (!string.IsNullOrEmpty(normalizedHash))
                {
                    entry.AuthTokenHash = normalizedHash;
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

    /// <summary>
    /// 信頼済み (自動リンク有効) の相手からの接続要求なら承認バーを出さずに即承認する。承認した場合 true。
    /// 保存済みエントリに長期認証トークンハッシュ (auth_token_hash) が紐付いている場合、相手の ECDSA 署名検証に通過して
    /// 同一ハッシュが確認できた時だけ自動承認する (Bluetooth MAC + PC 名偽装による自動承認バイパスを防止)。
    /// </summary>
    internal bool TryAutoApprove(P2PApprovalRequest request, string name, ulong address, string? verifiedPeerAuthHash = null)
    {
        bool trusted = false;
        bool spoofSuspected = false;
        string? normalizedIncoming = NormalizeAuthTokenHash(verifiedPeerAuthHash);
        lock (_trustGate)
        {
            TrustedPeerEntry? entry = FindTrustedLocked(name, address);
            if (entry != null && entry.AutoLink)
            {
                if (!string.IsNullOrEmpty(entry.AuthTokenHash))
                {
                    if (!string.IsNullOrEmpty(normalizedIncoming) && AuthTokenHashesEqual(entry.AuthTokenHash, normalizedIncoming))
                    {
                        trusted = true;
                    }
                    else
                    {
                        spoofSuspected = true;
                    }
                }
                else
                {
                    trusted = true;
                }
            }
        }

        if (spoofSuspected)
        {
            ReportDiagnostic($"[ WARN ] TRUST auto-approve blocked for {name}: peer auth_token_hash mismatch or missing proof (manual SAS verification required)");
            return false;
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
    // 長期識別鍵 (ECDSA P-256 + DPAPI) と署名証明
    // ==================================================================

    private void TryRestoreLocalIdentityLocked(string encryptedPkcs8)
    {
        string pkcs8Base64 = DpapiSecretProtector.UnprotectString(encryptedPkcs8);
        if (string.IsNullOrEmpty(pkcs8Base64))
        {
            return;
        }

        byte[]? pkcs8 = null;
        try
        {
            pkcs8 = Convert.FromBase64String(pkcs8Base64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(pkcs8, out _);
            if (ecdsa.KeySize != 256)
            {
                return;
            }

            _encryptedLocalIdentityKey = encryptedPkcs8;
            _localIdentityPublicKeyBase64 = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            _encryptedLocalIdentityKey = "";
            _localIdentityPublicKeyBase64 = "";
        }
        finally
        {
            if (pkcs8 != null)
            {
                CryptographicOperations.ZeroMemory(pkcs8);
            }
        }
    }

    private void EnsureLocalIdentityLocked(bool saveIfCreated)
    {
        if (!string.IsNullOrEmpty(_localIdentityPublicKeyBase64) && !string.IsNullOrEmpty(_encryptedLocalIdentityKey))
        {
            return;
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] pkcs8 = ecdsa.ExportPkcs8PrivateKey();
        try
        {
            string plainBase64 = Convert.ToBase64String(pkcs8);
            _encryptedLocalIdentityKey = DpapiSecretProtector.ProtectString(plainBase64);
            _localIdentityPublicKeyBase64 = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }

        if (saveIfCreated && !string.IsNullOrEmpty(_dataDirectory) && Directory.Exists(_dataDirectory))
        {
            SaveTrustedPeersLocked();
        }
    }

    internal (string PublicKeyBase64, string SignatureBase64) CreateConnectIdentityProof(string keyExchangeLine)
    {
        return SignIdentityPayload(s_connectProofPrefix, keyExchangeLine);
    }

    internal (string PublicKeyBase64, string SignatureBase64) CreateApproveIdentityProof(string initiatorHello, string responderHello)
    {
        return SignIdentityPayload(s_approveProofPrefix, initiatorHello + "|" + responderHello);
    }

    private (string PublicKeyBase64, string SignatureBase64) SignIdentityPayload(byte[] domainPrefix, string payload)
    {
        string encryptedKey;
        string pubBase64;
        lock (_trustGate)
        {
            EnsureLocalIdentityLocked(saveIfCreated: false);
            encryptedKey = _encryptedLocalIdentityKey;
            pubBase64 = _localIdentityPublicKeyBase64;
        }

        string pkcs8Base64 = DpapiSecretProtector.UnprotectString(encryptedKey);
        if (string.IsNullOrEmpty(pkcs8Base64))
        {
            return ("", "");
        }

        byte[] pkcs8 = Convert.FromBase64String(pkcs8Base64);
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(pkcs8, out _);
            byte[] data = BuildSignedBytes(domainPrefix, payload);
            byte[] sig = ecdsa.SignData(data, HashAlgorithmName.SHA256);
            return (pubBase64, Convert.ToBase64String(sig));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    internal static bool VerifyConnectIdentityProof(string? publicKeyBase64, string? signatureBase64, string? keyExchangeLine, out string verifiedKeyHash)
    {
        return VerifyIdentityPayload(s_connectProofPrefix, keyExchangeLine, publicKeyBase64, signatureBase64, out verifiedKeyHash);
    }

    internal static bool VerifyApproveIdentityProof(string? publicKeyBase64, string? signatureBase64, string initiatorHello, string responderHello, out string verifiedKeyHash)
    {
        return VerifyIdentityPayload(s_approveProofPrefix, initiatorHello + "|" + responderHello, publicKeyBase64, signatureBase64, out verifiedKeyHash);
    }

    private static bool VerifyIdentityPayload(byte[] domainPrefix, string? payload, string? publicKeyBase64, string? signatureBase64, out string verifiedKeyHash)
    {
        verifiedKeyHash = "";
        if (string.IsNullOrEmpty(payload) || string.IsNullOrEmpty(publicKeyBase64) || string.IsNullOrEmpty(signatureBase64))
        {
            return false;
        }

        try
        {
            byte[] spki = Convert.FromBase64String(publicKeyBase64);
            byte[] sig = Convert.FromBase64String(signatureBase64);
            if (spki.Length is <= 0 or > 512 || sig.Length is <= 0 or > 256)
            {
                return false;
            }

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
            if (ecdsa.KeySize != 256)
            {
                return false;
            }

            byte[] data = BuildSignedBytes(domainPrefix, payload);
            if (!ecdsa.VerifyData(data, sig, HashAlgorithmName.SHA256))
            {
                return false;
            }

            verifiedKeyHash = Convert.ToHexString(SHA256.HashData(spki));
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    private static byte[] BuildSignedBytes(byte[] domainPrefix, string payload)
    {
        byte[] body = Encoding.UTF8.GetBytes(payload);
        byte[] combined = new byte[domainPrefix.Length + body.Length];
        domainPrefix.CopyTo(combined, 0);
        body.CopyTo(combined, domainPrefix.Length);
        return combined;
    }

    private static string? NormalizeAuthTokenHash(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return null;
        }

        string trimmed = hash.Trim();
        return trimmed.Length == 64 && P2PWireProtocol.IsHex(trimmed) ? trimmed.ToUpperInvariant() : null;
    }

    private static bool AuthTokenHashesEqual(string aHex, string bHex)
    {
        if (aHex.Length != 64 || bHex.Length != 64)
        {
            return false;
        }

        byte[] a = Convert.FromHexString(aHex);
        byte[] b = Convert.FromHexString(bHex);
        return CryptographicOperations.FixedTimeEquals(a, b);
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
        public TrustedPeerEntry(string name, ulong address, bool autoLink, DateTime lastLinkedUtc, string? authTokenHash = null)
        {
            Name = name;
            Address = address;
            AutoLink = autoLink;
            LastLinkedUtc = lastLinkedUtc;
            AuthTokenHash = authTokenHash;
        }

        public string Name { get; set; }
        public ulong Address { get; set; }
        public bool AutoLink { get; set; }
        public DateTime LastLinkedUtc { get; set; }
        public string? AuthTokenHash { get; set; }
    }
}

/// <summary>trusted_peers.json のルート。</summary>
internal sealed class TrustedPeersFile
{
    public string? EncryptedLocalIdentityKey { get; set; }
    public List<TrustedPeerRecord> Peers { get; set; } = new();
}

/// <summary>trusted_peers.json の 1 件 (Bluetooth アドレスは 12 桁 16 進、不明なら空)。</summary>
internal sealed class TrustedPeerRecord
{
    public string? Name { get; set; }
    public string? BluetoothAddress { get; set; }
    public bool AutoLink { get; set; } = true;
    public DateTime LastLinkedUtc { get; set; }
    public string? AuthTokenHash { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(TrustedPeersFile))]
internal sealed partial class TrustedPeersJsonContext : JsonSerializerContext
{
}
