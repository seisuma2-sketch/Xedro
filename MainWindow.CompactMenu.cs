using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace _1210M14R10;

/// <summary>
/// カラーテーマ (ui.capsule_theme) の適用と、MiniCapsule / フローティングオーブの右クリック メニュー。
/// - テーマはカプセルの背景・縁・装填チップ、CapsuleLiquidHost の波 (カプセル / オーブ)、オーブの外周リングに連動する。
///   色はすべて CapsuleThemePalette のキャッシュ済み Frozen Brush / Pen で、切り替えは参照を差し替えるだけ。
/// - メニューは Win32 のポップアップ メニュー (TrackPopupMenuEx) で出す。WPF の ContextMenu は Popup (透過ウィンドウ) で描かれるため使わない
///   (CLAUDE.md 4章)。メニューは選ばれたコマンドを返して閉じるまでの間だけ存在し、閉じたら必ず DestroyMenu する。
/// </summary>
public partial class MainWindow
{
    private const uint MenuModeFull = 101;
    private const uint MenuModeCapsule = 102;
    private const uint MenuModeHud = 103;
    private const uint MenuModeOrb = 104;
    private const uint MenuThemeBase = 200;
    private const uint MenuIdleEdge = 301;
    private const uint MenuIdleOrb = 302;
    private const uint MenuTopmost = 311;
    private const uint MenuPin = 401;
    private const uint MenuMagnet = 402;
    private const uint MenuVitals = 403;
    private const uint MenuOrbStateSync = 404;
    private const uint MenuOrbSizeSmall = 440;
    private const uint MenuOrbSizeMedium = 441;
    private const uint MenuOrbSizeLarge = 442;
    private const uint MenuPhotoFolder = 406;
    private const uint MenuReceiveFolder = 409;
    private const uint MenuCpuAura = 411;
    private const uint MenuDropShelf = 412;
    private const uint MenuHistory = 413;
    private const uint MenuHandoffSend = 414;
    private const uint MenuEdgeWarpOff = 420;
    private const uint MenuEdgeWarpLeft = 421;
    private const uint MenuEdgeWarpRight = 422;
    private const uint MenuGestureTransfer = 430;
    private const uint MenuGesturePresentation = 431;
    private const uint MenuGestureMedia = 432;
    private const uint MenuAdvancedMode = 450;
    private const uint MenuRestart = 900;
    private const uint MenuExit = 901;

    private static readonly CapsuleTheme[] s_menuThemes =
    {
        CapsuleTheme.XenonPlasma,
        CapsuleTheme.EmeraldGreen,
        CapsuleTheme.CyanBlue,
        CapsuleTheme.CrimsonRed,
        CapsuleTheme.VioletPurple,
        CapsuleTheme.SunsetOrange,
        CapsuleTheme.HotPink,
        CapsuleTheme.AmberGold,
        CapsuleTheme.LimeNeon,
        CapsuleTheme.DeepAzure,
        CapsuleTheme.PlatinumWhite,
        CapsuleTheme.DeepEmerald,
        CapsuleTheme.DeepTeal,
        CapsuleTheme.ForestJade,
        CapsuleTheme.GoogleAurora,
        CapsuleTheme.GeminiAurora,
        CapsuleTheme.ColorlessGlass,
    };

    private CapsuleTheme _capsuleTheme = CapsuleTheme.EmeraldGreen;
    // ダーク テーマのメニューを試したか (起動時に 1 回だけ)。
    private bool _darkMenuApplied;
    // 右クリック メニュー表示中は最前面の再適用でメニューを隠さないようにする。
    private bool _compactMenuOpen;

    /// <summary>今のテーマの色一式 (キャッシュ済み)。</summary>
    private CapsuleThemePalette ThemePalette => CapsuleThemePalette.Get(_capsuleTheme);

    /// <summary>起動時 (InitializeComponent の後) に settings.json のテーマを読み、カプセル / オーブへ適用する (保存はしない)。</summary>
    private void InitializeCapsuleTheme()
    {
        ApplyCapsuleTheme(CapsuleThemePalette.Parse(_settings.Ui.CapsuleTheme), save: false);
    }

    /// <summary>テーマを適用する。save = true (メニューで選んだ) なら settings.json の ui.capsule_theme に保存する。</summary>
    private void ApplyCapsuleTheme(CapsuleTheme theme, bool save)
    {
        _capsuleTheme = theme;
        CapsuleLiquid.SetTheme(theme);
        UpdateCapsuleRows();
        UpdateCapsuleProgress();
        UpdateOrbVisuals();
        if (!save)
        {
            return;
        }

        string name = theme.ToString();
        if (string.Equals(_settings.Ui.CapsuleTheme, name, StringComparison.Ordinal))
        {
            return;
        }

        string previous = _settings.Ui.CapsuleTheme;
        _settings.Ui.CapsuleTheme = name;
        SaveUiPreference("theme " + ThemePalette.DisplayName, () => _settings.Ui.CapsuleTheme = previous);
    }

    /// <summary>
    /// 右クリック メニューや設定画面で変えた表示の設定を settings.json へ非同期保存する。
    /// ディスク I/O (FlushFileBuffers / File.Replace) を UI スレッドから分離してボタン切替のラグをなくし、
    /// 書き込めなければ UI スレッドへ戻って revert で値を戻す (画面と食い違わせない)。
    /// </summary>
    private async void SaveUiPreference(string what, Action revert)
    {
        (bool ok, string? error) = await _settings.SaveAsync(AppPaths.SettingsPath).ConfigureAwait(true);
        if (ok)
        {
            AppendEvent("[ OK ] UI " + what + " (saved)");
        }
        else
        {
            revert();
            AppendEvent("[ FAIL ] UI " + what + " not saved: " + error);
        }
    }

    // ==================================================================
    // 右クリック メニュー
    // ==================================================================

    private void CompactRoot_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_uiMode is not (UiMode.MiniCapsule or UiMode.FloatingOrb))
        {
            return;
        }

        e.Handled = true;
        uint command = ShowCompactMenu();
        if (command != 0)
        {
            RunCompactMenuCommand(command);
        }
    }

    /// <summary>カーソルの位置にメニューを出し、選ばれたコマンド ID (閉じただけなら 0) を返す。</summary>
    private uint ShowCompactMenu()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
        {
            return 0;
        }

        // 起動時に掛け損ねていても (ハンドル作成前など)、出す前にダーク テーマを掛ける。
        ApplyDarkMenuTheme();
        IntPtr menu = NativeMethods.CreatePopupMenu();
        IntPtr modeMenu = NativeMethods.CreatePopupMenu();
        IntPtr themeMenu = NativeMethods.CreatePopupMenu();
        IntPtr autoMenu = NativeMethods.CreatePopupMenu();
        IntPtr folderMenu = NativeMethods.CreatePopupMenu();
        IntPtr settingsMenu = NativeMethods.CreatePopupMenu();
        IntPtr idleMenu = NativeMethods.CreatePopupMenu();
        IntPtr recentMenu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero || modeMenu == IntPtr.Zero || themeMenu == IntPtr.Zero || autoMenu == IntPtr.Zero ||
            folderMenu == IntPtr.Zero || settingsMenu == IntPtr.Zero || idleMenu == IntPtr.Zero ||
            recentMenu == IntPtr.Zero)
        {
            DestroyMenus(menu, modeMenu, themeMenu, autoMenu, folderMenu, settingsMenu, idleMenu, recentMenu);
            AppendEvent("[ WARN ] MENU could not be created");
            return 0;
        }

        // サブメニューは親へ追加した時点で親が所有する (親の DestroyMenu で一緒に破棄される)。追加に失敗した分だけ個別に破棄する。
        // 自動格納の形 (idleMenu) は動作設定 (settingsMenu) の子、それ以外はトップの子。
        bool modeAttached = false;
        bool themeAttached = false;
        bool autoAttached = false;
        bool folderAttached = false;
        bool settingsAttached = false;
        bool idleAttached = false;
        bool recentAttached = false;
        try
        {
            // 1 つを選ぶ項目 (表示モード / カラーテーマ / 自動格納の形) は "● " / "○ " で選択中を示す。オン / オフの項目は OS のチェックで示す。
            AppendChoice(modeMenu, MenuModeFull, "フル (THROW DECK)", _uiMode == UiMode.Full);
            AppendChoice(modeMenu, MenuModeCapsule, "ミニカプセル", _uiMode == UiMode.MiniCapsule);
            AppendChoice(modeMenu, MenuModeHud, AppEdition.IsGestureEdition ? "3連HUD" : "リングHUD", _uiMode == UiMode.ThreeRingHud);
            AppendChoice(modeMenu, MenuModeOrb, "フローティングオーブ", _uiMode == UiMode.FloatingOrb);
            for (int i = 0; i < s_menuThemes.Length; i++)
            {
                CapsuleTheme theme = s_menuThemes[i];
                AppendChoice(themeMenu, MenuThemeBase + (uint)i, CapsuleThemePalette.Get(theme).DisplayName, theme == _capsuleTheme);
            }

            // オート変換: 装填中の項目を変換して装填し直す (クリップボードからの装填はいつでも)。
            AppendAutoActionItems(autoMenu, _deckItems, includeClipboard: true);

            // 写真・保存フォルダ (今の設定で実際に開くフォルダの名前を添える)。
            AppendItem(folderMenu, MenuPhotoFolder, "写真フォルダを開く (" + MenuPhotoFolderLabel() + ")", false);
            AppendItem(folderMenu, MenuReceiveFolder, "受信ファイルフォルダを開く (" + ReceivedFolderLabel + ")", false);

            // 動作設定 (オン / オフ) と、その下に自動格納の形。
            AppendItem(settingsMenu, MenuTopmost, "常に最前面に表示 (上にする)", IsTopmostZOrder);
            AppendItem(settingsMenu, MenuOrbStateSync, "装填・接続待ちで色を変える (状態連動)", _settings.Ui.OrbStateColorSync);
            AppendItem(settingsMenu, MenuVitals, "PC バイタル連動 (星の呼吸)", IsOrbVitalsEnabled);
            AppendItem(settingsMenu, MenuCpuAura, "PC 負荷オーラ (CPUアンビエント)", IsCpuAuraEnabled);
            AppendItem(settingsMenu, MenuPin, "ピン留め (常時展開)", _pinned);
            AppendItem(settingsMenu, MenuMagnet, "画面端マグネット吸着 (オーブ)", _settings.Ui.OrbEdgeMagnet);
            NativeMethods.AppendMenu(settingsMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            string orbSize = OrbSizePresets.Normalize(_settings.Ui.OrbSizePreset);
            AppendChoice(settingsMenu, MenuOrbSizeSmall, "オーブのサイズ: 小 (44px)", orbSize == OrbSizePresets.Small);
            AppendChoice(settingsMenu, MenuOrbSizeMedium, "オーブのサイズ: 中 (56px・既定)", orbSize == OrbSizePresets.Medium);
            AppendChoice(settingsMenu, MenuOrbSizeLarge, "オーブのサイズ: 大 (72px)", orbSize == OrbSizePresets.Large);
            NativeMethods.AppendMenu(settingsMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            bool orbIdle = UiIdleForms.IsOrb(_settings.Ui.IdleForm);
            AppendChoice(idleMenu, MenuIdleEdge, "画面の端に完全に隠す", !orbIdle);
            AppendChoice(idleMenu, MenuIdleOrb, "フローティングオーブを残す", orbIdle);
            idleAttached = AttachSubmenu(settingsMenu, idleMenu, "自動格納の形 (ピン留め OFF の時)");
            bool advanced = _settings.Ui.AdvancedModeEnabled;
            if (advanced)
            {
                NativeMethods.AppendMenu(settingsMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
                EdgeWarpSide warpSide = ConfiguredEdgeWarpSide;
                AppendChoice(settingsMenu, MenuEdgeWarpOff, "エッジ・ワープ送信: OFF", warpSide == EdgeWarpSide.None);
                AppendChoice(settingsMenu, MenuEdgeWarpRight, "エッジ・ワープ送信: 画面右端", warpSide == EdgeWarpSide.Right);
                AppendChoice(settingsMenu, MenuEdgeWarpLeft, "エッジ・ワープ送信: 画面左端", warpSide == EdgeWarpSide.Left);
                if (AppEdition.IsGestureEdition)
                {
                    NativeMethods.AppendMenu(settingsMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
                    AppendChoice(settingsMenu, MenuGestureTransfer, "ジェスチャー: ファイル送信 (省電力)", _gestureMode == SpatialGestureMode.Transfer);
                    AppendChoice(settingsMenu, MenuGesturePresentation, "ジェスチャー: プレゼン操作 (スライド)", _gestureMode == SpatialGestureMode.Presentation);
                    AppendChoice(settingsMenu, MenuGestureMedia, "ジェスチャー: メディア & スクロール", _gestureMode == SpatialGestureMode.Media);
                }
            }

            modeAttached = AttachSubmenu(menu, modeMenu, "表示モード");
            themeAttached = AttachSubmenu(menu, themeMenu, "カラーテーマ");
            if (advanced)
            {
                autoAttached = AttachSubmenu(menu, autoMenu, "オート変換して再装填");
                AppendRecentItems(recentMenu);
                recentAttached = AttachSubmenu(menu, recentMenu, "直近の履歴から再装填");
                AppendItem(menu, MenuDropShelf, "一時ストック棚 (Drop Shelf) を開く", _dropShelfWindow is { IsVisible: true });
                AppendItem(menu, MenuHistory, "送受信ヒストリー & ピン留めを開く", _historyWindow is { IsVisible: true });
                AppendItem(menu, MenuHandoffSend, "URL / テキストを瞬間ハンドオフ送信", false);
            }
            NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            folderAttached = AttachSubmenu(menu, folderMenu, "写真・保存フォルダ");
            settingsAttached = AttachSubmenu(menu, settingsMenu, "動作設定");
            AppendItem(menu, MenuAdvancedMode, "詳細モード / 高度な機能を有効にする", advanced);
            NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            AppendItem(menu, MenuRestart, "アプリを再起動", false);
            AppendItem(menu, MenuExit, "終了", false);

            // 前面にしてから出さないと、メニューの外をクリックしても閉じない (TrackPopupMenu の既知の動作)。
            _compactMenuOpen = true;
            NativeMethods.SetForegroundWindow(hwnd);
            int result = NativeMethods.TrackPopupMenuEx(
                menu, NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY | NativeMethods.TPM_RIGHTBUTTON,
                cursor.X, cursor.Y, hwnd, IntPtr.Zero);
            NativeMethods.PostMessage(hwnd, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
            return result > 0 ? (uint)result : 0;
        }
        finally
        {
            _compactMenuOpen = false;
            // 親の DestroyMenu は付いているサブメニューも破棄する。付け損ねたものだけ個別に破棄する
            // (idleMenu は settingsMenu の子のため、settingsMenu がトップに付いていなければ settingsMenu と一緒に破棄される)。
            NativeMethods.DestroyMenu(menu);
            if (!settingsAttached)
            {
                NativeMethods.DestroyMenu(settingsMenu);
            }

            if (!idleAttached)
            {
                NativeMethods.DestroyMenu(idleMenu);
            }

            DestroyIfDetached(modeMenu, modeAttached);
            DestroyIfDetached(themeMenu, themeAttached);
            DestroyIfDetached(autoMenu, autoAttached);
            DestroyIfDetached(folderMenu, folderAttached);
            DestroyIfDetached(recentMenu, recentAttached);
        }
    }

    private static bool AttachSubmenu(IntPtr parent, IntPtr child, string text) =>
        NativeMethods.AppendMenu(parent, NativeMethods.MF_POPUP, (UIntPtr)(ulong)child.ToInt64(), text);

    private static void DestroyIfDetached(IntPtr menu, bool attached)
    {
        if (!attached)
        {
            NativeMethods.DestroyMenu(menu);
        }
    }

    private void RestartApplicationFromMenu()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            AppendEvent("[ WARN ] RESTART failed: executable path unavailable");
            return;
        }

        AppendEvent("[ INFO ] RESTART (menu)");
        App.ReleaseSingleInstanceMutexForRestart();
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppendEvent("[ FAIL ] RESTART failed: " + ex.Message);
            return;
        }

        Close();
    }

    /// <summary>
    /// 右クリック メニューを Windows のダーク テーマ (黒背景・白文字) で描かせる (起動時に 1 回。uxtheme の序数 API)。
    /// 序数が無い古い Windows では何もしない (従来の明るいメニューのまま)。
    /// </summary>
    private void ApplyDarkMenuTheme()
    {
        if (_darkMenuApplied)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        _darkMenuApplied = true;
        try
        {
            NativeMethods.SetPreferredAppMode(NativeMethods.PreferredAppMode.ForceDark);
            NativeMethods.AllowDarkModeForWindow(hwnd, true);
            NativeMethods.SetWindowTheme(hwnd, "DarkMode_Explorer", null);
            NativeMethods.FlushMenuThemes();
            AppendEvent("[ OK ] MENU dark theme");
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            AppendEvent("[ INFO ] MENU dark theme not available on this Windows (" + ex.GetType().Name + ")");
        }
    }

    /// <summary>メニューに添える写真フォルダの名前 (ピクチャ (1210M14R10) など)。</summary>
    private string MenuPhotoFolderLabel()
    {
        ReceiveSettings receive = _settings.Receive;
        if (AppPaths.NormalizePhotoMode(receive.PhotoSaveDirectoryMode) == AppPaths.PhotoModeSameAsFiles)
        {
            return ReceivedFolderLabel;
        }

        string? pictures = AppPaths.GetPicturesFolder();
        if (AppPaths.NormalizePhotoMode(receive.PhotoSaveDirectoryMode) == AppPaths.PhotoModePictures && pictures != null)
        {
            string sub = AppPaths.SanitizeRelativeFolder(receive.PhotoSubFolder);
            return ReceivedFolderLabelFor(Path.Combine(sub.Length > 0 ? Path.Combine(pictures, sub) : pictures, "x"));
        }

        string custom = Environment.ExpandEnvironmentVariables((receive.PhotoCustomDirectory ?? "").Trim());
        return custom.Length > 0 ? ReceivedFolderLabelFor(Path.Combine(custom, "x")) : ReceivedFolderLabel;
    }

    private static void AppendItem(IntPtr menu, uint id, string text, bool isChecked)
    {
        NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING | (isChecked ? NativeMethods.MF_CHECKED : 0u), (UIntPtr)id, text);
    }

    private static void AppendChoice(IntPtr menu, uint id, string text, bool selected)
    {
        NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (UIntPtr)id, (selected ? "● " : "○ ") + text);
    }

    private static void DestroyMenus(params IntPtr[] menus)
    {
        foreach (IntPtr menu in menus)
        {
            if (menu != IntPtr.Zero)
            {
                NativeMethods.DestroyMenu(menu);
            }
        }
    }

    private void DismissFirstRunHint()
    {
        if (_settings.Ui.FirstRunHintDismissed)
        {
            return;
        }

        _settings.Ui.FirstRunHintDismissed = true;
        SaveUiPreference("first run hint dismissed", () => _settings.Ui.FirstRunHintDismissed = false);
    }

    private void RunCompactMenuCommand(uint command)
    {
        DismissFirstRunHint();
        switch (command)
        {
            case MenuAdvancedMode:
                bool nextAdvanced = !_settings.Ui.AdvancedModeEnabled;
                _settings.Ui.AdvancedModeEnabled = nextAdvanced;
                SaveUiPreference("advanced mode " + (nextAdvanced ? "on" : "off"), () => _settings.Ui.AdvancedModeEnabled = !nextAdvanced);
                StatusBarText.Text = nextAdvanced
                    ? "[ OK ] 詳細モード / 高度な機能を有効にしました"
                    : "[ OK ] シンプルモードへ切り替えました";
                return;
            case MenuModeFull:
                SetUiMode(UiMode.Full);
                Activate();
                return;
            case MenuModeCapsule:
                SetUiMode(UiMode.MiniCapsule);
                return;
            case MenuModeHud:
                SetUiMode(UiMode.ThreeRingHud);
                return;
            case MenuModeOrb:
                SetUiMode(UiMode.FloatingOrb);
                return;
            case MenuIdleEdge:
            case MenuIdleOrb:
                SetIdleForm(command == MenuIdleOrb ? UiIdleForms.Orb : UiIdleForms.Edge);
                return;
            case MenuTopmost:
                SetZOrderMode(IsTopmostZOrder ? ZOrderModes.Normal : ZOrderModes.Topmost);
                return;
            case MenuPin:
                SetPinned(!_pinned);
                return;
            case MenuVitals:
                ToggleOrbVitals();
                return;
            case MenuOrbStateSync:
                bool sync = !_settings.Ui.OrbStateColorSync;
                _settings.Ui.OrbStateColorSync = sync;
                SaveUiPreference("orb state color sync " + (sync ? "on" : "off"), () => _settings.Ui.OrbStateColorSync = !sync);
                UpdateOrbVisuals();
                UpdateSettingsAppearanceSection();
                return;
            case MenuOrbSizeSmall:
                ApplyOrbSizePreset(OrbSizePresets.Small, save: true);
                return;
            case MenuOrbSizeMedium:
                ApplyOrbSizePreset(OrbSizePresets.Medium, save: true);
                return;
            case MenuOrbSizeLarge:
                ApplyOrbSizePreset(OrbSizePresets.Large, save: true);
                return;
            case MenuPhotoFolder:
                _ = OpenPhotoFolderAsync();
                return;
            case MenuCpuAura:
                ToggleCpuAura();
                return;
            case MenuReceiveFolder:
                _ = OpenReceiveFolderAsync();
                return;
            case MenuDropShelf:
                OpenDropShelfWindow();
                return;
            case MenuHistory:
                OpenHistoryWindow();
                return;
            case MenuHandoffSend:
                _ = SendSelectionHandoffAsync("MENU");
                return;
            case MenuEdgeWarpOff:
                SetEdgeWarpMode(EdgeWarpSide.None);
                return;
            case MenuEdgeWarpLeft:
                SetEdgeWarpMode(EdgeWarpSide.Left);
                return;
            case MenuEdgeWarpRight:
                SetEdgeWarpMode(EdgeWarpSide.Right);
                return;
            case MenuGestureTransfer:
                SetSpatialGestureMode(SpatialGestureMode.Transfer);
                return;
            case MenuGesturePresentation:
                SetSpatialGestureMode(SpatialGestureMode.Presentation);
                return;
            case MenuGestureMedia:
                SetSpatialGestureMode(SpatialGestureMode.Media);
                return;
            case MenuMagnet:
                bool magnet = !_settings.Ui.OrbEdgeMagnet;
                _settings.Ui.OrbEdgeMagnet = magnet;
                SaveUiPreference("orb edge magnet " + (magnet ? "on" : "off"), () => _settings.Ui.OrbEdgeMagnet = !magnet);
                return;
            case MenuRestart:
                RestartApplicationFromMenu();
                return;
            case MenuExit:
                AppendEvent("[ INFO ] EXIT (menu)");
                Close();
                return;
        }

        if (command >= MenuThemeBase && command < MenuThemeBase + (uint)s_menuThemes.Length)
        {
            ApplyCapsuleTheme(s_menuThemes[command - MenuThemeBase], save: true);
            return;
        }

        if (TryRunRecentFromMenu(command))
        {
            return;
        }

        TryRunAutoActionFromMenu(command);
    }

    /// <summary>重なり順 (ui.z_order_mode: Topmost = 上にする / Normal = 下にする) を変えて保存し、その場で反映する。</summary>
    private void SetZOrderMode(string mode)
    {
        string previous = _settings.Ui.ZOrderMode;
        if (string.Equals(previous, mode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _settings.Ui.ZOrderMode = mode;
        SaveUiPreference("z-order " + mode, () => _settings.Ui.ZOrderMode = previous);
        ApplyWindowZOrder();
    }

    /// <summary>自動格納の形 (ui.idle_form) を変えて保存する。次にマウスが離れた時の格納から使う。</summary>
    private void SetIdleForm(string form)
    {
        string previous = _settings.Ui.IdleForm;
        if (string.Equals(previous, form, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _settings.Ui.IdleForm = form;
        SaveUiPreference("idle form " + form, () => _settings.Ui.IdleForm = previous);
        EvaluateAutoRetract();
    }
}
