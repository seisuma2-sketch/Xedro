using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;

namespace _1210M14R10;

/// <summary>
/// P2P による新しい版の配布の画面側 (AppUpdater.Peer.cs)。
/// - 設定画面の [ この版を相手へ送る ]: この PC の完全パッケージを、接続中の相手へ通常のファイルとして送る。
/// - 相手から完全パッケージが届いたら (相手のアプリが開いたままでも) 受け渡し用フォルダへ移し、タイトルバーに [ 更新 vX (受信) ] を出す。
///   適用は押した時だけ (終了時の自動適用はしない)。インターネットに出られない相手でも更新できる。
/// </summary>
public partial class MainWindow
{
    private bool _peerUpdateApplying;

    /// <summary>起動時: 前回受け取って未適用の版が受け渡し用フォルダに残っていれば、[ 更新 vX (受信) ] を出し直す。</summary>
    private async Task RestorePeerUpdateAsync(AppUpdater updater)
    {
        PeerPackageResult result;
        try
        {
            result = await Task.Run(updater.RestorePeerPackage).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendEvent("[ WARN ] UPDATE received package could not be read (" + ex.Message + ")");
            return;
        }

        if (result.Accepted && result.Version != null)
        {
            AppendEvent("[ INFO ] UPDATE v" + result.Version + " received from a peer earlier, press [ 更新 ] to apply");
            ShowPeerUpdateButton(result.Version);
        }
    }

    /// <summary>
    /// 受信したファイルが完全パッケージ (-full.nupkg) なら、更新として受け入れを試みて true を返す (受信カードは出さない)。
    /// それ以外 / インストール版でない時は false (通常の受信ファイルとして扱う)。
    /// </summary>
    private bool TryHandleReceivedUpdatePackage(FileReceivedEventArgs args)
    {
        AppUpdater? updater = _updater;
        if (updater == null || !AppPaths.IsVelopackLayout || !AppUpdater.LooksLikeFullPackage(args.FilePath))
        {
            return false;
        }

        _ = StagePeerUpdateAsync(updater, args);
        return true;
    }

    private async Task StagePeerUpdateAsync(AppUpdater updater, FileReceivedEventArgs args)
    {
        StatusBarText.Text = "[ WAIT ] 受け取った更新パッケージを確認しています: " + Path.GetFileName(args.FilePath);
        PeerPackageResult result;
        try
        {
            result = await Task.Run(() => updater.StagePeerPackageAsync(args.FilePath, args.PeerName, System.Threading.CancellationToken.None)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            result = new PeerPackageResult(false, null, ex.Message);
        }

        if (!result.Accepted)
        {
            AppendEvent("[ WARN ] UPDATE package from " + args.PeerName + " not used (" + result.Detail + "), kept as " + args.FilePath);
            StatusBarText.Text = "[ WARN ] 受け取った更新パッケージは使えません (" + result.Detail + ")。ファイルは " + ReceivedFolderLabel + " に残しました";
            return;
        }

        AppendEvent("[ OK ] UPDATE v" + result.Version + " received from " + args.PeerName + ", press [ 更新 v" + result.Version + " (受信) ] to apply");
        StatusBarText.Text = "[ OK ] " + args.PeerName + " から v" + result.Version + " を受け取りました。タイトルバーの [ 更新 v" + result.Version + " (受信) ] で再起動して適用します";
        ShowPeerUpdateButton(result.Version!);
    }

    /// <summary>SHA-256 の 64 桁を 8 桁ごとに空白で区切り、32 桁で改行して読みやすくする (比較しやすいよう全桁を出す)。</summary>
    private static string FormatSha256(string? sha256)
    {
        if (string.IsNullOrEmpty(sha256))
        {
            return "(不明)";
        }

        var builder = new System.Text.StringBuilder(sha256.Length + 16);
        for (int i = 0; i < sha256.Length; i++)
        {
            if (i > 0 && i % 32 == 0)
            {
                builder.Append('\n');
            }
            else if (i > 0 && i % 8 == 0)
            {
                builder.Append(' ');
            }

            builder.Append(sha256[i]);
        }

        return builder.ToString();
    }

    /// <summary>タイトルバーに [ 更新 vX (受信) ] を出す (GitHub からダウンロード済みの版があればそちらを優先して何もしない)。</summary>
    private void ShowPeerUpdateButton(string version)
    {
        if (_updater?.PendingVersion != null)
        {
            return;
        }

        UpdateButton.Content = "更新 v" + version + " (受信)";
        UpdateButton.ToolTip = "相手の PC から受け取った v" + version + " を適用して再起動する (押さなければ適用しません)";
        UpdateButton.Visibility = Visibility.Visible;
        _updateStatusText = "[ OK ] 相手から受け取った v" + version + " があります。タイトルバーの [ 更新 v" + version + " (受信) ] で適用します";
        UpdateSettingsUpdateSection();
    }

    /// <summary>[ 更新 vX (受信) ] を押した時: Velopack へ取り込み、終了後に適用・再起動する。</summary>
    private async Task ApplyPeerUpdateAsync(AppUpdater updater)
    {
        if (_peerUpdateApplying)
        {
            return;
        }

        if (_receiving || _updateCheckRunning)
        {
            AppendEvent("[ WARN ] UPDATE postponed: " + (_receiving ? "receiving a file" : "an update check is running") + ", press [ 更新 ] again after it finishes");
            return;
        }

        // P2P で受け取った更新パッケージは署名で検証できないため、送信元と SHA-256 (先頭 12 桁) を見せて、利用者が確認した時だけ適用する
        // (2026-11-09 セキュリティ修正)。
        string message =
            "この更新パッケージは P2P 通信で受信したものです。信頼できる PC から送信されたことを確認して適用してください。\n\n" +
            "版: v" + (updater.PeerPendingVersion ?? "?") + "\n" +
            "送信元: " + (updater.PeerPendingSource ?? "(不明)") + "\n" +
            "受け入れた根拠: " + (updater.PeerPendingTrust ?? "(不明)") + "\n" +
            "SHA-256 (全 64 桁):\n" + FormatSha256(updater.PeerPendingSha256) + "\n\n" +
            "送信元の PC の packages フォルダにある同じ版のパッケージ、または GitHub Releases の公開値と SHA-256 が全桁一致するか確かめてから適用してください。\n" +
            "(この画面で Ctrl + C を押すと、表示中の内容をクリップボードへコピーできます)\n\n" +
            "適用して再起動しますか?";
        MessageBoxResult answer = MessageBox.Show(this, message, "1210M14R10 - P2P で受信した更新の確認", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            AppendEvent("[ INFO ] UPDATE v" + updater.PeerPendingVersion + " from " + (updater.PeerPendingSource ?? "a peer") + " not applied (user declined)");
            return;
        }

        AppendEvent("[ INFO ] UPDATE v" + updater.PeerPendingVersion + " from " + (updater.PeerPendingSource ?? "a peer") +
                    " confirmed by the user (SHA-256 " + (updater.PeerPendingSha256 ?? "-") + ", " + (updater.PeerPendingTrust ?? "-") + ")");
        _peerUpdateApplying = true;
        UpdateButton.IsEnabled = false;
        AppendEvent("[ WAIT ] UPDATE importing v" + updater.PeerPendingVersion + " received from a peer");
        (bool ok, string detail) result;
        try
        {
            result = await updater.ApplyPeerPackageAsync(_updateCts?.Token ?? System.Threading.CancellationToken.None).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 終了中。
            return;
        }
        finally
        {
            _peerUpdateApplying = false;
        }

        if (!result.ok)
        {
            UpdateButton.IsEnabled = true;
            AppendEvent("[ FAIL ] UPDATE received package could not be applied (" + result.detail + ")");
            if (updater.PeerPendingVersion == null)
            {
                UpdateButton.Visibility = Visibility.Collapsed;
                _updateStatusText = "[ WARN ] 受け取った版を適用できませんでした (" + result.detail + ")";
                UpdateSettingsUpdateSection();
            }

            return;
        }

        AppendEvent("[ INFO ] UPDATE applying v" + result.detail + " received from a peer, restarting");
        Close();
    }

    /// <summary>設定画面の [ この版を相手へ送る ]: この PC の完全パッケージを接続中の相手へ送る。</summary>
    private async void SettingsSendUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AppUpdater.TryGetLocalFullPackage(out string path, out string version, out string error))
        {
            SettingsUpdateText.Text = "[ WARN ] " + error;
            return;
        }

        if (_p2p.State != P2PConnectionState.Connected)
        {
            SettingsUpdateText.Text = "[ WARN ] 相手の PC と接続してから送ってください";
            return;
        }

        if (_throwSending)
        {
            SettingsUpdateText.Text = "[ WARN ] 送信中です。終わってからもう一度押してください";
            return;
        }

        string peer = _p2p.SessionPeerName ?? "相手";
        _throwSending = true;
        _throwProgress = 0.0;
        UpdateDeckStatus();
        UpdateHudThrow();
        SettingsSendUpdateButton.IsEnabled = false;
        SettingsUpdateText.Text = "[ WAIT ] v" + version + " を " + peer + " へ送っています (" + P2PNetworkEngine.FormatBytes(new FileInfo(path).Length) + ")";
        AppendEvent("[ INFO ] UPDATE sending v" + version + " package to " + peer);
        bool sent;
        try
        {
            sent = await _p2p.SendFileAsync(path);
        }
        catch (ObjectDisposedException)
        {
            // ウィンドウ終了中。
            return;
        }
        finally
        {
            _throwSending = false;
            SettingsSendUpdateButton.IsEnabled = true;
        }

        UpdateDeckStatus();
        UpdateHudThrow();
        SettingsUpdateText.Text = sent
            ? "[ OK ] v" + version + " を " + peer + " へ送りました。相手の画面の [ 更新 v" + version + " (受信) ] で適用できます (相手が v1.2.6 以降の場合。それより前の版ではファイルとして保存されるだけです)"
            : "[ FAIL ] v" + version + " を送れませんでした (詳細は EVENTS)";
        AppendEvent(sent ? "[ OK ] UPDATE v" + version + " package sent to " + peer : "[ FAIL ] UPDATE v" + version + " package not sent to " + peer);
    }
}
