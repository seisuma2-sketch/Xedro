using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;

namespace _1210M14R10;

/// <summary>
/// エクスプローラーの「送る (Send to)」と Windows のスタートアップへの登録 (仕様書 6.4)。外部プロセス (reg / schtasks 等) は使わず、
/// ショートカットは IShellLinkW (COM)、スタートアップは HKCU の Run キー (Microsoft.Win32.Registry) で直接書く (CLAUDE.md 5)。
/// </summary>
internal static class WindowsIntegration
{
    /// <summary>「送る」から起動された時の引数 (後ろに選んだファイルのパスが続く)。</summary>
    public const string SendArgument = "--send";
    /// <summary>Windows の起動時に MiniCapsule で静かに起動する引数。</summary>
    public const string StartupArgument = "--startup";
    /// <summary>管理者権限へ昇格してファイアウォール受信許可規則を登録し、即座に終了する引数。</summary>
    public const string RegisterFirewallArgument = "--register-firewall";
    /// <summary>外部コンパニオンアプリから「装填 + 即時自動送信」を指示するペイロード接頭辞。</summary>
    public const string AutoSendPrefix = "AUTO_SEND|";

    private const string SendToShortcutName = "Xedro (THROW DECK).lnk";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Xedro";
    private static readonly Guid s_clsidShellLink = new("00021401-0000-0000-C000-000000000046");

    /// <summary>このアプリの実行ファイル (Velopack 版は &lt;ルート&gt;\current\1210M14R10.exe で、更新しても変わらない)。</summary>
    public static string? ExecutablePath => Environment.ProcessPath;

    private static string SendToShortcutPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), SendToShortcutName);

    // ==================================================================
    // 送る (Send to)
    // ==================================================================

    public static bool IsSendToRegistered => File.Exists(SendToShortcutPath);

    /// <summary>「送る」フォルダへこのアプリのショートカット (引数 --send) を作る。失敗は error に入れて false。</summary>
    public static bool TryRegisterSendTo(out string? error)
    {
        string? exe = ExecutablePath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            error = "executable path unknown";
            return false;
        }

        Type? type = Type.GetTypeFromCLSID(s_clsidShellLink, false);
        if (type == null)
        {
            error = "ShellLink is not available";
            return false;
        }

        object? shellLink = null;
        try
        {
            shellLink = Activator.CreateInstance(type);
            if (shellLink is not IShellLinkW link || shellLink is not IPersistFile persist)
            {
                error = "ShellLink interfaces are not available";
                return false;
            }

            ThrowIfFailed(link.SetPath(exe));
            ThrowIfFailed(link.SetArguments(SendArgument));
            ThrowIfFailed(link.SetWorkingDirectory(Path.GetDirectoryName(exe) ?? ""));
            ThrowIfFailed(link.SetDescription("Xedro の THROW DECK に装填する (接続中ならそのまま送信)"));
            ThrowIfFailed(link.SetIconLocation(exe, 0));
            Directory.CreateDirectory(Path.GetDirectoryName(SendToShortcutPath)!);
            persist.Save(SendToShortcutPath, true);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (shellLink != null)
            {
                Marshal.FinalReleaseComObject(shellLink);
            }
        }
    }

    public static bool TryUnregisterSendTo(out string? error)
    {
        try
        {
            if (File.Exists(SendToShortcutPath))
            {
                File.Delete(SendToShortcutPath);
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void ThrowIfFailed(int hr)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
    }

    // ==================================================================
    // スタートアップ (HKCU\Software\Microsoft\Windows\CurrentVersion\Run)
    // ==================================================================

    /// <summary>Run キーに、今の実行ファイルを指す値が登録されているか。</summary>
    public static bool IsStartupRegistered
    {
        get
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(RunValueName) is string value && value.Length > 0;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                Debug.WriteLine($"[ WARN ] Run key read failed: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// 登録済みの値が別の場所の実行ファイル (移動前のフォルダ等) を指していれば、今の実行ファイルへ書き直す。
    /// 起動時に 1 回だけ呼ぶ。登録していなければ何もしない。
    /// </summary>
    public static void RefreshStartupPath()
    {
        string? exe = ExecutablePath;
        if (string.IsNullOrEmpty(exe))
        {
            return;
        }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(RunValueName) is string value && value.Length > 0 && !string.Equals(value, BuildRunCommand(exe), StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(RunValueName, BuildRunCommand(exe), RegistryValueKind.String);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Debug.WriteLine($"[ WARN ] Run key refresh failed: {ex.Message}");
        }
    }

    public static bool TrySetStartup(bool enabled, out string? error)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (enabled)
            {
                string? exe = ExecutablePath;
                if (string.IsNullOrEmpty(exe))
                {
                    error = "executable path unknown";
                    return false;
                }

                key.SetValue(RunValueName, BuildRunCommand(exe), RegistryValueKind.String);
            }
            else if (key.GetValue(RunValueName) != null)
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string BuildRunCommand(string exe) => "\"" + exe + "\" " + StartupArgument;

    // ==================================================================
    // ファイアウォール受信許可のアプリ内 1 クリック登録 (自己 UAC 昇格 + COM)
    // ==================================================================

    /// <summary>
    /// 自アプリの実行ファイルを管理者権限 (UAC) で "--register-firewall" 付き起動し、COM API で受信許可規則を登録させる。
    /// 外部シェル (cmd / PowerShell / netsh) は一切使わない。キャンセル時は cancelled = true。
    /// </summary>
    public static async Task<(bool Succeeded, bool Cancelled, string? Error)> RunElevatedFirewallSetupAsync()
    {
        string? exe = ExecutablePath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            return (false, false, "executable path unknown");
        }

        var startInfo = new ProcessStartInfo(exe)
        {
            Arguments = RegisterFirewallArgument,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
        };

        try
        {
            using Process? process = Process.Start(startInfo);
            if (process == null)
            {
                return (false, false, "could not start elevated helper");
            }

            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode == 0
                ? (true, false, null)
                : (false, false, "firewall rule registration failed (exit code " + process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: ユーザーが UAC ダイアログで「いいえ」を押した。
            return (false, true, null);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, false, ex.Message);
        }
    }

    // ==================================================================
    // COM: IShellLinkW (vtable の順番どおりに全メソッドを宣言する)
    // ==================================================================

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig]
        int GetPath(IntPtr pszFile, int cch, IntPtr pfd, uint fFlags);

        [PreserveSig]
        int GetIDList(out IntPtr ppidl);

        [PreserveSig]
        int SetIDList(IntPtr pidl);

        [PreserveSig]
        int GetDescription(IntPtr pszName, int cch);

        [PreserveSig]
        int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);

        [PreserveSig]
        int GetWorkingDirectory(IntPtr pszDir, int cch);

        [PreserveSig]
        int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);

        [PreserveSig]
        int GetArguments(IntPtr pszArgs, int cch);

        [PreserveSig]
        int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);

        [PreserveSig]
        int GetHotkey(out ushort pwHotkey);

        [PreserveSig]
        int SetHotkey(ushort wHotkey);

        [PreserveSig]
        int GetShowCmd(out int piShowCmd);

        [PreserveSig]
        int SetShowCmd(int iShowCmd);

        [PreserveSig]
        int GetIconLocation(IntPtr pszIconPath, int cch, out int piIcon);

        [PreserveSig]
        int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);

        [PreserveSig]
        int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);

        [PreserveSig]
        int Resolve(IntPtr hwnd, uint fFlags);

        [PreserveSig]
        int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}

/// <summary>
/// 「送る」で 2 つ目のプロセスとして起動された時に、選ばれたファイルのパスを動作中の 1210M14R10 へ渡す名前付きパイプ。
/// 待ち受けは WaitForConnectionAsync (カーネル待機。ポーリングしない)。PipeOptions.CurrentUserOnly で同じ利用者からの接続だけを受ける。
/// 1 回の接続 = 1 回の送る操作で、UTF-8 の 1 行 1 パス (最大 MaxPaths 件 / MaxPayloadBytes)。
/// </summary>
internal sealed class SendToPipeServer : IDisposable
{
    private const int MaxPaths = 1000;
    private const int MaxPayloadBytes = 1024 * 1024;
    private static readonly TimeSpan ClientConnectTimeout = TimeSpan.FromSeconds(3);

    private readonly Dispatcher _dispatcher;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public SendToPipeServer(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    /// <summary>「送る」で渡されたパス一覧 (UI スレッドで発火)。</summary>
    public event Action<string[]>? PathsReceived;

    /// <summary>このセッションの利用者ごとのパイプ名 (別のログオン セッションとは混ざらない)。</summary>
    private static string PipeName => "1210M14R10.SendTo." + Process.GetCurrentProcess().SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public void Start()
    {
        if (_cts != null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;
        _loop = Task.Run(() => ListenLoopAsync(token), token);
    }

    public void Dispose()
    {
        CancellationTokenSource? cts = _cts;
        _cts = null;
        if (cts == null)
        {
            return;
        }

        cts.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 取り消しによる終了。
        }

        cts.Dispose();
        PathsReceived = null;
    }

    private async Task ListenLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (IOException ex)
            {
                // 同じ名前のパイプを別のインスタンスが持っている (単一インスタンスの Mutex を通らない起動) など。
                Debug.WriteLine($"[ WARN ] Send-to pipe could not be created: {ex.Message}");
                return;
            }

            // D-04: DisposeAsync の継続も UI スレッドへ戻さない。
            await using (server.ConfigureAwait(false))
            {
                try
                {
                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    string[] paths = await ReadPathsAsync(server, token).ConfigureAwait(false);
                    if (paths.Length > 0)
                    {
                        _ = _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => PathsReceived?.Invoke(paths)));
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException ex)
                {
                    Debug.WriteLine($"[ WARN ] Send-to pipe read failed: {ex.Message}");
                }
            }
        }
    }

    private static async Task<string[]> ReadPathsAsync(Stream stream, CancellationToken token)
    {
        var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaxPayloadBytes)
            {
                throw new IOException("send-to payload too large");
            }

            buffer.Write(chunk, 0, read);
        }

        string text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        var paths = new List<string>();
        foreach (string line in text.Split('\n'))
        {
            string? payload = NormalizePayload(line);
            if (payload != null)
            {
                paths.Add(payload);
                if (paths.Count >= MaxPaths)
                {
                    break;
                }
            }
        }

        return paths.ToArray();
    }

    /// <summary>
    /// 受信した 1 行のペイロード (通常パスまたは "AUTO_SEND|パス") を検証し、有効な完全修飾パスなら正規化した文字列を返す。
    /// 無効な場合は null を返す。
    /// </summary>
    public static string? NormalizePayload(string raw)
    {
        if (!TryParsePayload(raw, out string path, out bool autoSend))
        {
            return null;
        }

        return autoSend ? WindowsIntegration.AutoSendPrefix + path : path;
    }

    /// <summary>
    /// ペイロード文字列から "AUTO_SEND|" プレフィックスの有無と対象の完全修飾パスを取り出す。
    /// V-12: 受け付けるのは、ローカル ドライブの完全修飾パス (ドライブ文字 + ':' + 区切り) で、実在するファイル / フォルダのうち
    /// シンボリック リンク / ジャンクション (再解析ポイント) でないものだけ。デバイス パス (\\.\ / \\?\)、UNC パス (\\server\share)、
    /// 代替データ ストリーム (ドライブ以外の ':')、相対パスは拒否する。
    /// </summary>
    public static bool TryParsePayload(string raw, out string path, out bool autoSend)
    {
        path = "";
        autoSend = false;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim('\r', '\n', ' ', '\0', '"');
        if (trimmed.StartsWith(WindowsIntegration.AutoSendPrefix, StringComparison.OrdinalIgnoreCase))
        {
            autoSend = true;
            trimmed = trimmed.Substring(WindowsIntegration.AutoSendPrefix.Length).Trim(' ', '"');
        }

        if (trimmed.Length == 0 || trimmed.Length >= 32768 || !IsLocalDrivePath(trimmed))
        {
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return false;
        }

        // 正規化 (".." の解決) の後も同じ条件を満たし、実在する通常のファイル / フォルダであること。
        if (!IsLocalDrivePath(full) || !IsExistingNonReparseEntry(full))
        {
            return false;
        }

        path = full;
        return true;
    }

    /// <summary>V-12: "X:\..." / "X:/..." の形のローカル ドライブの完全修飾パスか (デバイス / UNC / 代替データ ストリームは false)。</summary>
    internal static bool IsLocalDrivePath(string value)
    {
        if (value.Length < 3 ||
            !char.IsAsciiLetter(value[0]) ||
            value[1] != ':' ||
            (value[2] != '\\' && value[2] != '/') ||
            !Path.IsPathFullyQualified(value))
        {
            return false;
        }

        // ドライブ文字以外の ':' は代替データ ストリームの指定のため受け付けない。
        return value.IndexOf(':', 2) < 0;
    }

    /// <summary>V-12: 実在するファイル / フォルダで、再解析ポイント (シンボリック リンク / ジャンクション) でないか。</summary>
    internal static bool IsExistingNonReparseEntry(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                return false;
            }

            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            // 親ディレクトリ鎖にシンボリックリンク / ジャンクションが含まれる場合も拒否する。
            string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(fullPath));
            while (!string.IsNullOrEmpty(parent))
            {
                string? next = Path.GetDirectoryName(parent);
                if (string.IsNullOrEmpty(next) || string.Equals(next, parent, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                parent = next;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>V-12: "AUTO_SEND|" を受けた時の扱い。</summary>
    public enum AutoSendVerdict
    {
        /// <summary>そのまま送信する (allow_pipe_auto_send が true で、接続中の相手が信頼済み)。</summary>
        Send,
        /// <summary>装填だけ: allow_pipe_auto_send が false (既定)。</summary>
        LoadDisabled,
        /// <summary>装填だけ: ブロードキャスト モード (複数の相手への一括送信は自動では行わない)。</summary>
        LoadBroadcast,
        /// <summary>装填だけ: 接続中の相手が信頼済みでない。</summary>
        LoadUntrusted,
        /// <summary>装填だけ: 接続中の相手がいない。</summary>
        LoadNoPeer,
    }

    /// <summary>V-12: "AUTO_SEND|" の扱いを決める (送信はユーザーの明示の許可 + 信頼済みの相手 + 1 対 1 の接続の時だけ)。</summary>
    public static AutoSendVerdict EvaluateAutoSend(bool allowPipeAutoSend, bool broadcastMode, bool connected, bool peerTrusted)
    {
        if (!allowPipeAutoSend)
        {
            return AutoSendVerdict.LoadDisabled;
        }

        if (broadcastMode)
        {
            return AutoSendVerdict.LoadBroadcast;
        }

        if (!connected)
        {
            return AutoSendVerdict.LoadNoPeer;
        }

        return peerTrusted ? AutoSendVerdict.Send : AutoSendVerdict.LoadUntrusted;
    }

    /// <summary>2 つ目のプロセスから: 動作中のインスタンスへパスを渡す。渡せなければ false。</summary>
    public static bool TrySend(IReadOnlyList<string> paths)
    {
        var builder = new StringBuilder();
        for (int i = 0; i < paths.Count && i < MaxPaths; i++)
        {
            builder.Append(paths[i]).Append('\n');
        }

        byte[] payload = Encoding.UTF8.GetBytes(builder.ToString());
        if (payload.Length > MaxPayloadBytes)
        {
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect((int)ClientConnectTimeout.TotalMilliseconds);
            client.Write(payload, 0, payload.Length);
            client.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[ WARN ] Send-to forward failed: {ex.Message}");
            return false;
        }
    }
}
