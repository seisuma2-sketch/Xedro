using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace _1210M14R10;

/// <summary>
/// 送信デッキ・イベントログ・システム稼働ステータスの表示を
/// 「日本語」「ハイブリッド (日本語＋英語)」「英語」の 3 モードで整形するヘルパー。
/// 内部ログファイル (AppEventLog) や内部状態は英語のまま維持し、UI 表示時にのみ変換する。
/// </summary>
internal static class DetailLanguageFormatter
{
    // ==================================================================
    // 送信デッキ (DeckStatusText)
    // ==================================================================

    public static string FormatDeckEmpty(string mode) => DetailDisplayLanguages.Normalize(mode) switch
    {
        DetailDisplayLanguages.English => "○ EMPTY  DROP A FILE / FOLDER OR OPEN A PHOTO",
        DetailDisplayLanguages.Hybrid => "○ 未装填 (EMPTY)  ファイル・フォルダをドロップ、または写真を開く",
        _ => "○ 未装填  ファイル・フォルダをドロップ、または写真を開く",
    };

    public static string FormatDeckSwitching(string mode, string detail) => DetailDisplayLanguages.Normalize(mode) switch
    {
        DetailDisplayLanguages.English => "● SWITCHING TO WIFI-DIRECT  (" + detail + ")",
        DetailDisplayLanguages.Hybrid => "● Wi-Fi Direct へ切替中 (SWITCHING)  (" + detail + ")",
        _ => "● Wi-Fi Direct へ切替中  (" + detail + ")",
    };

    public static string FormatDeckSending(string mode, string routeLabel, int percent)
    {
        string pct = percent.ToString(CultureInfo.InvariantCulture);
        return DetailDisplayLanguages.Normalize(mode) switch
        {
            DetailDisplayLanguages.English => $"● SENDING via {routeLabel}  {pct} %",
            DetailDisplayLanguages.Hybrid => $"● 送信中 (SENDING / {routeLabel})  {pct} %",
            _ => $"● {routeLabel} で送信中  {pct} %",
        };
    }

    public static string FormatDeckSent(string mode, string routeLabel, string summary) => DetailDisplayLanguages.Normalize(mode) switch
    {
        DetailDisplayLanguages.English => $"[ OK ] SENT via {routeLabel}  ({summary})",
        DetailDisplayLanguages.Hybrid => $"[正常] 送信完了 (SENT / {routeLabel})  ({summary})",
        _ => $"[正常] {routeLabel} で送信完了  ({summary})",
    };

    public static string FormatDeckFailed(string mode, string routeLabel, string summary) => DetailDisplayLanguages.Normalize(mode) switch
    {
        DetailDisplayLanguages.English => $"[ FAIL ] NOT SENT via {routeLabel}  ({summary})",
        DetailDisplayLanguages.Hybrid => $"[失敗] 送信できませんでした (NOT SENT / {routeLabel})  ({summary})",
        _ => $"[失敗] {routeLabel} で送信できませんでした  ({summary})",
    };

    public static string FormatDeckReady(string mode, string peerName, string routeLabel) => DetailDisplayLanguages.Normalize(mode) switch
    {
        DetailDisplayLanguages.English => $"● READY  THROW TO SEND -> {peerName} via {routeLabel}",
        DetailDisplayLanguages.Hybrid => $"● 送信準備完了 (READY)  {peerName} へ送信可能 ({routeLabel})",
        _ => $"● 送信準備完了  {peerName} へ送信できます ({routeLabel})",
    };

    public static string FormatDeckLoaded(string mode) => DetailDisplayLanguages.Normalize(mode) switch
    {
        DetailDisplayLanguages.English => "● LOADED  LINK A PEER TO THROW",
        DetailDisplayLanguages.Hybrid => "● 装填済み (LOADED)  相手の PC に接続すると送信できます",
        _ => "● 装填済み  相手の PC に接続すると送信できます",
    };

    // ==================================================================
    // システム稼働ステータス (SystemDetailsPanel)
    // ==================================================================

    public static string FormatStatusWait(string mode, string keyEn, string keyJa) => DetailDisplayLanguages.Normalize(mode) switch
    {
        DetailDisplayLanguages.English => $"{keyEn,-8}[ WAIT ]",
        DetailDisplayLanguages.Hybrid => $"{keyJa} ({keyEn})  [待機 / WAIT]",
        _ => $"{keyJa}  [待機]",
    };

    public static string FormatEcoQos(string mode, EcoQosResult status)
    {
        bool ecoOk = status.PriorityApplied && status.ThrottlingApplied;
        string en = ecoOk
            ? "ECOQOS  [ OK ] IDLE_PRIORITY + EXEC_SPEED"
            : $"ECOQOS  [ FAIL ] PRIORITY={(status.PriorityApplied ? "OK" : "NG")} THROTTLE={(status.ThrottlingApplied ? "OK" : "NG")}";

        return DetailDisplayLanguages.Normalize(mode) switch
        {
            DetailDisplayLanguages.English => en,
            DetailDisplayLanguages.Hybrid => ecoOk
                ? "省電力 (ECOQOS)  [正常] 効率モード有効 (IDLE_PRIORITY + EXEC_SPEED)"
                : $"省電力 (ECOQOS)  [失敗] 優先度={(status.PriorityApplied ? "OK" : "NG")} 制御={(status.ThrottlingApplied ? "OK" : "NG")}",
            _ => ecoOk
                ? "省電力  [正常] 効率モード有効 (低優先度・省電力制御)"
                : $"省電力  [失敗] 優先度={(status.PriorityApplied ? "OK" : "NG")} / 省電力制御={(status.ThrottlingApplied ? "OK" : "NG")}",
        };
    }

    public static string FormatAffinity(string mode, EcoQosResult status)
    {
        if (status.AffinityApplied)
        {
            string cpuEn = status.HybridCpuDetected ? "E-CORE" : "UPPER-HALF";
            string cpuJa = status.HybridCpuDetected ? "高効率コア (E-Core)" : "後半コア";
            return DetailDisplayLanguages.Normalize(mode) switch
            {
                DetailDisplayLanguages.English => $"AFFIN   [ OK ] 0x{status.AffinityMask:X} {cpuEn}",
                DetailDisplayLanguages.Hybrid => $"CPU割当 (AFFIN)  [正常] {cpuJa} 0x{status.AffinityMask:X} ({cpuEn})",
                _ => $"CPU割当  [正常] {cpuJa}に固定 (0x{status.AffinityMask:X})",
            };
        }

        if (status.AffinityMask == 0)
        {
            return DetailDisplayLanguages.Normalize(mode) switch
            {
                DetailDisplayLanguages.English => "AFFIN   [ INFO ] UNCHANGED (< 4 CPUS)",
                DetailDisplayLanguages.Hybrid => "CPU割当 (AFFIN)  [情報] 変更なし (4 コア未満 / UNCHANGED)",
                _ => "CPU割当  [情報] 変更なし (4 コア未満のため自動)",
            };
        }

        return DetailDisplayLanguages.Normalize(mode) switch
        {
            DetailDisplayLanguages.English => $"AFFIN   [ FAIL ] 0x{status.AffinityMask:X}",
            DetailDisplayLanguages.Hybrid => $"CPU割当 (AFFIN)  [失敗] 0x{status.AffinityMask:X}",
            _ => $"CPU割当  [失敗] コア固定に失敗 (0x{status.AffinityMask:X})",
        };
    }

    public static string FormatHook(string mode, bool fgActive, bool clipAutoSync, bool clipActive, bool kbActive)
    {
        string en = string.Concat(
            "HOOK    ",
            fgActive ? "● FG " : "○ FG ",
            clipAutoSync
                ? (clipActive ? "● CLIP " : "○ CLIP ")
                : "- CLIP (ON DEMAND) ",
            kbActive ? "● KB" : "○ KB");

        string ja = string.Concat(
            "操作監視  ",
            fgActive ? "● 画面監視 " : "○ 画面監視 ",
            clipAutoSync
                ? (clipActive ? "● クリップボード " : "○ クリップボード ")
                : "- クリップボード(手動) ",
            kbActive ? "● キーボード" : "○ キーボード");

        return DetailDisplayLanguages.Normalize(mode) switch
        {
            DetailDisplayLanguages.English => en,
            DetailDisplayLanguages.Hybrid => string.Concat(
                "操作監視 (HOOK)  ",
                fgActive ? "● 画面(FG) " : "○ 画面(FG) ",
                clipAutoSync
                    ? (clipActive ? "● クリップ(CLIP) " : "○ クリップ(CLIP) ")
                    : "- クリップ(手動) ",
                kbActive ? "● キー(KB)" : "○ キー(KB)"),
            _ => ja,
        };
    }

    public static string FormatNic(string mode, LocalNic? lan, LocalNic? preferred, Func<NicKind, string> formatKind)
    {
        if (lan == null && preferred == null)
        {
            return DetailDisplayLanguages.Normalize(mode) switch
            {
                DetailDisplayLanguages.English => "NIC     [ WAIT ] NO PHYSICAL IPV4",
                DetailDisplayLanguages.Hybrid => "ネットワーク (NIC)  [待機] 物理 IPv4 なし (NO PHYSICAL IPV4)",
                _ => "ネットワーク  [待機] 利用可能な IPv4 がありません",
            };
        }

        string kindText = lan != null ? formatKind(lan.Kind) : formatKind(preferred!.Kind);
        string addr = lan != null ? lan.Address.ToString() : preferred!.Address.ToString();
        bool hasWfd = lan != null && preferred != null && preferred.Kind == NicKind.WiFiDirect;
        string wfdSuffixEn = hasWfd ? $"  + WFD {preferred!.Address}" : string.Empty;
        string wfdSuffixJa = hasWfd ? $"  + Wi-Fi Direct {preferred!.Address}" : string.Empty;

        return DetailDisplayLanguages.Normalize(mode) switch
        {
            DetailDisplayLanguages.English => lan != null
                ? $"NIC     [ OK ] {kindText} {addr}{wfdSuffixEn}"
                : $"NIC     [ WARN ] NO LAN  {kindText} {addr}",
            DetailDisplayLanguages.Hybrid => lan != null
                ? $"ネットワーク (NIC)  [正常] {kindText} {addr}{wfdSuffixEn}"
                : $"ネットワーク (NIC)  [警告] LAN なし (NO LAN)  {kindText} {addr}",
            _ => lan != null
                ? $"ネットワーク  [正常] {kindText} {addr}{wfdSuffixJa}"
                : $"ネットワーク  [警告] LAN なし  {kindText} {addr}",
        };
    }

    public static string FormatBle(string mode, string rawStatus)
    {
        string normalized = DetailDisplayLanguages.Normalize(mode);
        if (normalized == DetailDisplayLanguages.English)
        {
            return "BLE     " + rawStatus;
        }

        string ja = TranslateBleStatus(rawStatus);
        return normalized == DetailDisplayLanguages.Hybrid
            ? $"近接探索 (BLE)  {ja}  [{rawStatus}]"
            : $"近接探索  {ja}";
    }

    public static string FormatBt(string mode, string rawStatus)
    {
        string normalized = DetailDisplayLanguages.Normalize(mode);
        if (normalized == DetailDisplayLanguages.English)
        {
            return "BT      " + rawStatus;
        }

        string ja = TranslateBtStatus(rawStatus);
        return normalized == DetailDisplayLanguages.Hybrid
            ? $"Bluetooth (BT)  {ja}  [{rawStatus}]"
            : $"Bluetooth  {ja}";
    }

    public static string FormatUdp(string mode, bool lanAllowed, bool udpActive, int discoveryPort)
    {
        if (!lanAllowed)
        {
            return DetailDisplayLanguages.Normalize(mode) switch
            {
                DetailDisplayLanguages.English => "UDP     ○ OFF  (allow_lan_path = false: Bluetooth + Wi-Fi Direct only)",
                DetailDisplayLanguages.Hybrid => "LAN探索 (UDP)  ○ 停止 (Bluetooth + Wi-Fi Direct のみ)",
                _ => "LAN探索  ○ 停止 (Bluetooth と Wi-Fi Direct のみ使用)",
            };
        }

        return DetailDisplayLanguages.Normalize(mode) switch
        {
            DetailDisplayLanguages.English => udpActive
                ? $"UDP     [ OK ] :{discoveryPort}"
                : $"UDP     [ FAIL ] :{discoveryPort}",
            DetailDisplayLanguages.Hybrid => udpActive
                ? $"LAN探索 (UDP)  [正常] ポート :{discoveryPort}"
                : $"LAN探索 (UDP)  [失敗] ポート :{discoveryPort}",
            _ => udpActive
                ? $"LAN探索  [正常] ポート :{discoveryPort} で待機中"
                : $"LAN探索  [失敗] ポート :{discoveryPort} を開けません",
        };
    }

    public static string FormatTcp(string mode, bool active, int controlPort, int dataPort)
    {
        return DetailDisplayLanguages.Normalize(mode) switch
        {
            DetailDisplayLanguages.English => active
                ? $"TCP     [ OK ] :{controlPort} CTRL  :{dataPort} DATA"
                : $"TCP     [ FAIL ] :{controlPort} CTRL",
            DetailDisplayLanguages.Hybrid => active
                ? $"通信ポート (TCP)  [正常] 制御 :{controlPort} (CTRL) / データ :{dataPort} (DATA)"
                : $"通信ポート (TCP)  [失敗] 制御 :{controlPort} (CTRL)",
            _ => active
                ? $"通信ポート  [正常] 制御 :{controlPort} / データ :{dataPort}"
                : $"通信ポート  [失敗] 制御 :{controlPort} を開けません",
        };
    }

    private static string TranslateBleStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "[待機]";
        }

        if (raw.Contains("ADV STARTED / SCAN STARTED", StringComparison.OrdinalIgnoreCase))
        {
            return "[正常] 発信・スキャン稼働中";
        }

        if (raw.Contains("ADV STARTED", StringComparison.OrdinalIgnoreCase))
        {
            return "[正常] 発信中";
        }

        if (raw.Contains("SCAN STARTED", StringComparison.OrdinalIgnoreCase))
        {
            return "[正常] スキャン中";
        }

        if (raw.Contains("UNAVAILABLE", StringComparison.OrdinalIgnoreCase) || raw.Contains("OFF", StringComparison.OrdinalIgnoreCase))
        {
            return "[停止] 利用不可 / オフ";
        }

        return TranslateStatusTags(raw);
    }

    private static string TranslateBtStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "[待機]";
        }

        string s = TranslateStatusTags(raw);
        s = s.Replace("RFCOMM", "Bluetooth 通信", StringComparison.OrdinalIgnoreCase);
        s = s.Replace("UNAVAILABLE", "利用不可", StringComparison.OrdinalIgnoreCase);
        s = s.Replace("DISABLED", "無効", StringComparison.OrdinalIgnoreCase);
        return s;
    }

    // ==================================================================
    // イベントログ (EventLogText)
    // ==================================================================

    /// <summary>
    /// タイムスタンプ付きログ行 ("HH:mm:ss  [ OK ] ...") を現在の表示言語モードへ整形する。
    /// </summary>
    public static string FormatEventLine(string rawLine, string mode)
    {
        string normalized = DetailDisplayLanguages.Normalize(mode);
        if (normalized == DetailDisplayLanguages.English || string.IsNullOrEmpty(rawLine))
        {
            return rawLine;
        }

        // 先頭 "HH:mm:ss  " を分離する。
        string timePrefix = string.Empty;
        string body = rawLine;
        if (rawLine.Length >= 10 && rawLine[2] == ':' && rawLine[5] == ':' && rawLine[8] == ' ')
        {
            timePrefix = rawLine[..10];
            body = rawLine[10..];
        }

        string translated = TranslateEventBody(body);
        if (normalized == DetailDisplayLanguages.Hybrid && !string.Equals(translated, body, StringComparison.Ordinal))
        {
            return $"{timePrefix}{translated}  ({body})";
        }

        return timePrefix + translated;
    }

    private static string TranslateEventBody(string body)
    {
        // 1. 先頭タグ ([ OK ] など) を日本語化
        string s = TranslateStatusTags(body);

        // 2. 頻出する英語メッセージを自然な日本語へ変換 (技術値・カッコ内は極力保持)
        if (TryReplacePrefix(s, "BLUETOOTH adapter ", "Bluetooth アダプター準備完了 ", out string r)) return r;
        if (TryReplacePrefix(s, "BLUETOOTH discovery: app-only", "Bluetooth 探索: アプリ専用モード", out r)) return r;
        if (TryReplacePrefix(s, "BLUETOOTH discovery:", "Bluetooth 探索:", out r)) return r;
        if (TryReplacePrefix(s, "RFCOMM server listening", "Bluetooth (RFCOMM) 受信待機中", out r)) return r;
        if (TryReplacePrefix(s, "WIFI-DIRECT enabled", "Wi-Fi Direct を有効化しました", out r)) return r;
        if (TryReplacePrefix(s, "WIFI-DIRECT disabled", "Wi-Fi Direct は無効です", out r)) return r;
        if (TryReplacePrefix(s, "FIREWALL inbound TCP", "ファイアウォール受信許可を確認 (TCP", out r))
        {
            return r.EndsWith(')') ? r : r + ")";
        }

        if (TryReplacePrefix(s, "UPDATE offline", "更新確認: オフライン", out r)) return r;
        if (TryReplacePrefix(s, "UPDATE network connected, checking", "更新確認: ネットワーク接続を検出、確認中", out r)) return r;
        if (TryReplacePrefix(s, "UPDATE network connected", "更新確認: ネットワーク接続を検出", out r)) return r;
        if (TryReplacePrefix(s, "UPDATE up to date", "アプリは最新です", out r)) return r;
        if (TryReplacePrefix(s, "UPDATE available", "新しいアップデートがあります", out r)) return r;
        if (TryReplacePrefix(s, "UPDATE ", "アップデート: ", out r)) return r;

        if (TryReplacePrefix(s, "DECK LOADED ", "送信デッキに装填: ", out r)) return r;
        if (TryReplacePrefix(s, "DECK NOT FOUND ", "送信デッキのファイルが見つかりません: ", out r)) return r;
        if (TryReplacePrefix(s, "DECK CLEARED", "送信デッキをクリアしました", out r)) return r;

        if (TryReplacePrefix(s, "CLIPBOARD SEND ", "クリップボード送信 ", out r)) return r;
        if (TryReplacePrefix(s, "CLIPBOARD hotkey ", "クリップボードのショートカットキー: ", out r)) return r;
        if (TryReplacePrefix(s, "BROADCAST mode on:", "一斉送信モード ON:", out r)) return r;
        if (TryReplacePrefix(s, "BROADCAST ", "一斉送信 ", out r)) return r;
        if (TryReplacePrefix(s, "AUTO ACTION ", "自動アクション ", out r)) return r;
        if (TryReplacePrefix(s, "UI ", "画面設定 ", out r)) return r;
        if (TryReplacePrefix(s, "MENU ", "メニュー ", out r)) return r;
        if (TryReplacePrefix(s, "RESTART ", "再起動 ", out r)) return r;
        if (TryReplacePrefix(s, "EXIT ", "終了 ", out r)) return r;
        if (TryReplacePrefix(s, "PEER ", "接続先PC ", out r)) return r;
        if (TryReplacePrefix(s, "LINK ", "接続 ", out r)) return r;
        if (TryReplacePrefix(s, "VISION ", "カメラ認識 ", out r)) return r;

        return s;
    }

    private static string TranslateStatusTags(string text)
    {
        return text
            .Replace("[ OK ]", "[正常]", StringComparison.Ordinal)
            .Replace("[ INFO ]", "[情報]", StringComparison.Ordinal)
            .Replace("[ WARN ]", "[警告]", StringComparison.Ordinal)
            .Replace("[ FAIL ]", "[失敗]", StringComparison.Ordinal)
            .Replace("[ WAIT ]", "[待機]", StringComparison.Ordinal);
    }

    private static bool TryReplacePrefix(string input, string keyword, string replacement, out string result)
    {
        int idx = input.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            result = input[..idx] + replacement + input[(idx + keyword.Length)..];
            return true;
        }

        result = input;
        return false;
    }
}
