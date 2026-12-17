using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Windows.Devices.Enumeration;

namespace _1210M14R10;

/// <summary>
/// 基本設定の画面 (仕様書 8.3) と Windows との連携 (スタートアップ / 「送る」)。
/// - カメラ / ジェスチャー感度 / 受信ファイルの保存先 / 通信経路 / ブロードキャスト送信 / 代替 HUD キーは [ 保存 ] で settings.json へ書き戻して反映する
///   (カメラと感度は Python エンジンが起動時に読むため、エンジンを再起動する。通信経路と転送速度モードは P2P エンジンへその場で反映する)。
/// - スタートアップ (HKCU の Run) と「送る」のショートカット、信頼済み PC のリセット、firewall_allow.bat の場所を開くは
///   押した時点で反映する (settings.json には書かない)。
/// - 一覧はポップアップ (ComboBox) を使わずボタンで並べる (透過のポップアップ ウィンドウを作らない)。
/// </summary>
public partial class MainWindow
{
    private SendToPipeServer? _sendToServer;
    // 設定画面で選択中の値 ([ 保存 ] まで settings.json には書かない)。
    private bool _settingsVisionEnabled;
    private bool _settingsHandoffAutoOpen;
    private EdgeWarpSide _settingsEdgeWarpSide;
    private bool _settingsHistoryEnabled;
    private int _settingsCameraIndex;
    private string _settingsSensitivity = SensitivityNormal;
    private string _settingsSaveDirectory = "";
    // 写真・画像の保存先 (receive.photo_save_directory_mode / photo_sub_folder / photo_custom_directory / auto_sort_by_peer)。
    private string _settingsPhotoMode = AppPaths.PhotoModePictures;
    private string _settingsPhotoSubFolder = AppPaths.DefaultPhotoSubFolder;
    private string _settingsPhotoCustomDirectory = "";
    private bool _settingsPhotoByPeer;
    // サブフォルダの入力欄へ値を入れている間は TextChanged を設定値へ戻さない。
    private bool _settingsPhotoSubFolderUpdating;
    private int _settingsGeneration;
    // 設定画面のカメラ一覧の表示名 (番号 = 一覧の位置)。
    private readonly List<string> _settingsCameraNames = new();
    // 通信経路のモード (RouteStable / RouteTurbo / RoutePowerSave / RouteBluetooth)。settings.json の値がどれにも当てはまらなければ null (手で書いた値を保つ)。
    private string? _settingsRouteMode;
    private bool _settingsAllowLanPath;
    private bool _settingsAlternateHudKeys;
    private bool _settingsBroadcastMode;
    private bool _settingsTransferBoost;
    private bool _settingsPowerOverlayBoost;
    private bool _settingsWlanSuspend;
    private bool _settingsClipboardShare;
    private bool _settingsClipboardQuickShare;
    private bool _settingsClipboardQuickRangeNearby;
    private bool _settingsClipboardQuickAutoApply;
    private bool _settingsClipboardCopyFeedback;
    private bool _settingsSharedBoxEnabled;
    private string _settingsSharedBoxFolder = "";
    private bool _settingsSharedBoxAutoDelete = true;
    // [ 信頼済み PC をリセット ] を 1 回押した (もう一度押すと消す)。誤操作で消さないための 2 段階の確認。
    private bool _trustResetArmed;
    private string _settingsCategory = "appearance";
    private bool _settingsShowAdvanced;

    private const string SensitivityLow = "low";
    private const string SensitivityNormal = "normal";
    private const string SensitivityHigh = "high";

    // 高速モード 2 種 (どちらも Wi-Fi Direct を常時維持し、ファイルは Wi-Fi Direct / LAN でしか送らない) + 省電力 + Bluetooth のみ。
    private const string RouteStable = "stable";
    private const string RouteTurbo = "turbo";
    private const string RoutePowerSave = "powersave";
    private const string RouteBluetooth = "bluetooth";
    /// <summary>省電力モードで Wi-Fi Direct へ切り替えるファイルの大きさ (1 MiB) と、使わない時間が続いたら Bluetooth に戻すまでの秒数。</summary>
    private const long RoutePowerSaveMinFileBytes = 1048576;
    private const double RoutePowerSaveIdleSeconds = 20.0;

    /// <summary>ジェスチャー感度の 3 段階 (標準 = 仕様書 4.2 の既定値)。</summary>
    private static readonly Dictionary<string, GesturePreset> s_gesturePresets = new(StringComparer.Ordinal)
    {
        [SensitivityLow] = new GesturePreset(0.041, 0.058, 0.044, 0.061, 0.086, 1.55, 0.90),
        [SensitivityNormal] = new GesturePreset(0.048, 0.068, 0.052, 0.072, 0.095, 1.40, 0.75),
        [SensitivityHigh] = new GesturePreset(0.055, 0.078, 0.060, 0.083, 0.105, 1.30, 0.60),
    };

    private readonly record struct GesturePreset(
        double Pinch,
        double PinchRelease,
        double MiddlePinch,
        double MiddlePinchRelease,
        double FistCurl,
        double PushScaleRatio,
        double SwipeVelocity);

    // ==================================================================
    // 起動時: スタートアップ起動と「送る」
    // ==================================================================

    /// <summary>
    /// コンストラクタから呼ぶ。Windows の起動時 (--startup)、初回起動 (前回終了モード未記録)、
    /// または前回オーブ / カプセルで終了していた場合は、中央に Full を一瞬出さないよう手動配置にする。
    /// </summary>
    private void PrepareStartupLaunch()
    {
        bool isFirstRun = !_uiState.HasLastExitMode;
        bool restoreCompact = _uiState.HasLastExitMode && _uiState.LastExitMode is UiMode.MiniCapsule or UiMode.FloatingOrb;
        if (!App.LaunchedAtStartup && !restoreCompact && !isFirstRun)
        {
            return;
        }

        WindowStartupLocation = WindowStartupLocation.Manual;
        if (App.LaunchedAtStartup)
        {
            ShowActivated = false;
        }
    }

    /// <summary>OnSourceInitialized (表示の直前) から呼ぶ: 前回終了時の形 (オーブ / カプセル) を引き継ぎ、「送る」の受け口を開く。</summary>
    private void StartWindowsIntegration()
    {
        WindowsIntegration.RefreshStartupPath();
        if (App.LaunchedAtStartup)
        {
            UiMode startupMode = _uiState.HasLastExitMode && _uiState.LastExitMode == UiMode.FloatingOrb
                ? UiMode.FloatingOrb
                : UiMode.MiniCapsule;
            SetUiMode(startupMode);
            AppendEvent(startupMode == UiMode.FloatingOrb
                ? "[ OK ] STARTUP launch: floating orb (restored)"
                : "[ OK ] STARTUP launch: mini capsule (silent)");
        }
        else if (_uiState.HasLastExitMode && _uiState.LastExitMode is UiMode.FloatingOrb or UiMode.MiniCapsule)
        {
            UiMode restoredMode = _uiState.LastExitMode;
            SetUiMode(restoredMode);
            AppendEvent(restoredMode == UiMode.FloatingOrb
                ? "[ OK ] LAUNCH: floating orb (restored)"
                : "[ OK ] LAUNCH: mini capsule (restored)");
        }
        else if (!_uiState.HasLastExitMode)
        {
            // 初回起動: 認知負荷を下げるため MiniCapsule 単一モードで起動し、最小限の 1 ステップヒントを提示する。
            SetUiMode(UiMode.MiniCapsule);
            AppendEvent("[ OK ] FIRST RUN launch: mini capsule (simple mode)");
            if (!_settings.Ui.FirstRunHintDismissed)
            {
                StatusBarText.Text = "ファイルをドラッグ＆ドロップ、または相手PCを選択";
            }
        }

        _sendToServer = new SendToPipeServer(Dispatcher);
        _sendToServer.PathsReceived += OnSendToPathsReceived;
        _sendToServer.Start();

        string[] pending = App.TakePendingSendPaths();
        if (pending.Length > 0)
        {
            // 「送る」で起動された (まだ動いていなかった): サービスの開始後に装填する。
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() => OnSendToPathsReceived(pending)));
        }

        UpdateSettingsIntegrationButtons();
    }

    private void StopWindowsIntegration()
    {
        if (_sendToServer != null)
        {
            _sendToServer.PathsReceived -= OnSendToPathsReceived;
            _sendToServer.Dispose();
            _sendToServer = null;
        }
    }

    /// <summary>
    /// エクスプローラーの「送る」または外部コンパニオンアプリから名前付きパイプ / 引数で渡されたペイロードを処理する。
    /// - 通常のファイル / フォルダ パス: THROW DECK への装填処理のみを実行し、カメラを起床して待機する。
    /// - "AUTO_SEND|" プレフィックス付きのパス: プレフィックスを除去して THROW DECK へ装填する。V-12: 送信まで自動で行うのは
    ///   ui.allow_pipe_auto_send が true で、1 対 1 で接続中 (Connected) の相手が信頼済みの時だけ。それ以外 (既定 /
    ///   未信頼の相手 / ブロードキャスト モード / 未接続) は装填とカメラの起床までで止め、送信はユーザーの操作を必須にする
    ///   (同じユーザーの任意のプロセスからの無断送信を防ぐ)。
    /// </summary>
    private async void OnSendToPathsReceived(string[] paths)
    {
        var cleanPaths = new List<string>(paths.Length);
        bool autoSend = false;
        for (int i = 0; i < paths.Length; i++)
        {
            if (SendToPipeServer.TryParsePayload(paths[i], out string cleanPath, out bool itemAutoSend))
            {
                cleanPaths.Add(cleanPath);
                if (itemAutoSend)
                {
                    autoSend = true;
                }
            }
        }

        if (cleanPaths.Count == 0)
        {
            return;
        }

        string source = autoSend ? "AUTO_SEND" : "SEND TO";
        AppendEvent("[ INFO ] " + source + " " + cleanPaths.Count.ToString(CultureInfo.InvariantCulture) + " item(s)");
        if (_uiMode == UiMode.TopEdgeSensor)
        {
            SetUiMode(_lastCompactMode);
        }
        else if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (!LoadDeckItems(cleanPaths, source))
        {
            return;
        }

        if (autoSend)
        {
            bool connected = _p2p.State == P2PConnectionState.Connected;
            SendToPipeServer.AutoSendVerdict verdict = SendToPipeServer.EvaluateAutoSend(
                _settings.Ui.AllowPipeAutoSend,
                _broadcastMode,
                connected,
                connected && _p2p.IsSessionPeerTrusted());
            switch (verdict)
            {
                case SendToPipeServer.AutoSendVerdict.Send:
                    await ThrowDeckAsync("AUTO_SEND");
                    break;
                case SendToPipeServer.AutoSendVerdict.LoadDisabled:
                    AppendEvent("[ INFO ] AUTO_SEND loaded to deck (auto-send is disabled by allow_pipe_auto_send; ready to throw)");
                    RequestAutoWake("DECK");
                    break;
                case SendToPipeServer.AutoSendVerdict.LoadBroadcast:
                    AppendEvent("[ INFO ] AUTO_SEND loaded to deck (auto-send is not used in broadcast mode; ready to throw)");
                    RequestAutoWake("DECK");
                    break;
                case SendToPipeServer.AutoSendVerdict.LoadUntrusted:
                    AppendEvent("[ INFO ] AUTO_SEND loaded to deck (linked peer is not trusted; ready to throw)");
                    RequestAutoWake("DECK");
                    break;
                default:
                    AppendEvent("[ INFO ] AUTO_SEND loaded to deck (no linked peer)");
                    RequestAutoWake("DECK");
                    break;
            }
        }
        else
        {
            RequestAutoWake("DECK");
        }
    }

    // ==================================================================
    // 設定画面
    // ==================================================================

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        CloseHelp();
        CloseReleaseNotes();
        CloseReceivedPhoto();
        _settingsVisionEnabled = _settings.Vision.Enabled;
        _settingsHandoffAutoOpen = _settings.Handoff.AutoOpenTrustedUrls;
        _settingsEdgeWarpSide = ConfiguredEdgeWarpSide;
        _settingsHistoryEnabled = _settings.History.Enabled;
        _settingsCameraIndex = Math.Max(0, _settings.Vision.CameraIndex);
        _settingsSensitivity = DetectSensitivity(_settings.Gesture);
        _settingsSaveDirectory = _settings.Receive.SaveDirectory ?? "";
        _settingsPhotoMode = AppPaths.NormalizePhotoMode(_settings.Receive.PhotoSaveDirectoryMode);
        _settingsPhotoSubFolder = _settings.Receive.PhotoSubFolder ?? "";
        _settingsPhotoCustomDirectory = _settings.Receive.PhotoCustomDirectory ?? "";
        _settingsPhotoByPeer = _settings.Receive.AutoSortByPeer;
        _settingsRouteMode = DetectRouteMode(_settings.Network);
        _settingsAllowLanPath = _settings.Network.AllowLanPath;
        _settingsAlternateHudKeys = _settings.Hook.AlternateHudKeysEnabled;
        _settingsBroadcastMode = _settings.Network.BroadcastModeEnabled;
        _settingsTransferBoost = _settings.Network.TransferBoostEnabled;
        _settingsPowerOverlayBoost = _settings.Network.PowerOverlayBoostEnabled;
        _settingsWlanSuspend = _settings.Network.WifiDirectAutoSuspendWlanEnabled;
        _settingsClipboardShare = _settings.Clipboard.Enabled;
        _settingsClipboardQuickShare = _settings.Clipboard.QuickShareEnabled;
        _settingsClipboardQuickRangeNearby = _settings.Clipboard.QuickShareAcceptNearby;
        _settingsClipboardQuickAutoApply = _settings.Clipboard.QuickShareAutoApply;
        _settingsClipboardCopyFeedback = _settings.Clipboard.CopyFeedbackEnabled;
        _settingsSharedBoxEnabled = _settings.SharedBox.Enabled;
        _settingsSharedBoxFolder = _settings.SharedBox.FolderPath ?? "";
        _settingsSharedBoxAutoDelete = _settings.SharedBox.DeleteAfterReceive;
        SettingsSharedBoxPassphraseBox.Password = _settings.SharedBox.Passphrase ?? "";
        _settingsToggleHotkey = (_settings.Ui.ToggleHotkey ?? "").Trim();
        _trustResetArmed = false;
        SettingsStatusText.Text = "";

        // 最初に現在表示中のカテゴリだけ反映し、即座に設定オーバーレイを表示して 0ms 応答にする。
        // ディスク / レジストリ参照や他カテゴリの更新は初回フレーム描画後に回す。
        SelectSettingsCategory(_settingsCategory);
        UpdateSettingsAppearanceSection();
        SettingsOverlay.Visibility = Visibility.Visible;

        int generation = ++_settingsGeneration;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (generation != _settingsGeneration || SettingsOverlay.Visibility != Visibility.Visible)
            {
                return;
            }

            UpdateSettingsWorkflowButtons();
            UpdateSettingsSensitivityButtons();
            UpdateSettingsSaveDirectoryText();
            _settingsPhotoSubFolderUpdating = true;
            SettingsPhotoSubFolderBox.Text = _settingsPhotoSubFolder;
            _settingsPhotoSubFolderUpdating = false;
            UpdateSettingsPhotoSection();
            UpdateSettingsRouteButtons();
            UpdateSettingsAllowLanButtons();
            UpdateSettingsBroadcastButtons();
            UpdateSettingsTransferBoostButtons();
            UpdateSettingsPowerOverlayBoostButtons();
            UpdateSettingsWlanSuspendButtons();
            UpdateSettingsClipboardShareButtons();
            UpdateSettingsClipboardQuickShareButtons();
            UpdateSettingsAdvancedVisibility();
            UpdateSettingsSharedBoxSection();
            UpdateSettingsTrustSection();
            UpdateSettingsAlternateHudKeyButtons();
            UpdateSettingsToggleHotkeyText();
            UpdateSettingsUpdateSection();

            _ = LoadSettingsIntegrationAsync(generation);
            _ = LoadSettingsFirewallAsync(generation);
            if (AppEdition.IsGestureEdition)
            {
                _ = LoadSettingsVisionRuntimeAsync(generation);
                _ = LoadSettingsCamerasAsync(generation);
            }
        });
    }

    private void SettingsCloseButton_Click(object sender, RoutedEventArgs e)
    {
        CloseSettings();
    }

    private readonly HashSet<Border> _settingsSearchHiddenCards = new();
    private readonly Dictionary<Border, string> _settingsSearchIndex = new();
    private readonly Dictionary<Border, string> _settingsCardTitles = new();
    private bool _suppressSettingsSearchChanged;

    /// <summary>ひらがな・カタカナ・英字などの表記ゆれを吸収するための簡易エイリアス辞書。</summary>
    private static readonly (string Alias, string[] Targets)[] s_settingsSearchAliases =
    {
        ("じっぷ", new[] { "ZIP", "解凍", "ローディング" }),
        ("ジップ", new[] { "ZIP", "解凍", "ローディング" }),
        ("かいとう", new[] { "解凍", "ZIP" }),
        ("ろーでぃんぐ", new[] { "ローディング", "解凍" }),
        ("てーま", new[] { "テーマ", "カラー", "オーロラ" }),
        ("いろ", new[] { "カラー", "テーマ", "色" }),
        ("おーろら", new[] { "オーロラ", "Google", "テーマ" }),
        ("わいふぁい", new[] { "Wi-Fi", "通信", "経路" }),
        ("wifi", new[] { "Wi-Fi", "通信", "経路" }),
        ("つうしん", new[] { "通信", "Wi-Fi", "転送" }),
        ("ほぞん", new[] { "保存先", "フォルダ", "写真" }),
        ("ふぉるだ", new[] { "フォルダ", "保存先", "共有" }),
        ("しゃしん", new[] { "写真", "画像", "ピクチャ" }),
        ("こうしん", new[] { "更新", "アップデート" }),
        ("あっぷでーと", new[] { "更新", "アップデート" }),
        ("かめら", new[] { "カメラ", "ジェスチャー" }),
        ("じぇすちゃー", new[] { "ジェスチャー", "カメラ" }),
        ("ほっときー", new[] { "キー", "ショートカット", "呼び出し" }),
        ("しょーとかっと", new[] { "キー", "ショートカット" }),
        ("おーぶ", new[] { "オーブ", "カプセル" }),
        ("かぷせる", new[] { "カプセル", "オーブ", "リング" }),
        ("きょうゆう", new[] { "共有", "クリップボード", "Google" }),
        ("ふぁいあうぉーる", new[] { "ファイアウォール" }),
    };

    private void SettingsCategoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string cat })
        {
            ClearSettingsSearchBox();
            SelectSettingsCategory(cat);
            UpdateSettingsAdvancedVisibility();
        }
    }

    private void SettingsAdvancedToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _settingsShowAdvanced = !_settingsShowAdvanced;
        UpdateSettingsAdvancedVisibility();
    }

    /// <summary>基本設定 / 上級者向け設定の表示切替 (既定 OFF = 基本設定のみ表示)。</summary>
    private void UpdateSettingsAdvancedVisibility()
    {
        Visibility advVis = _settingsShowAdvanced ? Visibility.Visible : Visibility.Collapsed;
        if (SettingsCardAdvTransferBoost != null) SettingsCardAdvTransferBoost.Visibility = advVis;
        if (SettingsCardAdvPowerOverlay != null) SettingsCardAdvPowerOverlay.Visibility = advVis;
        if (SettingsCardAdvWlanSuspend != null) SettingsCardAdvWlanSuspend.Visibility = advVis;
        if (SettingsCardAdvBroadcast != null) SettingsCardAdvBroadcast.Visibility = advVis;
        if (SettingsCardAdvSharedBox != null) SettingsCardAdvSharedBox.Visibility = advVis;
        if (SettingsCardAdvAltHudKey != null) SettingsCardAdvAltHudKey.Visibility = advVis;

        if (SettingsAdvancedToggleButton != null)
        {
            SettingsAdvancedToggleButton.Content = _settingsShowAdvanced ? "● 上級者向け設定" : "○ 上級者向け設定";
            SetSettingsChoice(SettingsAdvancedToggleButton, _settingsShowAdvanced);
        }
    }

    private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSettingsSearchChanged)
        {
            return;
        }

        ApplySettingsSearchFilter(SettingsSearchBox.Text);
    }

    private void SettingsSearchClearButton_Click(object sender, RoutedEventArgs e)
    {
        ClearSettingsSearchBox();
        SelectSettingsCategory(_settingsCategory);
        SettingsSearchBox.Focus();
    }

    private void SettingsSearchExampleButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string keyword })
        {
            SettingsSearchBox.Text = keyword;
            SettingsSearchBox.CaretIndex = keyword.Length;
            SettingsSearchBox.Focus();
        }
    }

    private void SettingsSearchSuggestionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Border targetCard })
        {
            return;
        }

        string title = GetOrBuildCardTitle(targetCard);
        _suppressSettingsSearchChanged = true;
        try
        {
            SettingsSearchBox.Text = title;
            SettingsSearchBox.CaretIndex = title.Length;
        }
        finally
        {
            _suppressSettingsSearchChanged = false;
        }

        ShowSingleSearchCard(targetCard, title);
    }

    /// <summary>検索ボックスを空にし、検索で隠していたカードを元の表示状態へ戻す。</summary>
    private void ClearSettingsSearchBox()
    {
        if (SettingsSearchBox.Text.Length > 0)
        {
            _suppressSettingsSearchChanged = true;
            try
            {
                SettingsSearchBox.Text = "";
            }
            finally
            {
                _suppressSettingsSearchChanged = false;
            }
        }

        RestoreSearchHiddenCards();
        SettingsSearchPlaceholder.Visibility = Visibility.Visible;
        SettingsSearchClearButton.Visibility = Visibility.Collapsed;
        SettingsSearchStatusText.Visibility = Visibility.Collapsed;
        SettingsSearchExamplesPanel.Visibility = Visibility.Visible;
        SettingsSearchSuggestionsPanel.Children.Clear();
        SettingsSearchSuggestionsPanel.Visibility = Visibility.Collapsed;
        SettingsSearchEmptyCard.Visibility = Visibility.Collapsed;
    }

    private void RestoreSearchHiddenCards()
    {
        foreach (Border card in _settingsSearchHiddenCards)
        {
            card.Visibility = Visibility.Visible;
        }

        _settingsSearchHiddenCards.Clear();
    }

    private void ShowSingleSearchCard(Border targetCard, string title)
    {
        RestoreSearchHiddenCards();
        SettingsSearchPlaceholder.Visibility = Visibility.Collapsed;
        SettingsSearchClearButton.Visibility = Visibility.Visible;
        SettingsSearchExamplesPanel.Visibility = Visibility.Collapsed;
        SettingsSearchSuggestionsPanel.Children.Clear();
        SettingsSearchSuggestionsPanel.Visibility = Visibility.Collapsed;

        StackPanel[] categories = GetSearchableCategoryPanels();
        for (int c = 0; c < categories.Length; c++)
        {
            StackPanel catPanel = categories[c];
            if (ReferenceEquals(catPanel, SettingsCatGesture) && !AppEdition.IsGestureEdition)
            {
                catPanel.Visibility = Visibility.Collapsed;
                continue;
            }

            bool foundInCategory = false;
            for (int i = 0; i < catPanel.Children.Count; i++)
            {
                if (catPanel.Children[i] is not Border card || card.Visibility == Visibility.Collapsed)
                {
                    continue;
                }

                if (ReferenceEquals(card, targetCard))
                {
                    foundInCategory = true;
                }
                else
                {
                    card.Visibility = Visibility.Collapsed;
                    _settingsSearchHiddenCards.Add(card);
                }
            }

            catPanel.Visibility = foundInCategory ? Visibility.Visible : Visibility.Collapsed;
        }

        SettingsSearchStatusText.Text = "表示中: " + title;
        SettingsSearchStatusText.Visibility = Visibility.Visible;
        SettingsSearchEmptyCard.Visibility = Visibility.Collapsed;
        SettingsScrollViewer.ScrollToTop();
    }

    private StackPanel[] GetSearchableCategoryPanels() => new[]
    {
        SettingsCatAppearance,
        SettingsCatNetwork,
        SettingsCatStorage,
        SettingsCatGesture,
        SettingsCatIntegration,
        SettingsCatSystem,
    };

    /// <summary>
    /// 検索キーワード (空白区切りで AND 検索・ひらがな/英字エイリアス対応) で全カテゴリの設定カードを横断絞り込みし、
    /// 一致した設定カードの候補を最大 4 件まで左ペインに表示する。
    /// </summary>
    private void ApplySettingsSearchFilter(string? rawQuery)
    {
        string query = (rawQuery ?? "").Trim();
        bool hasQuery = query.Length > 0;
        SettingsSearchPlaceholder.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
        SettingsSearchClearButton.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;
        SettingsSearchExamplesPanel.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;

        RestoreSearchHiddenCards();

        if (!hasQuery)
        {
            SettingsSearchStatusText.Visibility = Visibility.Collapsed;
            SettingsSearchSuggestionsPanel.Children.Clear();
            SettingsSearchSuggestionsPanel.Visibility = Visibility.Collapsed;
            SettingsSearchEmptyCard.Visibility = Visibility.Collapsed;
            SelectSettingsCategory(_settingsCategory);
            return;
        }

        string[] terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        StackPanel[] categories = GetSearchableCategoryPanels();

        int matchedCards = 0;
        var suggestions = new List<(Border Card, string Title)>(4);
        for (int c = 0; c < categories.Length; c++)
        {
            StackPanel catPanel = categories[c];
            if (ReferenceEquals(catPanel, SettingsCatGesture) && !AppEdition.IsGestureEdition)
            {
                catPanel.Visibility = Visibility.Collapsed;
                continue;
            }

            int catMatches = 0;
            for (int i = 0; i < catPanel.Children.Count; i++)
            {
                if (catPanel.Children[i] is not Border card)
                {
                    continue;
                }

                // 元々非表示のカード (エディション限定等) は検索対象外にする。
                if (card.Visibility == Visibility.Collapsed)
                {
                    continue;
                }

                string haystack = GetOrBuildCardSearchText(card);
                if (MatchesAllSearchTerms(haystack, terms))
                {
                    catMatches++;
                    matchedCards++;
                    if (suggestions.Count < 4)
                    {
                        suggestions.Add((card, GetOrBuildCardTitle(card)));
                    }
                }
                else
                {
                    card.Visibility = Visibility.Collapsed;
                    _settingsSearchHiddenCards.Add(card);
                }
            }

            catPanel.Visibility = catMatches > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        RebuildSearchSuggestions(suggestions);

        SettingsSearchStatusText.Text = matchedCards.ToString(CultureInfo.InvariantCulture) + " 件の設定が一致";
        SettingsSearchStatusText.Visibility = Visibility.Visible;
        SettingsSearchEmptyCard.Visibility = matchedCards == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (matchedCards == 0)
        {
            SettingsSearchEmptyNote.Text = "「" + query + "」に一致する設定が見つかりませんでした。別のキーワードで試すか、左の「x」ボタンで検索を解除してください。";
        }

        SettingsScrollViewer.ScrollToTop();
    }

    private void RebuildSearchSuggestions(List<(Border Card, string Title)> suggestions)
    {
        SettingsSearchSuggestionsPanel.Children.Clear();
        if (suggestions.Count == 0)
        {
            SettingsSearchSuggestionsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        Style? btnStyle = TryFindResource("ChromeButton") as Style;
        for (int i = 0; i < suggestions.Count; i++)
        {
            (Border card, string title) = suggestions[i];
            var btn = new Button
            {
                Content = "-> " + title,
                Tag = card,
                Style = btnStyle,
                FontSize = 11,
                Height = 24,
                Padding = new Thickness(7, 0, 7, 0),
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 4),
                ToolTip = "「" + title + "」のみを表示します",
            };
            btn.Click += SettingsSearchSuggestionButton_Click;
            SettingsSearchSuggestionsPanel.Children.Add(btn);
        }

        SettingsSearchSuggestionsPanel.Visibility = Visibility.Visible;
    }

    /// <summary>検索語すべてが haystack に一致するか判定する (ひらがな・英字の表記ゆれエイリアスを含む)。</summary>
    internal static bool MatchesAllSearchTerms(string haystack, string[] terms)
    {
        for (int t = 0; t < terms.Length; t++)
        {
            string term = terms[t];
            if (haystack.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool aliasMatched = false;
            for (int a = 0; a < s_settingsSearchAliases.Length; a++)
            {
                (string alias, string[] targets) = s_settingsSearchAliases[a];
                if (alias.StartsWith(term, StringComparison.OrdinalIgnoreCase) ||
                    term.Contains(alias, StringComparison.OrdinalIgnoreCase))
                {
                    for (int k = 0; k < targets.Length; k++)
                    {
                        if (haystack.Contains(targets[k], StringComparison.OrdinalIgnoreCase))
                        {
                            aliasMatched = true;
                            break;
                        }
                    }

                    if (aliasMatched)
                    {
                        break;
                    }
                }
            }

            if (!aliasMatched)
            {
                return false;
            }
        }

        return true;
    }

    private string GetOrBuildCardTitle(Border card)
    {
        if (_settingsCardTitles.TryGetValue(card, out string? cached))
        {
            return cached;
        }

        string? found = FindFirstCardTitle(card);
        string title = string.IsNullOrWhiteSpace(found) ? "設定項目" : found.TrimStart('●', '○', ' ');
        _settingsCardTitles[card] = title;
        return title;
    }

    private static string? FindFirstCardTitle(DependencyObject node)
    {
        if (node is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
        {
            return tb.Text.Trim();
        }

        foreach (object child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject dep)
            {
                string? result = FindFirstCardTitle(dep);
                if (result != null)
                {
                    return result;
                }
            }
        }

        return null;
    }

    private string GetOrBuildCardSearchText(Border card)
    {
        if (_settingsSearchIndex.TryGetValue(card, out string? cached))
        {
            return cached;
        }

        var sb = new System.Text.StringBuilder(256);
        CollectSearchText(card, sb);
        string text = sb.ToString();
        _settingsSearchIndex[card] = text;
        return text;
    }

    private static void CollectSearchText(DependencyObject node, System.Text.StringBuilder sb)
    {
        if (node is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
        {
            sb.Append(tb.Text).Append(' ');
        }
        else if (node is ContentControl cc && cc.Content is string contentStr && !string.IsNullOrWhiteSpace(contentStr))
        {
            sb.Append(contentStr).Append(' ');
        }

        if (node is FrameworkElement fe && fe.ToolTip is string tip && !string.IsNullOrWhiteSpace(tip))
        {
            sb.Append(tip).Append(' ');
        }

        foreach (object child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject dep)
            {
                CollectSearchText(dep, sb);
            }
        }
    }

    /// <summary>設定画面の左ペイン選択に応じて、右ペインに表示するカテゴリを切り替える。</summary>
    private void SelectSettingsCategory(string category)
    {
        if (!AppEdition.IsGestureEdition && category == "gesture")
        {
            category = "appearance";
        }

        _settingsCategory = category;
        bool all = category == "all";
        SettingsCatAppearance.Visibility = all || category == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatNetwork.Visibility = all || category == "network" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatStorage.Visibility = all || category == "storage" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatGesture.Visibility = AppEdition.IsGestureEdition && (all || category == "gesture")
            ? Visibility.Visible
            : Visibility.Collapsed;
        SettingsCatIntegration.Visibility = all || category == "integration" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatSystem.Visibility = all || category == "system" ? Visibility.Visible : Visibility.Collapsed;

        SetCategoryChoice(SettingsCatBtnAppearance, "外観と表示", category == "appearance");
        SetCategoryChoice(SettingsCatBtnNetwork, "通信と共有", category == "network");
        SetCategoryChoice(SettingsCatBtnStorage, "保存先・ワークフロー", category == "storage");
        SetCategoryChoice(SettingsCatBtnGesture, "ジェスチャーとカメラ", category == "gesture");
        SetCategoryChoice(SettingsCatBtnIntegration, "キーと Windows 連携", category == "integration");
        SetCategoryChoice(SettingsCatBtnSystem, "セキュリティと更新", category == "system");
        SetCategoryChoice(SettingsCatBtnAll, "すべて表示", all);

        SettingsScrollViewer.ScrollToTop();
    }

    private static void SetCategoryChoice(Button button, string label, bool selected)
    {
        button.Content = (selected ? "● " : "○ ") + label;
        SetSettingsChoice(button, selected);
    }

    /// <summary>保存せずに設定画面を閉じる (ESC / [ 閉じる ])。開いていなければ false。</summary>
    private bool CloseSettings()
    {
        if (SettingsOverlay.Visibility != Visibility.Visible)
        {
            return false;
        }

        ClearSettingsSearchBox();
        _settingsGeneration++;
        SettingsOverlay.Visibility = Visibility.Collapsed;
        SettingsCameraPanel.Children.Clear();
        return true;
    }

    private void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        if (HelpOverlay.Visibility == Visibility.Visible)
        {
            CloseHelp();
            return;
        }

        CloseSettings();
        CloseReleaseNotes();
        CloseReceivedPhoto();
        HelpOverlay.Visibility = Visibility.Visible;
    }

    private void HelpCloseButton_Click(object sender, RoutedEventArgs e)
    {
        CloseHelp();
    }

    /// <summary>使い方ガイドを閉じる (ESC / [ 閉じる ])。開いていなければ false。</summary>
    private bool CloseHelp()
    {
        if (HelpOverlay.Visibility != Visibility.Visible)
        {
            return false;
        }

        HelpOverlay.Visibility = Visibility.Collapsed;
        return true;
    }

    private void ReleaseNotesButton_Click(object sender, RoutedEventArgs e)
    {
        if (ReleaseNotesOverlay.Visibility == Visibility.Visible)
        {
            CloseReleaseNotes();
            return;
        }

        CloseSettings();
        CloseHelp();
        CloseReceivedPhoto();
        BuildReleaseNotesCards();
        ReleaseNotesScrollViewer.ScrollToTop();
        ReleaseNotesOverlay.Visibility = Visibility.Visible;
    }

    private void ReleaseNotesCloseButton_Click(object sender, RoutedEventArgs e)
    {
        CloseReleaseNotes();
    }

    /// <summary>リリースノートを閉じる (ESC / [ 閉じる ])。開いていなければ false。</summary>
    private bool CloseReleaseNotes()
    {
        if (ReleaseNotesOverlay.Visibility != Visibility.Visible)
        {
            return false;
        }

        ReleaseNotesOverlay.Visibility = Visibility.Collapsed;
        return true;
    }

    private void BuildReleaseNotesCards()
    {
        if (ReleaseNotesPanel.Children.Count > 0)
        {
            return;
        }

        Style cardStyle = (Style)FindResource("SettingsCard");
        Style titleStyle = (Style)FindResource("SettingsCardTitle");
        Style hintStyle = (Style)FindResource("SettingsCardHint");
        Style noteStyle = (Style)FindResource("SettingsCardNote");
        Style labelStyle = (Style)FindResource("SettingsToggleLabel");

        foreach (ReleaseNotes.Entry entry in ReleaseNotes.All)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(new TextBlock { Text = "● v" + entry.Version, Style = titleStyle });
            header.Children.Add(new TextBlock { Text = entry.Date, Style = hintStyle });

            var body = new StackPanel();
            body.Children.Add(header);
            body.Children.Add(new TextBlock
            {
                Text = entry.Title,
                Style = labelStyle,
                Margin = new Thickness(0, 6, 0, 6),
                TextWrapping = TextWrapping.Wrap,
            });

            foreach (string item in entry.Items)
            {
                body.Children.Add(new TextBlock
                {
                    Text = "・" + item,
                    Style = noteStyle,
                    Margin = new Thickness(0, 2, 0, 2),
                });
            }

            ReleaseNotesPanel.Children.Add(new Border
            {
                Style = cardStyle,
                Child = body,
            });
        }
    }

    private void SystemDetailsToggleButton_Click(object sender, RoutedEventArgs e)
    {
        bool show = SystemDetailsPanel.Visibility != Visibility.Visible;
        SystemDetailsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SystemDetailsToggleButton.Content = show ? "隠す" : "詳細を表示";
    }

    /// <summary>
    /// カメラの一覧 (WinRT の DeviceInformation。外部プロセスは使わない)。番号は列挙順で、OpenCV (DirectShow) の番号と多くの PC で一致する。
    /// 見つからなければ既定のカメラ (0) だけを出す。
    /// </summary>
    private async Task LoadSettingsCamerasAsync(int generation)
    {
        SettingsCameraPanel.Children.Clear();
        var names = new List<string>();
        try
        {
            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            for (int i = 0; i < devices.Count; i++)
            {
                names.Add(devices[i].Name);
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppendEvent("[ WARN ] CAMERA list unavailable: " + ex.Message);
        }

        if (generation != _settingsGeneration)
        {
            return;
        }

        if (names.Count == 0)
        {
            names.Add("既定のカメラ");
        }

        // 設定済みの番号が一覧に無い (カメラを外した等) 場合も、選択中として残す。
        for (int i = names.Count; i <= _settingsCameraIndex; i++)
        {
            names.Add("(見つからないカメラ)");
        }

        for (int i = 0; i < names.Count; i++)
        {
            var button = new Button
            {
                Style = (Style)FindResource("SettingsChoiceButton"),
                MinWidth = 280,
                Margin = new Thickness(0, 0, 0, 6),
                HorizontalAlignment = HorizontalAlignment.Left,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Tag = i,
                ToolTip = "camera_index = " + i.ToString(CultureInfo.InvariantCulture),
            };
            button.Click += SettingsCameraButton_Click;
            SettingsCameraPanel.Children.Add(button);
        }

        _settingsCameraNames.Clear();
        _settingsCameraNames.AddRange(names);
        UpdateSettingsCameraButtons();
    }

    private void SettingsCameraButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index })
        {
            _settingsCameraIndex = index;
            UpdateSettingsCameraButtons();
        }
    }

    /// <summary>
    /// SETTINGS の選択ボタンの見た目。選択中はアクセント枠 + テーマ色を暗く落とした塗り + 明るいアクセントの文字、
    /// 非選択はサーフェスの塗りと落ち着いた文字にして、今の設定が一目でわかるようにする (幅が変わらないよう太さは変えない)。
    /// リソース参照にするため、画面全体の色の連動 (ui.sync_ui_with_orb_color) でテーマが変わると選択中の色もその場で変わる。
    /// </summary>
    private static void SetSettingsChoice(Button button, bool isSelected)
    {
        button.SetResourceReference(Control.BackgroundProperty, isSelected ? "BrushChoiceSelected" : "BrushSurfaceRaised");
        button.SetResourceReference(Control.BorderBrushProperty, isSelected ? "BrushAccent" : "BrushLine");
        button.SetResourceReference(Control.ForegroundProperty, isSelected ? "BrushAccentBright" : "BrushTextDim");
    }

    /// <summary>カメラのボタン表記: 選択中は "● 0: 名前" (アクセント強調)、それ以外は "○ 1: 名前"。</summary>
    private void UpdateSettingsCameraButtons()
    {
        for (int i = 0; i < SettingsCameraPanel.Children.Count; i++)
        {
            if (SettingsCameraPanel.Children[i] is not Button button || button.Tag is not int index)
            {
                continue;
            }

            string name = index < _settingsCameraNames.Count ? _settingsCameraNames[index] : "";

            bool isSelected = index == _settingsCameraIndex;
            button.Content = (isSelected ? "● " : "○ ") + index.ToString(CultureInfo.InvariantCulture) + ": " + name;
            SetSettingsChoice(button, isSelected);
        }
    }

    private void SettingsSensitivityButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string level } && s_gesturePresets.ContainsKey(level))
        {
            _settingsSensitivity = level;
            UpdateSettingsSensitivityButtons();
        }
    }

    private void UpdateSettingsSensitivityButtons()
    {
        bool low = _settingsSensitivity == SensitivityLow;
        bool normal = _settingsSensitivity == SensitivityNormal;
        bool high = _settingsSensitivity == SensitivityHigh;
        SettingsSensitivityLow.Content = low ? "● 低" : "○ 低";
        SetSettingsChoice(SettingsSensitivityLow, low);
        SettingsSensitivityNormal.Content = normal ? "● 標準" : "○ 標準";
        SetSettingsChoice(SettingsSensitivityNormal, normal);
        SettingsSensitivityHigh.Content = high ? "● 高" : "○ 高";
        SetSettingsChoice(SettingsSensitivityHigh, high);
        GesturePreset preset = s_gesturePresets[_settingsSensitivity];
        SettingsSensitivityText.Text = (_settingsSensitivity switch
        {
            SensitivityLow => "● 低: 誤動作しにくい",
            SensitivityHigh => "● 高: 反応しやすい",
            _ => "● 標準",
        }) + "   pinch " + preset.Pinch.ToString("0.000", CultureInfo.InvariantCulture) +
               "  push x" + preset.PushScaleRatio.ToString("0.00", CultureInfo.InvariantCulture) +
               "  swipe " + preset.SwipeVelocity.ToString("0.00", CultureInfo.InvariantCulture);
    }

    /// <summary>今の settings.json のしきい値に最も近い段階 (手で書き換えた値でも近いものを選択状態にする)。</summary>
    private static string DetectSensitivity(GestureSettings gesture)
    {
        string best = SensitivityNormal;
        double bestDistance = double.MaxValue;
        foreach (KeyValuePair<string, GesturePreset> pair in s_gesturePresets)
        {
            double distance = Math.Abs(pair.Value.Pinch - gesture.PinchThreshold) * 20.0 +
                              Math.Abs(pair.Value.PushScaleRatio - gesture.PushScaleRatioThreshold) +
                              Math.Abs(pair.Value.SwipeVelocity - gesture.SwipeVelocityThreshold);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = pair.Key;
            }
        }

        return best;
    }

    private void SettingsSaveDirPresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsSaveDirectory = value;
            UpdateSettingsSaveDirectoryText();
        }
    }

    private void SettingsSaveDirBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        string current = AppPaths.ResolveReceiveDirectory(_settingsSaveDirectory, _p2p.DefaultReceivedDirectory, out _);
        var dialog = new OpenFolderDialog
        {
            Title = "Xedro - 受信ファイルの保存先",
            Multiselect = false,
            InitialDirectory = Directory.Exists(current) ? current : "",
        };
        if (dialog.ShowDialog(this) == true)
        {
            _settingsSaveDirectory = dialog.FolderName;
            UpdateSettingsSaveDirectoryText();
        }
    }

    private void UpdateSettingsSaveDirectoryText()
    {
        string resolved = AppPaths.ResolveReceiveDirectory(_settingsSaveDirectory, _p2p.DefaultReceivedDirectory, out string? warning);
        bool downloads = string.Equals(_settingsSaveDirectory, AppPaths.DownloadsKeyword, StringComparison.OrdinalIgnoreCase);
        bool receivedFiles = _settingsSaveDirectory.Length == 0;
        string label = downloads ? "既定 (ダウンロード)" : receivedFiles ? "received_files" : "指定フォルダ";
        SettingsSaveDirText.Text = label + ":  " + resolved + (warning != null ? "   [ WARN ] " + warning : "");
        SetSettingsChoice(SettingsSaveDirDownloads, downloads);
        SetSettingsChoice(SettingsSaveDirReceived, receivedFiles);
        SetSettingsChoice(SettingsSaveDirBrowse, !receivedFiles && !downloads);
    }

    // ==================================================================
    // 写真・画像の保存先
    // ==================================================================

    private void SettingsPhotoModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsPhotoMode = AppPaths.NormalizePhotoMode(value);
            UpdateSettingsPhotoSection();
        }
    }

    private void SettingsPhotoBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        string? current = AppPaths.NormalizePhotoMode(_settingsPhotoMode) == AppPaths.PhotoModeCustom
            ? Environment.ExpandEnvironmentVariables(_settingsPhotoCustomDirectory)
            : AppPaths.GetPicturesFolder();
        var dialog = new OpenFolderDialog
        {
            Title = "Xedro - 受信した写真・画像の保存先",
            Multiselect = false,
            InitialDirectory = current != null && Directory.Exists(current) ? current : "",
        };
        if (dialog.ShowDialog(this) == true)
        {
            _settingsPhotoMode = AppPaths.PhotoModeCustom;
            _settingsPhotoCustomDirectory = dialog.FolderName;
            UpdateSettingsPhotoSection();
        }
    }

    private void SettingsPhotoSubFolderBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingsPhotoSubFolderUpdating)
        {
            return;
        }

        _settingsPhotoSubFolder = SettingsPhotoSubFolderBox.Text;
        UpdateSettingsPhotoSection();
    }

    private void SettingsPhotoPeerButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsPhotoByPeer = value == "on";
            UpdateSettingsPhotoSection();
        }
    }

    /// <summary>写真の保存先のボタンの選択、サブフォルダ欄の有効 / 無効、保存先の表示 (作成はしない) を合わせる。</summary>
    private void UpdateSettingsPhotoSection()
    {
        string mode = AppPaths.NormalizePhotoMode(_settingsPhotoMode);
        SetSettingsChoice(SettingsPhotoPictures, mode == AppPaths.PhotoModePictures);
        SetSettingsChoice(SettingsPhotoCustom, mode == AppPaths.PhotoModeCustom);
        SetSettingsChoice(SettingsPhotoSame, mode == AppPaths.PhotoModeSameAsFiles);
        SettingsPhotoSubFolderBox.IsEnabled = mode == AppPaths.PhotoModePictures;
        SettingsPhotoPeerOn.Content = _settingsPhotoByPeer ? "● 送信元PC名ごとにフォルダを分ける" : "○ 送信元PC名ごとにフォルダを分ける";
        SetSettingsChoice(SettingsPhotoPeerOn, _settingsPhotoByPeer);
        SettingsPhotoPeerOff.Content = _settingsPhotoByPeer ? "○ 分けない" : "● 分けない";
        SetSettingsChoice(SettingsPhotoPeerOff, !_settingsPhotoByPeer);
        SettingsPhotoPeerOn.IsEnabled = mode != AppPaths.PhotoModeSameAsFiles;
        SettingsPhotoPeerOff.IsEnabled = mode != AppPaths.PhotoModeSameAsFiles;
        SettingsPhotoDirText.Text = DescribePhotoTarget(mode, _settingsPhotoSubFolder, _settingsPhotoCustomDirectory, _settingsPhotoByPeer);
    }

    /// <summary>設定画面に出す写真の保存先 (フォルダは作らずに表示だけ)。</summary>
    private string DescribePhotoTarget(string mode, string subFolder, string customDirectory, bool byPeer)
    {
        string suffix = byPeer ? "\\<送信元PC名>" : "";
        if (mode == AppPaths.PhotoModeSameAsFiles)
        {
            return "ファイルと同じ:  " + AppPaths.ResolveReceiveDirectory(_settingsSaveDirectory, _p2p.DefaultReceivedDirectory, out _);
        }

        if (mode == AppPaths.PhotoModeCustom)
        {
            string expanded = Environment.ExpandEnvironmentVariables(customDirectory.Trim());
            return expanded.Length > 0 && Path.IsPathFullyQualified(expanded)
                ? "指定フォルダ:  " + expanded + suffix
                : "指定フォルダ:  [ WARN ] フォルダを選んでください (未指定の間はファイルと同じ保存先)";
        }

        string? pictures = AppPaths.GetPicturesFolder();
        if (pictures == null)
        {
            return "ピクチャ:  [ WARN ] ピクチャ フォルダを取得できません (ファイルと同じ保存先を使います)";
        }

        string sub = AppPaths.SanitizeRelativeFolder(subFolder);
        return "ピクチャ:  " + (sub.Length > 0 ? Path.Combine(pictures, sub) : pictures) + suffix;
    }

    // ==================================================================
    // 通信経路 (Wi-Fi Direct の使い方)
    // ==================================================================

    /// <summary>
    /// settings.json の値に当てはまるモード。安定 / 超高速ターボ = 有効 + 使わなくても解除しない + 1 バイトから
    /// (transfer_speed_mode で分ける)、省電力 = 有効 + 使わない時間で解除、Bluetooth のみ = 無効。
    /// どれでもない (手で書いた組み合わせ) なら null。
    /// </summary>
    private static string? DetectRouteMode(NetworkSettings network)
    {
        if (!network.WifiDirectEnabled)
        {
            return RouteBluetooth;
        }

        bool teardown = double.IsFinite(network.WifiDirectIdleTeardownSeconds) && network.WifiDirectIdleTeardownSeconds > 0;
        if (teardown)
        {
            return RoutePowerSave;
        }

        if (network.WifiDirectMinFileBytes > 1)
        {
            return null;
        }

        return TransferSpeedModes.IsTurbo(network.TransferSpeedMode) ? RouteTurbo : RouteStable;
    }

    private void SettingsRouteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode } && mode is RouteStable or RouteTurbo or RoutePowerSave or RouteBluetooth)
        {
            _settingsRouteMode = mode;
            UpdateSettingsRouteButtons();
        }
    }

    /// <summary>通信経路のボタン表記: 選択中は "[ ● ... ]" (アクセント強調)、それ以外は "[ ○ ... ]"。詳しい説明は下の解説テキスト。</summary>
    private void UpdateSettingsRouteButtons()
    {
        bool stable = _settingsRouteMode == RouteStable;
        bool turbo = _settingsRouteMode == RouteTurbo;
        bool powerSave = _settingsRouteMode == RoutePowerSave;
        bool bluetooth = _settingsRouteMode == RouteBluetooth;
        SettingsRouteStable.Content = stable ? "● 安定モード (10MB/s 安定保証)" : "○ 安定モード (10MB/s 安定保証)";
        SetSettingsChoice(SettingsRouteStable, stable);
        SettingsRouteTurbo.Content = turbo ? "● 超高速ターボ (20MB/s+ 追求)" : "○ 超高速ターボ (20MB/s+ 追求)";
        SetSettingsChoice(SettingsRouteTurbo, turbo);
        SettingsRoutePowerSave.Content = powerSave ? "● 省電力 (大きいファイルのみ WFD)" : "○ 省電力 (大きいファイルのみ WFD)";
        SetSettingsChoice(SettingsRoutePowerSave, powerSave);
        SettingsRouteBluetooth.Content = bluetooth ? "● Bluetooth のみ" : "○ Bluetooth のみ";
        SetSettingsChoice(SettingsRouteBluetooth, bluetooth);
        SettingsRouteText.Text = _settingsRouteMode switch
        {
            RouteStable => "安定モード (推奨): 接続直後に Wi-Fi Direct へ切り替えて切断まで維持し、パイプライン約 1 MB / ソケット バッファ 4 MB で安定転送します。高速経路を確立できない時は Bluetooth では送らずに中止して知らせます。",
            RouteTurbo => "超高速ターボ: 高速経路 (Wi-Fi Direct / LAN) でしか送らず、約 4 MB の先読みと 8 MB のソケット バッファで最高速を狙います。転送中は省電力制限を外し、優先度も上げるため消費電力は増えます (転送が終われば元に戻ります)。",
            RoutePowerSave => "省電力: 1 MiB 以上のファイルの時だけ Wi-Fi Direct へ切り替え、使わない時間が 20 秒続くと Bluetooth に戻して Wi-Fi を休ませます。小さいファイルは Bluetooth で送ります。",
            RouteBluetooth => "Bluetooth のみ: Wi-Fi Direct を使いません (Wi-Fi Direct 非対応の PC 向け)。大きなファイルは時間がかかります。",
            _ => "[ INFO ] settings.json に手で書いた組み合わせです。ボタンを選んで保存するとその値に置き換えます。",
        };
    }

    private void SettingsAllowLanButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsAllowLanPath = value == "on";
            UpdateSettingsAllowLanButtons();
        }
    }

    private void UpdateSettingsAllowLanButtons()
    {
        SettingsAllowLanOff.Content = (!_settingsAllowLanPath ? "● " : "○ ") + "OFF (Wi-Fi Direct 基本)";
        SettingsAllowLanOn.Content = (_settingsAllowLanPath ? "● " : "○ ") + "ON (LAN 優先・WFD 自動フォールバック)";
        SetSettingsChoice(SettingsAllowLanOff, !_settingsAllowLanPath);
        SetSettingsChoice(SettingsAllowLanOn, _settingsAllowLanPath);
        SettingsAllowLanText.Text = _settingsAllowLanPath
            ? "ON: 同じ Wi-Fi ルーター / 有線 LAN につながっている時は LAN を優先して高速転送 (5GHz / 有線で 30-100 MB/s 級) し、LAN が届かない環境では自動で Wi-Fi Direct へフォールバックします (両方の PC で ON にしてください)。"
            : "OFF (既定): 通常の LAN を使わず、ルーター不要の Wi-Fi Direct (+ Bluetooth) のみで通信します。";
    }

    /// <summary>選んだモードを settings.json の値へ書き込む (null = 手で書いた値を変えない)。</summary>
    private static void ApplyRouteMode(NetworkSettings network, string? mode)
    {
        switch (mode)
        {
            case RouteStable:
            case RouteTurbo:
                network.WifiDirectEnabled = true;
                network.WifiDirectMinFileBytes = 1;
                network.WifiDirectIdleTeardownSeconds = 0.0;
                network.TransferSpeedMode = mode == RouteTurbo ? TransferSpeedModes.Turbo : TransferSpeedModes.Stable;
                break;
            case RoutePowerSave:
                network.WifiDirectEnabled = true;
                network.WifiDirectMinFileBytes = RoutePowerSaveMinFileBytes;
                network.WifiDirectIdleTeardownSeconds = RoutePowerSaveIdleSeconds;
                break;
            case RouteBluetooth:
                network.WifiDirectEnabled = false;
                break;
        }
    }

    private static string FormatRouteMode(string? mode) => mode switch
    {
        RouteStable => "stable",
        RouteTurbo => "turbo",
        RoutePowerSave => "power-save",
        RouteBluetooth => "bluetooth-only",
        _ => "custom",
    };

    // ==================================================================
    // 信頼済み PC / ファイアウォール / 代替 HUD キー
    // ==================================================================

    private void UpdateSettingsTrustSection()
    {
        int count = _p2p.TrustedPeerCount;
        SettingsTrustResetButton.Content = _trustResetArmed ? "もう一度押すとリセット" : "信頼済み PC をリセット";
        SetSettingsChoice(SettingsTrustResetButton, false);
        if (_trustResetArmed)
        {
            SettingsTrustResetButton.SetResourceReference(Control.BorderBrushProperty, "BrushLinkPending");
            SettingsTrustResetButton.SetResourceReference(Control.ForegroundProperty, "BrushLinkPending");
        }
        SettingsTrustResetButton.IsEnabled = count > 0;
        SettingsTrustText.Text = count > 0
            ? "登録済み: " + count.ToString(CultureInfo.InvariantCulture) + " 台 (この PC から承認なしで自動接続します)" + (_trustResetArmed ? "   [ WARN ] もう一度押すとすべて消えます" : "")
            : "登録済み: 0 台 (次に接続する PC は確認と承認から始まります)";
    }

    /// <summary>1 回目は確認の表示だけ、2 回目で trusted_peers.json を空にする (接続中のセッションは切らない)。</summary>
    private void SettingsTrustResetButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_trustResetArmed)
        {
            _trustResetArmed = true;
            UpdateSettingsTrustSection();
            return;
        }

        _trustResetArmed = false;
        int removed = _p2p.ClearTrustedPeers();
        SettingsStatusText.Text = "[ OK ] 信頼済み PC を " + removed.ToString(CultureInfo.InvariantCulture) + " 台リセットしました。次の接続から確認と承認をやり直します。";
        UpdateSettingsTrustSection();
    }

    /// <summary>ファイアウォールの判定 (規則の列挙に数十 - 数百ミリ秒かかるため裏で行う)。設定画面を開いた時に 1 回だけ。</summary>
    private async Task LoadSettingsFirewallAsync(int generation)
    {
        SettingsFirewallText.Text = "[ WAIT ] パブリック受信: 確認中";
        SettingsFirewallText.SetResourceReference(TextBlock.ForegroundProperty, "BrushTextDim");
        FirewallCheckResult result = await Task.Run(_p2p.QueryLocalFirewall).ConfigureAwait(true);
        if (generation != _settingsGeneration)
        {
            return;
        }

        (string text, string brush) = result.Verdict switch
        {
            FirewallVerdict.Allowed => ("[ OK ] パブリック受信: 許可", "BrushLinked"),
            FirewallVerdict.Blocked => ("[ WARN ] パブリック受信: ブロックの可能性 (「今すぐ許可する」を押してください)", "BrushLinkPending"),
            _ => ("[ INFO ] パブリック受信: 判定できません (他社製のファイアウォール等)", "BrushTextDim"),
        };
        SettingsFirewallText.Text = text;
        SettingsFirewallText.SetResourceReference(TextBlock.ForegroundProperty, brush);
        SettingsFirewallText.ToolTip = result.Reason;
    }

    /// <summary>設定画面の「今すぐ許可する (管理者)」: 自アプリを UAC 昇格して COM API で受信規則を登録し、直後に再診断する。</summary>
    private async void SettingsFirewallFixButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsFirewallFixButton.IsEnabled = false;
        SettingsStatusText.Text = "[ WAIT ] Windows ファイアウォールの許可を登録しています (管理者の確認に同意してください)";
        try
        {
            (bool succeeded, bool cancelled, string? error) = await WindowsIntegration.RunElevatedFirewallSetupAsync().ConfigureAwait(true);
            if (succeeded)
            {
                SettingsStatusText.Text = "[ OK ] Windows ファイアウォールの受信許可を登録しました (パブリック含む)";
                AppendEvent("[ OK ] FIREWALL inbound rules registered via elevated COM helper");
                await LoadSettingsFirewallAsync(_settingsGeneration);
            }
            else if (cancelled)
            {
                SettingsStatusText.Text = "[ INFO ] 管理者確認がキャンセルされました";
                AppendEvent("[ INFO ] FIREWALL setup cancelled by user");
            }
            else
            {
                SettingsStatusText.Text = "[ FAIL ] ファイアウォールの登録に失敗しました: " + (error ?? "unknown error");
                AppendEvent("[ FAIL ] FIREWALL setup failed: " + (error ?? "unknown error"));
            }
        }
        finally
        {
            SettingsFirewallFixButton.IsEnabled = true;
        }
    }

    private void SettingsVisionEnabledButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsVisionEnabled = value == "on";
            UpdateSettingsVisionEnabledButtons();
        }
    }

    private async Task LoadSettingsVisionRuntimeAsync(int generation)
    {
        string configuredPython = _settings.Vision.PythonExecutable;
        (bool hasPython, bool hasBundled) = await Task.Run(() =>
        {
            bool found = PythonLocator.Find(configuredPython, out _) != null;
            bool bundled = VisionRuntimeInstaller.IsBundledRuntimePresent();
            return (found, bundled);
        }).ConfigureAwait(true);

        if (generation != _settingsGeneration || SettingsOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        ApplySettingsVisionEnabledButtons(hasPython, hasBundled);
    }

    private void UpdateSettingsVisionEnabledButtons()
    {
        if (!AppEdition.IsGestureEdition)
        {
            return;
        }

        bool hasPython = PythonLocator.Find(_settings.Vision.PythonExecutable, out _) != null;
        bool hasBundled = VisionRuntimeInstaller.IsBundledRuntimePresent();
        ApplySettingsVisionEnabledButtons(hasPython, hasBundled);
    }

    private void ApplySettingsVisionEnabledButtons(bool hasPython, bool hasBundled)
    {
        if (!AppEdition.IsGestureEdition)
        {
            return;
        }

        SettingsVisionEnabledOff.Content = (!_settingsVisionEnabled ? "● " : "○ ") + "OFF (未使用 / 省電力)";
        SettingsVisionEnabledOn.Content = (_settingsVisionEnabled ? "● " : "○ ") + "ON (カメラ認識を使う)";
        SetSettingsChoice(SettingsVisionEnabledOff, !_settingsVisionEnabled);
        SetSettingsChoice(SettingsVisionEnabledOn, _settingsVisionEnabled);

        // Gesture Edition ではランタイム同梱済みのため、通常はダウンロード導線を表示しない (欠損時のみ表示)。
        SettingsVisionRuntimeRow.Visibility = !hasPython ? Visibility.Visible : Visibility.Collapsed;
        SettingsVisionRuntimeStatusText.Text = hasPython
            ? hasBundled
                ? "[ OK ] Python ランタイム同梱済み (すぐにご利用いただけます)"
                : "[ OK ] システムの Python ランタイムを検出済み"
            : "[ WARN ] Python ランタイムが見つかりません (下のボタンから再取得できます)";
        SettingsVisionEnabledText.Text = _settingsVisionEnabled
            ? hasPython
                ? "ON: 装填時などに Web カメラと Python エンジンが起動し、スロー送信・仮想デスクトップ切替が使えます。"
                : "[ WARN ] Python ランタイムが見つからないため、このまま保存してもカメラ認識は起動できません。"
            : "OFF: カメラと Python エンジンを一切起動しません。ファイル共有のみを使う場合は OFF のままでも動作します。";
    }

    private async void SettingsVisionRuntimeDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        string repo = (_settings.Update.GithubRepository ?? "").Trim().TrimEnd('/');
        if (repo.Length == 0)
        {
            SettingsStatusText.Text = "[ FAIL ] 更新元の GitHub リポジトリ URL が設定されていません";
            return;
        }

        SettingsVisionRuntimeDownloadButton.IsEnabled = false;
        SettingsStatusText.Text = "[ WAIT ] 公式リリースの SHA-256 ダイジェストを確認しています...";
        try
        {
            (string? downloadUrl, string? expectedSha256, string? resolveError) =
                await VisionRuntimeInstaller.ResolveLatestReleaseRuntimeAsync(repo, System.Threading.CancellationToken.None).ConfigureAwait(true);
            if (downloadUrl == null || expectedSha256 == null)
            {
                string detail = resolveError ?? "release metadata unavailable";
                SettingsStatusText.Text = "[ FAIL ] 公式リリースの検証情報を取得できません: " + detail;
                AppendEvent("[ FAIL ] VISION runtime pack SHA-256 resolve failed: " + detail);
                return;
            }

            var progress = new Progress<double>(ratio =>
            {
                int pct = (int)Math.Round(ratio * 100.0);
                SettingsStatusText.Text = "[ WAIT ] ジェスチャーパックをダウンロード中 (" + pct.ToString(CultureInfo.InvariantCulture) + "%)...";
            });
            (bool succeeded, string? error) = await VisionRuntimeInstaller.DownloadAndInstallAsync(
                downloadUrl, expectedSha256, progress, System.Threading.CancellationToken.None).ConfigureAwait(true);
            if (succeeded)
            {
                _settingsVisionEnabled = true;
                SettingsStatusText.Text = "[ OK ] ジェスチャーパックを UserData\\python へ導入しました。「保存」で有効化できます。";
                AppendEvent("[ OK ] VISION runtime pack installed on demand");
                UpdateSettingsVisionEnabledButtons();
            }
            else
            {
                SettingsStatusText.Text = "[ FAIL ] ダウンロードに失敗しました: " + (error ?? "unknown error");
                AppendEvent("[ FAIL ] VISION runtime pack install failed: " + (error ?? "unknown error"));
            }
        }
        finally
        {
            SettingsVisionRuntimeDownloadButton.IsEnabled = true;
        }
    }

    private void SettingsHandoffAutoOpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsHandoffAutoOpen = value == "on";
            UpdateSettingsWorkflowButtons();
        }
    }

    private void SettingsEdgeWarpButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsEdgeWarpSide = value switch
            {
                "right" => EdgeWarpSide.Right,
                "left" => EdgeWarpSide.Left,
                _ => EdgeWarpSide.None,
            };
            UpdateSettingsWorkflowButtons();
        }
    }

    private void SettingsHistoryEnabledButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsHistoryEnabled = value == "on";
            UpdateSettingsWorkflowButtons();
        }
    }

    private void UpdateSettingsWorkflowButtons()
    {
        SettingsHandoffAutoOpenOff.Content = (!_settingsHandoffAutoOpen ? "● " : "○ ") + "1クリック確認カード (安全 / 既定)";
        SettingsHandoffAutoOpenOn.Content = (_settingsHandoffAutoOpen ? "● " : "○ ") + "信頼済みピアの URL を即開く";
        SetSettingsChoice(SettingsHandoffAutoOpenOff, !_settingsHandoffAutoOpen);
        SetSettingsChoice(SettingsHandoffAutoOpenOn, _settingsHandoffAutoOpen);

        SettingsEdgeWarpOff.Content = (_settingsEdgeWarpSide == EdgeWarpSide.None ? "● " : "○ ") + "OFF";
        SettingsEdgeWarpRight.Content = (_settingsEdgeWarpSide == EdgeWarpSide.Right ? "● " : "○ ") + "画面右端";
        SettingsEdgeWarpLeft.Content = (_settingsEdgeWarpSide == EdgeWarpSide.Left ? "● " : "○ ") + "画面左端";
        SetSettingsChoice(SettingsEdgeWarpOff, _settingsEdgeWarpSide == EdgeWarpSide.None);
        SetSettingsChoice(SettingsEdgeWarpRight, _settingsEdgeWarpSide == EdgeWarpSide.Right);
        SetSettingsChoice(SettingsEdgeWarpLeft, _settingsEdgeWarpSide == EdgeWarpSide.Left);

        SettingsHistoryOn.Content = (_settingsHistoryEnabled ? "● " : "○ ") + "ON (記録する)";
        SettingsHistoryOff.Content = (!_settingsHistoryEnabled ? "● " : "○ ") + "OFF (記録しない)";
        SetSettingsChoice(SettingsHistoryOn, _settingsHistoryEnabled);
        SetSettingsChoice(SettingsHistoryOff, !_settingsHistoryEnabled);
    }

    /// <summary>実行フォルダの firewall_allow.bat を選択した状態でエクスプローラーを開く (SHOpenFolderAndSelectItems。外部プロセスは起動しない)。</summary>
    private void SettingsFirewallFolderButton_Click(object sender, RoutedEventArgs e)
    {
        string script = Path.Combine(AppContext.BaseDirectory, P2PNetworkEngine.FirewallScriptName);
        if (!File.Exists(script))
        {
            SettingsStatusText.Text = "[ FAIL ] " + P2PNetworkEngine.FirewallScriptName + " が見つかりません: " + script;
            AppendEvent("[ WARN ] FIREWALL script not found: " + script);
            return;
        }

        ShowInFolder(script);
    }

    private void SettingsBroadcastButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsBroadcastMode = value == "on";
            UpdateSettingsBroadcastButtons();
        }
    }

    private void UpdateSettingsBroadcastButtons()
    {
        SettingsBroadcastOn.Content = _settingsBroadcastMode ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsBroadcastOn, _settingsBroadcastMode);
        SettingsBroadcastOff.Content = _settingsBroadcastMode ? "○ OFF" : "● OFF";
        SetSettingsChoice(SettingsBroadcastOff, !_settingsBroadcastMode);
    }

    private void SettingsClipboardShareButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsClipboardShare = value == "on";
            UpdateSettingsClipboardShareButtons();
            UpdateSettingsClipboardQuickShareButtons();
            UpdateSettingsAdvancedVisibility();
        }
    }

    private void UpdateSettingsClipboardShareButtons()
    {
        SettingsClipboardShareOn.Content = _settingsClipboardShare ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsClipboardShareOn, _settingsClipboardShare);
        SettingsClipboardShareOff.Content = _settingsClipboardShare ? "○ OFF" : "● OFF";
        SetSettingsChoice(SettingsClipboardShareOff, !_settingsClipboardShare);
    }

    private void SettingsClipboardQuickShareButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsClipboardQuickShare = value == "on";
            UpdateSettingsClipboardQuickShareButtons();
        }
    }

    private void SettingsClipboardQuickRangeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsClipboardQuickRangeNearby = value == "nearby";
            UpdateSettingsClipboardQuickShareButtons();
        }
    }

    private void SettingsClipboardQuickAutoApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsClipboardQuickAutoApply = value == "on";
            UpdateSettingsClipboardQuickShareButtons();
        }
    }

    private void SettingsClipboardCopyFeedbackButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsClipboardCopyFeedback = value == "on";
            UpdateSettingsClipboardQuickShareButtons();
        }
    }

    private void UpdateSettingsClipboardQuickShareButtons()
    {
        SettingsClipboardQuickShareOn.Content = _settingsClipboardQuickShare ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsClipboardQuickShareOn, _settingsClipboardQuickShare);
        SettingsClipboardQuickShareOff.Content = _settingsClipboardQuickShare ? "○ OFF" : "● OFF";
        SetSettingsChoice(SettingsClipboardQuickShareOff, !_settingsClipboardQuickShare);

        SettingsClipboardQuickRangeTrusted.Content = !_settingsClipboardQuickRangeNearby ? "● 信頼済みのみ" : "○ 信頼済みのみ";
        SetSettingsChoice(SettingsClipboardQuickRangeTrusted, !_settingsClipboardQuickRangeNearby);
        SettingsClipboardQuickRangeNearby.Content = _settingsClipboardQuickRangeNearby ? "● 信頼済み + 近接" : "○ 信頼済み + 近接";
        SetSettingsChoice(SettingsClipboardQuickRangeNearby, _settingsClipboardQuickRangeNearby);

        SettingsClipboardQuickAutoApplyOn.Content = _settingsClipboardQuickAutoApply ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsClipboardQuickAutoApplyOn, _settingsClipboardQuickAutoApply);
        SettingsClipboardQuickAutoApplyOff.Content = _settingsClipboardQuickAutoApply ? "○ OFF" : "● OFF";
        SetSettingsChoice(SettingsClipboardQuickAutoApplyOff, !_settingsClipboardQuickAutoApply);

        SettingsClipboardCopyFeedbackOn.Content = _settingsClipboardCopyFeedback ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsClipboardCopyFeedbackOn, _settingsClipboardCopyFeedback);
        SettingsClipboardCopyFeedbackOff.Content = _settingsClipboardCopyFeedback ? "○ OFF" : "● OFF";
        SetSettingsChoice(SettingsClipboardCopyFeedbackOff, !_settingsClipboardCopyFeedback);
    }

    private void SettingsSharedBoxEnabledButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsSharedBoxEnabled = value == "on";
            UpdateSettingsSharedBoxSection();
        }
    }

    private void SettingsSharedBoxAutoDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsSharedBoxAutoDelete = value == "on";
            UpdateSettingsSharedBoxSection();
        }
    }

    private void SettingsSharedBoxBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Xedro - 共有フォルダの選択 (Google ドライブ等)",
            Multiselect = false,
            InitialDirectory = !string.IsNullOrWhiteSpace(_settingsSharedBoxFolder) && Directory.Exists(_settingsSharedBoxFolder)
                ? _settingsSharedBoxFolder
                : "",
        };
        if (dialog.ShowDialog(this) == true)
        {
            _settingsSharedBoxFolder = dialog.FolderName;
            UpdateSettingsSharedBoxSection();
        }
    }

    private void UpdateSettingsSharedBoxSection()
    {
        SettingsSharedBoxOff.Content = _settingsSharedBoxEnabled ? "○ OFF (既定)" : "● OFF (既定)";
        SetSettingsChoice(SettingsSharedBoxOff, !_settingsSharedBoxEnabled);
        SettingsSharedBoxOn.Content = _settingsSharedBoxEnabled ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsSharedBoxOn, _settingsSharedBoxEnabled);

        SettingsSharedBoxFolderText.Text = string.IsNullOrWhiteSpace(_settingsSharedBoxFolder)
            ? "(未設定: Google ドライブの共有フォルダ等を選んでください)"
            : _settingsSharedBoxFolder;

        SettingsSharedBoxAutoDeleteOn.Content = _settingsSharedBoxAutoDelete ? "● 受信後に削除 (既定)" : "○ 受信後に削除 (既定)";
        SetSettingsChoice(SettingsSharedBoxAutoDeleteOn, _settingsSharedBoxAutoDelete);
        SettingsSharedBoxAutoDeleteOff.Content = _settingsSharedBoxAutoDelete ? "○ フォルダに残す" : "● フォルダに残す";
        SetSettingsChoice(SettingsSharedBoxAutoDeleteOff, !_settingsSharedBoxAutoDelete);
    }

    private void SettingsTransferBoostButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsTransferBoost = value == "on";
            UpdateSettingsTransferBoostButtons();
        }
    }

    private void UpdateSettingsTransferBoostButtons()
    {
        SettingsTransferBoostOn.Content = _settingsTransferBoost ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsTransferBoostOn, _settingsTransferBoost);
        SettingsTransferBoostOff.Content = _settingsTransferBoost ? "○ OFF" : "● OFF";
        SetSettingsChoice(SettingsTransferBoostOff, !_settingsTransferBoost);
    }

    private void SettingsPowerOverlayBoostButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsPowerOverlayBoost = value == "on";
            UpdateSettingsPowerOverlayBoostButtons();
        }
    }

    private void UpdateSettingsPowerOverlayBoostButtons()
    {
        SettingsPowerOverlayBoostOn.Content = _settingsPowerOverlayBoost ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsPowerOverlayBoostOn, _settingsPowerOverlayBoost);
        SettingsPowerOverlayBoostOff.Content = _settingsPowerOverlayBoost ? "○ OFF" : "● OFF";
        SetSettingsChoice(SettingsPowerOverlayBoostOff, !_settingsPowerOverlayBoost);
    }

    private void SettingsWlanSuspendButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsWlanSuspend = value == "on";
            UpdateSettingsWlanSuspendButtons();
        }
    }

    private void UpdateSettingsWlanSuspendButtons()
    {
        SettingsWlanSuspendOn.Content = _settingsWlanSuspend ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsWlanSuspendOn, _settingsWlanSuspend);
        SettingsWlanSuspendOff.Content = _settingsWlanSuspend ? "○ OFF" : "● OFF";
        SetSettingsChoice(SettingsWlanSuspendOff, !_settingsWlanSuspend);
    }

    private void SettingsAltKeysButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value })
        {
            _settingsAlternateHudKeys = value == "on";
            UpdateSettingsAlternateHudKeyButtons();
        }
    }

    private void UpdateSettingsAlternateHudKeyButtons()
    {
        SettingsAltKeysOn.Content = _settingsAlternateHudKeys ? "● ON" : "○ ON";
        SetSettingsChoice(SettingsAltKeysOn, _settingsAlternateHudKeys);
        SettingsAltKeysOff.Content = _settingsAlternateHudKeys ? "○ OFF" : "● OFF";
        SetSettingsChoice(SettingsAltKeysOff, !_settingsAlternateHudKeys);
    }

    private void SettingsStartupButton_Click(object sender, RoutedEventArgs e)
    {
        bool enable = !WindowsIntegration.IsStartupRegistered;
        if (WindowsIntegration.TrySetStartup(enable, out string? error))
        {
            AppendEvent(enable ? "[ OK ] STARTUP registered (mini capsule, silent)" : "[ OK ] STARTUP unregistered");
        }
        else
        {
            AppendEvent("[ FAIL ] STARTUP " + (enable ? "register" : "unregister") + ": " + error);
            SettingsStatusText.Text = "[ FAIL ] スタートアップを変更できませんでした: " + error;
        }

        UpdateSettingsIntegrationButtons();
    }

    private void SettingsSendToButton_Click(object sender, RoutedEventArgs e)
    {
        bool enable = !WindowsIntegration.IsSendToRegistered;
        string? error;
        bool ok = enable ? WindowsIntegration.TryRegisterSendTo(out error) : WindowsIntegration.TryUnregisterSendTo(out error);
        if (ok)
        {
            AppendEvent(enable ? "[ OK ] SEND TO menu registered" : "[ OK ] SEND TO menu removed");
        }
        else
        {
            AppendEvent("[ FAIL ] SEND TO " + (enable ? "register" : "remove") + ": " + error);
            SettingsStatusText.Text = "[ FAIL ] 「送る」を変更できませんでした: " + error;
        }

        UpdateSettingsIntegrationButtons();
    }

    private async Task LoadSettingsIntegrationAsync(int generation)
    {
        (bool startup, bool sendTo) = await Task.Run(() =>
            (WindowsIntegration.IsStartupRegistered, WindowsIntegration.IsSendToRegistered)).ConfigureAwait(true);
        if (generation != _settingsGeneration || SettingsOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        ApplySettingsIntegrationButtons(startup, sendTo);
    }

    private void UpdateSettingsIntegrationButtons()
    {
        ApplySettingsIntegrationButtons(WindowsIntegration.IsStartupRegistered, WindowsIntegration.IsSendToRegistered);
    }

    private void ApplySettingsIntegrationButtons(bool startup, bool sendTo)
    {
        SettingsStartupButton.Content = startup ? "● 起動時に起動: ON" : "○ 起動時に起動: OFF";
        SetSettingsChoice(SettingsStartupButton, startup);
        SettingsSendToButton.Content = sendTo ? "● 「送る」: 登録済み" : "○ 「送る」: 未登録";
        SetSettingsChoice(SettingsSendToButton, sendTo);
    }

    private bool _settingsSaving;

    /// <summary>
    /// [ 保存 ]: カメラ / ジェスチャー感度 / 保存先を settings.json へ書き戻し、保存先は即座に、
    /// カメラと感度はビジョン エンジンの再起動で反映する。書き込めなければ何も変えない。
    /// </summary>
    private async void SettingsSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsSaving)
        {
            return;
        }

        _settingsSaving = true;
        SettingsSaveButton.IsEnabled = false;
        try
        {
        GesturePreset preset = s_gesturePresets[_settingsSensitivity];
        VisionSettings vision = _settings.Vision;
        GestureSettings gesture = _settings.Gesture;
        bool oldVisionEnabled = vision.Enabled;
        bool visionEnabledChanged = oldVisionEnabled != _settingsVisionEnabled;
        bool visionChanged = vision.CameraIndex != _settingsCameraIndex ||
                             DetectSensitivity(gesture) != _settingsSensitivity ||
                             Math.Abs(gesture.PinchThreshold - preset.Pinch) > 1e-9;

        int oldCamera = vision.CameraIndex;
        var oldGesture = new GesturePreset(
            gesture.PinchThreshold, gesture.PinchReleaseThreshold, gesture.MiddlePinchThreshold, gesture.MiddlePinchReleaseThreshold,
            gesture.FistFingerCurlThreshold, gesture.PushScaleRatioThreshold, gesture.SwipeVelocityThreshold);
        string oldSaveDirectory = _settings.Receive.SaveDirectory;
        ReceiveSettings receive = _settings.Receive;
        string oldPhotoMode = receive.PhotoSaveDirectoryMode;
        string oldPhotoSubFolder = receive.PhotoSubFolder;
        string oldPhotoCustom = receive.PhotoCustomDirectory;
        bool oldPhotoByPeer = receive.AutoSortByPeer;
        NetworkSettings network = _settings.Network;
        bool oldWifiDirectEnabled = network.WifiDirectEnabled;
        long oldMinFileBytes = network.WifiDirectMinFileBytes;
        double oldIdleTeardown = network.WifiDirectIdleTeardownSeconds;
        string oldSpeedMode = network.TransferSpeedMode;
        bool oldAllowLanPath = network.AllowLanPath;
        bool oldAlternateHudKeys = _settings.Hook.AlternateHudKeysEnabled;
        bool oldBroadcastMode = network.BroadcastModeEnabled;
        bool oldTransferBoost = network.TransferBoostEnabled;
        bool oldPowerOverlayBoost = network.PowerOverlayBoostEnabled;
        bool oldWlanSuspend = network.WifiDirectAutoSuspendWlanEnabled;
        bool oldClipboardShare = _settings.Clipboard.Enabled;
        bool oldClipboardQuickShare = _settings.Clipboard.QuickShareEnabled;
        bool oldClipboardQuickRangeNearby = _settings.Clipboard.QuickShareAcceptNearby;
        bool oldClipboardQuickAutoApply = _settings.Clipboard.QuickShareAutoApply;
        bool oldClipboardCopyFeedback = _settings.Clipboard.CopyFeedbackEnabled;
        bool oldSharedBoxEnabled = _settings.SharedBox.Enabled;
        string oldSharedBoxFolder = _settings.SharedBox.FolderPath;
        string oldSharedBoxPassphrase = _settings.SharedBox.Passphrase;
        bool oldSharedBoxAutoDelete = _settings.SharedBox.DeleteAfterReceive;
        bool oldHandoffAutoOpen = _settings.Handoff.AutoOpenTrustedUrls;
        bool oldEdgeWarpEnabled = _settings.EdgeWarp.Enabled;
        string oldEdgeWarpEdge = _settings.EdgeWarp.Edge;
        bool oldHistoryEnabled = _settings.History.Enabled;
        string oldToggleHotkey = _settings.Ui.ToggleHotkey;

        if (AppEdition.IsGestureEdition)
        {
            vision.Enabled = _settingsVisionEnabled;
            vision.CameraIndex = _settingsCameraIndex;
            ApplyGesturePreset(gesture, preset);
        }
        _settings.Receive.SaveDirectory = _settingsSaveDirectory;
        receive.PhotoSaveDirectoryMode = AppPaths.NormalizePhotoMode(_settingsPhotoMode);
        receive.PhotoSubFolder = _settingsPhotoSubFolder.Trim();
        receive.PhotoCustomDirectory = _settingsPhotoCustomDirectory.Trim();
        receive.AutoSortByPeer = _settingsPhotoByPeer;
        ApplyRouteMode(network, _settingsRouteMode);
        network.AllowLanPath = _settingsAllowLanPath;
        _settings.Hook.AlternateHudKeysEnabled = _settingsAlternateHudKeys;
        network.BroadcastModeEnabled = _settingsBroadcastMode;
        // 転送ブーストは P2P エンジンが転送を始めるたびにこの値を読むため、保存した時点で次の転送から反映される。
        network.TransferBoostEnabled = _settingsTransferBoost;
        network.PowerOverlayBoostEnabled = _settingsPowerOverlayBoost;
        network.WifiDirectAutoSuspendWlanEnabled = _settingsWlanSuspend;
        _settings.Clipboard.Enabled = _settingsClipboardShare;
        _settings.Clipboard.QuickShareEnabled = _settingsClipboardQuickShare;
        _settings.Clipboard.QuickShareAcceptNearby = _settingsClipboardQuickRangeNearby;
        _settings.Clipboard.QuickShareAutoApply = _settingsClipboardQuickAutoApply;
        _settings.Clipboard.CopyFeedbackEnabled = _settingsClipboardCopyFeedback;
        _settings.SharedBox.Enabled = _settingsSharedBoxEnabled;
        _settings.SharedBox.FolderPath = _settingsSharedBoxFolder.Trim();
        _settings.SharedBox.Passphrase = SettingsSharedBoxPassphraseBox.Password ?? "";
        _settings.SharedBox.DeleteAfterReceive = _settingsSharedBoxAutoDelete;
        _settings.Handoff.AutoOpenTrustedUrls = _settingsHandoffAutoOpen;
        _settings.EdgeWarp.Enabled = _settingsEdgeWarpSide != EdgeWarpSide.None;
        if (_settingsEdgeWarpSide != EdgeWarpSide.None)
        {
            _settings.EdgeWarp.Edge = _settingsEdgeWarpSide.ToString();
        }

        _settings.History.Enabled = _settingsHistoryEnabled;
        _settings.Ui.ToggleHotkey = _settingsToggleHotkey;
        (bool saved, string? error) = await _settings.SaveAsync(AppPaths.SettingsPath).ConfigureAwait(true);
        if (!saved)
        {
            // 書き込めなかった: 実行中の値も元に戻す (画面と settings.json を食い違わせない)。
            vision.Enabled = oldVisionEnabled;
            vision.CameraIndex = oldCamera;
            ApplyGesturePreset(gesture, oldGesture);
            _settings.Receive.SaveDirectory = oldSaveDirectory;
            receive.PhotoSaveDirectoryMode = oldPhotoMode;
            receive.PhotoSubFolder = oldPhotoSubFolder;
            receive.PhotoCustomDirectory = oldPhotoCustom;
            receive.AutoSortByPeer = oldPhotoByPeer;
            network.WifiDirectEnabled = oldWifiDirectEnabled;
            network.WifiDirectMinFileBytes = oldMinFileBytes;
            network.WifiDirectIdleTeardownSeconds = oldIdleTeardown;
            network.TransferSpeedMode = oldSpeedMode;
            network.AllowLanPath = oldAllowLanPath;
            _settings.Hook.AlternateHudKeysEnabled = oldAlternateHudKeys;
            network.BroadcastModeEnabled = oldBroadcastMode;
            network.TransferBoostEnabled = oldTransferBoost;
            network.PowerOverlayBoostEnabled = oldPowerOverlayBoost;
            network.WifiDirectAutoSuspendWlanEnabled = oldWlanSuspend;
            _settings.Clipboard.Enabled = oldClipboardShare;
            _settings.Clipboard.QuickShareEnabled = oldClipboardQuickShare;
            _settings.Clipboard.QuickShareAcceptNearby = oldClipboardQuickRangeNearby;
            _settings.Clipboard.QuickShareAutoApply = oldClipboardQuickAutoApply;
            _settings.Clipboard.CopyFeedbackEnabled = oldClipboardCopyFeedback;
            _settings.SharedBox.Enabled = oldSharedBoxEnabled;
            _settings.SharedBox.FolderPath = oldSharedBoxFolder;
            _settings.SharedBox.Passphrase = oldSharedBoxPassphrase;
            _settings.SharedBox.DeleteAfterReceive = oldSharedBoxAutoDelete;
            _settings.Handoff.AutoOpenTrustedUrls = oldHandoffAutoOpen;
            _settings.EdgeWarp.Enabled = oldEdgeWarpEnabled;
            _settings.EdgeWarp.Edge = oldEdgeWarpEdge;
            _settings.History.Enabled = oldHistoryEnabled;
            _settings.Ui.ToggleHotkey = oldToggleHotkey;
            SettingsStatusText.Text = "[ FAIL ] settings.json に保存できませんでした: " + error;
            AppendEvent("[ FAIL ] SETTINGS not saved: " + error);
            return;
        }

        // 通信経路はその場で P2P エンジンへ反映する (接続中なら今の経路も新しいモードへ合わせる)。
        // 転送速度モード (安定 / 超高速ターボ) はエンジンが転送を始めるたびに読むため、次の転送から反映される。
        bool routeChanged = network.WifiDirectEnabled != oldWifiDirectEnabled ||
                            network.WifiDirectMinFileBytes != oldMinFileBytes ||
                            network.WifiDirectIdleTeardownSeconds != oldIdleTeardown ||
                            network.AllowLanPath != oldAllowLanPath ||
                            !string.Equals(network.TransferSpeedMode, oldSpeedMode, StringComparison.Ordinal);
        if (routeChanged)
        {
            _p2p.ApplyRouteSettings(network);
        }

        ApplyReceiveDirectorySetting();
        ApplyPhotoDirectorySetting();
        ApplySharedBoxSettings();
        _hookWatcher.AlternateHudKeysEnabled = _settingsAlternateHudKeys;
        string visionLogPrefix = AppEdition.IsGestureEdition
            ? "camera " + _settingsCameraIndex.ToString(CultureInfo.InvariantCulture) + ", sensitivity " + _settingsSensitivity + ", "
            : "";
        AppendEvent("[ OK ] SETTINGS saved (" + visionLogPrefix +
                    "route " + FormatRouteMode(DetectRouteMode(network)) +
                    ", lan " + (network.AllowLanPath ? "on" : "off") +
                    ", alternate HUD keys " + (_settingsAlternateHudKeys ? "on" : "off") +
                    ", broadcast " + (_settingsBroadcastMode ? "on" : "off") +
                    ", transfer boost " + (_settingsTransferBoost ? "on" : "off") +
                    ", power overlay boost " + (_settingsPowerOverlayBoost ? "on" : "off") +
                    ", wlan suspend " + (_settingsWlanSuspend ? "on" : "off") +
                    ", clipboard share " + (_settingsClipboardShare ? "on" : "off") +
                    ", UI hotkey " + (_settingsToggleHotkey.Length == 0 ? "off" : _settingsToggleHotkey) + ")");
        // クリップボード共有・簡易共有は再起動なしで反映する。
        if (_settingsClipboardShare != oldClipboardShare ||
            _settingsClipboardQuickShare != oldClipboardQuickShare ||
            _settingsClipboardCopyFeedback != oldClipboardCopyFeedback)
        {
            ApplyClipboardShareSettingsRuntime();
        }
        // ブロードキャスト送信モードは再起動なしで反映する (自動リンクの停止 / 再開と PEERS の行の表示)。
        ApplyBroadcastMode(_settingsBroadcastMode);
        // エッジ・ワープ送信は再起動なしでフックを切り替える。
        _edgeWarpHook?.Stop();
        UpdateEdgeWarpHookState();
        // アプリ呼び出しキーは変わった時だけ解放して登録し直す (他のアプリが使用中なら [ WARN ] を記録して続行)。
        if (!string.Equals((oldToggleHotkey ?? "").Trim(), _settingsToggleHotkey, StringComparison.OrdinalIgnoreCase))
        {
            InstallUiToggleHotkey();
        }
        if (routeChanged)
        {
            AppendEvent("[ INFO ] ROUTE mode changed to " + FormatRouteMode(DetectRouteMode(network)) + " (applied now; set the same mode on the peer PC)");
        }

        CloseSettings();
        if (AppEdition.IsGestureEdition)
        {
            if (visionEnabledChanged)
            {
                if (_settingsVisionEnabled)
                {
                    StatusBarText.Text = "[ WAIT ] Settings saved - starting the vision engine";
                    AppendEvent("[ OK ] VISION enabled from settings - starting Python engine");
                    _vision.Start();
                }
                else
                {
                    StatusBarText.Text = "[ WAIT ] Settings saved - stopping the vision engine";
                    AppendEvent("[ OK ] VISION disabled from settings - stopping Python engine");
                    try
                    {
                        await _vision.StopAsync("DISABLED");
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }
            }
            else if (_settingsVisionEnabled && visionChanged)
            {
                StatusBarText.Text = "[ WAIT ] Settings saved - restarting the vision engine";
                try
                {
                    await _vision.RestartAsync("SETTINGS");
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }

        StatusBarText.Text = routeChanged
            ? "[ OK ] Settings saved  -  route mode " + FormatRouteMode(DetectRouteMode(network)) + " applied (set the same mode on the peer PC)"
            : "[ OK ] Settings saved  -  received files -> " + _p2p.ReceivedDirectory;
        }
        finally
        {
            _settingsSaving = false;
            SettingsSaveButton.IsEnabled = true;
        }
    }

    private static void ApplyGesturePreset(GestureSettings gesture, GesturePreset preset)
    {
        gesture.PinchThreshold = preset.Pinch;
        gesture.PinchReleaseThreshold = preset.PinchRelease;
        gesture.MiddlePinchThreshold = preset.MiddlePinch;
        gesture.MiddlePinchReleaseThreshold = preset.MiddlePinchRelease;
        gesture.FistFingerCurlThreshold = preset.FistCurl;
        gesture.PushScaleRatioThreshold = preset.PushScaleRatio;
        gesture.SwipeVelocityThreshold = preset.SwipeVelocity;
    }
}
