using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>リモート PC から受信したクリップボード内容の適用結果。</summary>
public enum ClipboardApplyResult
{
    /// <summary>ローカルのクリップボードへ書き込めた。</summary>
    Applied,
    /// <summary>他プロセスがクリップボードを開いていて書き込めなかった (時間を置けば適用できる)。</summary>
    Busy,
    /// <summary>内容が壊れていて適用できない (再試行しても成功しない)。</summary>
    Invalid,
}

public enum ClipboardContentKind
{
    Other,
    Text,
    Image,
    FileDrop,
}

/// <summary>WM_CLIPBOARDUPDATE 受信時のクリップボード内容。</summary>
public sealed class ClipboardSnapshot
{
    public ClipboardSnapshot(uint sequenceNumber, ClipboardContentKind kind, string? text, string[]? filePaths, byte[]? pngBytes)
    {
        SequenceNumber = sequenceNumber;
        Kind = kind;
        Text = text;
        FilePaths = filePaths;
        PngBytes = pngBytes;
    }

    public uint SequenceNumber { get; }
    public ClipboardContentKind Kind { get; }
    /// <summary>テキスト本文 (CaptureClipboardContent が true の時のみ)。</summary>
    public string? Text { get; }
    /// <summary>CF_HDROP のファイルパス一覧 (THROW DECK への自動装填に使うため常に取得する)。</summary>
    public string[]? FilePaths { get; }
    /// <summary>PNG 圧縮済み画像 (CaptureClipboardContent が true の時のみ)。</summary>
    public byte[]? PngBytes { get; }
}

/// <summary>
/// 待機電力 0W のイベント駆動システムフック (仕様書 6 章)。
/// - EVENT_SYSTEM_FOREGROUND: フォトアプリ検知 + Recent .lnk 解析 (Ctrl+C 不使用)
/// - WM_CLIPBOARDUPDATE: メッセージ専用ウィンドウでクリップボード監視 (リモート適用時の無限ループ防止付き。
///   常時同期を行わない間 (FeatureFlags.EnableClipboardAutoSync = false) は登録しない。送信は CaptureClipboardNow のオンデマンドのみ)
/// - WH_KEYBOARD_LL: Copilot キー (VK_F23) 吸収、仮想デスクトップ切替検知
/// UI スレッドで生成・Start すること。各イベントは UI スレッドで発火する。
/// </summary>
public sealed unsafe class SystemHookWatcher : IDisposable
{
    private const int RecentShortcutScanLimit = 10;
    private static readonly TimeSpan RecentShortcutMaxAge = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PhotoResolveDelay = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan DuplicatePhotoWindow = TimeSpan.FromSeconds(5);
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private const uint StgmRead = 0x00000000;
    private const uint SlgpUncPriority = 0x0002;
    private const int ShortcutPathCapacity = 1024;
    // 他プロセスがクリップボードを開いている (CLIPBRD_E_CANT_OPEN) 場合の再試行。最悪 5 x 40ms だけ UI スレッドを待たせる。
    private const int ClipboardRetryTimes = 5;
    private const int ClipboardRetryDelayMs = 40;

    private static readonly string[] s_mediaExtensions =
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".heic", ".heif", ".tif", ".tiff", ".mp4", ".mov",
    };

    private static SystemHookWatcher? s_instance;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _photoResolveTimer;
    // フォトアプリで同じ写真が表示され続けているかを確かめるワンショット タイマー (フォトアプリが前面にある間だけ動かす)。
    private readonly DispatcherTimer _photoDwellTimer;
    private TimeSpan _photoDwell = TimeSpan.FromSeconds(2);
    // 静止を確かめている写真 (Recent から得た実体パス) と、その時のフォトアプリのウィンドウ / タイトル。
    private string? _dwellPhotoPath;
    private IntPtr _dwellWindow;
    private string? _dwellTitle;
    private readonly Action _raiseCopilotKeyAction;
    private readonly Action _raiseDesktopLeftAction;
    private readonly Action _raiseDesktopRightAction;

    private IntPtr _foregroundHook;
    private HwndSource? _clipboardSink;
    private bool _clipboardListenerRegistered;

    private Thread? _keyboardHookThread;
    private uint _keyboardHookThreadId;
    private IntPtr _keyboardHook;
    private readonly ManualResetEventSlim _keyboardHookReady = new(false);

    // キーボードフックスレッドからのみアクセスする状態
    private bool _copilotKeyHeld;
    private bool _alternateKeyHeld;
    private bool _suppressStartMenuOnWinUp;

    private volatile bool _alternateHudKeysEnabled;
    private volatile bool _photoAutoLoadEnabled;
    private bool _isUpdatingFromRemote;
    // リモート適用で進んだシーケンス番号の範囲 (start, end]。OLE の遅延レンダリング等で複数回進んでもすべて自分の更新とみなす。
    private uint _remoteSequenceStart;
    private uint _remoteSequenceEnd;
    private string? _lastPhotoPath;
    private DateTime _lastPhotoUtc;
    private bool _started;
    private bool _disposed;
    // スクショ即装填 (ui.auto_load_screenshot) のためにコピーの通知を受けるか。常時同期が無効の間はこれが true の時だけ監視を登録する。
    private bool _clipboardWatchWanted;

    public SystemHookWatcher()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _photoResolveTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = PhotoResolveDelay };
        _photoResolveTimer.Tick += OnPhotoResolveTimerTick;
        _photoDwellTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = _photoDwell };
        _photoDwellTimer.Tick += OnPhotoDwellTimerTick;
        _raiseCopilotKeyAction = RaiseCopilotKeyPressed;
        _raiseDesktopLeftAction = RaiseDesktopSwitchedLeft;
        _raiseDesktopRightAction = RaiseDesktopSwitchedRight;
    }

    /// <summary>フォトアプリで画像 / 動画が開かれた (実体ファイルの絶対パス)。</summary>
    public event Action<string>? PhotoOpened;

    /// <summary>ローカルでクリップボードが更新された (リモート適用分は通知しない)。</summary>
    public event Action<ClipboardSnapshot>? ClipboardChanged;

    /// <summary>Copilot キー (または有効時は代替キー) が押された。OS 既定の動作は吸収済み。</summary>
    public event Action? CopilotKeyPressed;

    /// <summary>ユーザーが Ctrl + Win + 左右キーで仮想デスクトップを切り替えた (-1: 左, +1: 右)。</summary>
    public event Action<int>? VirtualDesktopSwitched;

    /// <summary>
    /// 他プロセスのウィンドウが前面になった (EVENT_SYSTEM_FOREGROUND)。別の仮想デスクトップのウィンドウがアクティブになった時や、
    /// タスクビューから切り替えた時にメインウィンドウを現在の仮想デスクトップへ追従させるために使う。UI スレッドで発火する。
    /// </summary>
    public event Action? ForegroundChanged;

    /// <summary>true の場合、ClipboardSnapshot にテキスト / PNG 本体を格納する。false なら種別のみ (ファイルのパス一覧は常に格納する)。</summary>
    public bool CaptureClipboardContent { get; set; }

    /// <summary>
    /// true の場合、Copilot キーに加えて代替キー (Right Ctrl = 0xA3, F12 = 0x7B) も吸収して HUD 展開に使う。
    /// 他アプリのショートカットを奪うため既定は false。
    /// </summary>
    public bool AlternateHudKeysEnabled
    {
        get => _alternateHudKeysEnabled;
        set => _alternateHudKeysEnabled = value;
    }

    /// <summary>
    /// Windows フォトで画像・動画を開いた際に Recent フォルダを走査して PhotoOpened を発火するか (既定 false)。
    /// </summary>
    public bool PhotoAutoLoadEnabled
    {
        get => _photoAutoLoadEnabled;
        set
        {
            _photoAutoLoadEnabled = value;
            if (!value && _started && !_disposed)
            {
                _photoResolveTimer.Stop();
                CancelPhotoDwell();
            }
        }
    }

    /// <summary>
    /// フォトアプリで同じ写真をこの時間以上表示し続けた時だけ PhotoOpened を発火する (hook.photo_dwell_seconds)。
    /// 写真を次々スライドして閲覧している間 (タイトルが変わる間) は発火しない。Zero 以下なら開いた時点で発火する。
    /// </summary>
    public TimeSpan PhotoDwell
    {
        get => _photoDwell;
        set
        {
            _photoDwell = value > TimeSpan.Zero ? value : TimeSpan.Zero;
            if (_photoDwell > TimeSpan.Zero)
            {
                _photoDwellTimer.Interval = _photoDwell;
            }
        }
    }

    public bool IsForegroundHookActive => _foregroundHook != IntPtr.Zero;
    public bool IsClipboardListenerActive => _clipboardListenerRegistered;
    public bool IsKeyboardHookActive => _keyboardHook != IntPtr.Zero;

    /// <summary>すべてのフックを登録する。UI スレッドから呼ぶこと。</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _dispatcher.VerifyAccess();
        if (_started)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref s_instance, this, null) != null)
        {
            throw new InvalidOperationException("SystemHookWatcher supports a single active instance per process.");
        }

        _started = true;
        StartForegroundHook();
        // クリップボードはオンデマンド送信だけ (FeatureFlags.EnableClipboardAutoSync = false)。常時同期をしない間は
        // WM_CLIPBOARDUPDATE の監視自体を登録しない (コピーのたびにプロセスを起こさない)。
        // スクショ即装填が ON の時だけは、画像のコピーを知るために監視を登録する (SetClipboardWatch)。
        if (FeatureFlags.EnableClipboardAutoSync || _clipboardWatchWanted)
        {
            StartClipboardListener();
        }

        StartKeyboardHookThread();
    }

    /// <summary>クリップボード共有 (受信内容の適用) を有効にするか (既定 false)。</summary>
    public bool ClipboardShareEnabled { get; set; }

    /// <summary>
    /// リモート PC から受信したテキストをローカルクリップボードへ適用する。
    /// 自身の WM_CLIPBOARDUPDATE は再送しない (無限ピンポンループ防止)。
    /// </summary>
    /// <returns>適用できた場合 Applied。他プロセスがクリップボードを占有し続けた場合は Busy。</returns>
    public ClipboardApplyResult ApplyRemoteText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!FeatureFlags.EnableClipboardShare || !ClipboardShareEnabled)
        {
            return ClipboardApplyResult.Invalid;
        }

        var data = new DataObject();
        data.SetText(text, TextDataFormat.UnicodeText);
        return ApplyRemote(data);
    }

    /// <summary>リモート PC から受信したファイル一覧 (ローカル保存済みパス) を CF_HDROP として適用する。</summary>
    public ClipboardApplyResult ApplyRemoteFiles(string[] localPaths)
    {
        ArgumentNullException.ThrowIfNull(localPaths);
        if (!FeatureFlags.EnableClipboardShare || !ClipboardShareEnabled)
        {
            return ClipboardApplyResult.Invalid;
        }

        var collection = new StringCollection();
        collection.AddRange(localPaths);
        var data = new DataObject();
        data.SetFileDropList(collection);
        return ApplyRemote(data);
    }

    /// <summary>リモート PC から受信した PNG 画像をクリップボードへ適用する。</summary>
    public ClipboardApplyResult ApplyRemoteImagePng(byte[] pngBytes)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (!FeatureFlags.EnableClipboardShare || !ClipboardShareEnabled)
        {
            return ClipboardApplyResult.Invalid;
        }

        BitmapSource image;
        try
        {
            image = DecodePng(pngBytes);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or IOException)
        {
            Debug.WriteLine($"[ WARN ] Remote clipboard image decode failed: {ex.Message}");
            return ClipboardApplyResult.Invalid;
        }

        var data = new DataObject();
        data.SetImage(image);
        return ApplyRemote(data);
    }

    /// <summary>
    /// Ctrl + Win + 左右キーを送出して仮想デスクトップを切り替える (仕様書 1.1 水平スワイプ)。
    /// 送出したキーは注入フラグ付きのため、自身のキーボードフックでは切替検知として扱わない。
    /// </summary>
    public static void SendVirtualDesktopSwitch(bool toRight)
    {
        byte arrow = toRight ? NativeMethods.VK_RIGHT : NativeMethods.VK_LEFT;
        NativeMethods.keybd_event(NativeMethods.VK_CONTROL, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_LWIN, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        NativeMethods.keybd_event(arrow, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        NativeMethods.keybd_event(arrow, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_LWIN, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_CONTROL, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>プレゼン操作モード: スライド送り (Right) / 戻し (Left) キーを送出する。</summary>
    public static void SendSlideNavigation(bool next)
    {
        byte key = next ? NativeMethods.VK_RIGHT : NativeMethods.VK_LEFT;
        NativeMethods.keybd_event(key, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        NativeMethods.keybd_event(key, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>メディア操作モード: 動画・音楽の再生 / 一時停止キー (VK_MEDIA_PLAY_PAUSE) を送出する。</summary>
    public static void SendMediaPlayPause()
    {
        NativeMethods.keybd_event(NativeMethods.VK_MEDIA_PLAY_PAUSE, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_MEDIA_PLAY_PAUSE, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>メディア操作モード: 音量上げ / 下げキーを送出する。</summary>
    public static void SendMediaVolumeStep(bool up)
    {
        byte key = up ? NativeMethods.VK_VOLUME_UP : NativeMethods.VK_VOLUME_DOWN;
        NativeMethods.keybd_event(key, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        NativeMethods.keybd_event(key, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>Web ページ / ドキュメントの縦スクロール (正 = 上へ、負 = 下へ) を送出する。</summary>
    public static void SendVerticalScroll(int wheelDelta)
    {
        if (wheelDelta == 0)
        {
            return;
        }

        NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_WHEEL, 0, 0, wheelDelta, UIntPtr.Zero);
    }

    /// <summary>
    /// 現在のフォアグラウンド アプリへ Ctrl+C を 1 回送出する (選択中テキストのハンドオフ取得用)。
    /// ホットキー由来の Alt / Shift が押下中のまま残らないよう先に解放してから Ctrl+C を送る。
    /// </summary>
    public static void SendCopyShortcut()
    {
        const byte vkShift = 0x10;
        const byte vkMenu = 0x12;
        const byte vkC = 0x43;
        NativeMethods.keybd_event(vkMenu, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        NativeMethods.keybd_event(vkShift, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_CONTROL, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(vkC, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(vkC, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_CONTROL, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _photoResolveTimer.Stop();
        _photoResolveTimer.Tick -= OnPhotoResolveTimerTick;
        _photoDwellTimer.Stop();
        _photoDwellTimer.Tick -= OnPhotoDwellTimerTick;

        StopKeyboardHookThread();

        if (_foregroundHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }

        StopClipboardListener();

        _keyboardHookReady.Dispose();
        Interlocked.CompareExchange(ref s_instance, null, this);

        PhotoOpened = null;
        ClipboardChanged = null;
        CopilotKeyPressed = null;
        VirtualDesktopSwitched = null;
        ForegroundChanged = null;
    }

    // ==================================================================
    // EVENT_SYSTEM_FOREGROUND: フォトアプリ検知
    // ==================================================================

    private void StartForegroundHook()
    {
        _foregroundHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            &ForegroundEventCallback,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        if (_foregroundHook == IntPtr.Zero)
        {
            Debug.WriteLine($"[ FAIL ] SetWinEventHook error={Marshal.GetLastWin32Error()}");
        }
    }

    [UnmanagedCallersOnly]
    private static void ForegroundEventCallback(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        try
        {
            SystemHookWatcher? self = s_instance;
            if (self == null || self._disposed || hwnd == IntPtr.Zero)
            {
                return;
            }

            if (self._photoAutoLoadEnabled && IsPhotosWindow(hwnd))
            {
                // Recent フォルダへの .lnk 書き込みはフォトアプリの前面化より遅れるため、少し待ってから解析する。
                self._photoResolveTimer.Stop();
                self._photoResolveTimer.Start();
            }
            else if (self._photoAutoLoadEnabled)
            {
                // フォトアプリから離れた: 静止の確認をやめる (閲覧しただけの写真は装填しない)。
                self.CancelPhotoDwell();
            }

            self.ForegroundChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ FAIL ] Foreground hook: {ex.Message}");
        }
    }

    private static bool IsPhotosWindow(IntPtr hwnd)
    {
        char* title = stackalloc char[256];
        int titleLength = NativeMethods.GetWindowTextW(hwnd, title, 256);
        if (titleLength > 0)
        {
            var titleSpan = new ReadOnlySpan<char>(title, titleLength);
            if (titleSpan.Contains("フォト", StringComparison.Ordinal) ||
                titleSpan.EndsWith("Photos", StringComparison.OrdinalIgnoreCase) ||
                titleSpan.StartsWith("Microsoft Photos", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint processId);
        if (processId == 0)
        {
            return false;
        }

        IntPtr hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (hProcess == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            char* path = stackalloc char[1024];
            uint pathLength = 1024;
            if (!NativeMethods.QueryFullProcessImageNameW(hProcess, 0, path, ref pathLength) || pathLength == 0)
            {
                return false;
            }

            var pathSpan = new ReadOnlySpan<char>(path, (int)pathLength);
            int lastSeparator = pathSpan.LastIndexOf('\\');
            ReadOnlySpan<char> fileName = lastSeparator >= 0 ? pathSpan[(lastSeparator + 1)..] : pathSpan;
            return fileName.Equals("Microsoft.Photos.exe", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals("Photos.exe", StringComparison.OrdinalIgnoreCase) ||
                   pathSpan.Contains("Microsoft.Windows.Photos", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            NativeMethods.CloseHandle(hProcess);
        }
    }

    private void OnPhotoResolveTimerTick(object? sender, EventArgs e)
    {
        _photoResolveTimer.Stop();
        string? mediaPath = ResolveRecentMediaPath();
        if (mediaPath == null)
        {
            return;
        }

        if (_photoDwell <= TimeSpan.Zero)
        {
            RaisePhotoOpened(mediaPath);
            return;
        }

        // 写真の「閲覧」と「送信意図」を分ける: 同じ写真が photo_dwell_seconds 以上表示され続けた時だけ装填する。
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero || !IsPhotosWindow(foreground))
        {
            CancelPhotoDwell();
            return;
        }

        StartPhotoDwell(mediaPath, foreground, ReadWindowTitle(foreground));
    }

    private void StartPhotoDwell(string mediaPath, IntPtr window, string title)
    {
        _dwellPhotoPath = mediaPath;
        _dwellWindow = window;
        _dwellTitle = title;
        _photoDwellTimer.Stop();
        _photoDwellTimer.Start();
    }

    private void CancelPhotoDwell()
    {
        _photoDwellTimer.Stop();
        _dwellPhotoPath = null;
        _dwellWindow = IntPtr.Zero;
        _dwellTitle = null;
    }

    /// <summary>
    /// 静止時間が過ぎた: フォトアプリがまだ前面で、表示中の写真 (ウィンドウのタイトル) が変わっていなければ装填する。
    /// タイトルが変わっていれば次の写真へスライドしたとみなし、その写真で静止の確認をやり直す (スライド閲覧中は発火しない)。
    /// </summary>
    private void OnPhotoDwellTimerTick(object? sender, EventArgs e)
    {
        _photoDwellTimer.Stop();
        string? path = _dwellPhotoPath;
        if (path == null || _disposed)
        {
            return;
        }

        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero || !IsPhotosWindow(foreground))
        {
            CancelPhotoDwell();
            return;
        }

        string title = ReadWindowTitle(foreground);
        if (foreground != _dwellWindow || !string.Equals(title, _dwellTitle, StringComparison.Ordinal))
        {
            // スライドで表示中の写真が変わった: 新しい写真の実体パスを求め直して、静止の確認を続ける。
            string viewed = ResolveViewedPhotoPath(title, path) ?? ResolveRecentMediaPath() ?? path;
            StartPhotoDwell(viewed, foreground, title);
            return;
        }

        CancelPhotoDwell();
        RaisePhotoOpened(ResolveViewedPhotoPath(title, path) ?? path);
    }

    private void RaisePhotoOpened(string mediaPath)
    {
        DateTime now = DateTime.UtcNow;
        if (string.Equals(mediaPath, _lastPhotoPath, StringComparison.OrdinalIgnoreCase) && now - _lastPhotoUtc < DuplicatePhotoWindow)
        {
            return;
        }

        _lastPhotoPath = mediaPath;
        _lastPhotoUtc = now;
        PhotoOpened?.Invoke(mediaPath);
    }

    private static string ReadWindowTitle(IntPtr hwnd)
    {
        char* title = stackalloc char[256];
        int length = NativeMethods.GetWindowTextW(hwnd, title, 256);
        return length > 0 ? new string(title, 0, length) : "";
    }

    /// <summary>
    /// フォトアプリのタイトル ("IMG_0001.jpg - フォト" 等) の先頭のファイル名と、Recent から得た写真のフォルダを組み合わせて、
    /// スライドで表示中の写真の実体パスを求める。存在しなければ null。
    /// </summary>
    private static string? ResolveViewedPhotoPath(string title, string knownPath)
    {
        if (title.Length == 0)
        {
            return null;
        }

        int separator = title.IndexOf(" - ", StringComparison.Ordinal);
        string fileName = (separator > 0 ? title.Substring(0, separator) : title).Trim();
        if (fileName.Length == 0 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !HasMediaExtension(fileName))
        {
            return null;
        }

        string? directory = Path.GetDirectoryName(knownPath);
        if (string.IsNullOrEmpty(directory))
        {
            return null;
        }

        string candidate = Path.Combine(directory, fileName);
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// %AppData%\Microsoft\Windows\Recent の新しい .lnk (最大 10 件) を IShellLinkW で解析し、
    /// 直近に開かれた画像 / 動画の実体パスを返す。該当が無ければ null。
    /// </summary>
    private static string? ResolveRecentMediaPath()
    {
        string recentFolder = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
        if (string.IsNullOrEmpty(recentFolder) || !Directory.Exists(recentFolder))
        {
            return null;
        }

        var newest = new FileInfo[RecentShortcutScanLimit];
        int count = 0;
        DateTime threshold = DateTime.UtcNow - RecentShortcutMaxAge;
        try
        {
            foreach (FileInfo file in new DirectoryInfo(recentFolder).EnumerateFiles("*.lnk"))
            {
                DateTime written = file.LastWriteTimeUtc;
                if (written < threshold || !HasMediaExtension(Path.GetFileNameWithoutExtension(file.Name)))
                {
                    continue;
                }

                // 新しい順の固定長配列へ挿入 (全件ソートを避ける)。
                int index = count < newest.Length ? count : newest.Length - 1;
                if (count == newest.Length && written <= newest[index].LastWriteTimeUtc)
                {
                    continue;
                }

                while (index > 0 && newest[index - 1].LastWriteTimeUtc < written)
                {
                    newest[index] = newest[index - 1];
                    index--;
                }

                newest[index] = file;
                if (count < newest.Length)
                {
                    count++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[ WARN ] Recent folder scan failed: {ex.Message}");
            return null;
        }

        for (int i = 0; i < count; i++)
        {
            string? target = ResolveShortcutTarget(newest[i].FullName);
            if (target != null && HasMediaExtension(target) && File.Exists(target))
            {
                return target;
            }
        }

        return null;
    }

    private static bool HasMediaExtension(string path)
    {
        ReadOnlySpan<char> extension = Path.GetExtension(path.AsSpan());
        for (int i = 0; i < s_mediaExtensions.Length; i++)
        {
            if (extension.Equals(s_mediaExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ResolveShortcutTarget(string shortcutPath)
    {
        Type? shellLinkType = Type.GetTypeFromCLSID(ClsidShellLink, false);
        if (shellLinkType == null)
        {
            return null;
        }

        object? shellLink = null;
        try
        {
            shellLink = Activator.CreateInstance(shellLinkType);
            if (shellLink is not IPersistFile persistFile || shellLink is not IShellLinkW link)
            {
                return null;
            }

            persistFile.Load(shortcutPath, (int)StgmRead);
            char* buffer = stackalloc char[ShortcutPathCapacity];
            buffer[0] = '\0';
            int hr = link.GetPath(buffer, ShortcutPathCapacity, IntPtr.Zero, SlgpUncPriority);
            if (hr != 0 || buffer[0] == '\0')
            {
                return null;
            }

            return new string(buffer);
        }
        catch (COMException ex)
        {
            Debug.WriteLine($"[ WARN ] Shortcut resolve failed: {ex.Message}");
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        finally
        {
            if (shellLink != null)
            {
                Marshal.FinalReleaseComObject(shellLink);
            }
        }
    }

    // ==================================================================
    // WM_CLIPBOARDUPDATE: クリップボード監視
    // ==================================================================

    /// <summary>
    /// スクショ即装填 (ui.auto_load_screenshot) のために WM_CLIPBOARDUPDATE を受けるかを切り替える (UI スレッドから呼ぶ)。
    /// Start の前に呼べば Start で反映する。常時同期 (FeatureFlags.EnableClipboardAutoSync) が有効なら監視は常に登録したまま。
    /// </summary>
    public void SetClipboardWatch(bool enabled)
    {
        _dispatcher.VerifyAccess();
        _clipboardWatchWanted = enabled;
        if (!_started || _disposed || FeatureFlags.EnableClipboardAutoSync)
        {
            return;
        }

        if (enabled && _clipboardSink == null)
        {
            StartClipboardListener();
        }
        else if (!enabled && _clipboardSink != null)
        {
            StopClipboardListener();
        }
    }

    private void StopClipboardListener()
    {
        if (_clipboardSink == null)
        {
            return;
        }

        if (_clipboardListenerRegistered)
        {
            NativeMethods.RemoveClipboardFormatListener(_clipboardSink.Handle);
            _clipboardListenerRegistered = false;
        }

        _clipboardSink.RemoveHook(ClipboardWndProc);
        _clipboardSink.Dispose();
        _clipboardSink = null;
    }

    private void StartClipboardListener()
    {
        var parameters = new HwndSourceParameters("1210M14R10.ClipboardSink")
        {
            ParentWindow = NativeMethods.HWND_MESSAGE,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            Width = 0,
            Height = 0,
        };
        _clipboardSink = new HwndSource(parameters);
        _clipboardSink.AddHook(ClipboardWndProc);
        _clipboardListenerRegistered = NativeMethods.AddClipboardFormatListener(_clipboardSink.Handle);
        if (!_clipboardListenerRegistered)
        {
            Debug.WriteLine($"[ FAIL ] AddClipboardFormatListener error={Marshal.GetLastWin32Error()}");
        }
    }

    private IntPtr ClipboardWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE)
        {
            handled = true;
            OnClipboardUpdate();
        }

        return IntPtr.Zero;
    }

    private void OnClipboardUpdate()
    {
        uint sequence = NativeMethods.GetClipboardSequenceNumber();
        // 無限ピンポンループ防止: 適用中 (同期的に届いた通知) と、適用で進んだシーケンス範囲 (非同期に届いた通知) は送り返さない。
        if (_isUpdatingFromRemote || IsRemoteAppliedSequence(sequence))
        {
            return;
        }

        ClipboardSnapshot? snapshot = TryCaptureClipboard(sequence, CaptureClipboardContent);
        if (snapshot != null)
        {
            ClipboardChanged?.Invoke(snapshot);
        }
    }

    /// <summary>
    /// 今のクリップボードの内容 (テキスト / PNG 画像 / ファイル一覧) を 1 回だけ読む (オンデマンド送信用。UI スレッドから呼ぶ)。
    /// 他プロセスが開いていて読めなければ null。
    /// </summary>
    public ClipboardSnapshot? CaptureClipboardNow()
    {
        _dispatcher.VerifyAccess();
        return TryCaptureClipboard(NativeMethods.GetClipboardSequenceNumber(), capture: true);
    }

    private ClipboardSnapshot? TryCaptureClipboard(uint sequence, bool capture)
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                // パス一覧は小さく、エクスプローラーのコピー (Ctrl + C) で THROW DECK へ装填するため接続状態に関係なく取得する。
                StringCollection list = Clipboard.GetFileDropList();
                string[] files = new string[list.Count];
                list.CopyTo(files, 0);
                return new ClipboardSnapshot(sequence, ClipboardContentKind.FileDrop, null, files, null);
            }

            if (Clipboard.ContainsImage())
            {
                byte[]? png = null;
                if (capture)
                {
                    BitmapSource? image = Clipboard.GetImage();
                    if (image != null)
                    {
                        png = EncodePng(image);
                    }
                }

                return new ClipboardSnapshot(sequence, ClipboardContentKind.Image, null, null, png);
            }

            if (Clipboard.ContainsText())
            {
                string? text = capture ? Clipboard.GetText(TextDataFormat.UnicodeText) : null;
                return new ClipboardSnapshot(sequence, ClipboardContentKind.Text, text, null, null);
            }

            return new ClipboardSnapshot(sequence, ClipboardContentKind.Other, null, null, null);
        }
        catch (COMException ex)
        {
            // 他プロセスがクリップボードを開いたままの場合 (CLIPBRD_E_CANT_OPEN)。次回の更新で再取得される。
            Debug.WriteLine($"[ WARN ] Clipboard read failed: {ex.Message}");
            return null;
        }
        catch (ExternalException ex)
        {
            Debug.WriteLine($"[ WARN ] Clipboard read failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// このアプリ自身の内容 (受け取ったファイル / 画像など) をクリップボードへ置く。リモート適用と同じく
    /// 適用中と適用で進んだシーケンス範囲の WM_CLIPBOARDUPDATE は ClipboardChanged を出さない
    /// (スクショ即装填が装填し直したり、相手の PC へ送り返したりしない)。UI スレッドから呼ぶ。
    /// </summary>
    public ClipboardApplyResult ApplyLocalData(DataObject data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return ApplyRemote(data);
    }

    private ClipboardApplyResult ApplyRemote(DataObject data)
    {
        _dispatcher.VerifyAccess();
        uint before = NativeMethods.GetClipboardSequenceNumber();
        _isUpdatingFromRemote = true;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    // copy: true でアプリ終了後もデータを残す。
                    Clipboard.SetDataObject(data, true);
                    return ClipboardApplyResult.Applied;
                }
                catch (ExternalException ex)
                {
                    // COMException (CLIPBRD_E_CANT_OPEN) を含む。他プロセスの占有中は短い間隔で有限回だけ再試行する。
                    if (attempt >= ClipboardRetryTimes)
                    {
                        Debug.WriteLine($"[ WARN ] Remote clipboard apply failed: {ex.Message}");
                        return ClipboardApplyResult.Busy;
                    }

                    Thread.Sleep(ClipboardRetryDelayMs);
                }
            }
        }
        finally
        {
            // WM_CLIPBOARDUPDATE は非同期に届くため、適用で進んだシーケンス範囲を記録して自分の更新を識別する。
            _remoteSequenceStart = before;
            _remoteSequenceEnd = NativeMethods.GetClipboardSequenceNumber();
            _isUpdatingFromRemote = false;
        }
    }

    private bool IsRemoteAppliedSequence(uint sequence)
    {
        // uint の巻き戻りを考慮した (start, end] 判定。
        uint span = unchecked(_remoteSequenceEnd - _remoteSequenceStart);
        uint offset = unchecked(sequence - _remoteSequenceStart);
        return span != 0 && offset != 0 && offset <= span;
    }

    private static byte[] EncodePng(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static BitmapSource DecodePng(byte[] pngBytes)
    {
        using var stream = new MemoryStream(pngBytes, writable: false);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapFrame frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
    }

    // ==================================================================
    // WH_KEYBOARD_LL: 専用スレッド (TIME_CRITICAL) で GetMessage ブロッキング待機
    // ==================================================================

    private void StartKeyboardHookThread()
    {
        _keyboardHookThread = new Thread(KeyboardHookThreadMain)
        {
            IsBackground = true,
            Name = "1210M14R10.KeyboardHook",
        };
        _keyboardHookThread.SetApartmentState(ApartmentState.STA);
        _keyboardHookThread.Start();
        _keyboardHookReady.Wait(TimeSpan.FromSeconds(2));
    }

    private void KeyboardHookThreadMain()
    {
        // IDLE_PRIORITY_CLASS のプロセス内でも LL フックのタイムアウトを起こさないよう、スレッド優先度を最大にする。
        NativeMethods.SetThreadPriority(NativeMethods.GetCurrentThread(), NativeMethods.THREAD_PRIORITY_TIME_CRITICAL);
        _keyboardHookThreadId = NativeMethods.GetCurrentThreadId();
        _keyboardHook = NativeMethods.SetWindowsHookExW(
            NativeMethods.WH_KEYBOARD_LL,
            &KeyboardHookCallback,
            NativeMethods.GetModuleHandleW(null),
            0);
        if (_keyboardHook == IntPtr.Zero)
        {
            Debug.WriteLine($"[ FAIL ] SetWindowsHookEx(WH_KEYBOARD_LL) error={Marshal.GetLastWin32Error()}");
            _keyboardHookReady.Set();
            return;
        }

        _keyboardHookReady.Set();
        try
        {
            while (NativeMethods.GetMessageW(out NativeMethods.MSG message, IntPtr.Zero, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(in message);
                NativeMethods.DispatchMessageW(in message);
            }
        }
        finally
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private void StopKeyboardHookThread()
    {
        Thread? thread = _keyboardHookThread;
        if (thread == null)
        {
            return;
        }

        if (_keyboardHookThreadId != 0)
        {
            NativeMethods.PostThreadMessageW(_keyboardHookThreadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        thread.Join(TimeSpan.FromSeconds(2));
        _keyboardHookThread = null;
        _keyboardHookThreadId = 0;
    }

    [UnmanagedCallersOnly]
    private static IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            SystemHookWatcher? self = s_instance;
            if (nCode >= 0 && self != null && !self._disposed)
            {
                if (self.HandleKeyboardEvent((int)wParam, (NativeMethods.KBDLLHOOKSTRUCT*)lParam))
                {
                    return (IntPtr)1;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ FAIL ] Keyboard hook: {ex.Message}");
        }

        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    /// <summary>キーボードイベントを処理する。true を返すとイベントを吸収する。</summary>
    private bool HandleKeyboardEvent(int message, NativeMethods.KBDLLHOOKSTRUCT* info)
    {
        if ((info->flags & NativeMethods.LLKHF_INJECTED) != 0)
        {
            return false;
        }

        bool isDown = message == NativeMethods.WM_KEYDOWN || message == NativeMethods.WM_SYSKEYDOWN;
        bool isUp = message == NativeMethods.WM_KEYUP || message == NativeMethods.WM_SYSKEYUP;
        uint vk = info->vkCode;

        if (vk == NativeMethods.VK_F23)
        {
            if (isDown && !_copilotKeyHeld)
            {
                _copilotKeyHeld = true;
                _suppressStartMenuOnWinUp = true;
                _dispatcher.BeginInvoke(DispatcherPriority.Send, _raiseCopilotKeyAction);
            }
            else if (isUp)
            {
                _copilotKeyHeld = false;
            }

            return true;
        }

        if (_alternateHudKeysEnabled && (vk == NativeMethods.VK_RCONTROL || vk == NativeMethods.VK_F12))
        {
            if (isDown && !_alternateKeyHeld)
            {
                _alternateKeyHeld = true;
                _dispatcher.BeginInvoke(DispatcherPriority.Send, _raiseCopilotKeyAction);
            }
            else if (isUp)
            {
                _alternateKeyHeld = false;
            }

            return true;
        }

        if (isUp && _suppressStartMenuOnWinUp && (vk == NativeMethods.VK_LWIN || vk == NativeMethods.VK_RWIN))
        {
            // Copilot キーは Win + Shift + F23 を送るため、F23 だけ吸収すると Win 単独押下扱いでスタートメニューが開く。
            // Win キー解放の直前に未割り当てキーを挟んで抑止する。
            _suppressStartMenuOnWinUp = false;
            NativeMethods.keybd_event(NativeMethods.VK_UNASSIGNED_E8, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event(NativeMethods.VK_UNASSIGNED_E8, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
            return false;
        }

        if (isDown && (vk == NativeMethods.VK_LEFT || vk == NativeMethods.VK_RIGHT) &&
            IsKeyPressed(NativeMethods.VK_CONTROL) &&
            (IsKeyPressed(NativeMethods.VK_LWIN) || IsKeyPressed(NativeMethods.VK_RWIN)))
        {
            _dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                vk == NativeMethods.VK_RIGHT ? _raiseDesktopRightAction : _raiseDesktopLeftAction);
        }

        return false;
    }

    private static bool IsKeyPressed(byte vk)
    {
        return (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    private void RaiseCopilotKeyPressed()
    {
        CopilotKeyPressed?.Invoke();
    }

    private void RaiseDesktopSwitchedLeft()
    {
        VirtualDesktopSwitched?.Invoke(-1);
    }

    private void RaiseDesktopSwitchedRight()
    {
        VirtualDesktopSwitched?.Invoke(1);
    }

    // ==================================================================
    // COM: IShellLinkW (vtable 先頭の GetPath のみ宣言)
    // ==================================================================

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig]
        int GetPath(char* pszFile, int cch, IntPtr pfd, uint fFlags);
    }
}
