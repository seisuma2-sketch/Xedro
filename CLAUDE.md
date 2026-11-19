# CLAUDE.md - 1210M14R10 プロジェクト絶対ルール

本ファイルは 1210M14R10 の全フェーズにおいて AI (Claude Code) が絶対に遵守すべきルールを定義する。
本ファイルのルールと個別の指示が衝突した場合は、ユーザーが明示的に解除を指示しない限り本ファイルを優先する。

## 0. プロジェクト概要

- 製品名: 1210M14R10 (Windows 常駐ユーティリティ)
- 中核機能:
  - BLE (Public Bluetooth アドレス交換) による近接 PC 探索と、Bluetooth による接続 + Wi-Fi Direct / Bluetooth RFCOMM による PC 間 P2P 転送 (接続要求・承認・切断は常に Bluetooth RFCOMM。LINKED 後のデータ経路は RFCOMM の Out-of-Band の合図で Wi-Fi Direct > Bluetooth RFCOMM。既定 `allow_lan_path = false` では通常の LAN (UDP 50057 / LAN TCP) を使わない。true の時だけ LAN TCP を最優先に加える: 仕様書 5.3 / 9.5)
  - Web カメラによる空間ハンドジェスチャー操作 (THROW DECK / 仮想デスクトップ切替)
  - サイバーパンク・ミニマリズム UI (WPF)
  - 待機 0.02W / 稼働 0.7W の極限省電力
- 構成: C# WPF メインプロセス (`net10.0-windows10.0.19041.0`) + Python ビジョンエンジン (`vision_engine.py`)
- IPC: Loopback UDP 50060 (Py -> C# ジェスチャーストリーム) / 50061 (C# -> Py 制御コマンド)

## 1. 情報源 (Single Source of Truth)

- 仕様の情報源は常に `1210M14R10_TECHNICAL_SPECIFICATION.md` とする。
- 実装前に該当セクションを必ず読み直し、ポート番号・しきい値・サイズ・色コード等の数値は仕様書から転記すること。記憶や推測で数値を書かない。
- 仕様書と既存コードが食い違う場合は仕様書を正とし、差異をユーザーに報告すること。
- 仕様書自体に明白な誤りがある場合 (例: 下記 7.1 の `vEthernet` 比較) は、勝手に仕様を変えず「仕様の意図を満たす実装」を行い、その理由をコードコメントと報告に残すこと。

## 2. 絵文字・特殊記号の完全禁止

- UI の TextBlock / Button の Content / ToolTip、ログ出力、例外メッセージ、ソースコード内コメント、Python の print / logging のすべてにおいて、絵文字および特殊 Unicode 記号を一切使用しない。
  - 禁止例: 絵文字全般、矢印記号 (U+2190-U+21FF, U+27A0-U+27BF 等)、丸数字、星印、チェックマーク、Dingbats、装飾記号、異体字セレクタ (U+FE0F)
- ステータス表示に使用してよいのは次の標準文字のみ:
  - `[ OK ]`, `[ WAIT ]`, `[ FAIL ]`, `[ WARN ]`, `[ INFO ]`, `[ AC ]`, `[ BAT ]` 等の ASCII 角括弧表記
  - `●` (U+25CF), `○` (U+25CB)
  - ASCII 記号 (`->`, `//`, `|`, `-`, `+` 等)
- 日本語の通常文字 (ひらがな・カタカナ・漢字・全角英数・句読点) は使用してよい。
- 理由: 一部 Windows 環境・フォントリンク・Shift-JIS / UTF-8 境界で文字化けやレイアウト崩壊を起こすため (仕様書 9.2)。

## 3. 省電力制約の厳守

- `timeBeginPeriod` / `timeEndPeriod` / `NtSetTimerResolution` は絶対に使用しない (C#, Python, P/Invoke, ctypes のいずれでも禁止)。OS 全体のタイマー割り込みを 1ms に固定し Package C-State を破壊するため (仕様書 9.1)。
- EcoQoS の二重適用を必ず維持する:
  - C# 側: 自プロセスおよび起動した Python プロセスのハンドルに対し `SetPriorityClass(IDLE_PRIORITY_CLASS)` + `SetProcessInformation(ProcessPowerThrottling, EXECUTION_SPEED)` を適用 (`EcoQos.ApplyToHandle`)。
  - Python 側: `vision_engine.py` の起動直後に `apply_self_eco_qos()` で自己ロック。
- E コアアフィニティ固定を必ず適用する:
  - C#: `EcoQos.ComputeEfficiencyCoreMask()` (ハイブリッド CPU は `GetLogicalProcessorInformationEx` の EfficiencyClass 最小コア、非ハイブリッドは仕様書 3.3 の後半コアフォールバック) を `SetProcessAffinityMask` で適用。
  - Python: C# 側からプロセスハンドルに適用し、Python 自身も同じマスク計算で自己適用する。
  - 例外 (2026-10-31 ユーザー指示): TCP 50056 のファイル送受信の間だけ、C# 自プロセスの EcoQoS と E コア固定を外して全コアで動かす (`EcoQos.BeginTransferBoost`。最後の転送の終了で必ず元へ戻す。仕様書 5.3)。
  - 例外 (2026-11-02 ユーザー指示): `network.transfer_speed_mode = Turbo20M` の転送中だけ、さらにプロセスの優先度クラスを ABOVE_NORMAL に上げる (`EcoQos.BeginTransferBoost(turbo: true)`。Turbo の転送が無くなれば NORMAL、全転送の終了で IDLE へ必ず戻す)。
  - 例外 (2026-11-11 ユーザー指示): 転送ブースト有効時の 1 MiB 以上の TCP 50056 の送受信の間だけ、電源プランの「ワイヤレス アダプターの省電力モード」を最大パフォーマンスにする (`WirelessPowerBoost`。最後の転送の終了で元の値へ必ず戻し、異常終了時は次の起動時に戻す。仕様書 5.5)。
  - 例外の拡張 (2026-11-12 ユーザー指示「案 B」): 同じ設定の変更を、Wi-Fi Direct の確立 (要求側の探索 / 接続、承認側の Publisher の起動) の直前から、最初の 1 MiB 以上の転送の終わりまで保つ (`BeginWfdPowerHold` / `ReleaseWfdPowerHold`)。確立の失敗 / 中止、受付期間の満了、Bluetooth への切り戻し、セッションの終了、確立後 30 秒の無転送のいずれかで必ず戻す (仕様書 5.5)。
  - 上の 2 つ (Wi-Fi の省電力モードの変更) は `network.wifi_power_boost_enabled = true` の時だけ行う (1.5.6、既定 false = 電源プランを一切変えない。変える時も今使っている電源側の値だけ。仕様書 5.5)。
  - 例外 (1.5.7 / 1.5.8 ユーザー判断): 1 MiB 以上の TCP 50056 の送受信の間だけ、システムのスリープ移行を止め (`PowerRequestSystemRequired`)、`network.power_overlay_boost_enabled = true` (既定 true、設定画面で ON / OFF) の時は Windows の電源モードを一時的に「最適なパフォーマンス」へ上げる (`TransferPowerGuard`。最後の転送の終了で元のモードへ必ず戻し、異常終了時は次の起動時に戻す。仕様書 5.5)。
- 推論スレッドは 1 に制限する (`OMP_NUM_THREADS=1`, `TF_NUM_INTRAOP_THREADS=1`, `TF_NUM_INTEROP_THREADS=1`, `cv2.setNumThreads(1)`)。
- アイドル時はポーリングしない。待機はイベント駆動 (WinEventHook / WM_CLIPBOARDUPDATE / LL フック / ブロッキング `recvfrom`) で行う。周期タイマーが必要な場合は、必要な状態の間だけ動かし、不要になったら必ず停止すること。
- 手未検出時は UDP パケットをエッジトリガー (手あり -> 手なしの最初の 1 回のみ) で送信し、垂れ流さない。
- 受信側 PC ではカメラを起動しない (`wakeCamera: false`、仕様書 3.9)。
- 仕様書 3.6 の拡張 (ユーザー承認済み、2026-10-22):
  - 探索中 (手未検出) は 80x60 フレーム差分のモーションゲートで静止フレームの推論を省略し、1 秒に 1 回は強制推論する。
  - 手が OPEN_PALM / POINT のまま静止している間は `still_hand_fps` (既定 7.5) に下げ、移動・ジェスチャー変化で次フレームから `active_fps` に戻す。PINCH / 握り / THROW_CHARGE 中は常に `active_fps`。
  - 理由: この PC の実測で推論 1 回あたり E コア + EcoQoS で約 61ms の CPU 時間があり、15FPS 常時推論では仕様の CPU 値に届かないため。
- 注意: `IDLE_PRIORITY_CLASS` のプロセス内で低レベルキーボードフック (WH_KEYBOARD_LL) を UI スレッドに置くと、CPU 高負荷時にフックがタイムアウトし OS 全体のキー入力が遅延する。LL フックは専用スレッド (`THREAD_PRIORITY_TIME_CRITICAL`、`GetMessage` ブロッキング待機) で動かすこと。

## 4. WPF 描画制約

- `AllowsTransparency="True"` は絶対に使用しない (XAML / コードビハインドの両方)。DWM 負荷増大とソフトウェアレンダリング落ちを招くため。
- ウィンドウは必ず `AllowsTransparency="False"` + `WindowChrome` (`CaptionHeight="0"`, `GlassFrameThickness="0"`) で実装する。
- 手のランドマーク描画は `DrawingVisual` + Frozen Brush / Pen + `StreamGeometry` によるゼロアロケーション描画とする。
  - Brush / Pen はすべて `static readonly` で生成し `Freeze()` 済みにする。XAML のリソースブラシには `po:Freeze="True"` を付与する。
  - 描画ループ (毎フレーム呼ばれるメソッド) 内で `new` (参照型)、LINQ、文字列補間、ボクシング、クロージャ生成を行わない。座標は事前確保した `Point[]` に上書きする。
  - Canvas 上の Shape 要素 (`Line`, `Ellipse` 等) を大量配置して座標を更新する方式は禁止。
- `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly` を設定しない。

## 5. 外部プロセス呼び出し禁止

- アプリのランタイム中に cmd, PowerShell, netsh, arp, ipconfig, wmic, reg, schtasks 等の外部プロセスを一切起動しない。
- すべて Win32 API P/Invoke および WinRT API (`Windows.Devices.Bluetooth`, `Windows.Devices.WiFiDirect` 等)、.NET 標準 API (`System.Net.NetworkInformation` 等) で直接処理する。
- 例外は次の 3 つだけ:
  - 仕様上必須の Python ビジョンエンジン (`vision_engine.py`) の起動。起動時は `CreateNoWindow = true`、起動直後に EcoQoS とアフィニティを適用すること。
  - 自動更新の適用時の Velopack `Update.exe` (`UpdateManager.WaitExitThenApplyUpdates`、仕様書 8.2。2026-10-23 ユーザー承認)。更新の確認とダウンロードは外部プロセスを使わず、次の時だけ行う (周期的な確認はしない): 起動時の 1 回 / 起動時の確認が失敗した場合だけ、ネットワーク接続の通知 (`NetworkStatusChanged`) で 1 回 / 設定画面の `[ 更新を確認 ]` を押した時 (2026-10-27 ユーザー承認、仕様書 8.2)。
  - ファイアウォールの受信許可のアプリ内 1 クリック登録 (`WindowsIntegration.RunElevatedFirewallSetupAsync`、2026-11-19 ユーザー承認、1.6.2)。利用者が設定画面のボタンを押した時だけ、自分自身の `1210M14R10.exe` を `--register-firewall` 付きで UAC (`runas`) で起動し、昇格したプロセスは COM API (`INetFwPolicy2`) で規則を登録して即終了する。自分の exe 以外は起動せず、cmd / PowerShell / netsh は使わない。
- ビルド / 配布用バッチ (`配布用フォルダを最新に更新.bat`, `prepare_python_runtime.bat`, `make_velopack_release.bat`) はランタイムではないため対象外。

## 6. コード省略の禁止

- `// TODO`, `// 省略`, `// ...`, `# TODO`, `pass` だけの関数、`throw new NotImplementedException()` 等でコードを端折らない。
- 存在するメソッドはすべてプロダクション品質で完全実装する (例外処理、リソース解放、スレッド安全性、キャンセル対応を含む)。
- あるフェーズで未着手の機能は「空のスタブを置く」のではなく「そのメソッド自体をまだ作らない」こと。未着手範囲は報告で明示する。

## 7. 実装上の補足ルール

### 7.1 仮想 NIC フィルタ
- 仕様書 5.2 の `isVirtual` 判定は緩めない。追加の除外 (docker, wireguard 等) は可。
- 仕様書のコードは `ToLowerInvariant()` 後に `"vEthernet"` と比較しており一致しないため、実装では `"vethernet"` で比較する。
- `192.168.56.x` (VirtualBox ホストオンリー) は明示的に除外する。
- 例外として Wi-Fi Direct アダプタ (説明に `wi-fi direct` を含む、または `wifi_direct_subnet` 内のアドレスを持つ) は `isVirtual` 判定より先に評価し、最優先で採用する (Microsoft Wi-Fi Direct Virtual Adapter は説明に "virtual" を含むため)。
- 優先順位: Wi-Fi Direct (192.168.137.x) > 物理 Wi-Fi (Wireless80211) > 物理 Ethernet > その他。

### 7.2 BLE
- カンパニー ID は `settings.json` の `ble_manufacturer_id` (既定 4624 = 0x1210)。
- Manufacturer Data のペイロードは 20 バイト以内 (仕様書 5.1、ペイロード版 4): `[0]` 上位 4bit プロトコル版 / 下位 4bit ステータス、`[1..6]` 自機の Public Bluetooth アドレス下位 6 バイト (リトルエンディアン)、`[7]` PC 名バイト長、`[8..19]` UTF-8 PC 名 (12 バイト以内)。
- BLE の送信元アドレス (`args.BluetoothAddress`) は Random アドレスのため RFCOMM の接続先に使わない。接続先はペイロードの Public アドレスを使う。
- Watcher は `BluetoothLEScanningMode.Passive` で動かす (スキャン要求を送らず電波送信を抑える)。

### 7.3 ポート
- UDP 50057: 近接ピア相互発見ブロードキャスト (`allow_lan_path = true` の時だけ。既定 false では送受信しない)
- UDP 50060 / 50061: Python IPC
- TCP 50055: P2P 制御 (UTF-8 行指向)
- TCP 50056: P2P データ転送 (`ArrayPool<byte>.Shared.Rent(65536)` の 64KB チャンク)
- Bluetooth RFCOMM サービス UUID `4F46B374-DAAE-4089-AD19-0BCD9F1C426E` (1210M14R10 専用。DynamicCapsule 等の他アプリと共有しない。JSON ヘッダーの `App` は `1210M14R10`): 接続要求・承認・切断の唯一の経路。データ経路の切り替えの合図 (LAN_REQ / WFD_REQ) もここで送る (1 接続 = 1 操作、JSON ヘッダー行 + ペイロード + 応答 1 行。仕様書 5.3 / 5.4)
- TCP 50055 / 50056 と UDP 50057 は接続には使わない (TCP は LINKED 後のデータ経路、UDP は探索の HELLO のみ)。TCP 50055 で接続要求を受け付ける処理や UDP の接続シグナルを復活させない。
- Wi-Fi Direct: RFCOMM で LINKED 後の昇格先。Wi-Fi Direct の IPv4 (`wifi_direct_subnet`、既定 192.168.137.x) 上で TCP 50055 / 50056 をそのまま使う。

### 7.4 コーディング規約
- 名前空間: `_1210M14R10` (アセンブリ名 `1210M14R10`)
- `Nullable` 有効、`ImplicitUsings` 無効 (using は明示する)。
- P/Invoke 宣言は `NativeMethods.cs` に集約する。フックのコールバックは `delegate* unmanaged` + `[UnmanagedCallersOnly]` を用い、デリゲートの GC 回収事故を防ぐ。`[UnmanagedCallersOnly]` 内では例外を外へ出さない。
- 設定値は `AppSettings` (System.Text.Json ソース生成、snake_case) 経由で取得し、ハードコードしない。
- ソースファイルは UTF-8 で保存する。バッチファイルは ASCII のみで記述し CRLF 改行とする。

### 7.5 Wi-Fi Direct (仕様書 5.3 / 9.5)
- 実装は `P2PNetworkEngine.WiFiDirect.cs` に置く。
- 無差別探索は禁止。`DeviceInformation.FindAllAsync` の全件や「最初の候補」から接続先を選ばない。RFCOMM の `WFD_REQ` -> `WFD_READY:<SSID>:<Passphrase>:<BTアドレス>:<IPv4>:<名前>|<名前>` で受け取った名前 (PC 名 / SSID) と完全一致するデバイスだけに接続する (周囲のプリンター / テレビ `DIRECT-xx-...` の誤検出防止)。BT アドレスが RFCOMM の相手と一致しなければ接続しない。
- Publisher / Listener は `WFD_REQ` の受付中 (60 秒) と Wi-Fi Direct 経路で接続している間だけ動かし、常時アドバタイズしない。
- `WiFiDirectDevice` は切断・エラー・受付期限切れ・終了のすべての経路でイベント解除と `Dispose()` を行う。
- 非対応 / Wi-Fi OFF / 失敗時は `[ WARN ] Wi-Fi Direct not supported, falling back to Bluetooth RFCOMM` 等を記録して RFCOMM のまま継続し、リンク消失時もセッションを閉じずに RFCOMM へ切り戻す。
- `settings.json` の `wifi_direct_enabled` が `false` なら昇格しない。

## 8. ビルド・検証コマンド

```
dotnet build -c Debug
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:TieredPGO=true -o ./Publish_Offline
```

- 配布パッケージ作成: `配布用フォルダを最新に更新.bat` (自動化時は `/nopause` 引数)
- カスタムコマンド: `/audit` (規約監査と自動修正), `/publish-offline` (配布 ZIP 作成)
- 実装を変更したら、完了報告の前に必ず `dotnet build` でエラー 0 を確認すること。
