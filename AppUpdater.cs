using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace _1210M14R10;

/// <summary>更新の確認 / ダウンロードの結果 (AppUpdater.CheckAsync / DownloadAsync)。</summary>
internal enum AppUpdateStatus
{
    /// <summary>Setup.exe / Portable.zip でインストールした版ではない (ZIP 版・開発中のビルド)。</summary>
    NotInstalled,
    /// <summary>起動時 / ネットワーク復帰時の確認で settings.json の update.check_on_startup が false、または update.github_repository が空。</summary>
    Disabled,
    /// <summary>最新の版を使っている。</summary>
    UpToDate,
    /// <summary>新しい版が見つかった (まだダウンロードしていない。続けて DownloadAsync を呼ぶ)。</summary>
    UpdateAvailable,
    /// <summary>新しい版をダウンロード済みで、再起動 (または終了) で適用できる。</summary>
    ReadyToApply,
    /// <summary>インターネットに出られない (ネットワーク未接続 / DNS で解決できない / 確認が時間内に終わらない)。次回の起動時にもう一度確認する。</summary>
    Offline,
    /// <summary>確認 / ダウンロードに失敗した (Offline 以外の理由)。次回の起動時にもう一度確認する。</summary>
    Failed,
}

/// <summary>AppUpdater.CheckAsync / DownloadAsync の結果。Detail はログに出す補足 (失敗理由や版番号)。</summary>
internal readonly record struct AppUpdateResult(AppUpdateStatus Status, string? NewVersion, string Detail);

/// <summary>
/// Velopack による GitHub Releases からの自動更新 (仕様書 8.2)。
/// - 確認するのは次の 3 つの時だけで、周期的な確認はしない (CLAUDE.md 3章 / 5章)。新しい版があれば裏でダウンロードしておく。
///   確認 (CheckAsync: 版の一覧の問い合わせだけ。数百 KB 以下で 1 秒前後) とダウンロード (DownloadAsync: 約 200 MB、進捗 % を通知) は
///   別の段階に分け、確認が終わった時点で「最新です」/「新しい版 vX が見つかりました」を画面に出す (2026-11-09。以前は 1 回の呼び出しで
///   ダウンロードが終わるまで「確認中」のままだったため、確認が非常に遅いように見えていた)。
///   1. 起動後の 1 回 (update.check_on_startup)
///   2. 1 が失敗した場合だけ、ネットワークに接続した通知で 1 回 (MainWindow.Update.cs。ポーリングしない)
///   3. 利用者が設定画面の [ 更新を確認 ] を押した時 (check_on_startup = false でも確認する)
/// - 適用は利用者の [ 更新 ] 操作で再起動して行う。押されなかった場合はアプリの終了時に適用し、次の起動から新しい版になる。
/// - 適用時だけ Velopack の Update.exe が起動する (CLAUDE.md 5章の例外。2026-10-23 ユーザー承認)。確認とダウンロードはアプリ内の HTTP 通信だけで行う。
/// 公開メソッドは UI スレッドから呼ぶ。CheckAndDownloadAsync の通信はスレッドプールで行う。
/// </summary>
internal sealed partial class AppUpdater
{
    /// <summary>
    /// GitHub Releases への問い合わせ (CheckForUpdatesAsync) を待つ最大の時間。新しい版のダウンロードは大きいため、この時間では区切らない。
    /// オフライン (Wi-Fi Direct だけでつながっている時など) は先に ProbeDnsAsync (ResilientDns) で見分けるため、ここで長く待つのはネットワークがある時だけ。
    /// 2026-11-11: 以前は 10 秒だったが、Velopack の確認は GitHub API のリリース一覧 (約 140 KB) と releases.win.json (別ホストへの
    /// リダイレクト付き) の 2 段階で、正常なネットワーク・通常の優先度でも 5.6 - 11.6 秒かかっていた (実測)。アプリは IDLE 優先度 + EcoQoS +
    /// E コアで動き、起動直後は Wi-Fi Direct の接続と無線を分け合うため、10 秒ではほぼ毎回「did not answer」で失敗していた。
    /// </summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(60);
    /// <summary>
    /// オフラインの理由が名前解決 (DNS) の失敗であることを表す、Detail の中の語句 (MainWindow がこのネットワークの DNS の案内を出すのに使う)。
    /// </summary>
    public const string NameResolutionMarker = "name resolution";
    /// <summary>GithubSource が版の一覧を問い合わせるホスト。名前解決できなければインターネットに出られないと判断する。</summary>
    private const string GithubApiHost = "api.github.com";

    private readonly UpdateManager? _manager;
    private readonly string _repository;
    private readonly bool _checkOnStartup;
    private VelopackAsset? _pending;
    // 署名で確かめられない P2P の更新パッケージを受け入れるか (update.allow_unsigned_peer_update、既定 false)。
    private readonly bool _allowUnsignedPeerUpdate;
    // GitHub Releases の公式の完全パッケージの SHA-256 (版 -> 16 進数大文字)。確認で見つけた版だけを覚える (P2P で受け取ったパッケージの照合用)。
    private readonly System.Collections.Generic.Dictionary<string, string> _officialDigests = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _digestGate = new();
    // CheckAsync で見つけた、まだダウンロードしていない新しい版 (DownloadAsync で使う)。
    private UpdateInfo? _available;
    private int _applyRequested;
    // GitHub からの確認 / ダウンロードと、相手から受け取ったパッケージの受け入れ / 適用を同時に走らせない。
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AppUpdater(UpdateSettings settings)
    {
        _checkOnStartup = settings.CheckOnStartup;
        _allowUnsignedPeerUpdate = settings.AllowUnsignedPeerUpdate;
        _repository = ResolveRepository(settings.GithubRepository);
        if (!AppPaths.IsVelopackLayout || _repository.Length == 0)
        {
            return;
        }

        try
        {
            // 2026-11-19: 名前解決は ResilientDns (遅い DNS / 否定キャッシュ / UDP の DNS を捨てるネットワークでも通す。仕様書 8.2)。
            // 2026-11-26: エディション別チャンネル (Standard = "win", Gesture = "win-gesture") を明示指定し、
            // 別エディションのパッケージで上書きされる事故を防ぐ。
            UpdateOptions options = CreateUpdateOptions(AppEdition.Current);
            var manager = new UpdateManager(new GithubSource(_repository, accessToken: null, prerelease: settings.IncludePrerelease, new ResilientHttpFileDownloader()), options);
            _manager = manager.IsInstalled ? manager : null;
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or InvalidOperationException or IOException)
        {
            // URL の形式が正しくない / インストール情報を読めない: 更新の確認だけを止めてアプリは続ける。
            _manager = null;
            InitializationError = ex.Message;
        }
    }

    /// <summary>エディション種別に対応する Velopack の UpdateOptions を生成する (チャンネル分離用)。</summary>
    internal static UpdateOptions CreateUpdateOptions(EditionKind edition) => new()
    {
        ExplicitChannel = AppEdition.GetUpdateChannel(edition),
    };

    /// <summary>UpdateManager を作れなかった理由 (URL の誤りなど)。</summary>
    public string? InitializationError { get; }

    /// <summary>インストールされている版 (インストール版でなければ null)。</summary>
    public string? CurrentVersion => _manager?.CurrentVersion?.ToString();

    /// <summary>ダウンロード済みで適用待ちの版 (無ければ null)。</summary>
    public string? PendingVersion => _pending?.Version?.ToString();

    /// <summary>
    /// 更新を 1 回確認する (版の一覧の問い合わせだけで、ダウンロードはしない)。ダウンロード済みで未適用の版があれば通信せずにそれを使う。
    /// 新しい版があれば UpdateAvailable を返す (続けて DownloadAsync)。
    /// userRequested = true (設定画面の「更新を確認」) は利用者の操作なので update.check_on_startup = false でも確認する。
    /// 同時に 2 つ呼ばないこと (呼び出し側の MainWindow が UI スレッドで 1 つに絞る)。
    /// </summary>
    public async Task<AppUpdateResult> CheckAsync(bool userRequested, CancellationToken token)
    {
        if (!AppPaths.IsVelopackLayout)
        {
            return new AppUpdateResult(AppUpdateStatus.NotInstalled, null, "not installed with Setup.exe / Portable.zip");
        }

        if (!userRequested && !_checkOnStartup)
        {
            return new AppUpdateResult(AppUpdateStatus.Disabled, null, "update.check_on_startup = false");
        }

        if (_pending != null)
        {
            return new AppUpdateResult(AppUpdateStatus.ReadyToApply, PendingVersion, "downloaded earlier");
        }

        if (_repository.Length == 0)
        {
            return new AppUpdateResult(AppUpdateStatus.Disabled, null, "update.github_repository is empty");
        }

        UpdateManager? manager = _manager;
        if (manager == null)
        {
            return new AppUpdateResult(AppUpdateStatus.Failed, null, InitializationError ?? "update manager unavailable");
        }

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            VelopackAsset? alreadyDownloaded = manager.UpdatePendingRestart;
            if (alreadyDownloaded != null)
            {
                _pending = alreadyDownloaded;
                return new AppUpdateResult(AppUpdateStatus.ReadyToApply, PendingVersion, "downloaded earlier");
            }

            // ネットワーク アダプターがすべて切れている時は問い合わせずに終える。
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                return new AppUpdateResult(AppUpdateStatus.Offline, null, "no network adapter is connected");
            }

            // Wi-Fi Direct だけでつながっている時はアダプターは「接続」でもインターネットに出られないため、
            // 先に GitHub の API ホストを名前解決し、どの段階でも解決できなければ終える (ResilientDns。最長で約 25 秒)。
            string? dnsFailure = await ProbeDnsAsync(token).ConfigureAwait(false);
            if (dnsFailure != null)
            {
                return new AppUpdateResult(AppUpdateStatus.Offline, null, dnsFailure);
            }

            // CheckForUpdatesAsync はキャンセルを受け付けないため、待つ時間だけを CheckTimeout で区切る。
            // 時間切れで置いていく問い合わせは裏で終わるまで走るので、その失敗は観測済みにして未処理の例外として残さない。
            Task<UpdateInfo?> check = Task.Run(() => manager.CheckForUpdatesAsync(), token);
            UpdateInfo? info;
            try
            {
                info = await check.WaitAsync(CheckTimeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _ = check.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return new AppUpdateResult(AppUpdateStatus.Offline, null, "GitHub Releases did not finish the update check within " + CheckTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s");
            }

            if (info == null)
            {
                _available = null;
                return new AppUpdateResult(AppUpdateStatus.UpToDate, null, _repository);
            }

            _available = info;
            RememberOfficialDigest(info.TargetFullRelease);
            return new AppUpdateResult(AppUpdateStatus.UpdateAvailable, info.TargetFullRelease?.Version?.ToString(), _repository);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or InvalidDataException or System.Text.Json.JsonException)
        {
            string? offline = DescribeOffline(ex);
            return offline != null
                ? new AppUpdateResult(AppUpdateStatus.Offline, null, offline)
                : new AppUpdateResult(AppUpdateStatus.Failed, null, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>GitHub Releases の公式の完全パッケージの SHA-256 を覚える (P2P で受け取った同じ版のパッケージと照合する)。</summary>
    private void RememberOfficialDigest(VelopackAsset? asset)
    {
        string? version = asset?.Version?.ToString();
        string? sha256 = asset?.SHA256;
        if (string.IsNullOrEmpty(version) || string.IsNullOrEmpty(sha256) || sha256.Length != 64)
        {
            return;
        }

        lock (_digestGate)
        {
            _officialDigests[version] = sha256.ToUpperInvariant();
        }
    }

    /// <summary>覚えている公式の SHA-256 (無ければ null)。</summary>
    private string? GetOfficialDigest(string version)
    {
        lock (_digestGate)
        {
            return _officialDigests.TryGetValue(version, out string? digest) ? digest : null;
        }
    }

    /// <summary>
    /// CheckAsync で見つけた新しい版をダウンロードする。progress はダウンロードの進捗 (0 - 100、スレッドプールから呼ばれる。
    /// 呼び出し側で UI スレッドへ移し、値が変わった時だけ表示を書き換えること)。ダウンロードできれば ReadyToApply。
    /// </summary>
    public async Task<AppUpdateResult> DownloadAsync(Action<int> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (_pending != null)
        {
            return new AppUpdateResult(AppUpdateStatus.ReadyToApply, PendingVersion, "downloaded earlier");
        }

        UpdateManager? manager = _manager;
        UpdateInfo? info = _available;
        if (manager == null || info == null)
        {
            return new AppUpdateResult(AppUpdateStatus.Failed, null, "no update to download (check first)");
        }

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() => manager.DownloadUpdatesAsync(info, progress, token), token).ConfigureAwait(false);
            _pending = info.TargetFullRelease;
            _available = null;
            return new AppUpdateResult(AppUpdateStatus.ReadyToApply, PendingVersion, _repository);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or InvalidDataException or System.Text.Json.JsonException)
        {
            string? offline = DescribeOffline(ex);
            return offline != null
                ? new AppUpdateResult(AppUpdateStatus.Offline, null, "download: " + offline)
                : new AppUpdateResult(AppUpdateStatus.Failed, null, "download: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// GitHub の API ホストを名前解決できるか確かめる (ResilientDns: 通常の名前解決 -> キャッシュを通さない問い合わせ -> TCP の DNS、
    /// 各 8 秒)。できれば null、できなければログ用の理由 (NameResolutionMarker を含む)。
    /// 2026-11-19: 以前は通常の名前解決を 2 秒だけ待って諦めていたため、応答に 3 秒前後かかる DNS や、1 回目の失敗が否定キャッシュに
    /// 残った後の [ 更新を確認 ] で、つながるネットワークでも「インターネットに接続されていません」になっていた。
    /// 呼び出し元の token によるキャンセル (終了中) だけはそのまま投げる。
    /// </summary>
    private static async Task<string?> ProbeDnsAsync(CancellationToken token)
    {
        ResilientDnsResult result = await ResilientDns.ResolveAsync(GithubApiHost, token).ConfigureAwait(false);
        return result.Succeeded ? null : GithubApiHost + " " + NameResolutionMarker + " failed (" + result.Detail + ")";
    }

    /// <summary>
    /// 例外 (と内側の例外) がネットワーク未接続 / 名前解決の失敗 / 接続の失敗によるものなら、ログ用の短い理由を返す。それ以外は null。
    /// </summary>
    private static string? DescribeOffline(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            switch (current)
            {
                case SocketException socket when socket.SocketErrorCode is
                    SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain or
                    SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.HostUnreachable or
                    SocketError.HostDown or SocketError.TimedOut or SocketError.ConnectionRefused:
                    return "network unreachable (" + socket.SocketErrorCode + ")";
                case HttpRequestException http when http.HttpRequestError is HttpRequestError.NameResolutionError:
                    return NameResolutionMarker + " failed (" + http.Message + ")";
                case HttpRequestException http when http.HttpRequestError is HttpRequestError.ConnectionError:
                    return "network unreachable (" + http.HttpRequestError + ")";
                case TimeoutException:
                    return "request timed out";
            }
        }

        return null;
    }

    /// <summary>
    /// ダウンロード済みの版を適用する: Update.exe を「このプロセスの終了を待って適用する」形で起動する。
    /// 呼び出し側はこの後アプリを通常どおり終了させる (終了処理を飛ばさない)。restart = true なら適用後に新しい版を起動する。
    /// 適用待ちが無い / 既に依頼済みなら false。
    /// </summary>
    public bool RequestApplyOnExit(bool restart, out string? error)
    {
        error = null;
        UpdateManager? manager = _manager;
        VelopackAsset? pending = _pending;
        if (manager == null || pending == null || Interlocked.Exchange(ref _applyRequested, 1) != 0)
        {
            return false;
        }

        try
        {
            manager.WaitExitThenApplyUpdates(pending, silent: !restart, restart: restart, restartArgs: Array.Empty<string>());
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Volatile.Write(ref _applyRequested, 0);
            error = ex.Message;
            return false;
        }
    }

    /// <summary>利用者の設定が空なら、同梱 (実行フォルダ) の settings.json の update.github_repository を使う。</summary>
    private static string ResolveRepository(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        string bundledPath = Path.Combine(AppPaths.AppDirectory, AppPaths.SettingsFileName);
        if (string.Equals(Path.GetFullPath(bundledPath), Path.GetFullPath(AppPaths.SettingsPath), StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        string? bundled = AppSettings.Load(bundledPath).Update.GithubRepository;
        return string.IsNullOrWhiteSpace(bundled) ? "" : bundled.Trim();
    }
}
