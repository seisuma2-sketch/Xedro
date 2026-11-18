namespace _1210M14R10;

/// <summary>
/// リリース単位で機能を封鎖するスイッチ。設定ファイル (settings.json) からは変更できない。
/// </summary>
internal static class FeatureFlags
{
    /// <summary>
    /// クリップボード共有 (仕様書 6.2) のオンデマンド送受信を製品として利用可能にするか。
    /// 実際の ON / OFF は settings.json (clipboard.enabled、既定 false) と基本設定画面で切り替える。
    /// </summary>
    public static readonly bool EnableClipboardShare = true;

    /// <summary>
    /// クリップボードに画像が入った時 (PrtScn / Win+Shift+S 等) に自動で PNG 保存・装填する「スクショ即装填」を有効にするか。
    /// ユーザー指示により無効化 (false: クリップボードに入った画像の自動保存・装填を完全停止)。
    /// </summary>
    public static readonly bool EnableAutoLoadScreenshot = false;

    /// <summary>
    /// コピーのたびに自動で送る常時同期 (WM_CLIPBOARDUPDATE の監視) を有効にするか。不要な常時同期は行わない方針のため無効
    /// (監視自体を登録せず、コピーの通知も受け取らない)。
    /// </summary>
    public static readonly bool EnableClipboardAutoSync = false;
}
