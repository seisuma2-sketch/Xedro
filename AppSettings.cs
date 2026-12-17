using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace _1210M14R10;

/// <summary>settings.json のルート (仕様書 8.1)。キーは snake_case。</summary>
public sealed class AppSettings
{
    public ApplicationSettings Application { get; set; } = new();
    public NetworkSettings Network { get; set; } = new();
    public VisionSettings Vision { get; set; } = new();
    public GestureSettings Gesture { get; set; } = new();
    public PowerSettings Power { get; set; } = new();
    public HookSettings Hook { get; set; } = new();
    public UpdateSettings Update { get; set; } = new();
    public UiSettings Ui { get; set; } = new();
    public ReceiveSettings Receive { get; set; } = new();
    public ClipboardSettings Clipboard { get; set; } = new();
    public HandoffSettings Handoff { get; set; } = new();
    public HistorySettings History { get; set; } = new();
    public EdgeWarpSettings EdgeWarp { get; set; } = new();
    public SharedBoxSettings SharedBox { get; set; } = new();

    /// <summary>
    /// D-03: 同じプロセスの中の保存 / 復元を 1 つずつにする (設定画面の保存と HotSync の取り込みはスレッドが違うため。
    /// 同じファイルへの File.Replace が重なると後の方がアクセス拒否で失敗する)。
    /// </summary>
    private static readonly object s_saveGate = new();

    /// <summary>D-03: 置き換えの直前の settings.json を残すバックアップ (同じフォルダの settings.json.bak)。</summary>
    public static string BackupPathFor(string path) => path + ".bak";

    /// <summary>
    /// 設定画面での変更を settings.json へ書き戻す (D-03: 原子的な置き換え。途中で終了 / 停電しても壊れたファイルを残さない)。
    /// 1. 同じフォルダの一時ファイル (settings.json.tmp.&lt;Guid&gt;) へ書き、Flush(true) でディスクまで書き切ってから閉じる。
    /// 2. 今の settings.json が健全なら File.Replace で不可分に置き換え、置き換え前の内容を settings.json.bak に残す。
    ///    今の settings.json が無い / 壊れている場合は、壊れた内容でバックアップを上書きしないよう File.Move で置き換える。
    /// 3. File.Replace を使えないボリューム (一部のネットワーク共有など) では、バックアップを複写してから File.Move で置き換える。
    /// 失敗は呼び出し側へ返す (元の settings.json はそのまま残る)。
    /// </summary>
    public bool TrySave(string path, out string? error)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(this, AppSettingsJsonContext.Default.AppSettings);
        long seq = System.Threading.Interlocked.Increment(ref s_saveSequence);
        lock (s_saveGate)
        {
            bool ok = TrySaveBytesLocked(path, utf8, out error);
            if (ok && seq > s_lastWrittenSequence)
            {
                s_lastWrittenSequence = seq;
            }
            return ok;
        }
    }

    private static long s_saveSequence;
    private static long s_lastWrittenSequence;

    /// <summary>
    /// 現在の設定スナップショットを呼び出し元スレッドで即座に UTF-8 JSON 化し、
    /// 重いディスク書き込み (FlushFileBuffers / File.Replace) のみをバックグラウンドスレッドで実行する。
    /// UI スレッドでの画面切替・テーマ変更時のラグを防ぐ。
    /// </summary>
    public Task<(bool Succeeded, string? Error)> SaveAsync(string path)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(this, AppSettingsJsonContext.Default.AppSettings);
        long seq = System.Threading.Interlocked.Increment(ref s_saveSequence);
        return Task.Run(() =>
        {
            lock (s_saveGate)
            {
                // より新しいスナップショットが既に永続化済みなら古い書き込みをスキップする (Lost Update 防止)。
                if (seq < s_lastWrittenSequence)
                {
                    return (true, (string?)null);
                }

                bool ok = TrySaveBytesLocked(path, utf8, out string? error);
                if (ok)
                {
                    s_lastWrittenSequence = seq;
                }
                return (ok, error);
            }
        });
    }

    private static bool TrySaveBytesLocked(string path, byte[] utf8, out string? error)
    {
        string temp = path + ".tmp." + Guid.NewGuid().ToString("N");
        string backup = BackupPathFor(path);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
                stream.Write(utf8, 0, utf8.Length);
                stream.Flush(flushToDisk: true);
            }

            if (TryRead(path, out _, out _))
            {
                try
                {
                    File.Replace(temp, path, backup, ignoreMetadataErrors: true);
                }
                catch (Exception ex) when ((ex is IOException or PlatformNotSupportedException) && File.Exists(temp) && File.Exists(path))
                {
                    // 置き換えの機能が無いボリューム: 元を残したまま複写でバックアップを作ってから移す。
                    Debug.WriteLine($"[ INFO ] settings.json File.Replace unavailable ({ex.Message}), using copy + move");
                    File.Copy(path, backup, overwrite: true);
                    File.Move(temp, path, overwrite: true);
                }
            }
            else
            {
                File.Move(temp, path, overwrite: true);
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException)
        {
            error = ex.Message;
            DeleteQuietly(temp);
            return false;
        }
    }

    /// <summary>一時ファイルを消す (失敗はログだけ)。</summary>
    private static void DeleteQuietly(string temp)
    {
        try
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[ WARN ] {Path.GetFileName(temp)} could not be removed: {cleanup.Message}");
        }
    }

    /// <summary>
    /// D-03: 設定ファイルを読む。無い / 空 / JSON として壊れている / 中身が null なら false と理由。
    /// </summary>
    private static bool TryRead(string path, out AppSettings settings, out string? error)
    {
        settings = new AppSettings();
        try
        {
            if (!File.Exists(path))
            {
                error = "not found";
                return false;
            }

            using FileStream stream = File.OpenRead(path);
            if (stream.Length == 0)
            {
                error = "empty file";
                return false;
            }

            AppSettings? loaded = JsonSerializer.Deserialize(stream, AppSettingsJsonContext.Default.AppSettings);
            if (loaded == null)
            {
                error = "null document";
                return false;
            }

            settings = loaded;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>D-03: 健全なバックアップの内容で settings.json を書き直す (一時ファイル + Flush(true) + 置き換え)。失敗は理由を返す。</summary>
    private static string? RestoreFromBackup(string path, string backup)
    {
        lock (s_saveGate)
        {
            return RestoreFromBackupLocked(path, backup);
        }
    }

    private static string? RestoreFromBackupLocked(string path, string backup)
    {
        string temp = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            byte[] data = File.ReadAllBytes(backup);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
                stream.Write(data, 0, data.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            DeleteQuietly(temp);
            return ex.Message;
        }
    }

    /// <summary>
    /// HotSync で相手から受け取った設定を、今の設定に「安全な項目だけ」マージする (2026-11-09 セキュリティ修正)。
    /// 受け取ったファイルで settings.json を丸ごと置き換えると、Python の実行ファイル / モデル / 更新の取得元 / 受信の保存先 /
    /// ポートなどを相手の PC から書き換えられてしまうため、ホワイトリストの項目だけをコピーし、それ以外はすべて local の値を保つ。
    /// - 取り込む: ジェスチャー感度 (Gesture)、操作感 (Ui の端の反応幅 / 待ち時間、写真カードの秒数、オーブの磁石 / PC バイタル / 負荷オーラ、
    ///   スクショ即装填、テキストの履歴。オーブの位置 OrbX / OrbY と呼び出しキーは PC ごとのため除く)、
    ///   ビジョンの fps / 認識のしきい値、転送モード (TransferSpeedMode / WifiDirectEnabled / Wi-Fi Direct の昇格と破棄の条件 / 転送ブースト)、
    ///   電力の推定値とログの有無 / 間隔、代替 HUD キー / 写真の滞在秒数、クリップボード送信キー。
    /// - 取り込まない (local を強制維持): Vision.PythonExecutable / ModelPath / CameraIndex / 解像度、Update のすべて、
    ///   Receive の保存先のすべて、Network のポート / サブネット / BLE / SSID / LAN 経路 / ブロードキャスト、Clipboard.Enabled (PC ごとのプライバシーの設定)、
    ///   Power のログのファイル名 / 上限、Application、
    ///   外観とテーマ (2026-11-10: Ui.CapsuleTheme / UiTheme / SyncUiWithOrbColor / OrbStateColorSync / IdleForm / ZOrderMode。
    ///   PC ごとに利用者が選ぶもので、相手の PC の色や画面の設定で上書きしない)。
    /// 数値は範囲に収め、範囲外 / 非数なら local の値を使う。incoming のセクションが null なら、そのセクションは取り込まない。local を書き換えて返す。
    /// </summary>
    public static AppSettings MergeSafeHotSyncSettings(AppSettings local, AppSettings incoming)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(incoming);

        // 相手の設定のセクションが null (JSON の "gesture": null 等) なら、そのセクションは取り込まず local の値をそのまま保つ
        // (既定値の new で置き換えない。届いた値の欠落でこの PC の調整を既定値へ戻さないため)。local 側が null のセクションも触らない。
        // ジェスチャー感度: しきい値だけの数値の組。
        if (incoming.Gesture is { } ig && local.Gesture is { } g)
        {
            g.PinchThreshold = Clamp(ig.PinchThreshold, 0.01, 0.3, g.PinchThreshold);
            g.PinchReleaseThreshold = Clamp(ig.PinchReleaseThreshold, 0.01, 0.4, g.PinchReleaseThreshold);
            g.MiddlePinchThreshold = Clamp(ig.MiddlePinchThreshold, 0.01, 0.3, g.MiddlePinchThreshold);
            g.MiddlePinchReleaseThreshold = Clamp(ig.MiddlePinchReleaseThreshold, 0.01, 0.4, g.MiddlePinchReleaseThreshold);
            g.FistFingerCurlThreshold = Clamp(ig.FistFingerCurlThreshold, 0.01, 0.5, g.FistFingerCurlThreshold);
            g.PushScaleRatioThreshold = Clamp(ig.PushScaleRatioThreshold, 1.0, 3.0, g.PushScaleRatioThreshold);
            g.SwipeVelocityThreshold = Clamp(ig.SwipeVelocityThreshold, 0.1, 5.0, g.SwipeVelocityThreshold);
            g.ThrowCooldownSeconds = Clamp(ig.ThrowCooldownSeconds, 0.2, 30.0, g.ThrowCooldownSeconds);
            g.MouseSmoothingFactor = Clamp(ig.MouseSmoothingFactor, 0.0, 1.0, g.MouseSmoothingFactor);
        }

        // 操作感 (オーブの位置と呼び出しキーは PC ごとのため除く)。外観とテーマ (CapsuleTheme / UiTheme / SyncUiWithOrbColor /
        // OrbStateColorSync / IdleForm / ZOrderMode) は利用者がこの PC で選んだものを常に保ち、相手の値は取り込まない。
        if (incoming.Ui is { } iu && local.Ui is { } u)
        {
            u.EdgeRevealWidth = Clamp(iu.EdgeRevealWidth, 40.0, 4000.0, u.EdgeRevealWidth);
            u.EdgeRevealDelayMs = (int)Clamp(iu.EdgeRevealDelayMs, 0, 2000, u.EdgeRevealDelayMs);
            u.ReceivedCardSeconds = Clamp(iu.ReceivedCardSeconds, -1.0, 600.0, u.ReceivedCardSeconds);
            u.OrbEdgeMagnet = iu.OrbEdgeMagnet;
            u.OrbVitals = iu.OrbVitals;
            u.AutoLoadScreenshot = iu.AutoLoadScreenshot;
            u.CpuAmbientAura = iu.CpuAmbientAura;
            u.RecentClipboard = iu.RecentClipboard;
        }

        // ビジョン: fps と認識のしきい値だけ (実行ファイル / モデル / カメラ番号 / 解像度は取り込まない)。
        if (incoming.Vision is { } iv && local.Vision is { } v)
        {
            v.SleepTimeoutSeconds = Clamp(iv.SleepTimeoutSeconds, 1.0, 600.0, v.SleepTimeoutSeconds);
            v.SleepFps = Clamp(iv.SleepFps, 0.0, 5.0, v.SleepFps);
            v.ActiveFps = Clamp(iv.ActiveFps, 1.0, 30.0, v.ActiveFps);
            v.StillHandFps = Clamp(iv.StillHandFps, 1.0, 30.0, v.StillHandFps);
            v.StillHandSeconds = Clamp(iv.StillHandSeconds, 0.0, 10.0, v.StillHandSeconds);
            v.StillHandSpeedThreshold = Clamp(iv.StillHandSpeedThreshold, 0.0, 5.0, v.StillHandSpeedThreshold);
            v.AutoWakeSeconds = Clamp(iv.AutoWakeSeconds, 1.0, 600.0, v.AutoWakeSeconds);
            v.DarkBrightnessThreshold = Clamp(iv.DarkBrightnessThreshold, 0.0, 255.0, v.DarkBrightnessThreshold);
            v.FarHandSizeThreshold = Clamp(iv.FarHandSizeThreshold, 0.0, 1.0, v.FarHandSizeThreshold);
            v.LowConfidenceThreshold = Clamp(iv.LowConfidenceThreshold, 0.0, 1.0, v.LowConfidenceThreshold);
        }

        // 転送モード (両方の PC で同じにする項目)。ポート / サブネット / BLE / SSID / LAN 経路 / ブロードキャストは取り込まない。
        if (incoming.Network is { } inn && local.Network is { } n)
        {
            n.TransferSpeedMode = SafeToken(inn.TransferSpeedMode, n.TransferSpeedMode);
            n.WifiDirectEnabled = inn.WifiDirectEnabled;
            n.WifiDirectLargeTransferSeconds = Clamp(inn.WifiDirectLargeTransferSeconds, 0.0, 86400.0, n.WifiDirectLargeTransferSeconds);
            n.WifiDirectMinFileBytes = (long)Clamp(inn.WifiDirectMinFileBytes, 0.0, 1099511627776.0, n.WifiDirectMinFileBytes);
            n.WifiDirectIdleTeardownSeconds = Clamp(inn.WifiDirectIdleTeardownSeconds, 0.0, 86400.0, n.WifiDirectIdleTeardownSeconds);
            n.BluetoothEstimatedBytesPerSecond = Clamp(inn.BluetoothEstimatedBytesPerSecond, 1000.0, 10000000.0, n.BluetoothEstimatedBytesPerSecond);
            n.TransferBoostEnabled = inn.TransferBoostEnabled;
            n.WifiDirectAutoSuspendWlanEnabled = inn.WifiDirectAutoSuspendWlanEnabled;
            n.WifiDirectSuspendWlanMinFileBytes = (long)Clamp(inn.WifiDirectSuspendWlanMinFileBytes, 0.0, 1099511627776.0, n.WifiDirectSuspendWlanMinFileBytes);
            n.WifiDirectSuspendWlanSlowEtaMinutes = Clamp(inn.WifiDirectSuspendWlanSlowEtaMinutes, 1.0, 1440.0, n.WifiDirectSuspendWlanSlowEtaMinutes);
        }

        // 電力の推定値とログの有無 / 間隔 (ログのファイル名と上限は取り込まない)。
        if (incoming.Power is { } ip && local.Power is { } p)
        {
            p.SleepWatts = Clamp(ip.SleepWatts, 0.0, 50.0, p.SleepWatts);
            p.MiniCapsuleWatts = Clamp(ip.MiniCapsuleWatts, 0.0, 50.0, p.MiniCapsuleWatts);
            p.FullWatts = Clamp(ip.FullWatts, 0.0, 50.0, p.FullWatts);
            p.ThreeRingHudWatts = Clamp(ip.ThreeRingHudWatts, 0.0, 50.0, p.ThreeRingHudWatts);
            p.EdgeSensorWatts = Clamp(ip.EdgeSensorWatts, 0.0, 50.0, p.EdgeSensorWatts);
            p.ActiveMinWatts = Clamp(ip.ActiveMinWatts, 0.0, 50.0, p.ActiveMinWatts);
            p.ActiveMaxWatts = Clamp(ip.ActiveMaxWatts, 0.0, 50.0, p.ActiveMaxWatts);
            p.LogEnabled = ip.LogEnabled;
            p.LogIntervalSeconds = Clamp(ip.LogIntervalSeconds, 5.0, 86400.0, p.LogIntervalSeconds);
        }

        // キー操作。
        if (incoming.Hook is { } ih && local.Hook is { } h)
        {
            h.AlternateHudKeysEnabled = ih.AlternateHudKeysEnabled;
            h.PhotoDwellSeconds = Clamp(ih.PhotoDwellSeconds, 0.0, 60.0, h.PhotoDwellSeconds);
        }

        // クリップボード送信キー。
        if (incoming.Clipboard is { } ic && local.Clipboard is { } c)
        {
            c.SendHotkey = SafeToken(ic.SendHotkey, c.SendHotkey);
        }

        return local;
    }

    /// <summary>非数 / 範囲外なら fallback、それ以外はそのまま。</summary>
    private static double Clamp(double value, double min, double max, double fallback)
    {
        return double.IsFinite(value) && value >= min && value <= max ? value : fallback;
    }

    /// <summary>名前 / キーの組み合わせなど短い記号だけの値 (英数字と + - _ 空白、64 文字まで)。それ以外は fallback。</summary>
    private static string SafeToken(string? value, string fallback)
    {
        if (value == null || value.Length > 64)
        {
            return fallback;
        }

        foreach (char c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '_' or ' '))
            {
                return fallback;
            }
        }

        return value;
    }

    /// <summary>
    /// 設定ファイルを読み込む。欠落したキーは既定値のまま維持される。
    /// D-03: 読めない (壊れている / 0 バイト / 中身が null / 無い) 場合は、同じフォルダの settings.json.bak が健全ならその内容で
    /// settings.json を書き直して使い、[ WARN ] settings.json corrupted, restored from settings.json.bak を記録する。
    /// バックアップも使えなければ仕様書 8.1 の既定値を返す (壊れたファイルは上書きしない。次の保存で置き換わる)。
    /// </summary>
    public static AppSettings Load(string path)
    {
        if (TryRead(path, out AppSettings settings, out string? error))
        {
            if (settings.SharedBox.NeedsPassphraseMigration)
            {
                settings.SharedBox.NeedsPassphraseMigration = false;
                if (settings.TrySave(path, out _))
                {
                    AppEventLog.Write(DateTime.Now, "[ OK ] SHAREDBOX migrated plaintext passphrase to DPAPI encrypted_passphrase");
                }
            }

            return settings;
        }

        bool exists = File.Exists(path);
        string backup = BackupPathFor(path);
        string fileName = Path.GetFileName(path);
        if (TryRead(backup, out AppSettings restored, out _))
        {
            string? restoreError = RestoreFromBackup(path, backup);
            string message = (exists ? "[ WARN ] " + fileName + " corrupted, restored from " : "[ WARN ] " + fileName + " missing, restored from ") +
                             Path.GetFileName(backup) +
                             (restoreError == null ? "" : " (in memory only; rewrite failed: " + restoreError + ")");
            Debug.WriteLine(message + " (" + error + ")");
            AppEventLog.Write(DateTime.Now, message);
            return restored;
        }

        if (!exists)
        {
            Debug.WriteLine($"[ WARN ] {fileName} not found: {path}. Using defaults.");
            return new AppSettings();
        }

        Debug.WriteLine($"[ FAIL ] {fileName} could not be read: {error}. Using defaults.");
        AppEventLog.Write(DateTime.Now, "[ FAIL ] " + fileName + " could not be read (" + error + ") and no healthy backup was found; using defaults");
        return new AppSettings();
    }

    /// <summary>receive.save_directory の既定を received_files からダウンロード フォルダへ変えた版。</summary>
    private static readonly Version s_downloadsDefaultVersion = new(1, 2, 9);

    /// <summary>
    /// 起動時に 1 回だけ呼ぶ: 利用者の settings.json が前の版で書かれていれば (application.version が実行中の版より古い)、
    /// 版ごとの既定値の変更を当てはめ、application.version を実行中の版にして保存する (次の起動からは何もしない)。
    /// - 1.2.9: receive.save_directory が空 (旧既定の received_files) ならダウンロード フォルダ ("downloads") にする
    ///   (2026-11-02 ユーザー指示。旧既定のまま使っていた人と、わざと received_files を選んでいた人は区別できないため両方とも変わる)。
    /// 版を読めない / 保存できない場合は実行中の値だけ変え、ログに残す。
    /// </summary>
    public void MigrateFromOlderVersion(string path, string currentVersion)
    {
        if (!File.Exists(path) ||
            !Version.TryParse(currentVersion, out Version? current) ||
            (Version.TryParse(Application.Version, out Version? stored) && stored >= current))
        {
            return;
        }

        string from = Application.Version;
        bool storedKnown = Version.TryParse(from, out Version? storedVersion);
        bool receiveMigrated = false;
        if ((!storedKnown || storedVersion! < s_downloadsDefaultVersion) &&
            current >= s_downloadsDefaultVersion &&
            (Receive.SaveDirectory ?? "").Trim().Length == 0)
        {
            Receive.SaveDirectory = AppPaths.DownloadsKeyword;
            receiveMigrated = true;
        }

        Application.Version = currentVersion;
        if (TrySave(path, out string? error))
        {
            AppEventLog.Write(DateTime.Now, "[ OK ] SETTINGS migrated from v" + from + " to v" + currentVersion +
                (receiveMigrated ? " (received files are now saved to the Downloads folder)" : ""));
        }
        else
        {
            AppEventLog.Write(DateTime.Now, "[ WARN ] SETTINGS migration from v" + from + " could not be saved (" + error + "); applied for this run only");
        }
    }
}

public sealed class ApplicationSettings
{
    public string Name { get; set; } = "Xedro";
    public string Version { get; set; } = "1.0.5";
    public string LogLevel { get; set; } = "INFO";
}

/// <summary>
/// Velopack による自動更新 (仕様書 8.2)。確認は起動時の 1 回、それが失敗した場合だけネットワーク接続時の 1 回、
/// 設定画面の [ 更新を確認 ] を押した時だけで、周期的な確認はしない。
/// Setup.exe / Portable.zip でインストールした版だけが対象 (ZIP 版と開発中のビルドは確認しない)。
/// </summary>
public sealed class UpdateSettings
{
    /// <summary>
    /// 更新を配る GitHub リポジトリの URL (例: https://github.com/owner/name)。空なら確認しない。
    /// 利用者の settings.json (UserData) で空の場合は、同梱の settings.json の値を使う (新しい版で配布元を設定できるように)。
    /// </summary>
    public string GithubRepository { get; set; } = "";
    /// <summary>
    /// 起動時に新しい版を確認し、あれば裏でダウンロードするか (起動時に失敗した場合のネットワーク接続時の再確認も含む)。
    /// false でも設定画面の [ 更新を確認 ] は利用者の操作として確認する。
    /// </summary>
    public bool CheckOnStartup { get; set; } = true;
    /// <summary>GitHub のプレリリースも更新の対象にするか。</summary>
    public bool IncludePrerelease { get; set; }

    /// <summary>
    /// 署名で確かめられない P2P の更新パッケージ (相手の PC から受け取った -full.nupkg) の受け入れを許すか (既定 false。V-04)。
    /// この PC の 1210M14R10.exe に Authenticode 署名が無い (開発中 / 未署名の配布) 場合、受け取ったパッケージは
    /// GitHub Releases の公式のダイジェストと一致する時だけ受け入れ、それ以外は通常の受信ファイルとして扱う (更新として取り込まない)。
    /// true にすると未署名でも受け入れる (適用前の確認で SHA-256 の全桁を必ず照合すること)。HotSync では同期しない。
    /// </summary>
    public bool AllowUnsignedPeerUpdate { get; set; }
}

public sealed class NetworkSettings
{
    /// <summary>BLE カンパニー ID (0x1210)。</summary>
    public int BleManufacturerId { get; set; } = 4624;
    /// <summary>BLE 発信間隔 (ms)。Windows の Publisher は間隔指定 API を持たないため、受信側のピア更新間引き間隔として使用する。</summary>
    public int BleAdvertisementIntervalMs { get; set; } = 250;
    public int UdpVisionPort { get; set; } = 50060;
    public int UdpCommandPort { get; set; } = 50061;
    public int TcpControlPort { get; set; } = 50055;
    public int TcpDataPort { get; set; } = 50056;
    /// <summary>Wi-Fi Direct アダプタ判定用サブネット (NIC 優先順位の判定と、Wi-Fi Direct の GroupOwner ゲートウェイの推定に使用。CLAUDE.md 7.1)。</summary>
    public string WifiDirectSubnet { get; set; } = "192.168.137.0/24";
    /// <summary>RFCOMM で LINKED になった後、データ経路を Wi-Fi Direct へ昇格するか (false なら Bluetooth RFCOMM のみ、または LAN TCP)。</summary>
    public bool WifiDirectEnabled { get; set; } = true;
    /// <summary>Wi-Fi Direct の自律 GroupOwner (Legacy AP) の SSID 接頭辞 (後ろにランダム 4 桁 16 進を付ける)。</summary>
    public string WifiDirectSsidPrefix { get; set; } = "DIRECT-1210-";
    /// <summary>
    /// 通常の LAN (ルーター経由の Wi-Fi / Ethernet) の常時探索を使うか。false (既定) ならアイドル時の UDP 50057 探索を完全停止し、
    /// 待機電力 0.02W を維持する。
    /// </summary>
    public bool AllowLanPath { get; set; }
    /// <summary>
    /// スマート LAN 優先プローブ (既定 true)。
    /// アイドル時の UDP 50057 探索は OFF のまま維持し、Bluetooth RFCOMM 確立後に帯域外で交換したローカル IPv4 に対してのみ
    /// 超短時間 (lan_probe_timeout_ms: 500 - 800ms) の TCP 到達性確認を行う。学校 Wi-Fi 等の AP 分離環境では即座に見切って
    /// Wi-Fi Direct へフォールバックし、同一ネットワーク内では次回以降 0ms でスキップする。
    /// </summary>
    public bool SmartLanProbeEnabled { get; set; } = true;
    /// <summary>
    /// RFCOMM 確立後の LAN TCP 到達性プローブのタイムアウト (ミリ秒、既定 650、有効範囲 500 - 800)。
    /// 同一 LAN なら数ミリ秒で応答するため、AP 分離・FW 遮断環境で待たされないよう短時間で打ち切る。
    /// </summary>
    public int LanProbeTimeoutMs { get; set; } = 650;
    /// <summary>
    /// Bluetooth RFCOMM で送ると、この秒数以上かかると見込まれるファイルは、送る前に Wi-Fi Direct へ切り替える
    /// (切り替え中なら完了を待ち、未切り替えならその場で昇格を試す。失敗時は Bluetooth で送る)。0 以下で無効。
    /// </summary>
    public double WifiDirectLargeTransferSeconds { get; set; } = 300.0;
    /// <summary>
    /// このバイト数以上のファイル / フォルダ (ZIP) は、Bluetooth RFCOMM ではなく Wi-Fi Direct へ切り替えてから送る
    /// (既定 1 = 1 バイト以上のすべてのファイル。同梱の settings.json と仕様書 5.4 の Wi-Fi Direct の常時維持に合わせる。
    /// wifi_direct_large_transfer_seconds と併用し、どちらかに当てはまれば切り替える)。0 以下で無効。
    /// </summary>
    public long WifiDirectMinFileBytes { get; set; } = 1;
    /// <summary>
    /// 所要時間の見込みに使う Bluetooth RFCOMM の転送速度の初期値 (バイト / 秒)。
    /// 256KB 以上の RFCOMM 転送を 1 回行うと、実測値 (本体の転送時間から算出) で置き換える。
    /// </summary>
    public double BluetoothEstimatedBytesPerSecond { get; set; } = 50000.0;
    /// <summary>
    /// Wi-Fi Direct をオンデマンドで使う時の、最後の転送からリンクを破棄 (ティアダウン) するまでのアイドル秒数
    /// (既定 0 = 常時維持。同梱の settings.json と仕様書 5.4 に合わせる)。
    /// 0 より大きい間は、接続直後に Wi-Fi Direct へ昇格せず、大きなファイル / HotSync の時だけ昇格し、
    /// 転送後この秒数アイドルが続いたら Bluetooth RFCOMM へ戻して Wi-Fi アダプタを省電力状態へ戻す。
    /// 0 以下なら従来どおり接続直後に昇格し、切断までリンクを維持する。
    /// </summary>
    public double WifiDirectIdleTeardownSeconds { get; set; }
    /// <summary>
    /// ブロードキャスト送信 (複数台への一括順次送信) モード (既定 false = 従来の 1 対 1 通信)。
    /// true の間は PEERS 一覧で複数の送信先を選び、1 回の THROW / [ 送信 ] で選んだ相手へ 1 台ずつ「接続 -&gt; 送信 -&gt; 切断」を
    /// 順番に行う (同時に複数のセッションは張らない)。信頼済みピアへの自動リンクは一時停止する。
    /// </summary>
    public bool BroadcastModeEnabled { get; set; }
    /// <summary>
    /// 転送ブースト (既定 true)。
    /// true: ファイル送受信中のみ一時的にプロセスの EcoQoS (省電力スロットリング) を解除して最高速で転送し、
    /// 転送完了後は即座に元の省電力設定へ復帰する (Race to Sleep 原理により総消費電力量も抑制)。
    /// false: 送受信中も EcoQoS を完全維持し、CPU クロックの上昇を抑える。
    /// 転送を始めるたびに読むため、設定画面の [ 保存 ] で次の転送から反映される (進行中の転送は変えない)。
    /// </summary>
    public bool TransferBoostEnabled { get; set; } = true;
    /// <summary>
    /// 1 MiB 以上の送受信の間だけ Windows 電源モード (オーバーレイ) の診断および可能環境での一時昇格 (最適なパフォーマンス) を
    /// 試みるか (既定 true)。OFF にするとオーバーレイの確認・昇格を行わない (システムの電源要求 PowerRequestSystemRequired のみ維持)。
    /// </summary>
    public bool PowerOverlayBoostEnabled { get; set; } = true;
    /// <summary>
    /// Wi-Fi Direct での大容量転送 (既定 700 MiB 以上) または低速により残り 10 分超と予測される転送時に、
    /// 既存 Wi-Fi (AP 接続) を一時切断して異バンド時分割 (MCC) を回避し、転送完了後に自動再接続するか (既定 true)。
    /// </summary>
    public bool WifiDirectAutoSuspendWlanEnabled { get; set; } = true;
    /// <summary>Wi-Fi Direct 転送開始と同時に既存 Wi-Fi を一時退避するファイルサイズの下限 (既定 700 MiB)。</summary>
    public long WifiDirectSuspendWlanMinFileBytes { get; set; } = TransferWlanGuard.DefaultMinFileBytes;
    /// <summary>Wi-Fi Direct 転送中に残り所要時間の予測がこの分数以上になったら既存 Wi-Fi を動的退避する (既定 10 分)。</summary>
    public double WifiDirectSuspendWlanSlowEtaMinutes { get; set; } = TransferWlanGuard.DefaultSlowEtaMinutes;
    /// <summary>
    /// Wi-Fi Direct を常時維持する経路 (wifi_direct_enabled = true かつ wifi_direct_idle_teardown_seconds &lt;= 0) の転送速度モード
    /// (TransferSpeedModes。既定 Stable10M)。どちらのモードも Wi-Fi Direct / LAN に切り替えられなければファイルを送らない
    /// (Bluetooth RFCOMM へは黙ってフォールバックしない)。
    /// Stable10M: 送受信パイプライン 64KB x 16 (約 1 MB)、データ接続のソケット バッファ 4 MB (詰め込みすぎによる急減速を避ける)。
    /// Turbo20M: 送受信パイプライン 64KB x 64 (約 4 MB)、ソケット バッファ 8 MB。転送中は transfer_boost_enabled に関係なく EcoQoS を外し、
    /// プロセスの優先度クラスを ABOVE_NORMAL に上げる (最後の転送の終了で必ず戻す)。
    /// 転送を始めるたびに読むため、設定画面の [ 保存 ] で次の転送から反映される。
    /// </summary>
    public string TransferSpeedMode { get; set; } = TransferSpeedModes.Stable;
}

/// <summary>network.transfer_speed_mode の値。</summary>
public static class TransferSpeedModes
{
    public const string Stable = "Stable10M";
    public const string Turbo = "Turbo20M";

    /// <summary>Turbo20M か (大文字小文字は区別しない。それ以外 / 未設定は Stable10M として扱う)。</summary>
    public static bool IsTurbo(string? mode) => string.Equals(mode?.Trim(), Turbo, StringComparison.OrdinalIgnoreCase);
}

/// <summary>カプセル / エッジの表示 (仕様書 3.10)。</summary>
public sealed class UiSettings
{
    /// <summary>
    /// 格納中、画面の上端 (カプセルが下側配置なら作業領域の下端) のこの幅 (DIP) にマウスが触れたら展開する。
    /// 格納中は画面に何も残さない (完全自動隠蔽)。
    /// </summary>
    public double EdgeRevealWidth { get; set; } = 320.0;
    /// <summary>
    /// 上端に触れてから展開するまでの待ち時間 (ミリ秒)。既定 0 = 触れた瞬間に展開。
    /// 最大化したブラウザのタブを上端で押そうとして誤って展開する場合は 150 - 300 にする。
    /// 下端 (タスクバーの上) は通過するだけで触れるため、この値に関係なく最低 300 ミリ秒待つ。
    /// </summary>
    public int EdgeRevealDelayMs { get; set; }
    /// <summary>受信したファイルのカード (カプセル / リング) を自動で閉じるまでの秒数。0 以下で自動では閉じない。</summary>
    public double ReceivedCardSeconds { get; set; } = 20.0;
    /// <summary>
    /// アプリを呼び出す / 格納するショートカットキー (RegisterHotKey)。例: "Alt+Shift+X"。空なら登録しない。
    /// 隠れている / 格納中 / 最小化 / 非アクティブなら最前面に出してアクティブにし、アクティブなら格納 (Full は最小化) する。
    /// </summary>
    public string ToggleHotkey { get; set; } = "Alt+Shift+X";
    /// <summary>
    /// MiniCapsule / フローティングオーブ / 波形のカラーテーマ (CapsuleTheme の名前。既定 EmeraldGreen)。
    /// EmeraldGreen / CyanBlue / CrimsonRed / VioletPurple / SunsetOrange / HotPink / AmberGold / LimeNeon / DeepAzure / PlatinumWhite / DeepEmerald / DeepTeal / ForestJade。
    /// 右クリック メニューで切り替えると、その場で反映して保存する。1.3.x の名前も近い色として読む (CapsuleThemePalette.Parse)。
    /// </summary>
    public string CapsuleTheme { get; set; } = "XenonPlasma";
    /// <summary>
    /// ピン留め OFF のカプセル / リングから、マウスが離れて自動で格納する時の形 (UiIdleForms)。
    /// "edge" (既定) = 画面の端へ完全に隠す (TopEdgeSensor)、"orb" = デスクトップに直径 50 px のフローティングオーブを残す。
    /// </summary>
    public string IdleForm { get; set; } = UiIdleForms.Edge;
    /// <summary>フローティングオーブのドラッグを放した時、作業領域の端から OrbMagnetDistance 以内なら端へ吸着させるか (既定 true)。</summary>
    public bool OrbEdgeMagnet { get; set; } = true;
    /// <summary>
    /// フローティングオーブの左上 (DIP、仮想スクリーン座標)。ドラッグを放した時に保存し、次回もその位置に出す。
    /// null (未保存) ならカプセルのモニターの右端寄り。モニター構成が変わっても、最も近いモニターの作業領域に収めて出す
    /// (settings.json は HotSync で相手の PC へも同期されるため、画面の構成が違う相手でも同じく収めて出す)。
    /// </summary>
    public double? OrbX { get; set; }
    public double? OrbY { get; set; }
    /// <summary>
    /// コンパクト表示 (MiniCapsule / ThreeRingHud / FloatingOrb) の重なり順 (ZOrderModes)。
    /// "Topmost" (既定) = 上にする: 常に最前面。"Normal" = 下にする: 他のアプリを触ると自然に背面へ回り、クリックすると前面に出る。
    /// どちらでも、承認の要求を表示している間は一時的に最前面にする。Full は常に通常のウィンドウ。右クリック メニューで切り替えて保存する。
    /// </summary>
    public string ZOrderMode { get; set; } = ZOrderModes.Topmost;
    /// <summary>
    /// フローティングオーブの PC バイタル連動 (星の呼吸。既定 true)。バッテリー駆動中で残量 20% 以下なら未接続の待機中を赤色巨星の色に、
    /// AC につないだ / 充電で 100% に届いた時に光条を 1 回キラッと瞬かせ、深夜 (23:00 - 05:00) は待機中の光を抑える。
    /// 電源の通知とオーブの見た目の更新の時だけ反映し、周期的には確認しない。
    /// </summary>
    public bool OrbVitals { get; set; } = true;

    /// <summary>
    /// スクショ即装填: 画像がクリップボードに入ったら (Win + Shift + S / PrtScn 等) PNG にして THROW DECK へ装填する (自動では送らない)。
    /// 既定は false (ユーザー指示により自動保存を無効化)。
    /// ON の間だけ WM_CLIPBOARDUPDATE を監視する。右クリック メニューで切り替えて保存する。
    /// </summary>
    public bool AutoLoadScreenshot { get; set; } = false;

    /// <summary>
    /// PC 負荷アンビエント・オーラ: オーブ表示中だけ 5 秒ごとに PC 全体の CPU 使用率を見て、50% 以上でアンバー、80% 以上でフレアオレンジを
    /// オーブのコロナに混ぜる (既定 false: ファイル転送の本質に無関係な周期ポーリングを初期状態では動かさない)。
    /// 右クリック メニュー (動作設定) で切り替えて保存する。
    /// </summary>
    public bool CpuAmbientAura { get; set; } = false;

    /// <summary>
    /// 3連スマート・スタック: コピーしたテキストも直近の履歴 (最新 3 件、メモリの中だけ) に入れる。ON の間は WM_CLIPBOARDUPDATE を監視する。
    /// 装填したファイル / スクショはこの設定に関係なく入る。
    /// </summary>
    public bool RecentClipboard { get; set; } = true;

    /// <summary>
    /// 画面全体のアクセント色をオーブ / テーマの色に合わせる (既定 true)。ON: Full / ThreeRingHud / 設定画面の枠線・見出し・選択中のボタンを
    /// 選んだテーマ (オーブが状態シグナルや赤色巨星で色を変えている時はその色) に合わせる。OFF: 標準のライムに固定し、オーブ / カプセルだけテーマ色。
    /// 設定画面の「外観・カラーテーマ」で切り替えると、その場で反映して保存する。
    /// </summary>
    public bool SyncUiWithOrbColor { get; set; } = true;

    /// <summary>
    /// Full 画面の背景に Google 4色 (青・赤・黄・緑) の静止オーロラメッシュグラデーションを使う (既定 false)。
    /// ON にすると、選択中のカラーテーマに関係なく背景が Google 4色オーロラになる (Freeze 済み DrawingBrush のため待機電力増はゼロ)。
    /// </summary>
    [JsonPropertyName("google_aurora_background")]
    public bool GoogleAuroraBackground { get; set; } = false;

    /// <summary>
    /// ZIP ファイル解凍中にローディングアニメーションを表示するか (既定 true)。
    /// 解凍中のみ動作し、完了後は即座に停止するため待機電力には影響しない。
    /// </summary>
    [JsonPropertyName("zip_extract_loading_enabled")]
    public bool ZipExtractLoadingEnabled { get; set; } = true;

    /// <summary>
    /// オーブ / カプセルの状態連動カラー (既定 true)。ON: 接続中はライム、装填中はシアンのシグナル色を重ねる。
    /// OFF: 状態シグナル色を使わず、常に選んだテーマの色で表示する (バッテリー低下の赤色巨星は orb_vitals で別に切り替える)。
    /// </summary>
    public bool OrbStateColorSync { get; set; } = true;

    /// <summary>
    /// V-12: 名前付きパイプ / コマンド ライン引数の "AUTO_SEND|" で、ユーザーの操作なしに即座に送信してよいか (既定 false)。
    /// false: THROW DECK への装填とカメラの起床までで止め、送信 (THROW) はユーザーの操作を必須にする。
    /// true でも、接続中の相手が信頼済みの時だけ自動で送る (未信頼の相手 / ブロードキャスト モードでは装填だけ)。HotSync では同期しない。
    /// </summary>
    [JsonPropertyName("allow_pipe_auto_send")]
    public bool AllowPipeAutoSend { get; set; }

    /// <summary>
    /// UI テーマ (UiThemes): "Dark" (既定) / "Light" / "MutedSlate"。Full 画面と設定画面の下地の色を切り替える
    /// (HUD / カプセル / オーブはデスクトップの上の暗い表示のまま)。設定画面の「外観・カラーテーマ」で切り替えると、その場で反映して保存する。
    /// </summary>
    public string UiTheme { get; set; } = UiThemes.Dark;

    /// <summary>
    /// フローティングオーブの大きさプリセット (OrbSizePresets): "Small" (44px) / "Medium" (56px・既定) / "Large" (72px)。
    /// PC の解像度や好みに依存するため HotSync では同期しない。設定画面または右クリックメニューで切り替えると即座に反映して保存する。
    /// </summary>
    public string OrbSizePreset { get; set; } = OrbSizePresets.Medium;

    /// <summary>
    /// Standard Edition のフル画面上段ワークスペースの表示モード (StandardWorkspaceModes):
    /// "Split" (2分割: 左=一時ファイル置き場 / 右=最近の履歴・既定) または "Wide" (ワイド: 上段=広い一時置き場 / 下段右=履歴・イベント切替)。
    /// </summary>
    public string StandardWorkspaceMode { get; set; } = StandardWorkspaceModes.Split;

    /// <summary>
    /// Gesture Edition のフル画面上段の表示切り替え (GestureFullViewModes):
    /// "Radar" (ハンドレーダー・既定) または "Workspace" (標準版と同じハイブリッドワークスペース)。
    /// </summary>
    public string GestureFullViewMode { get; set; } = GestureFullViewModes.Radar;

    /// <summary>
    /// Full 画面タイトルバー右上の各ボタンを個別に表示するか (すべて既定 false)。
    /// 既定では「≡ (設定)」「カプセル」「閉じる」の 3 つのみを表示し、必要なボタンだけを設定画面から追加できる。
    /// HotSync では同期しない (PC ごとの好みに依存するため)。
    /// </summary>
    public bool ShowTitleBarShelf { get; set; }
    public bool ShowTitleBarHistory { get; set; }
    public bool ShowTitleBarHelp { get; set; }
    public bool ShowTitleBarHud { get; set; }
    public bool ShowTitleBarOrb { get; set; }
    public bool ShowTitleBarMaximize { get; set; }

    /// <summary>
    /// 送信デッキ・イベントログ・システム稼働ステータスの表示言語 (DetailDisplayLanguages):
    /// "Japanese" (日本語・既定) / "Hybrid" (日本語＋英語) / "English" (英語)。
    /// 設定画面の「外観と表示」で切り替えると即座に反映して保存する。
    /// </summary>
    public string DetailDisplayLanguage { get; set; } = DetailDisplayLanguages.Japanese;

    /// <summary>
    /// タイトルバー右上のボタンの並び順 (キー: "shelf", "history", "help", "hud", "orb", "maximize", "settings", "capsule", "close")。
    /// 空の場合は既定の並び順を使用する。HotSync では同期しない。
    /// </summary>
    public System.Collections.Generic.List<string> TitleBarButtonOrder { get; set; } = new();

    /// <summary>初回起動時の 1 ステップヒントを既に閉じたか (初回転送または初回操作で true に永続化)。</summary>
    public bool FirstRunHintDismissed { get; set; }

    /// <summary>
    /// 詳細モード / 高度な機能 (ジェスチャー・オート変換・エッジワープ・その他表示モード) を有効にするか。
    /// 初回起動時は false (シンプル構成) で開始し、右クリックメニューから 1 クリックで切り替え可能。
    /// </summary>
    public bool AdvancedModeEnabled { get; set; }
}

/// <summary>ui.detail_display_language の値 (送信デッキ・イベント・システム稼働ステータスの表示言語)。</summary>
public static class DetailDisplayLanguages
{
    public const string Japanese = "Japanese";
    public const string Hybrid = "Hybrid";
    public const string English = "English";

    /// <summary>大文字小文字を吸収して正規のモード名を返す (不明な値は Japanese)。</summary>
    public static string Normalize(string? value)
    {
        string? trimmed = value?.Trim();
        if (string.Equals(trimmed, Hybrid, StringComparison.OrdinalIgnoreCase))
        {
            return Hybrid;
        }

        if (string.Equals(trimmed, English, StringComparison.OrdinalIgnoreCase))
        {
            return English;
        }

        return Japanese;
    }

    /// <summary>設定画面やステータス表示用の日本語ラベル。</summary>
    public static string ToDisplayLabel(string? value)
    {
        return Normalize(value) switch
        {
            Hybrid => "ハイブリッド (日英)",
            English => "英語 (詳細)",
            _ => "日本語",
        };
    }
}

/// <summary>ui.gesture_full_view_mode の値 (Gesture Edition のフル画面上段 UI 切替)。</summary>
public static class GestureFullViewModes
{
    public const string Radar = "Radar";
    public const string Workspace = "Workspace";

    /// <summary>大文字小文字を吸収して正規のモード名を返す (不明な値は Radar)。</summary>
    public static string Normalize(string? value)
    {
        return string.Equals(value?.Trim(), Workspace, StringComparison.OrdinalIgnoreCase)
            ? Workspace
            : Radar;
    }
}

/// <summary>ui.standard_workspace_mode の値 (Standard Edition のフル画面上段レイアウト)。</summary>
public static class StandardWorkspaceModes
{
    public const string Split = "Split";
    public const string Wide = "Wide";

    /// <summary>大文字小文字を吸収して正規のモード名を返す (不明な値は Split)。</summary>
    public static string Normalize(string? value)
    {
        return string.Equals(value?.Trim(), Wide, StringComparison.OrdinalIgnoreCase)
            ? Wide
            : Split;
    }
}

/// <summary>ui.orb_size_preset の値と直径 (DIP)。</summary>
public static class OrbSizePresets
{
    public const string Small = "Small";
    public const string Medium = "Medium";
    public const string Large = "Large";

    public const double SmallDiameter = 44.0;
    public const double MediumDiameter = OrbStarHost.BodyDiameter; // 56.0
    public const double LargeDiameter = 72.0;

    /// <summary>大文字小文字を吸収して正規のプリセット名を返す (不明な値は Medium)。</summary>
    public static string Normalize(string? value)
    {
        if (string.Equals(value?.Trim(), Small, StringComparison.OrdinalIgnoreCase))
        {
            return Small;
        }

        if (string.Equals(value?.Trim(), Large, StringComparison.OrdinalIgnoreCase))
        {
            return Large;
        }

        return Medium;
    }

    /// <summary>プリセットに対応するオーブの直径 (DIP) を返す。</summary>
    public static double GetDiameter(string? value) => Normalize(value) switch
    {
        Small => SmallDiameter,
        Large => LargeDiameter,
        _ => MediumDiameter,
    };
}

/// <summary>ui.z_order_mode の値。</summary>
public static class ZOrderModes
{
    public const string Topmost = "Topmost";
    public const string Normal = "Normal";

    /// <summary>"Normal" か (大文字小文字は区別しない。それ以外 / 未設定は "Topmost" として扱う)。</summary>
    public static bool IsNormal(string? value) => string.Equals(value?.Trim(), Normal, StringComparison.OrdinalIgnoreCase);
}

/// <summary>ui.idle_form の値。</summary>
public static class UiIdleForms
{
    public const string Edge = "edge";
    public const string Orb = "orb";

    /// <summary>"orb" か (大文字小文字は区別しない。それ以外 / 未設定は "edge" として扱う)。</summary>
    public static bool IsOrb(string? value) => string.Equals(value?.Trim(), Orb, StringComparison.OrdinalIgnoreCase);
}

/// <summary>受信ファイルの保存先 (仕様書 5.4)。</summary>
public sealed class ReceiveSettings
{
    /// <summary>
    /// 受信ファイルの保存先フォルダ (既定 "downloads")。
    /// "downloads" = この PC のダウンロード フォルダ (SHGetKnownFolderPath)、
    /// "" = データフォルダの received_files、
    /// それ以外は絶対パス (%USERPROFILE% 等の環境変数を展開する)。
    /// ダウンロード フォルダを取得できない / 指定のフォルダを作れない場合は received_files を使う。
    /// HotSync の上書き先 (settings.json / vision_engine.py) はこの設定に関係なく従来どおり。
    /// </summary>
    public string SaveDirectory { get; set; } = AppPaths.DownloadsKeyword;

    /// <summary>
    /// 受信した写真・画像 (.jpg .jpeg .png .webp .bmp .gif .heic .heif .tif .tiff .ico) の保存先の決め方 (既定 "pictures")。
    /// "pictures" = ピクチャ フォルダ (SHGetKnownFolderPath) の photo_sub_folder、"custom" = photo_custom_directory の絶対パス、
    /// "same_as_files" = save_directory と同じ (従来の動作)。それ以外のファイルは常に save_directory。
    /// 受信は従来どおり save_directory で完了し、完了の後に写真だけをこのフォルダへ移す (通信エンジンの受信処理は変えない)。
    /// </summary>
    public string PhotoSaveDirectoryMode { get; set; } = AppPaths.PhotoModePictures;

    /// <summary>"pictures" の時のピクチャ フォルダ内のサブフォルダ (既定 "1210M14R10"。"1210M14R10/旅行" のような階層も可)。</summary>
    public string PhotoSubFolder { get; set; } = AppPaths.DefaultPhotoSubFolder;

    /// <summary>"custom" の時の写真の保存先 (絶対パス。%USERPROFILE% 等の環境変数を展開する)。</summary>
    public string PhotoCustomDirectory { get; set; } = "";

    /// <summary>写真を送信元の PC 名ごとのサブフォルダに分けるか (既定 false)。</summary>
    public bool AutoSortByPeer { get; set; }
}

/// <summary>クリップボードの送信 (仕様書 6.2)。常時・全自動の同期は行わず、明示した時だけ送る。</summary>
public sealed class ClipboardSettings
{
    /// <summary>
    /// クリップボード共有 (オンデマンド送受信) を有効にするか (既定 false = OFF でスタート)。
    /// HotSync では同期しない (PC ごとのプライバシー設定のため)。
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// 今のクリップボード (テキスト / 画像) を接続中の相手へ送るショートカットキー (RegisterHotKey)。
    /// 例: "Ctrl+Alt+Shift+C"。空なら登録しない (HUD / Full の送信ボタンだけで送る)。
    /// </summary>
    public string SendHotkey { get; set; } = "Ctrl+Alt+Shift+C";

    /// <summary>
    /// クリップボード簡易共有 (Bluetooth近接): BLE で見つけた近くの PC へ接続許可なしでテキストを 1 クリック送信・受信する (既定 false)。
    /// </summary>
    public bool QuickShareEnabled { get; set; } = false;

    /// <summary>
    /// 簡易共有で「信頼済み以外」の近接 PC からの受信も許可するか (既定 false = 信頼済みのみ)。
    /// </summary>
    public bool QuickShareAcceptNearby { get; set; } = false;

    /// <summary>
    /// コピー時の発光フィードバック: オーブの波紋発光・カプセルのエッジ光沢でコピーを知らせる (既定 false)。
    /// </summary>
    public bool CopyFeedbackEnabled { get; set; } = false;

    /// <summary>
    /// 簡易共有の受信時にクリップボードへ自動適用するか (既定 false = 右下にトースト通知のみ表示し、無断上書きしない)。
    /// </summary>
    public bool QuickShareAutoApply { get; set; } = false;
}

/// <summary>URL・選択テキストのワンアクション・ハンドオフ (瞬間トス) 設定。</summary>
public sealed class HandoffSettings
{
    /// <summary>選択中テキスト / クリップボードを接続中の相手へ瞬間送信するグローバルホットキー (既定 Ctrl+Alt+Shift+H)。</summary>
    public string SendHotkey { get; set; } = "Ctrl+Alt+Shift+H";

    /// <summary>
    /// 信頼済みピアから安全な http / https URL を受信した時、確認カードを出さずに既定ブラウザで即座に開くか (既定 false)。
    /// セキュリティ保護のため既定は false (1 クリックで開くカード表示) とし、HotSync でも同期しない。
    /// </summary>
    public bool AutoOpenTrustedUrls { get; set; }
}

/// <summary>送受信ヒストリー (永続履歴台帳) とピン留めの設定。</summary>
public sealed class HistorySettings
{
    /// <summary>送受信履歴をローカル (UserData\transfer_history.json) へ記録するか (既定 true)。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>保持する履歴の最大件数 (ピン留め項目はローテーション対象外)。</summary>
    public int MaxEntries { get; set; } = 200;
}

/// <summary>画面端を越える「エッジ・ワープ送信」(簡易 KVM ライク体験、提案 4) の設定。</summary>
public sealed class EdgeWarpSettings
{
    /// <summary>エッジ・ワープ送信を有効にするか (既定 false)。接続中かつドラッグ中のみ反応する。</summary>
    public bool Enabled { get; set; }

    /// <summary>相手 PC が置いてある方向 ("None" / "Left" / "Right"、既定 "Right")。</summary>
    public string Edge { get; set; } = "Right";

    /// <summary>画面端に押し当ててからミニカプセルを出すまでの待ち時間 (ミリ秒、既定 180)。スクロールバー操作の誤爆を防ぐ。</summary>
    public int DwellMs { get; set; } = 180;
}

public sealed class VisionSettings
{
    /// <summary>
    /// 空間ハンドジェスチャー機能 (Web カメラ + Python ビジョンエンジン) を有効にするか。
    /// Gesture Edition では既定 true、Standard Edition では常に起動しない (既定 false)。
    /// false の間は Python プロセスを起動せず、オートウェイク要求も無視する。
    /// HotSync では同期しない (PC ごとのカメラ有無・利用方針に依存するため)。
    /// </summary>
    public bool Enabled { get; set; } = AppEdition.IsGestureEdition;

    /// <summary>
    /// 空間ジェスチャーの操作モード ("Transfer" = ファイル送信+仮想デスクトップ / "Presentation" = スライド操作 / "Media" = メディア+縦スクロール)。
    /// </summary>
    public string GestureMode { get; set; } = "Transfer";

    /// <summary>
    /// プレゼン・メディア操作モード (カメラ常時稼働) を自動停止するバッテリー残量の下限 % (既定 20)。
    /// </summary>
    public int MediaModeBatteryFloorPercent { get; set; } = 20;

    public int CameraIndex { get; set; }
    public int FrameWidth { get; set; } = 320;
    public int FrameHeight { get; set; } = 240;
    public int TargetFps { get; set; } = 15;
    public int BufferSize { get; set; } = 1;
    public string ModelPath { get; set; } = "hand_landmarker.task";
    public double SleepTimeoutSeconds { get; set; } = 10.0;
    public double SleepFps { get; set; }
    public double ActiveFps { get; set; } = 15.0;
    /// <summary>手が静止している間の追跡 FPS (仕様書 3.6 の拡張)。0 以下または ActiveFps 以上で無効。</summary>
    public double StillHandFps { get; set; } = 7.5;
    /// <summary>静止と判定してから StillHandFps へ落とすまでの秒数。</summary>
    public double StillHandSeconds { get; set; } = 0.5;
    /// <summary>静止判定の速度しきい値 (正規化座標 / 秒)。</summary>
    public double StillHandSpeedThreshold { get; set; } = 0.10;
    /// <summary>Python 実行ファイルの絶対パス。空なら PATH と標準インストール先から自動検出する。</summary>
    public string PythonExecutable { get; set; } = "";
    /// <summary>フォト検知 / クリップボード更新 / 画面クリック時のオートウェイク秒数 (仕様書 1.1 / 6.1)。</summary>
    public double AutoWakeSeconds { get; set; } = 12.0;
    /// <summary>
    /// 認識しにくい理由の表示 (仕様書 4.4)。フレームの平均輝度 (0 - 255) がこれ未満なら「照明が暗すぎます」。
    /// </summary>
    public double DarkBrightnessThreshold { get; set; } = 45.0;
    /// <summary>手の外接矩形の長辺 (正規化座標) がこれ未満なら「手を近づけてください」。</summary>
    public double FarHandSizeThreshold { get; set; } = 0.14;
    /// <summary>MediaPipe の handedness スコアがこれ未満なら「認識が不安定です」(逆光など)。</summary>
    public double LowConfidenceThreshold { get; set; } = 0.70;
}

public sealed class GestureSettings
{
    public double PinchThreshold { get; set; } = 0.048;
    public double PinchReleaseThreshold { get; set; } = 0.068;
    public double MiddlePinchThreshold { get; set; } = 0.052;
    public double MiddlePinchReleaseThreshold { get; set; } = 0.072;
    public double FistFingerCurlThreshold { get; set; } = 0.095;
    public double PushScaleRatioThreshold { get; set; } = 1.40;
    public double SwipeVelocityThreshold { get; set; } = 0.75;
    public double ThrowCooldownSeconds { get; set; } = 2.0;
    public double MouseSmoothingFactor { get; set; } = 0.35;
}

/// <summary>
/// 電力テレメトリ (仕様書 3.1 実測値)。アプリ推定消費は状態ごとの実測値から求める推定モデルであり、計測値ではない。
/// </summary>
public sealed class PowerSettings
{
    /// <summary>スリープ (カメラ物理切断 + UI 非表示) の推定消費 (W)。</summary>
    public double SleepWatts { get; set; } = 0.02;
    /// <summary>UI 表示中 (ミニカプセル等) でカメラ休止の推定消費 (W)。</summary>
    public double MiniCapsuleWatts { get; set; } = 0.03;
    /// <summary>Full (THROW DECK) 表示中でカメラ休止の推定消費 (W)。仕様書 3.10。</summary>
    public double FullWatts { get; set; } = 0.03;
    /// <summary>ThreeRingHud 表示中でカメラ休止の推定消費 (W)。仕様書 3.10。</summary>
    public double ThreeRingHudWatts { get; set; } = 0.02;
    /// <summary>TopEdgeSensor 格納中でカメラ休止の推定消費 (W)。仕様書 3.10。</summary>
    public double EdgeSensorWatts { get; set; } = 0.01;
    /// <summary>カメラ稼働中、推論 FPS が 0 付近の推定消費 (W)。</summary>
    public double ActiveMinWatts { get; set; } = 0.47;
    /// <summary>カメラ稼働中、active_fps で推論している時の推定消費 (W)。</summary>
    public double ActiveMaxWatts { get; set; } = 0.70;
    /// <summary>power_consumption_log.csv への記録を行うか。</summary>
    public bool LogEnabled { get; set; } = true;
    /// <summary>ログファイル名 (アプリ実行フォルダ直下)。</summary>
    public string LogFileName { get; set; } = "power_consumption_log.csv";
    /// <summary>定期記録の間隔 (秒)。状態遷移時はこれとは別に即時記録する。</summary>
    public double LogIntervalSeconds { get; set; } = 60.0;
    /// <summary>この大きさを超えたら .1.csv へ退避して新しいファイルに切り替える (バイト)。</summary>
    public long LogMaxBytes { get; set; } = 10L * 1024 * 1024;
}

public sealed class HookSettings
{
    /// <summary>
    /// Copilot キーに加えて代替キー (Right Ctrl = 0xA3, F12 = 0x7B) も吸収して HUD 切替に使う (仕様書 6.3)。
    /// システム全体で他アプリのショートカットを奪うため既定は false。
    /// </summary>
    public bool AlternateHudKeysEnabled { get; set; }
    /// <summary>
    /// フォトアプリで同じ写真をこの秒数以上表示し続けた時だけ、THROW DECK への装填とオートウェイクを行う (既定 2.0)。
    /// 写真を次々スライドして閲覧しているだけではカメラを起こさない。0 以下なら従来どおり開いた時点で装填する。
    /// </summary>
    public double PhotoDwellSeconds { get; set; } = 2.0;
    /// <summary>
    /// Windows フォトで画像・動画を開いた際に Recent フォルダを走査して THROW DECK へ自動装填・オートウェイクするか (既定 false)。
    /// 意図しない装填やカメラ起床を防ぐため既定は OFF とし、必要な利用者のみ有効化する。HotSync では同期しない。
    /// </summary>
    public bool PhotoAutoLoadEnabled { get; set; } = false;
}

/// <summary>
/// 共有フォルダ (Google Drive / OneDrive 等) を介した暗号化遠隔送受信の設定。
/// 初期設定は OFF (Enabled = false)。HotSync では同期しない (PC ごとのパス・合言葉のため)。
/// 合言葉は Windows DPAPI (CurrentUser) で保護した Base64 文字列 (encrypted_passphrase) のみを settings.json に保存し、平文では残さない。
/// </summary>
public sealed class SharedBoxSettings
{
    private string _passphrase = "";

    /// <summary>共有フォルダ連携を有効にするか (既定 false)。</summary>
    public bool Enabled { get; set; }

    /// <summary>Google ドライブ等の共有フォルダのローカルパス。</summary>
    public string FolderPath { get; set; } = "";

    /// <summary>暗号化・復号に使う共通の合言葉 (メモリ上のみ保持し、JSON には直接出力しない)。</summary>
    [JsonIgnore]
    public string Passphrase
    {
        get => _passphrase;
        set => _passphrase = value ?? "";
    }

    /// <summary>DPAPI (CurrentUser) で保護された合言葉の Base64 文字列。</summary>
    [JsonPropertyName("encrypted_passphrase")]
    public string EncryptedPassphrase
    {
        get => DpapiSecretProtector.ProtectString(_passphrase);
        set
        {
            string unprotected = DpapiSecretProtector.UnprotectString(value);
            if (!string.IsNullOrEmpty(unprotected) || string.IsNullOrEmpty(_passphrase))
            {
                _passphrase = unprotected;
                NeedsPassphraseMigration = false;
            }
        }
    }

    /// <summary>旧版の平文 passphrase からの自動移行用 (読み込みのみ受け付け、保存時は出力しない)。</summary>
    [JsonPropertyName("passphrase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyPlainPassphrase
    {
        get => null;
        set
        {
            if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(_passphrase))
            {
                _passphrase = value;
                NeedsPassphraseMigration = true;
            }
        }
    }

    /// <summary>旧平文フィールドから読み込まれたため DPAPI 形式への書き戻しが必要か。</summary>
    [JsonIgnore]
    internal bool NeedsPassphraseMigration { get; set; }

    /// <summary>受信・復号が完了した共有フォルダ上の暗号化ファイルを自動削除するか (既定 true)。</summary>
    public bool DeleteAfterReceive { get; set; } = true;
}

/// <summary>
/// Windows DPAPI (DataProtectionScope.CurrentUser) を用いて設定ファイル内の秘密文字列を保護するヘルパー。
/// 同一 Windows ユーザーアカウント以外では復号できないため、settings.json 流出時の合言葉漏洩を防ぐ。
/// </summary>
internal static class DpapiSecretProtector
{
    private static readonly byte[] s_entropy = "1210M14R10.SharedBox.Passphrase.v1"u8.ToArray();

    public static string ProtectString(string? plain)
    {
        if (string.IsNullOrEmpty(plain))
        {
            return "";
        }

        byte[] plainBytes = Encoding.UTF8.GetBytes(plain);
        try
        {
            byte[] cipher = ProtectedData.Protect(plainBytes, s_entropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(cipher);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public static string UnprotectString(string? base64Cipher)
    {
        if (string.IsNullOrWhiteSpace(base64Cipher))
        {
            return "";
        }

        try
        {
            byte[] cipher = Convert.FromBase64String(base64Cipher.Trim());
            byte[] plainBytes = ProtectedData.Unprotect(cipher, s_entropy, DataProtectionScope.CurrentUser);
            try
            {
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or PlatformNotSupportedException)
        {
            Debug.WriteLine("[ WARN ] DPAPI unprotect failed: " + ex.Message);
            return "";
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext
{
}
