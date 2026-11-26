using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Windows.Networking.Connectivity;

namespace _1210M14R10;

/// <summary>更新を確認したきっかけ (ログと失敗時の扱いを分ける)。</summary>
internal enum UpdateCheckTrigger
{
    /// <summary>起動後の 1 回。失敗した場合だけネットワーク接続時の再確認を待ち受ける。</summary>
    Startup,
    /// <summary>起動時の確認が失敗した後、ネットワークに接続した通知での 1 回だけの再確認。失敗しても再度は待ち受けない。</summary>
    NetworkRetry,
    /// <summary>設定画面の [ 更新を確認 ]。</summary>
    Manual,
}

/// <summary>
/// 自動更新の画面側 (仕様書 8.2)。確認するのは次の時だけで、周期的な確認はしない (CLAUDE.md 3章 / 5章):
/// 1. 起動後の 1 回
/// 2. 1 が失敗した場合だけ、ネットワークに接続した通知 (NetworkInformation.NetworkStatusChanged) で 1 回。
///    通知はその間だけ登録し、確認を始めたら解除する (常駐中ずっと待ち受けない。ポーリングしない)
/// 3. 設定画面の [ 更新を確認 ] を押した時
/// 確認 (版の一覧) とダウンロードは分け、確認が終わった時点で「最新です」/「新バージョン vX が見つかりました」を出し、
/// ダウンロード中は進捗 % を出す (タイトルバーと設定画面)。
/// 新しい版をダウンロードできたらタイトルバーに [ 更新 vX ] を出す。[ 更新 ] で再起動して適用し、
/// 押さなかった場合はアプリの終了時に適用する (次の起動から新しい版)。確認は同時に 1 つだけ走らせる。
/// </summary>
public partial class MainWindow
{
    private AppUpdater? _updater;
    private CancellationTokenSource? _updateCts;
    // 確認 / ダウンロードの実行中か (UI スレッドだけで読み書きする)。起動時・再確認・手動の確認を重ねない
    // (GitHub API の未認証の回数制限を連打で使い切らないためでもある)。
    private bool _updateCheckRunning;
    // 新しい版のダウンロードの進捗 (0 - 100。ダウンロードしていない間は -1)。UI スレッドだけで読み書きする。
    private int _updateDownloadPercent = -1;
    // ダウンロード中の版 (表示用)。
    private string? _updateDownloadVersion;
    // 設定画面に出す直近の確認結果 (未確認なら null)。
    private string? _updateStatusText;
    // 起動時の確認に失敗した後の、ネットワーク接続の通知の待ち受け (登録中だけ非 null。UI スレッドで読み書きする)。
    private NetworkStatusChangedEventHandler? _updateNetworkHandler;
    // 通知はスレッドプールで何度も届くため、再確認を 1 回だけ起こすための印 (0 = 未発火 / 1 = 発火済み)。
    private int _updateNetworkRetryFired;

    /// <summary>起動時の 1 回だけ更新を確認する (StartServices から呼ぶ。周期的な確認はしない)。</summary>
    private void StartUpdateCheck()
    {
        _updater = new AppUpdater(_settings.Update);
        string? installed = _updater.CurrentVersion;
        if (installed != null)
        {
            VersionText.Text = $"{_settings.Application.Name}  v{installed}  [{AppEdition.DisplayName}]";
        }

        _updateCts = new CancellationTokenSource();
        // 確認は数秒かかる (GitHub への問い合わせ + 新しい版のダウンロード)。始めたことを記録し、終わらないまま終了した場合と区別できるようにする。
        AppendEvent("[ INFO ] UPDATE checking for a new version (installed v" + (installed ?? AppVersion.Current) + ", edition " + AppEdition.DisplayName + ", channel " + AppEdition.UpdateChannel + ")");
        _ = RunUpdateCheckAsync(_updater, UpdateCheckTrigger.Startup, _updateCts.Token);
        // 前回、相手の PC から受け取って未適用の版があれば [ 更新 vX (受信) ] を出し直す (MainWindow.PeerUpdate.cs)。
        _ = RestorePeerUpdateAsync(_updater);
    }

    private async Task RunUpdateCheckAsync(AppUpdater updater, UpdateCheckTrigger trigger, CancellationToken token)
    {
        if (_updateCheckRunning)
        {
            return;
        }

        _updateCheckRunning = true;
        _updateDownloadPercent = -1;
        UpdateSettingsUpdateSection();
        AppUpdateResult result;
        try
        {
            // 1. 確認 (版の一覧の問い合わせだけ)。結果をすぐ画面に出す。
            result = await updater.CheckAsync(trigger == UpdateCheckTrigger.Manual, token).ConfigureAwait(true);
            if (result.Status == AppUpdateStatus.UpdateAvailable)
            {
                // 2. 新しい版が見つかった: 見つけたことをすぐ知らせ、進捗 % 付きでダウンロードする。
                _updateDownloadVersion = result.NewVersion;
                _updateDownloadPercent = 0;
                AppendEvent("[ OK ] UPDATE v" + (result.NewVersion ?? "?") + " found" + DescribeTrigger(trigger) + ", downloading");
                _updateStatusText = "[ INFO ] 新バージョン v" + (result.NewVersion ?? "?") + " が見つかりました。ダウンロードしています";
                UpdateSettingsUpdateSection();
                result = await updater.DownloadAsync(OnUpdateDownloadProgress, token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // 終了中。
            return;
        }
        catch (Exception ex)
        {
            // 更新の確認はアプリの動作に必須ではないため、想定外の例外も失敗として記録だけして続ける。
            result = new AppUpdateResult(AppUpdateStatus.Failed, null, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _updateCheckRunning = false;
            _updateDownloadPercent = -1;
        }

        ReportUpdateResult(updater, result, trigger);
        UpdateSettingsUpdateSection();
    }

    /// <summary>
    /// ダウンロードの進捗 (Velopack からスレッドプールで届く)。UI スレッドへ移し、% が変わった時だけ表示を書き換える
    /// (1% 刻みなので周期処理にはならない)。
    /// </summary>
    private void OnUpdateDownloadProgress(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_updateCheckRunning || _updateDownloadPercent < 0 || clamped == _updateDownloadPercent)
            {
                return;
            }

            _updateDownloadPercent = clamped;
            UpdateSettingsUpdateSection();
        }));
    }

    private static string DescribeTrigger(UpdateCheckTrigger trigger) => trigger switch
    {
        UpdateCheckTrigger.Manual => " (manual check)",
        UpdateCheckTrigger.NetworkRetry => " (network retry)",
        _ => "",
    };

    private void ReportUpdateResult(AppUpdater updater, AppUpdateResult result, UpdateCheckTrigger trigger)
    {
        string source = DescribeTrigger(trigger);

        switch (result.Status)
        {
            case AppUpdateStatus.NotInstalled:
                AppendEvent("[ INFO ] UPDATE check skipped (" + result.Detail + ")" + source);
                _updateStatusText = "[ INFO ] インストール版 (Setup.exe / Portable.zip) ではないため確認できません。新しい版は配布サイトから入手してください";
                break;
            case AppUpdateStatus.Disabled:
                AppendEvent("[ INFO ] UPDATE check disabled (" + result.Detail + ")" + source);
                _updateStatusText = "[ INFO ] 更新の確認は無効です (" + result.Detail + ")";
                break;
            case AppUpdateStatus.UpToDate:
                DisarmUpdateNetworkRetry();
                AppendEvent("[ OK ] UPDATE up to date (v" + (updater.CurrentVersion ?? "-") + ")" + source);
                _updateStatusText = "[ OK ] 最新の版です (v" + (updater.CurrentVersion ?? "-") + ")";
                break;
            case AppUpdateStatus.ReadyToApply:
                DisarmUpdateNetworkRetry();
                UpdateButton.Content = "更新 v" + result.NewVersion;
                UpdateButton.Visibility = Visibility.Visible;
                AppendEvent("[ OK ] UPDATE v" + result.NewVersion + " downloaded (" + result.Detail + ")" + source + ", press [ 更新 ] to restart, or it is applied on exit");
                _updateStatusText = "[ OK ] v" + result.NewVersion + " をダウンロードしました。タイトルバーの [ 更新 v" + result.NewVersion + " ] で再起動して適用します (押さなければ終了時に適用)";
                break;
            case AppUpdateStatus.Offline:
                // 生の例外文 (HttpRequestException: そのようなホストは不明です ...) は出さず、理由はログにだけ残す。
                // 名前解決 (DNS) の失敗は、回線ではなくこのネットワークの DNS の問題であることが多いため、対処の案内を分けて出す。
                _updateStatusText = result.Detail.Contains(AppUpdater.NameResolutionMarker, StringComparison.Ordinal)
                    ? "[ WARN ] GitHub の名前解決 (DNS) ができませんでした。このネットワークの DNS が不安定な可能性があります (Wi-Fi の DNS 設定を「自動」に戻すか、別のネットワークで [ 更新を確認 ] を押してください)"
                    : "[ WARN ] インターネットに接続されていません (Wi-Fi Direct 接続中はルーター接続が一時切断される場合があります)";
                if (trigger == UpdateCheckTrigger.Startup && ArmUpdateNetworkRetry())
                {
                    AppendEvent("[ WARN ] UPDATE offline (" + result.Detail + "), retried once when the network connects");
                }
                else
                {
                    AppendEvent("[ WARN ] UPDATE offline (" + result.Detail + ")" + source + ", retried on next start or with [ 更新を確認 ]");
                }

                break;
            default:
                _updateStatusText = "[ WARN ] 確認できませんでした (" + result.Detail + ")";
                if (trigger == UpdateCheckTrigger.Startup && ArmUpdateNetworkRetry())
                {
                    AppendEvent("[ WARN ] UPDATE check failed (" + result.Detail + "), retried once when the network connects");
                }
                else
                {
                    AppendEvent("[ WARN ] UPDATE check failed (" + result.Detail + ")" + source + ", retried on next start or with [ 更新を確認 ]");
                }

                break;
        }
    }

    // ==================================================================
    // 起動時に失敗した場合だけ: ネットワークに接続した通知で 1 回だけ確認し直す
    // ==================================================================

    /// <summary>ネットワーク接続の通知の待ち受けを始める。登録できた (または登録済み) なら true。</summary>
    private bool ArmUpdateNetworkRetry()
    {
        if (_updateNetworkHandler != null)
        {
            return true;
        }

        if (_updateCts == null)
        {
            return false;
        }

        NetworkStatusChangedEventHandler handler = OnUpdateNetworkStatusChanged;
        Volatile.Write(ref _updateNetworkRetryFired, 0);
        try
        {
            NetworkInformation.NetworkStatusChanged += handler;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            AppendEvent("[ WARN ] UPDATE network retry unavailable (" + ex.Message + ")");
            return false;
        }

        _updateNetworkHandler = handler;
        return true;
    }

    /// <summary>ネットワーク接続の通知の待ち受けをやめる (再確認を始めた時 / 確認が成功した時 / 終了時)。</summary>
    private void DisarmUpdateNetworkRetry()
    {
        NetworkStatusChangedEventHandler? handler = _updateNetworkHandler;
        if (handler == null)
        {
            return;
        }

        _updateNetworkHandler = null;
        try
        {
            NetworkInformation.NetworkStatusChanged -= handler;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            // 既に解除されている / 終了処理中。
        }
    }

    /// <summary>
    /// ネットワークの状態が変わった (スレッドプールで届く)。インターネットに出られる状態になった最初の 1 回だけ、
    /// UI スレッドで再確認を始める。接続が切れた / まだ認証待ちなどの通知では何もしない。
    /// </summary>
    private void OnUpdateNetworkStatusChanged(object sender)
    {
        try
        {
            ConnectionProfile? profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile == null || profile.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.InternetAccess)
            {
                return;
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return;
        }

        if (Interlocked.Exchange(ref _updateNetworkRetryFired, 1) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RunUpdateNetworkRetry));
    }

    private void RunUpdateNetworkRetry()
    {
        bool armed = _updateNetworkHandler != null;
        DisarmUpdateNetworkRetry();
        AppUpdater? updater = _updater;
        CancellationTokenSource? cts = _updateCts;
        // 待ち受けの解除後 (手動の確認が成功した等) / 終了中 / ダウンロード済みなら何もしない。
        if (!armed || updater == null || cts == null || updater.PendingVersion != null)
        {
            return;
        }

        if (_updateCheckRunning)
        {
            AppendEvent("[ INFO ] UPDATE network connected, a check is already running");
            return;
        }

        AppendEvent("[ INFO ] UPDATE network connected, checking once more");
        _ = RunUpdateCheckAsync(updater, UpdateCheckTrigger.NetworkRetry, cts.Token);
    }

    // ==================================================================
    // 設定画面の [ 更新を確認 ]
    // ==================================================================

    private void SettingsUpdateCheckButton_Click(object sender, RoutedEventArgs e)
    {
        AppUpdater? updater = _updater;
        CancellationTokenSource? cts = _updateCts;
        if (updater == null || cts == null || _updateCheckRunning)
        {
            return;
        }

        AppendEvent("[ INFO ] UPDATE manual check");
        _ = RunUpdateCheckAsync(updater, UpdateCheckTrigger.Manual, cts.Token);
    }

    /// <summary>
    /// 設定画面の「アップデート」欄 (ボタンの有効 / 無効と直近の結果) と、タイトルバーの「更新を確認中」の表示を更新する。
    /// 確認の開始時と終了時に 1 回ずつだけ呼ぶ (周期的には呼ばない)。
    /// </summary>
    private void UpdateSettingsUpdateSection()
    {
        // ダウンロード済みで [ 更新 vX ] を出している間は、確認中の表示を重ねない。
        UpdateCheckingChip.Visibility = _updateCheckRunning && UpdateButton.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        bool available = _updater != null && _updateCts != null;
        bool downloading = _updateCheckRunning && _updateDownloadPercent >= 0;
        SettingsUpdateCheckButton.IsEnabled = available && !_updateCheckRunning;
        SettingsUpdateCheckButton.Content = downloading ? "ダウンロード中" : _updateCheckRunning ? "確認中" : "更新を確認";
        if (downloading)
        {
            string percent = _updateDownloadPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
            UpdateCheckingText.Text = "[ WAIT ] v" + (_updateDownloadVersion ?? "?") + " をダウンロード中 " + percent + "%";
            SettingsUpdateText.Text = "[ INFO ] 新バージョン v" + (_updateDownloadVersion ?? "?") + " が見つかりました。ダウンロード中 " + percent + "%";
            return;
        }

        UpdateCheckingText.Text = "[ WAIT ] 更新を確認中";
        if (_updateCheckRunning)
        {
            SettingsUpdateText.Text = "[ WAIT ] 確認しています";
            return;
        }

        string current = _updater?.CurrentVersion ?? AppVersion.Current;
        SettingsUpdateText.Text = _updateStatusText ?? "[ INFO ] 現在の版 v" + current + " (" + AppEdition.DisplayLabel + " / チャンネル: " + AppEdition.UpdateChannel + ")";
    }

    // ==================================================================
    // 適用
    // ==================================================================

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        AppUpdater? updater = _updater;
        if (updater != null && updater.PendingVersion == null && updater.PeerPendingVersion != null)
        {
            // 相手の PC から受け取った版: 押された今だけ Velopack へ取り込んで適用する。
            _ = ApplyPeerUpdateAsync(updater);
            return;
        }

        if (updater?.PendingVersion == null)
        {
            return;
        }

        // 受信中に再起動すると受信中のファイルが失われるため、終わるまで適用しない。
        if (_receiving)
        {
            AppendEvent("[ WARN ] UPDATE postponed: receiving a file, press [ 更新 ] again after it finishes");
            return;
        }

        if (!updater.RequestApplyOnExit(restart: true, out string? error))
        {
            AppendEvent("[ FAIL ] UPDATE could not start the updater (" + (error ?? "no update pending") + ")");
            return;
        }

        AppendEvent("[ INFO ] UPDATE applying v" + updater.PendingVersion + ", restarting");
        // 通常の終了処理 (カメラ / Python / Bluetooth / Wi-Fi Direct の停止) を行ってから Update.exe が適用・再起動する。
        Close();
    }

    /// <summary>
    /// 終了時 (OnClosed): 再確認の待ち受けを解除し、[ 更新 ] が押されなかった適用待ちの版を、再起動なしで適用するよう依頼する。
    /// 確認 / ダウンロードの途中で終了した場合は、中断したことを記録する (何も残らず「更新されない」理由が分からなくなるため)。
    /// 終了処理中は画面のログ欄を更新しないため、ファイルへ直接書く。
    /// </summary>
    private void FinishUpdateOnExit()
    {
        DisarmUpdateNetworkRetry();
        if (_updateCheckRunning)
        {
            AppEventLog.Write(DateTime.Now, "[ WARN ] UPDATE check interrupted by exit before it finished (nothing downloaded); checked again on next start - keep the app open until [ 更新 vX ] appears");
        }

        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = null;
        AppUpdater? updater = _updater;
        if (updater?.PendingVersion == null)
        {
            if (updater?.PeerPendingVersion != null)
            {
                // 相手から受け取った版は [ 更新 ] を押された時だけ適用する (終了時には適用しない。次の起動でも [ 更新 ] を出す)。
                AppEventLog.Write(DateTime.Now, "[ INFO ] UPDATE v" + updater.PeerPendingVersion + " received from a peer was not applied (press [ 更新 ] to apply)");
            }

            return;
        }

        // 既に [ 更新 ] で依頼済みなら false が返り、何もしない。
        if (updater.RequestApplyOnExit(restart: false, out string? error))
        {
            AppEventLog.Write(DateTime.Now, "[ INFO ] UPDATE v" + updater.PendingVersion + " will be applied after exit");
        }
        else if (error != null)
        {
            AppEventLog.Write(DateTime.Now, "[ WARN ] UPDATE could not be scheduled on exit (" + error + ")");
        }
    }
}
