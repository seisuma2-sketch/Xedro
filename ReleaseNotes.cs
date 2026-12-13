using System.Collections.Generic;

namespace _1210M14R10;

/// <summary>
/// アプリ内で表示する日本語リリースノートの定義。
/// </summary>
internal static class ReleaseNotes
{
    internal sealed record Entry(string Version, string Date, string Title, IReadOnlyList<string> Items);

    public static IReadOnlyList<Entry> All { get; } = new List<Entry>
    {
        new(
            "1.0.5",
            "2026-12-13",
            "セキュリティ・省電力強化と通信エンジン最適化 (v1.0.5)",
            new[]
            {
                "セキュリティ: Windows ファイアウォール許可規則を必要ポート (TCP 50055/50056・UDP 50057) のみへ限定し、旧全開放規則の自動削除と E2EE 必須仕様の整合を強化しました。",
                "省電力: LAN 探索 (UDP) の待機時バックオフ (500ms → 最大 10s) および画面 OFF / モダンスタンバイ時の探索停止 (転送中は非切断) を実装しました。",
                "内部設計: Wi-Fi Direct・Bluetooth RFCOMM・TCP 制御/データリスナーのトランスポート層を独立サービスへ分離し、接続安定性と保守性を向上しました。",
            }),
        new(
            "1.0.0",
            "2026-12-11",
            "正式リリース (v1.0.0)",
            new[]
            {
                "近接 PC 同士で Bluetooth / LAN / Wi-Fi Direct を自動切替して高速・安全 (E2EE) にファイル・テキスト・クリップボードを送受信できる P2P 転送エンジンを搭載しました。",
                "フル画面 (THROW DECK)、3連リング HUD、クリスタルガラス調のミニカプセル (中央上 / 中央下 / 中央左 / 中央右の 4 方向スナップ)、フローティングオーブの 4 モードと、全 15 種のカラーテーマ・オーロラ背景に対応しました。",
                "PC シャットダウンやアプリ終了時の表示モード (オーブ / カプセル) を記憶し、次回起動時にそのままの形を引き継ぐようにしました。",
                "フォルダ・複数ファイルの自動 ZIP 判定送信、受信 ZIP のワンクリック安全解凍、横断検索付き設定画面、日本語 / 日英ハイブリッド / 英語の表示切替、待機電力 0.02W の超省電力設計を実現しました。",
            }),
    };
}
