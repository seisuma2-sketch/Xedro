using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Velopack;

namespace _1210M14R10;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\1210M14R10.SingleInstance";
    private const string CrashLogFileName = "crash.log";

    private static Mutex? s_singleInstanceMutex;

    /// <summary>起動時に読み込んだ設定 (settings.json)。</summary>
    public static AppSettings Settings { get; private set; } = new();

    /// <summary>起動時に自プロセスへ適用した EcoQoS の結果。</summary>
    public static EcoQosResult EcoQosStatus { get; private set; }

    /// <summary>起動時に電源モードオーバーレイを元へ戻した結果 (戻すものが無ければ null)。MainWindow がイベント ログへ出す。</summary>
    public static string? PowerOverlayRestoreMessage { get; private set; }

    /// <summary>Windows の起動時 (Run キー、引数 --startup) に起動された: MiniCapsule で静かに起動する。</summary>
    public static bool LaunchedAtStartup { get; private set; }

    /// <summary>エクスプローラーの「送る」(引数 --send + パス) で起動された時のパス (起動後に THROW DECK へ装填する)。</summary>
    public static string[] PendingSendPaths { get; private set; } = Array.Empty<string>();

    [STAThread]
    public static int Main(string[] args)
    {
        // Velopack のインストール / 更新 / アンインストール フックは他の処理より先に実行する必要がある。
        // アンインストール時にはスタートアップ登録と「送る」ショートカットを自動解除する。
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => CleanupOnUninstall())
            .Run();

        if (HasArgument(args, WindowsIntegration.RegisterFirewallArgument))
        {
            return RunFirewallRegistrationMode();
        }

        ParseArguments(args);

        s_singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            s_singleInstanceMutex.Dispose();
            s_singleInstanceMutex = null;
            // 既に動いている: 「送る」で選ばれたファイルは動作中のインスタンスへ渡して終える (2 つ目は起動しない)。
            if (PendingSendPaths.Length > 0)
            {
                SendToPipeServer.TrySend(PendingSendPaths);
            }

            return 0;
        }

        try
        {
            // 仕様書 3.2 / 3.3: C# メインプロセス自身にも効率モード + E コア固定を適用する。
            EcoQosStatus = EcoQos.ApplyToCurrentProcess();
            // 利用者の settings.json は AppPaths.DataDirectory に置く (Velopack の更新で消えないように。仕様書 8.2)。
            AppPaths.EnsureUserSettings();
            // 前回の転送中に異常終了して、電源モードオーバーレイや一時退避した Wi-Fi が残っていれば元へ戻す。
            PowerOverlayRestoreMessage = TransferPowerGuard.RestorePendingAtStartup();
            if (TransferWlanGuard.RestorePendingAtStartup() is string wlanRestoreMessage)
            {
                AppEventLog.Write(DateTime.Now, wlanRestoreMessage);
            }
            Settings = AppSettings.Load(AppPaths.SettingsPath);
            // 前の版の settings.json なら、版ごとの既定値の変更 (1.2.9: 受信の保存先をダウンロード フォルダへ) を 1 回だけ当てはめる。
            Settings.MigrateFromOlderVersion(AppPaths.SettingsPath, AppVersion.Current);

            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }
        finally
        {
            // 再起動時などに既に解放済みでも null 参照にならないよう共通メソッドで安全に解放する。
            ReleaseSingleInstanceMutexForRestart();
        }
    }

    /// <summary>起動時の単一インスタンス Mutex を解放する (アプリ再起動時に新プロセスが即座に起動できるようにするため)。</summary>
    public static void ReleaseSingleInstanceMutexForRestart()
    {
        Mutex? mutex = Interlocked.Exchange(ref s_singleInstanceMutex, null);
        if (mutex == null)
        {
            return;
        }

        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 別スレッドからの呼び出し等は無視して破棄へ進む
        }
        catch (ObjectDisposedException)
        {
            // 既に破棄済みなら無視
        }

        mutex.Dispose();
    }

    /// <summary>--startup と、--send 以降のファイル パス (または外部連携の AUTO_SEND| 付きペイロード) を読む。</summary>
    private static void ParseArguments(string[] args)
    {
        var paths = new System.Collections.Generic.List<string>();
        bool sending = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, WindowsIntegration.StartupArgument, StringComparison.OrdinalIgnoreCase))
            {
                LaunchedAtStartup = true;
            }
            else if (string.Equals(arg, WindowsIntegration.SendArgument, StringComparison.OrdinalIgnoreCase))
            {
                sending = true;
            }
            else if (sending || arg.StartsWith(WindowsIntegration.AutoSendPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string? payload = SendToPipeServer.NormalizePayload(arg);
                if (payload != null)
                {
                    paths.Add(payload);
                }
            }
        }

        PendingSendPaths = paths.ToArray();
    }

    /// <summary>アンインストール時にスタートアップ登録と「送る」メニューを自動解除する。</summary>
    private static void CleanupOnUninstall()
    {
        WindowsIntegration.TrySetStartup(false, out _);
        WindowsIntegration.TryUnregisterSendTo(out _);
    }

    /// <summary>管理者昇格 (--register-firewall) で呼び出された時: COM API で受信許可規則を登録して即終了する。</summary>
    private static int RunFirewallRegistrationMode()
    {
        AppPaths.EnsureUserSettings();
        AppSettings settings = AppSettings.Load(AppPaths.SettingsPath);
        bool ok = FirewallInspector.TryRegisterInboundRules(
            WindowsIntegration.ExecutablePath,
            settings.Network.TcpControlPort,
            settings.Network.TcpDataPort,
            out string? error);
        if (!ok && !string.IsNullOrEmpty(error))
        {
            WriteCrashLog(new InvalidOperationException("Firewall registration failed: " + error));
        }

        return ok ? 0 : 1;
    }

    private static bool HasArgument(string[] args, string target)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>起動時に渡された「送る」のパスを受け取り、以後は空にする (二重に装填しない)。</summary>
    public static string[] TakePendingSendPaths()
    {
        string[] paths = PendingSendPaths;
        PendingSendPaths = Array.Empty<string>();
        return paths;
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog(e.Exception);

        // 常駐ユーティリティのため UI スレッドの単発例外では終了しない。
        // 致命的な例外 (メモリ不足など) はプロセスを継続できないため処理済みにしない。
        e.Handled = e.Exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    }

    private static void WriteCrashLog(Exception exception)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [ FAIL ] {exception}{Environment.NewLine}";
        Debug.WriteLine(line);
        try
        {
            File.AppendAllText(Path.Combine(AppPaths.DataDirectory, CrashLogFileName), line, Encoding.UTF8);
        }
        catch (IOException)
        {
            // ログ書き込み自体の失敗は無視する (読み取り専用メディアからの起動など)。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }
}
