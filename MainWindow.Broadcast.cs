using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;

namespace _1210M14R10;

/// <summary>
/// ブロードキャスト送信 (複数台への一括順次送信) モード (仕様書 5.7、1.2.2、2026-10-29 ユーザー指示)。
/// - network.broadcast_mode_enabled (既定 false) が true の間だけ有効。false の時は従来の 1 対 1 通信と自動リンクをそのまま使う。
/// - Bluetooth RFCOMM と Wi-Fi Direct は複数台と同時にセッションを張るとドライバが競合するため、P2PNetworkEngine の単一セッションは変えず、
///   選んだ相手へ 1 台ずつ「接続 -&gt; 送信 -&gt; 切断」を順番に行う (オーケストレーション)。Wi-Fi Direct を解放した後の落ち着き時間は
///   エンジンの既存の仕組み (次の昇格の前に待つ) がそのまま守る。
/// - 信頼済みピアへの自動リンクはモードの間だけ止める (1 台へ勝手に固定接続しない)。信頼済みピアからの自動承認は変えない。
/// - PEERS 一覧 / クイックピア接続リストの各行のボタンで送信対象を選ぶ。1 台も選んでいなければ、発見済みのすべての PC へ送る。
/// - [ 切断 ] で残りの相手への送信を取り消す。周期処理は行わず、各段階は前の段階の完了を await して進める。
/// </summary>
public partial class MainWindow
{
    // 送信対象に選んだ PC 名 (大文字小文字を区別しない)。圏外になっても選択は残し、送信時は発見済みのものだけを対象にする。
    private readonly HashSet<string> _broadcastTargets = new(StringComparer.OrdinalIgnoreCase);
    private bool _broadcastMode;
    // 一括送信の実行中だけ存在する ([ 切断 ] で取り消す)。
    private CancellationTokenSource? _broadcastCts;
    private int _broadcastIndex;
    private int _broadcastTotal;
    private string? _broadcastPeer;

    private bool IsBroadcastRunning => _broadcastCts != null;

    /// <summary>起動時 (P2P エンジンの開始前) に呼ぶ: 設定の値を反映し、自動リンクを止めるかを決める。</summary>
    private void InitializeBroadcastMode()
    {
        _broadcastMode = _settings.Network.BroadcastModeEnabled;
        _p2p.AutoLinkPaused = _broadcastMode;
        if (_broadcastMode)
        {
            AppendEvent("[ INFO ] BROADCAST mode on: select target peers in PEERS, then THROW / [ 送信 ] (auto-link paused)");
        }
    }

    /// <summary>設定画面の [ 保存 ] で ON / OFF を切り替えた: 再起動なしで表示と自動リンクに反映する。OFF にしたら実行中の一括送信を取り消す。</summary>
    private void ApplyBroadcastMode(bool enabled)
    {
        if (_broadcastMode == enabled)
        {
            return;
        }

        _broadcastMode = enabled;
        _p2p.AutoLinkPaused = enabled;
        if (!enabled)
        {
            CancelBroadcast();
        }

        AppendEvent(enabled
            ? "[ INFO ] BROADCAST mode on: select target peers in PEERS, then THROW / [ 送信 ] (auto-link paused)"
            : "[ INFO ] BROADCAST mode off: one-to-one link and auto-link restored");
        RefreshBroadcastVisuals();
    }

    /// <summary>実行中の一括送信を取り消す (残りの相手へは接続しない)。実行中でなければ何もしない。</summary>
    private void CancelBroadcast()
    {
        CancellationTokenSource? cts = _broadcastCts;
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 取り消しと同時に終わった。
        }
    }

    /// <summary>PEERS 一覧の行のボタン (ブロードキャスト モード): 送信対象の選択を切り替える。一括送信の実行中は変えない。</summary>
    private void ToggleBroadcastTarget(string name)
    {
        if (IsBroadcastRunning)
        {
            return;
        }

        if (!_broadcastTargets.Remove(name))
        {
            _broadcastTargets.Add(name);
        }

        RefreshBroadcastVisuals();
    }

    /// <summary>選んだ PC のうち発見済みのもの (1 台も選んでいなければ発見済みのすべて) を一覧の順で返す。</summary>
    private List<PeerInfo> ResolveBroadcastTargets()
    {
        bool all = !HasSelectedBroadcastTargetInRange();
        var targets = new List<PeerInfo>(_peers.Count);
        for (int i = 0; i < _peers.Count; i++)
        {
            if (all || _broadcastTargets.Contains(_peers[i].MachineName))
            {
                targets.Add(_peers[i]);
            }
        }

        return targets;
    }

    /// <summary>発見済みの PC の中に、送信対象として選んだものが 1 台でもあるか。</summary>
    private bool HasSelectedBroadcastTargetInRange()
    {
        for (int i = 0; i < _peers.Count; i++)
        {
            if (_broadcastTargets.Contains(_peers[i].MachineName))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>送信対象の台数 (選択が無ければ発見済みの台数)。</summary>
    private int CountBroadcastTargets()
    {
        if (!HasSelectedBroadcastTargetInRange())
        {
            return _peers.Count;
        }

        int count = 0;
        for (int i = 0; i < _peers.Count; i++)
        {
            if (_broadcastTargets.Contains(_peers[i].MachineName))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// NETWORK の大見出しに出す文言。一括送信中は進捗、待機中 (未接続) は対象の台数。
    /// ブロードキャスト モードでない時と、モード中でも 1 対 1 のセッション (相手からの接続等) がある時は null (通常の表示)。
    /// </summary>
    private string? FormatBroadcastBanner()
    {
        if (!_broadcastMode)
        {
            return null;
        }

        if (IsBroadcastRunning)
        {
            return "● 一括送信中 (" + _broadcastIndex.ToString(CultureInfo.InvariantCulture) + "/" + _broadcastTotal.ToString(CultureInfo.InvariantCulture) +
                   " 台目: " + (_broadcastPeer ?? "-") + ")";
        }

        if (_p2p.State != P2PConnectionState.Idle)
        {
            return null;
        }

        return "● ブロードキャスト待機 (対象 " + CountBroadcastTargets().ToString(CultureInfo.InvariantCulture) + " 台" +
               (HasSelectedBroadcastTargetInRange() ? ")" : " / 未選択: 発見済みすべて)");
    }

    /// <summary>カプセルの接続チップ / 3 連リングの通信欄に出す短い文言 (FormatBroadcastBanner と同じ条件で null)。</summary>
    private string? FormatBroadcastShort()
    {
        if (!_broadcastMode)
        {
            return null;
        }

        if (IsBroadcastRunning)
        {
            return "一括 " + _broadcastIndex.ToString(CultureInfo.InvariantCulture) + "/" + _broadcastTotal.ToString(CultureInfo.InvariantCulture) +
                   ": " + (_broadcastPeer ?? "-");
        }

        return _p2p.State == P2PConnectionState.Idle
            ? "一括待機 (" + CountBroadcastTargets().ToString(CultureInfo.InvariantCulture) + "台)"
            : null;
    }

    /// <summary>大見出しの色のリソース キー: 一括送信中は接続状態 (接続完了 = ネオンライム、それ以外 = アンバー)、待機中は明るいアクセント。</summary>
    private string GetBroadcastBannerKey(P2PConnectionState state)
    {
        if (IsBroadcastRunning)
        {
            return state == P2PConnectionState.Connected ? "BrushLinked" : "BrushLinkPending";
        }

        return "BrushAccentBright";
    }

    /// <summary>ブロードキャストの状態が変わった時だけ呼ぶ: 大見出し / PEERS の行 / リング / カプセル / [ 切断 ] を更新する。</summary>
    private void RefreshBroadcastVisuals()
    {
        P2PConnectionState state = _p2p.State;
        ApplyLinkVisuals(state, _p2p.SessionPeerName);
        DisconnectButton.IsEnabled = state != P2PConnectionState.Idle || IsBroadcastRunning;
        RefreshPeerRows();
        UpdateHudLink();
        UpdateCapsule();
    }

    /// <summary>
    /// ブロードキャスト モードの THROW / [ 送信 ]: 装填中の項目を、送信対象の PC へ 1 台ずつ順番に送る。
    /// 既にどれかの対象と接続していれば、その相手から送る。接続できない / 拒否された相手は記録して次へ進む。
    /// 1 台ごとに送信後 (失敗時も) 切断してから次へ進み、同時に 2 台以上とはセッションを張らない。
    /// </summary>
    private async Task BroadcastDeckAsync(string trigger, string path, string[] items, bool isFolder)
    {
        if (_throwSending || IsBroadcastRunning)
        {
            return;
        }

        List<PeerInfo> targets = ResolveBroadcastTargets();
        if (targets.Count == 0)
        {
            AppendEvent("[ WARN ] BROADCAST (" + trigger + ") no target peer in range");
            StatusBarText.Text = "[ WARN ] Broadcast: no target PC in range";
            return;
        }

        // 既に接続している相手が対象に含まれていれば、接続し直さずに最初に送る。
        if (_p2p.State == P2PConnectionState.Connected && _p2p.SessionPeerName is string current)
        {
            for (int i = 1; i < targets.Count; i++)
            {
                if (P2PNetworkEngine.IsSamePeerName(current, targets[i].MachineName))
                {
                    (targets[0], targets[i]) = (targets[i], targets[0]);
                    break;
                }
            }
        }

        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        _broadcastCts = cts;
        _broadcastTotal = targets.Count;
        _broadcastIndex = 0;
        _broadcastPeer = null;
        _throwSending = true;
        _throwDone = false;
        _throwFailed = false;
        _throwProgress = 0.0;
        AppendEvent("[ INFO ] BROADCAST (" + trigger + ") start: " + targets.Count.ToString(CultureInfo.InvariantCulture) + " peer(s), " + DeckNameText.Text);
        RefreshBroadcastVisuals();
        UpdateDeckStatus();
        UpdateHudThrow();

        int sent = 0;
        bool canceled = false;
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                _broadcastIndex = i + 1;
                _broadcastPeer = targets[i].MachineName;
                _throwProgress = 0.0;
                RefreshBroadcastVisuals();
                UpdateHudThrow();
                if (await BroadcastToPeerAsync(targets[i], path, items, isFolder, token))
                {
                    sent++;
                }
            }
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (ObjectDisposedException)
        {
            // ウィンドウ終了中 (エンジンが破棄された)。
            return;
        }
        finally
        {
            _throwSending = false;
            _broadcastCts = null;
            _broadcastPeer = null;
            cts.Dispose();
        }

        string count = sent.ToString(CultureInfo.InvariantCulture) + "/" + targets.Count.ToString(CultureInfo.InvariantCulture);
        if (canceled)
        {
            AppendEvent("[ WARN ] BROADCAST canceled: sent " + count + " peers");
            StatusBarText.Text = "[ WARN ] Broadcast canceled  -  sent to " + count + " PCs";
        }
        else
        {
            AppendEvent((sent == targets.Count ? "[ OK ] BROADCAST SENT " : "[ WARN ] BROADCAST SENT ") + count + " peers");
            StatusBarText.Text = (sent == targets.Count ? "[ OK ] Broadcast sent to " : "[ WARN ] Broadcast sent to ") + count + " PCs";
        }

        _throwDone = !canceled && sent == targets.Count;
        _throwFailed = !_throwDone;
        _throwProgress = _throwDone ? 1.0 : 0.0;
        RefreshBroadcastVisuals();
        UpdateDeckStatus();
        UpdateHudThrow();
    }

    /// <summary>
    /// 1 台分: 別の相手とのセッションが残っていれば閉じ、この相手へ接続を要求し (信頼済みなら相手側で自動承認)、送信して切断する。
    /// 送れたら true。接続できない / 拒否 / 送信失敗は false (一括送信は止めずに次へ)。取り消されたら切断してから OperationCanceledException を投げる。
    /// </summary>
    private async Task<bool> BroadcastToPeerAsync(PeerInfo peer, string path, string[] items, bool isFolder, CancellationToken token)
    {
        string name = peer.MachineName;
        try
        {
            if (!IsLinkedTo(name) && _p2p.State != P2PConnectionState.Idle)
            {
                // 別の相手との接続 / 要求中 / 相手からの接続が残っている: 閉じてから要求する (単一セッションのため)。
                await _p2p.DisconnectAsync();
            }

            if (!IsLinkedTo(name))
            {
                bool linked = await _p2p.RequestConnectionAsync(peer, token);
                token.ThrowIfCancellationRequested();
                if (!linked || !IsLinkedTo(name))
                {
                    AppendEvent("[ WARN ] BROADCAST skipped " + name + " (connection failed/rejected)");
                    await _p2p.DisconnectAsync();
                    return false;
                }
            }

            bool sent = items.Length > 1
                ? await _p2p.SendBundleAsync(items, token)
                : isFolder ? await _p2p.SendFolderAsync(path, token) : await _p2p.SendFileAsync(path, token);
            token.ThrowIfCancellationRequested();
            AppendEvent(sent
                ? "[ OK ] BROADCAST sent to " + name + " (" + _broadcastIndex.ToString(CultureInfo.InvariantCulture) + "/" + _broadcastTotal.ToString(CultureInfo.InvariantCulture) + ")"
                : "[ WARN ] BROADCAST send failed: " + name);
            // 次の相手へ進む前にセッションを閉じる (Wi-Fi Direct の解放後の落ち着き時間は、次の昇格の前にエンジンが待つ)。
            await _p2p.DisconnectAsync();
            return sent;
        }
        catch (OperationCanceledException)
        {
            await _p2p.DisconnectAsync();
            throw;
        }
    }

    /// <summary>この PC 名の相手と接続完了 (LINKED) の状態か。</summary>
    private bool IsLinkedTo(string name)
    {
        return _p2p.State == P2PConnectionState.Connected &&
               _p2p.SessionPeerName is string session &&
               P2PNetworkEngine.IsSamePeerName(session, name);
    }

    /// <summary>終了時: 実行中の一括送信を取り消す。</summary>
    private void DisposeBroadcast()
    {
        CancelBroadcast();
    }
}
