using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace _1210M14R10;

/// <summary>
/// 2026-11-08 UI 刷新 (UI_REDESIGN_FOR_CLAUDE.md): 画面全体のアクセント色の連動、設定画面の「外観・カラーテーマ」と
/// 「オーブの色変化・連動エフェクト」、右カラムの通信の診断カード。
/// - 画面全体の色の連動 (ui.sync_ui_with_orb_color): App.xaml のアクセント系のキー (BrushAccent / BrushAccentBright / BrushAccentDim /
///   BrushFrame / BrushEdgeGlow / BrushChoiceSelected) と同じキーで、CapsuleThemePalette の Frozen ブラシをウィンドウのリソースへ差し込む。
///   XAML 側は DynamicResource で参照しているため、差し替えるだけで Full / ThreeRingHud / 設定画面の枠線・見出し・選択中のボタンが変わる。
///   OFF の時は差し込んだキーを外し、App.xaml の標準のライムへ戻す。ThreeRingHud のリングは RingGaugeHost.SetAccent で Pen 一式を差し替える。
///   色は常に利用者が選んだカラーテーマ (CapsuleTheme) で、変わった時だけ差し替える (参照の比較だけで、割り当てはしない。周期処理なし)。
///   2026-11-10: 接続中のライム / 装填中のシアン / 低バッテリーの赤色巨星で画面全体の枠線・見出し・リングを塗り替えない
///   (接続や装填の合図はオーブの外周リング・カプセルの液面・接続チップ / ボタンの表示など局所に留める)。
///   PC 負荷オーラはオーブのコロナだけの演出のため、画面全体の色には混ぜない。
/// - 外観の設定は押した時点で反映して settings.json へ保存する (右クリック メニューと同じ SaveUiPreference)。
/// - 通信の診断カードは、ファイアウォールでの受信ブロック / Wi-Fi Direct への切り替え失敗の通知が来た時だけ出す (閉じるまで残す)。
/// </summary>
public partial class MainWindow
{
    private static readonly string[] s_uiAccentKeys =
    {
        "BrushAccent",
        "BrushAccentBright",
        "BrushAccentDim",
        "BrushFrame",
        "BrushEdgeGlow",
        "BrushChoiceSelected",
    };

    // 今ウィンドウのリソースへ差し込んでいるパレット (null = 差し込んでいない = 標準のライム) と、Full 画面に掛けている UI テーマ。
    private CapsuleThemePalette? _appliedUiPalette;
    private CapsuleTheme _appliedCapsuleTheme = CapsuleTheme.XenonPlasma;
    private string _appliedUiTheme = UiThemes.Dark;
    private bool _appliedGoogleAurora;

    /// <summary>
    /// 画面全体のアクセントと UI テーマを今の状態に合わせる (オーブ / カプセルの見た目を更新する時と、外観の設定を変えた時に呼ぶ)。
    /// 色もテーマも前回と同じなら何もしない。
    /// - ウィンドウのリソース: アクセント (暗い表示用。3連リング / カプセル / Full のダーク / ミュートスレート)。
    /// - FullRoot のリソース: UI テーマの下地 (ライト / ミュートスレート) と、ライトの時だけ白の上で読める暗めのアクセント。
    /// </summary>
    private void ApplyUiAccent()
    {
        CapsuleThemePalette? palette = _settings.Ui.SyncUiWithOrbColor ? UiAccentPaletteFor(_capsuleTheme) : null;
        string theme = UiThemes.Normalize(_settings.Ui.UiTheme);
        bool googleAurora = _settings.Ui.GoogleAuroraBackground;
        if (ReferenceEquals(palette, _appliedUiPalette) &&
            _capsuleTheme == _appliedCapsuleTheme &&
            string.Equals(theme, _appliedUiTheme, StringComparison.Ordinal) &&
            googleAurora == _appliedGoogleAurora)
        {
            return;
        }

        _appliedUiPalette = palette;
        _appliedCapsuleTheme = _capsuleTheme;
        _appliedUiTheme = theme;
        _appliedGoogleAurora = googleAurora;
        if (palette == null)
        {
            for (int i = 0; i < s_uiAccentKeys.Length; i++)
            {
                Resources.Remove(s_uiAccentKeys[i]);
            }

            RingHost.SetAccent(RingAccentPens.Default);
        }
        else
        {
            Resources["BrushAccent"] = palette.Accent;
            Resources["BrushAccentBright"] = palette.AccentSoft;
            Resources["BrushAccentDim"] = palette.AccentDim;
            Resources["BrushFrame"] = palette.FrameEdge;
            Resources["BrushEdgeGlow"] = palette.CardEdge;
            Resources["BrushChoiceSelected"] = palette.SurfaceTint;
            RingHost.SetAccent(palette.RingPens);
        }

        // 3連リング HUD とミニカプセルのテーマ連動グラデーション・グラスピルは選択中のカラーテーマへ常に同期する。
        CapsuleThemePalette compactPalette = UiAccentPaletteFor(_capsuleTheme);
        Resources["BrushHudBackground"] = compactPalette.HudBackground;
        Resources["BrushHudFooterBackground"] = compactPalette.HudFooterBackground;
        Resources["BrushHudFooterBorder"] = compactPalette.HudFooterBorder;
        Resources["BrushHudButtonBg"] = compactPalette.HudButtonBackground;
        Resources["BrushHudButtonHoverBg"] = compactPalette.HudButtonHoverBackground;
        Resources["BrushHudButtonBorder"] = compactPalette.HudButtonBorder;
        Resources["BrushCapsuleChipSurface"] = compactPalette.CapsuleChipSurface;
        Resources["BrushCapsuleChipSurfaceHover"] = compactPalette.CapsuleChipSurfaceHover;
        Resources["BrushCapsuleChipSurfacePress"] = compactPalette.CapsuleChipSurfacePress;
        Resources["BrushCapsuleChipLine"] = compactPalette.CapsuleChipLine;
        Resources["BrushCapsuleChipLineHover"] = compactPalette.CapsuleChipLineHover;

        ApplyFullRootTheme(theme, palette);
    }

    /// <summary>
    /// Full 画面 (FullRoot) の下地を UI テーマに合わせる。ダークは差し込まない (App.xaml のまま)。
    /// ライトは白の上で読めるアクセント (連動 OFF の時は標準のライムの暗め) も差し込む。ブラシはすべて Freeze 済み。
    /// </summary>
    private void ApplyFullRootTheme(string theme, CapsuleThemePalette? palette)
    {
        ResourceDictionary resources = FullRoot.Resources;
        for (int i = 0; i < UiThemeBrushes.BaseKeys.Length; i++)
        {
            resources.Remove(UiThemeBrushes.BaseKeys[i]);
        }

        for (int i = 0; i < s_uiAccentKeys.Length; i++)
        {
            resources.Remove(s_uiAccentKeys[i]);
        }

        if (UiThemeBrushes.Get(theme) is { } brushes)
        {
            foreach (var pair in brushes)
            {
                resources[pair.Key] = pair.Value;
            }
        }

        if (theme == UiThemes.Light)
        {
            CapsuleThemePalette light = palette ?? CapsuleThemePalette.Get(CapsuleTheme.LimeNeon);
            resources["BrushAccent"] = light.LightAccent;
            resources["BrushAccentBright"] = light.LightAccentInk;
            resources["BrushAccentDim"] = light.LightAccentDim;
            resources["BrushFrame"] = light.LightFrameEdge;
            resources["BrushEdgeGlow"] = light.LightCardEdge;
            resources["BrushChoiceSelected"] = light.LightSurfaceTint;
        }

        Color gradientAccent = (palette ?? CapsuleThemePalette.Get(CapsuleTheme.LimeNeon)).Accent.Color;
        bool isColorless = _capsuleTheme == CapsuleTheme.ColorlessGlass;
        Brush fullBackground = isColorless
            ? CreateColorlessFullBackground(theme)
            : _settings.Ui.GoogleAuroraBackground || _capsuleTheme == CapsuleTheme.GoogleAurora
                ? UiThemeBrushes.GetGoogleAuroraBackground(theme)
                : _capsuleTheme == CapsuleTheme.GeminiAurora
                    ? UiThemeBrushes.GetGeminiAuroraBackground(theme)
                    : UiThemeBrushes.GetFullBackgroundGradient(theme, gradientAccent);
        resources["BrushFullBackground"] = fullBackground;
        if (isColorless)
        {
            // キュラソー (クリアグラス): DWM Acrylic のすりガラスぼかしが美しく透けるグラスモーフィズム調のカード・パネル。
            bool isLight = theme == UiThemes.Light;
            var surface = new SolidColorBrush(isLight ? Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x42, 0x0D, 0x12, 0x1C));
            surface.Freeze();
            var bg = new SolidColorBrush(isLight ? Color.FromArgb(0x3C, 0xF8, 0xFA, 0xFC) : Color.FromArgb(0x30, 0x08, 0x0B, 0x12));
            bg.Freeze();
            resources["BrushSurface"] = surface;
            resources["BrushBackground"] = bg;
        }
        else
        {
            resources["BrushSurface"] = UiThemeBrushes.GetFullCardSurface(theme);
        }

        // キュラソー (クリアグラス) 時はカプセル外枠の不透明ベースを外し、ウィンドウ自体を DWM Acrylic グラスモーフィズムにする。
        if (CapsuleBorder != null)
        {
            Brush outerBase = isColorless
                ? Brushes.Transparent
                : (TryFindResource("BrushCapsuleOuterBase") as Brush ?? Brushes.Transparent);
            CapsuleBorder.Background = outerBase;
            CapsuleBorder.BorderBrush = outerBase;
        }

        ApplyColorlessWindowTransparency(isColorless, theme);
    }

    /// <summary>
    /// キュラソー (クリアグラス) テーマ時に、AllowsTransparency="False" (GPU 合成維持) のまま DWM ガラスシート拡張 +
    /// Windows 11 Acrylic (DWMSBT_TRANSIENTWINDOW) で背景がぼやけて透けるグラスモーフィズムを有効にする。
    /// </summary>
    private void ApplyColorlessWindowTransparency(bool enable, string uiTheme)
    {
        if (enable)
        {
            Background = Brushes.Transparent;
        }
        else
        {
            SetResourceReference(BackgroundProperty, "BrushBackground");
        }

        System.Windows.Shell.WindowChrome? chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (chrome != null)
        {
            chrome.GlassFrameThickness = enable ? new Thickness(-1) : new Thickness(0);
        }

        var source = System.Windows.Interop.HwndSource.FromVisual(this) as System.Windows.Interop.HwndSource;
        if (source == null || source.Handle == IntPtr.Zero)
        {
            return;
        }

        if (source.CompositionTarget != null)
        {
            source.CompositionTarget.BackgroundColor = enable ? Colors.Transparent : Color.FromRgb(0x12, 0x15, 0x19);
        }

        var margins = enable
            ? new NativeMethods.DWM_MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 }
            : new NativeMethods.DWM_MARGINS { Left = 0, Right = 0, Top = 0, Bottom = 0 };
        NativeMethods.DwmExtendFrameIntoClientArea(source.Handle, ref margins);

        // Windows 11 DWM Acrylic (すりガラスぼかし) とダークモード連動。Windows 10 では無害に無視される。
        // DWMSBT_TRANSIENTWINDOW は SetWindowRgn を無視して矩形のすりガラスを描画するため、
        // 矩形ウィンドウの Full モード時のみ有効にし、MiniCapsule / FloatingOrb 等では DWMSBT_NONE にする。
        int darkMode = uiTheme == UiThemes.Light ? 0 : 1;
        NativeMethods.DwmSetWindowAttribute(source.Handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        bool useSystemBackdrop = enable && _uiMode == UiMode.Full;
        int backdrop = useSystemBackdrop ? NativeMethods.DWMSBT_TRANSIENTWINDOW : NativeMethods.DWMSBT_NONE;
        NativeMethods.DwmSetWindowAttribute(source.Handle, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
    }

    private static Brush CreateColorlessFullBackground(string uiTheme)
    {
        bool isLight = uiTheme == UiThemes.Light;
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(isLight ? Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x2A, 0x0A, 0x0E, 0x16), 0.0),
                new GradientStop(isLight ? Color.FromArgb(0x20, 0xE2, 0xE8, 0xF0) : Color.FromArgb(0x1E, 0x06, 0x09, 0x10), 0.55),
                new GradientStop(isLight ? Color.FromArgb(0x34, 0xF1, 0xF5, 0xF9) : Color.FromArgb(0x2E, 0x0D, 0x13, 0x20), 1.0),
            },
            new Point(0.15, 0.0),
            new Point(0.85, 1.0));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// 画面全体 (Full / ThreeRingHud / 設定画面の枠線・見出し・選択中のボタン・リング) のアクセントの色の組。
    /// 接続状態 (未接続 / 要求中 / 接続済み / 切断)、装填、バッテリー低下、相手からの受信に関係なく、利用者が選んだテーマの色を返す
    /// (状態のシグナル色 LinkedSignal / LoadedSignal / RedGiantSignal は返さない。それらはオーブとカプセルの局所の表示だけに使う)。
    /// </summary>
    internal static CapsuleThemePalette UiAccentPaletteFor(CapsuleTheme theme) => CapsuleThemePalette.Get(theme);

    // ==================================================================
    // 設定画面: 外観・カラーテーマ / オーブの色変化・連動エフェクト (押した時点で反映・保存)
    // ==================================================================

    /// <summary>設定画面を開いた時: テーマのボタンを (初回だけ) 作り、すべての選択状態を今の設定に合わせる。</summary>
    private void UpdateSettingsAppearanceSection()
    {
        BuildSettingsThemeButtons();
        UpdateSettingsThemeButtons();
        SetToggleChoice(SettingsSyncUiOn, SettingsSyncUiOff, _settings.Ui.SyncUiWithOrbColor);
        SetToggleChoice(SettingsGoogleAuroraOn, SettingsGoogleAuroraOff, _settings.Ui.GoogleAuroraBackground);
        SetToggleChoice(SettingsZipLoadingOn, SettingsZipLoadingOff, _settings.Ui.ZipExtractLoadingEnabled);
        string uiTheme = UiThemes.Normalize(_settings.Ui.UiTheme);
        SetThemeChoice(SettingsUiThemeDark, "ダーク", uiTheme == UiThemes.Dark);
        SetThemeChoice(SettingsUiThemeLight, "ライト", uiTheme == UiThemes.Light);
        SetThemeChoice(SettingsUiThemeSlate, "ミュートスレート", uiTheme == UiThemes.MutedSlate);
        string detailLang = DetailDisplayLanguages.Normalize(_settings.Ui.DetailDisplayLanguage);
        SetThemeChoice(SettingsDetailLangJa, "日本語", detailLang == DetailDisplayLanguages.Japanese);
        SetThemeChoice(SettingsDetailLangHybrid, "ハイブリッド (日英)", detailLang == DetailDisplayLanguages.Hybrid);
        SetThemeChoice(SettingsDetailLangEn, "英語 (詳細)", detailLang == DetailDisplayLanguages.English);
        SetToggleChoice(SettingsOrbStateOn, SettingsOrbStateOff, _settings.Ui.OrbStateColorSync);
        SetToggleChoice(SettingsVitalsOn, SettingsVitalsOff, _settings.Ui.OrbVitals);
        SetToggleChoice(SettingsAuraOn, SettingsAuraOff, _settings.Ui.CpuAmbientAura);
        SetToggleChoice(SettingsMagnetOn, SettingsMagnetOff, _settings.Ui.OrbEdgeMagnet);
        string orbSize = OrbSizePresets.Normalize(_settings.Ui.OrbSizePreset);
        SetThemeChoice(SettingsOrbSizeSmall, "小 (44px)", orbSize == OrbSizePresets.Small);
        SetThemeChoice(SettingsOrbSizeMedium, "中 (56px・既定)", orbSize == OrbSizePresets.Medium);
        SetThemeChoice(SettingsOrbSizeLarge, "大 (72px)", orbSize == OrbSizePresets.Large);
        bool orbIdle = UiIdleForms.IsOrb(_settings.Ui.IdleForm);
        SettingsIdleOrb.Content = (orbIdle ? "● " : "○ ") + "フローティングオーブを残す";
        SetSettingsChoice(SettingsIdleOrb, orbIdle);
        SettingsIdleEdge.Content = (orbIdle ? "○ " : "● ") + "画面端に完全に隠す";
        SetSettingsChoice(SettingsIdleEdge, !orbIdle);
        if (AppEdition.IsGestureEdition)
        {
            string gestureView = GestureFullViewModes.Normalize(_settings.Ui.GestureFullViewMode);
            SetThemeChoice(SettingsGestureFullViewRadar, "ハンドレーダー (ジェスチャー UI)", gestureView == GestureFullViewModes.Radar);
            SetThemeChoice(SettingsGestureFullViewWorkspace, "ワークスペース (標準版 UI)", gestureView == GestureFullViewModes.Workspace);
        }

        UiSettings ui = _settings.Ui;
        SetThemeChoice(SettingsTbShelf, "棚 (Shelf)", ui.ShowTitleBarShelf);
        SetThemeChoice(SettingsTbHistory, "履歴", ui.ShowTitleBarHistory);
        SetThemeChoice(SettingsTbHelp, "使い方", ui.ShowTitleBarHelp);
        SetThemeChoice(SettingsTbHud, AppEdition.IsGestureEdition ? "3連リング" : "リングHUD", ui.ShowTitleBarHud);
        SetThemeChoice(SettingsTbOrb, "オーブ", ui.ShowTitleBarOrb);
        SetThemeChoice(SettingsTbMaximize, "最大化", ui.ShowTitleBarMaximize);
    }

    /// <summary>タイトルバー右上の各ボタン (棚・履歴・使い方・リングHUD・オーブ・最大化) の個別表示状態を反映する。</summary>
    private void ApplyTitleBarButtonsVisibility()
    {
        UiSettings ui = _settings.Ui;
        TitleBarShelfButton.Visibility = ui.ShowTitleBarShelf ? Visibility.Visible : Visibility.Collapsed;
        TitleBarHistoryButton.Visibility = ui.ShowTitleBarHistory ? Visibility.Visible : Visibility.Collapsed;
        TitleBarHelpButton.Visibility = ui.ShowTitleBarHelp ? Visibility.Visible : Visibility.Collapsed;
        ToHudTitleButton.Visibility = ui.ShowTitleBarHud ? Visibility.Visible : Visibility.Collapsed;
        TitleBarOrbButton.Visibility = ui.ShowTitleBarOrb ? Visibility.Visible : Visibility.Collapsed;
        MaximizeButton.Visibility = ui.ShowTitleBarMaximize ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleTitleBarButton(string key)
    {
        UiSettings ui = _settings.Ui;
        switch (key)
        {
            case "shelf":
                ui.ShowTitleBarShelf = !ui.ShowTitleBarShelf;
                ApplyTitleBarButtonsVisibility();
                SaveUiPreference("titlebar shelf " + ui.ShowTitleBarShelf, () => { ui.ShowTitleBarShelf = !ui.ShowTitleBarShelf; ApplyTitleBarButtonsVisibility(); });
                break;
            case "history":
                ui.ShowTitleBarHistory = !ui.ShowTitleBarHistory;
                ApplyTitleBarButtonsVisibility();
                SaveUiPreference("titlebar history " + ui.ShowTitleBarHistory, () => { ui.ShowTitleBarHistory = !ui.ShowTitleBarHistory; ApplyTitleBarButtonsVisibility(); });
                break;
            case "help":
                ui.ShowTitleBarHelp = !ui.ShowTitleBarHelp;
                ApplyTitleBarButtonsVisibility();
                SaveUiPreference("titlebar help " + ui.ShowTitleBarHelp, () => { ui.ShowTitleBarHelp = !ui.ShowTitleBarHelp; ApplyTitleBarButtonsVisibility(); });
                break;
            case "hud":
                ui.ShowTitleBarHud = !ui.ShowTitleBarHud;
                ApplyTitleBarButtonsVisibility();
                SaveUiPreference("titlebar hud " + ui.ShowTitleBarHud, () => { ui.ShowTitleBarHud = !ui.ShowTitleBarHud; ApplyTitleBarButtonsVisibility(); });
                break;
            case "orb":
                ui.ShowTitleBarOrb = !ui.ShowTitleBarOrb;
                ApplyTitleBarButtonsVisibility();
                SaveUiPreference("titlebar orb " + ui.ShowTitleBarOrb, () => { ui.ShowTitleBarOrb = !ui.ShowTitleBarOrb; ApplyTitleBarButtonsVisibility(); });
                break;
            case "maximize":
                ui.ShowTitleBarMaximize = !ui.ShowTitleBarMaximize;
                ApplyTitleBarButtonsVisibility();
                SaveUiPreference("titlebar maximize " + ui.ShowTitleBarMaximize, () => { ui.ShowTitleBarMaximize = !ui.ShowTitleBarMaximize; ApplyTitleBarButtonsVisibility(); });
                break;
        }
    }

    private static void SetThemeChoice(Button button, string name, bool selected)
    {
        button.Content = (selected ? "● " : "○ ") + name;
        SetSettingsChoice(button, selected);
    }

    /// <summary>ON / OFF の 2 つのボタンの表記 (● / ○) と強調を合わせる。</summary>
    private static void SetToggleChoice(Button on, Button off, bool enabled)
    {
        on.Content = enabled ? "● ON" : "○ ON";
        SetSettingsChoice(on, enabled);
        off.Content = enabled ? "○ OFF" : "● OFF";
        SetSettingsChoice(off, !enabled);
    }

    /// <summary>10 色のテーマのボタン (色の丸 + 名前) を、設定画面を最初に開いた時に 1 回だけ作る。</summary>
    private void BuildSettingsThemeButtons()
    {
        if (SettingsThemePanel.Children.Count > 0)
        {
            return;
        }

        var style = (Style)FindResource("ThemeSwatchButton");
        for (int i = 0; i < s_menuThemes.Length; i++)
        {
            CapsuleTheme theme = s_menuThemes[i];
            CapsuleThemePalette palette = CapsuleThemePalette.Get(theme);
            Brush swatchFill = theme switch
            {
                CapsuleTheme.GoogleAurora => CreateSwatchGradient(
                    Color.FromRgb(0x42, 0x85, 0xF4),
                    Color.FromRgb(0xEA, 0x43, 0x35),
                    Color.FromRgb(0xFB, 0xBC, 0x05),
                    Color.FromRgb(0x34, 0xA8, 0x53)),
                CapsuleTheme.GeminiAurora => CreateSwatchGradient(
                    Color.FromRgb(0x42, 0x85, 0xF4),
                    Color.FromRgb(0x9B, 0x72, 0xCB),
                    Color.FromRgb(0xD9, 0x65, 0x70),
                    Color.FromRgb(0x38, 0xBD, 0xF8)),
                CapsuleTheme.ColorlessGlass => CreateSwatchGradient(
                    Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x48, 0xE0, 0xF2, 0xFE),
                    Color.FromArgb(0x30, 0x1E, 0x29, 0x3B),
                    Color.FromArgb(0xB8, 0xF3, 0xE8, 0xFF)),
                _ => palette.Accent,
            };
            var swatch = new System.Windows.Shapes.Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = swatchFill,
                Stroke = palette.EdgeIdle,
                StrokeThickness = 1,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            // 色見本のボタンでは括弧の補足 (「(デフォルト)」等) を省いて短く出す (全文は ToolTip)。
            string name = palette.DisplayName;
            int paren = name.IndexOf(" (", StringComparison.Ordinal);
            var label = new TextBlock
            {
                Text = paren > 0 ? name[..paren] : name,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(swatch);
            content.Children.Add(label);
            var button = new Button
            {
                Style = style,
                Content = content,
                Tag = theme,
                ToolTip = palette.DisplayName + " (ui.capsule_theme = " + theme.ToString() + ")",
            };
            button.Click += SettingsThemeButton_Click;
            SettingsThemePanel.Children.Add(button);
        }
    }

    private static Brush CreateSwatchGradient(Color c0, Color c1, Color c2, Color c3)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop(c0, 0.0));
        brush.GradientStops.Add(new GradientStop(c1, 0.35));
        brush.GradientStops.Add(new GradientStop(c2, 0.70));
        brush.GradientStops.Add(new GradientStop(c3, 1.0));
        brush.Freeze();
        return brush;
    }

    /// <summary>テーマのボタンの選択状態 (選択中だけアクセント枠と塗り)。</summary>
    private void UpdateSettingsThemeButtons()
    {
        for (int i = 0; i < SettingsThemePanel.Children.Count; i++)
        {
            if (SettingsThemePanel.Children[i] is Button { Tag: CapsuleTheme theme } button)
            {
                SetSettingsChoice(button, theme == _capsuleTheme);
            }
        }
    }

    private void SettingsThemeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CapsuleTheme theme })
        {
            return;
        }

        // カプセル / オーブ / 画面全体へその場で反映し、ui.capsule_theme に保存する (ApplyCapsuleTheme -> UpdateOrbVisuals -> ApplyUiAccent)。
        ApplyCapsuleTheme(theme, save: true);
        ApplyUiAccent();
        UpdateSettingsThemeButtons();
        SettingsStatusText.Text = "[ OK ] カラーテーマ: " + CapsuleThemePalette.Get(theme).DisplayName;
    }

    /// <summary>外観 / オーブの色変化の切り替え (Tag = "項目:値")。押した時点で反映して保存する。</summary>
    private void SettingsAppearanceToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        int colon = tag.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return;
        }

        string item = tag[..colon];
        string value = tag[(colon + 1)..];
        bool on = value == "on";
        UiSettings ui = _settings.Ui;
        switch (item)
        {
            case "sync":
                if (ui.SyncUiWithOrbColor != on)
                {
                    ui.SyncUiWithOrbColor = on;
                    SaveUiPreference("sync ui with orb color " + value, () => ui.SyncUiWithOrbColor = !on);
                }

                break;
            case "googleaurora":
                if (ui.GoogleAuroraBackground != on)
                {
                    ui.GoogleAuroraBackground = on;
                    SaveUiPreference("google aurora background " + value, () =>
                    {
                        ui.GoogleAuroraBackground = !on;
                        ApplyUiAccent();
                        UpdateSettingsAppearanceSection();
                    });
                }

                break;
            case "ziploading":
                if (ui.ZipExtractLoadingEnabled != on)
                {
                    ui.ZipExtractLoadingEnabled = on;
                    SaveUiPreference("zip extract loading " + value, () =>
                    {
                        ui.ZipExtractLoadingEnabled = !on;
                        UpdateSettingsAppearanceSection();
                    });
                }

                break;
            case "state":
                if (ui.OrbStateColorSync != on)
                {
                    ui.OrbStateColorSync = on;
                    SaveUiPreference("orb state color sync " + value, () => ui.OrbStateColorSync = !on);
                }

                break;
            case "vitals":
                if (ui.OrbVitals != on)
                {
                    ToggleOrbVitals();
                }

                break;
            case "aura":
                if (ui.CpuAmbientAura != on)
                {
                    ToggleCpuAura();
                }

                break;
            case "magnet":
                if (ui.OrbEdgeMagnet != on)
                {
                    ui.OrbEdgeMagnet = on;
                    SaveUiPreference("orb edge magnet " + value, () => ui.OrbEdgeMagnet = !on);
                }

                break;
            case "idle":
                SetIdleForm(value == UiIdleForms.Orb ? UiIdleForms.Orb : UiIdleForms.Edge);
                break;
            case "orbsize":
                ApplyOrbSizePreset(value, save: true);
                break;
            case "gestureview":
                ApplyGestureFullViewMode(value, save: true);
                break;
            case "tb":
                ToggleTitleBarButton(value);
                break;
            case "uitheme":
                string next = UiThemes.Normalize(value);
                string previous = UiThemes.Normalize(ui.UiTheme);
                if (!string.Equals(previous, next, StringComparison.Ordinal))
                {
                    ui.UiTheme = next;
                    SaveUiPreference("ui theme " + next, () => ui.UiTheme = previous);
                }

                break;
            case "detaillang":
                string prevLang = DetailDisplayLanguages.Normalize(ui.DetailDisplayLanguage);
                string nextLang = DetailDisplayLanguages.Normalize(value);
                if (!string.Equals(prevLang, nextLang, StringComparison.Ordinal))
                {
                    ui.DetailDisplayLanguage = nextLang;
                    SaveUiPreference("detail display language " + nextLang, () =>
                    {
                        ui.DetailDisplayLanguage = prevLang;
                        RefreshDetailLanguageUi();
                        UpdateSettingsAppearanceSection();
                    });
                    RefreshDetailLanguageUi();
                    SettingsStatusText.Text = "[ OK ] 詳細・ログの表示言語: " + DetailDisplayLanguages.ToDisplayLabel(nextLang);
                }

                break;
            default:
                return;
        }

        // オーブ (表示中なら) と画面全体の色を新しい設定で描き直す (どちらも変化が無ければ描き直さない)。
        UpdateOrbVisuals();
        ApplyUiAccent();
        UpdateSettingsAppearanceSection();
    }

    // ==================================================================
    // 通信の診断カード (右カラム): ブロック理由 + 解決の操作
    // ==================================================================

    /// <summary>
    /// 通信がブロックされた理由と対処を、右カラムの角丸のカード (コーラルの枠) に出す。
    /// showFirewallButton = true なら「firewall_allow.bat の場所を開く」を出す (この PC で直せる時だけ)。
    /// </summary>
    private void ShowNetworkDiagnostic(string title, string reason, string action, bool showFirewallButton, bool showBluetoothButton)
    {
        DiagnosticTitleText.Text = title;
        DiagnosticReasonText.Text = reason;
        DiagnosticActionText.Text = action;
        DiagnosticFirewallFixButton.Visibility = showFirewallButton ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticFirewallButton.Visibility = showFirewallButton ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticBluetoothButton.Visibility = showBluetoothButton ? Visibility.Visible : Visibility.Collapsed;
        // 再試行 (今の設定の経路) は、送り直せる時 (Bluetooth で送れる時と同じ条件) だけ出す。
        DiagnosticRetryButton.Visibility = showBluetoothButton ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticPanel.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 送信の失敗 (OnTransferFinished) を、失敗の分類ごとの見出し・理由・対処にして診断カードへ出す。
    /// ボタン: 「ファイアウォール許可スクリプトの実行確認」(常に) と「Bluetooth で強制送信する」(接続中で装填が残っている時)。
    /// この PC が同じ Wi-Fi / LAN にもつながっていて、LAN 経路 (network.allow_lan_path) が OFF なら、LAN 経路を使う設定を案内する
    /// (CLAUDE.md: 既定では通常の LAN を使わない。ON の時だけ LAN TCP を最優先に加えるため、勝手には切り替えない)。
    /// </summary>
    private void ShowSendFailureDiagnostic(TransferResult result, bool firewall)
    {
        string title;
        string action;
        if (firewall)
        {
            title = "相手の PC のファイアウォールで送信が止まりました";
            action = "相手の PC で " + P2PNetworkEngine.FirewallScriptName + " を実行するか、Windows セキュリティでパブリック ネットワークの受信を許可してください。";
        }
        else
        {
            switch (result.FailureKind)
            {
                case TransferFailureKind.CompletionTimeout:
                    title = "相手の受信完了の応答が届きませんでした";
                    action = "相手の PC で受け取ったファイルが保存されているか確かめてください。保存されていなければ、相手の PC で " + P2PNetworkEngine.FirewallScriptName +
                             " を実行してから送り直すか、Bluetooth で送ってください。";
                    break;
                case TransferFailureKind.DataPortUnreachable:
                    title = "相手の PC に接続できませんでした";
                    action = "相手の PC のファイアウォールがブロックしている可能性があります。相手の PC で " + P2PNetworkEngine.FirewallScriptName + " を実行してから送り直してください。";
                    break;
                case TransferFailureKind.OfferTimeout:
                    title = "相手が受信を始めませんでした";
                    action = "相手の Xedro が起動していて応答できるか確かめてください。ファイアウォールが制御ポートをブロックしている場合は " + P2PNetworkEngine.FirewallScriptName + " を実行してください。";
                    break;
                case TransferFailureKind.PathBroken:
                    title = "Wi-Fi Direct の経路が転送中に切れました";
                    action = "両方の PC の Wi-Fi が ON で、近くにあるか確かめてから送り直してください。";
                    break;
                default:
                    title = "Wi-Fi Direct に切り替えられず、送信を中止しました";
                    action = "両方の PC の Wi-Fi が ON か確かめてから、もう一度送ってください。Wi-Fi Direct が使えない PC どうしは、設定の「通信経路と転送速度」で Bluetooth のみ にできます。";
                    break;
            }
        }

        if (!_p2p.IsLanPathAllowed && _p2p.LanNic != null)
        {
            action += " 両方の PC が同じ Wi-Fi ルーター / 有線 LAN につながっているなら、基本設定の「通信経路と転送速度」→「LAN 経路」を ON にすると、LAN 優先 (届かない時は Wi-Fi Direct へ自動フォールバック) で高速転送できます (TCP " +
                      _p2p.ControlPort.ToString(System.Globalization.CultureInfo.InvariantCulture) + " / " +
                      _p2p.DataPort.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")。";
        }

        bool canResend = _p2p.State == P2PConnectionState.Connected && _deckPath != null && !_broadcastMode;
        ShowNetworkDiagnostic(title, result.Detail ?? result.FileName, action, showFirewallButton: true, showBluetoothButton: canResend);
    }

    /// <summary>転送の行に出す失敗の短い理由。</summary>
    private static string DescribeFailureShort(TransferFailureKind kind) => kind switch
    {
        TransferFailureKind.CompletionTimeout => "受信完了の応答なし",
        TransferFailureKind.DataPortUnreachable => "相手に接続できない",
        TransferFailureKind.OfferTimeout => "相手が応答しない",
        TransferFailureKind.PathBroken => "経路が切断",
        _ => "Wi-Fi Direct 失敗",
    };

    /// <summary>診断カードの「高速モードで再試行」: 装填中の項目を、今の設定の経路 (Wi-Fi Direct / LAN) でもう一度送る。</summary>
    private void DiagnosticRetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_p2p.State != P2PConnectionState.Connected || _deckPath == null)
        {
            StatusBarText.Text = "[ WARN ] 接続中で、送る項目を装填している時だけ再試行できます";
            DiagnosticRetryButton.Visibility = Visibility.Collapsed;
            DiagnosticBluetoothButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (_throwSending)
        {
            StatusBarText.Text = "[ WAIT ] 送信中です。終わってから押してください";
            return;
        }

        DiagnosticPanel.Visibility = Visibility.Collapsed;
        AppendEvent("[ INFO ] SEND retry via the configured fast route (user request)");
        StatusBarText.Text = "[ INFO ] 高速モード (Wi-Fi Direct / LAN) で送り直しています";
        _ = ThrowDeckAsync("RETRY");
    }

    /// <summary>
    /// 診断カードの「今回だけ Bluetooth で送信する」: 装填中の項目を Bluetooth RFCOMM で送り直す (利用者の明示の操作。
    /// 高速モードでも自動では Bluetooth で送り直さない保護は、ここでは利用者の判断を優先する)。
    /// </summary>
    private void DiagnosticBluetoothButton_Click(object sender, RoutedEventArgs e)
    {
        if (_p2p.State != P2PConnectionState.Connected || _deckPath == null)
        {
            StatusBarText.Text = "[ WARN ] 接続中で、送る項目を装填している時だけ Bluetooth で送れます";
            DiagnosticBluetoothButton.Visibility = Visibility.Collapsed;
            DiagnosticRetryButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (_throwSending)
        {
            StatusBarText.Text = "[ WAIT ] 送信中です。終わってから押してください";
            return;
        }

        DiagnosticPanel.Visibility = Visibility.Collapsed;
        AppendEvent("[ INFO ] SEND retry via BLUETOOTH RFCOMM (user request)");
        StatusBarText.Text = "[ INFO ] Bluetooth で送信しています (Wi-Fi Direct より時間がかかります)";
        _ = ThrowDeckAsync("FORCE BT", forceBluetooth: true);
    }

    private void DiagnosticCloseButton_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>診断カードの「今すぐファイアウォールを許可する (管理者)」: 自アプリを UAC 昇格して COM API で受信規則を登録する。</summary>
    private async void DiagnosticFirewallFixButton_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticFirewallFixButton.IsEnabled = false;
        CapsuleFirewallFixButton.IsEnabled = false;
        StatusBarText.Text = "[ WAIT ] Windows ファイアウォールの許可を登録しています (管理者の確認に同意してください)";
        try
        {
            (bool succeeded, bool cancelled, string? error) = await WindowsIntegration.RunElevatedFirewallSetupAsync().ConfigureAwait(true);
            if (succeeded)
            {
                AppendEvent("[ OK ] FIREWALL rules registered via elevated COM helper");
                FirewallCheckResult recheck = await System.Threading.Tasks.Task.Run(_p2p.QueryLocalFirewall).ConfigureAwait(true);
                if (recheck.Verdict != FirewallVerdict.Blocked)
                {
                    DiagnosticPanel.Visibility = Visibility.Collapsed;
                    CapsuleFirewallFixButton.Visibility = Visibility.Collapsed;
                    StatusBarText.Text = "[ OK ] Windows ファイアウォールの送受信許可を登録しました (パブリック含む)";
                    if (TransferText.Text.Contains("ファイアウォール", StringComparison.Ordinal))
                    {
                        TransferText.Text = "転送: 待機中";
                    }
                }
                else
                {
                    StatusBarText.Text = "[ WARN ] 規則を登録しましたが、引き続きブロックが検知されました: " + recheck.Reason;
                    AppendEvent("[ WARN ] FIREWALL recheck still blocked: " + recheck.Reason);
                }
            }
            else if (cancelled)
            {
                StatusBarText.Text = "[ INFO ] 管理者確認がキャンセルされました";
                AppendEvent("[ INFO ] FIREWALL setup cancelled by user");
            }
            else
            {
                StatusBarText.Text = "[ FAIL ] ファイアウォールの登録に失敗しました: " + (error ?? "unknown error");
                AppendEvent("[ FAIL ] FIREWALL setup failed: " + (error ?? "unknown error"));
            }
        }
        finally
        {
            DiagnosticFirewallFixButton.IsEnabled = true;
            CapsuleFirewallFixButton.IsEnabled = true;
        }
    }

    /// <summary>診断カードの「firewall_allow.bat の場所を開く」: 実行フォルダの bat を選択した状態で開く (シェル API。外部プロセスは起動しない)。</summary>
    private void DiagnosticFirewallButton_Click(object sender, RoutedEventArgs e)
    {
        string script = Path.Combine(AppContext.BaseDirectory, P2PNetworkEngine.FirewallScriptName);
        if (!File.Exists(script))
        {
            StatusBarText.Text = "[ FAIL ] " + P2PNetworkEngine.FirewallScriptName + " が見つかりません: " + script;
            AppendEvent("[ WARN ] FIREWALL script not found: " + script);
            return;
        }

        ShowInFolder(script);
    }
}
