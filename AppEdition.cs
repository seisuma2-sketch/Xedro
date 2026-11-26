using System;

namespace _1210M14R10;

/// <summary>
/// ビルド時のエディション種別。
/// - Standard (既定): カメラ・ハンドジェスチャー機能と関連 UI を省いた軽量版 (Velopack チャンネル: "win")。
/// - Gesture (-p:AppEdition=Gesture): Python ランタイムとハンドモデルを同梱したフル版 (Velopack チャンネル: "win-gesture")。
/// </summary>
public enum EditionKind
{
    Standard,
    Gesture,
}

/// <summary>
/// 実行中バイナリのエディション判定・表示名・Velopack 更新チャンネルを一元管理する。
/// </summary>
internal static class AppEdition
{
    /// <summary>Standard Edition (カメラなし・軽量版) の Velopack 更新チャンネル。</summary>
    public const string StandardChannel = "win";

    /// <summary>Gesture Edition (カメラ・ハンドジェスチャー同梱版) の Velopack 更新チャンネル。</summary>
    public const string GestureChannel = "win-gesture";

    /// <summary>このバイナリが Gesture Edition としてビルドされているか。</summary>
    public static bool IsGestureEdition =>
#if GESTURE_EDITION
        true;
#else
        false;
#endif

    /// <summary>現在のビルドのエディション種別。</summary>
    public static EditionKind Current => ResolveEdition(IsGestureEdition);

    /// <summary>短い英語表記 ("Standard" / "Gesture")。</summary>
    public static string DisplayName => GetDisplayName(Current);

    /// <summary>設定画面・ログ向けの日本語表記。</summary>
    public static string DisplayLabel => GetDisplayLabel(Current);

    /// <summary>Velopack 自動更新で使用するチャンネル名 ("win" / "win-gesture")。</summary>
    public static string UpdateChannel => GetUpdateChannel(Current);

    /// <summary>P2P 更新ステージング時に生成するフィードのファイル名。</summary>
    public static string PeerFeedFileName => GetPeerFeedFileName(Current);

    internal static EditionKind ResolveEdition(bool isGestureBuild) =>
        isGestureBuild ? EditionKind.Gesture : EditionKind.Standard;

    internal static string GetUpdateChannel(EditionKind kind) =>
        kind == EditionKind.Gesture ? GestureChannel : StandardChannel;

    internal static string GetDisplayName(EditionKind kind) =>
        kind == EditionKind.Gesture ? "Gesture" : "Standard";

    internal static string GetDisplayLabel(EditionKind kind) =>
        kind == EditionKind.Gesture ? "Gesture 版 (カメラ・ジェスチャー同梱)" : "Standard 版 (軽量・カメラなし)";

    internal static string GetPeerFeedFileName(EditionKind kind) =>
        "releases." + GetUpdateChannel(kind) + ".json";

    /// <summary>
    /// 現在のエディションにおいて空間ジェスチャー機能 (Python ビジョンエンジン) を起動してよいか。
    /// Standard Edition では settings.json の vision.enabled が true でも一切起動しない。
    /// </summary>
    internal static bool ShouldStartVision(EditionKind kind, bool settingVisionEnabled) =>
        kind == EditionKind.Gesture && settingVisionEnabled;

    /// <summary>
    /// P2P 更新で受け取った .nupkg ファイル名が現在のエディションのチャンネルと整合するか。
    /// - Gesture Edition: ファイル名に "-win-gesture-" を含むパッケージのみ受け入れる。
    /// - Standard Edition: ファイル名に "-win-gesture-" を含まないパッケージを受け入れる。
    /// </summary>
    internal static bool IsPeerPackageCompatibleWithEdition(EditionKind kind, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        bool isGesturePackage = fileName.Contains("-" + GestureChannel + "-", StringComparison.OrdinalIgnoreCase);
        return kind == EditionKind.Gesture ? isGesturePackage : !isGesturePackage;
    }
}
