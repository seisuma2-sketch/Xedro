# 1210M14R10 アプリケーション概要書

## 1. 基本情報・製品コンセプト

| 項目 | 内容 |
| :--- | :--- |
| **アプリケーション名** | **1210M14R10** |
| **バージョン** | `1.2.0` (`1210M14R10.csproj`) |
| **対象OS / ランタイム** | Windows 10 / 11 (64-bit) / .NET 10 (`net10.0-windows10.0.19041.0`) + Python 3.10 - 3.12 |
| **アプリ種別** | 超省電力・近接P2Pデータ連携 & 空間ハンドジェスチャー常駐ユーティリティ |
| **デザインテーマ** | サイバーパンク・ミニマリズム (Deep OLED Black `#101214` & Cyber Lime `#84CC16`) |

### プロダクトの目的
**1210M14R10** は、外部クラウドやインターネット回線、ルーター設定を一切必要とせず、手元の複数台の Windows PC 間で**「直感的なファイル・写真・クリップボードの高速共有」**と**「Webカメラを用いた空間ハンドジェスチャー操作」**を提供する常駐型デスクトップ・ユーティリティです。

常駐アプリの課題である「バッテリー消費」と「画面の圧迫」を解決するため、**待機時 0.02W (CPU使用率 0.00%)** の極限省電力設計と、普段は画面から完全に姿を消しマウスを上端に触れた瞬間だけ展開する **4段階のマルチUIモード** を備えています。

---

## 2. コア機能一覧

### (1) 近接P2P高速データ連携 (`P2PNetworkEngine`)
インターネットや同一LANルーターがない環境 (オフライン環境、カフェや大学・オフィスのAP分離Wi-Fi環境) でも、隣り合うPC同士を自動発見して直結します。

- **ゼロ設定の近接PC探索**:
  - Bluetooth Low Energy (BLE) Advertisement (カンパニーID `0x1210`) による Public Bluetooth アドレスの交換と、ペアリング済みPC検出により周辺PCを自動リストアップ (`P2PNetworkEngine.Bluetooth.cs`)。
- **ハイブリッド自動経路昇格 (Bluetooth RFCOMM -> Wi-Fi Direct)**:
  - 接続要求・承認・切断のハンドシェイクは常に確実な **Bluetooth RFCOMM** で実施。
  - リンク確立後、RFCOMM の Out-of-Band シグナリングで相手PC名・SSID・パスフレーズ・BTアドレスを照合し、**Wi-Fi Direct (`192.168.137.x`)** へ自動昇格して大容量ファイルを高速ストリーム転送 (64KBチャンク + SHA-256検証) します (`P2PNetworkEngine.WiFiDirect.cs`)。
  - 万が一 Wi-Fi Direct が切断された場合も、セッションを維持したまま Bluetooth RFCOMM へ自動フォールバックします。
- **信頼済みピアと自動即時リンク (Auto-Link)**:
  - 一度接続が成立したPCは `trusted_peers.json` に記憶され、次回以降は近づくだけでボタン操作・承認操作なしの自動リンク (`AUTO_CONNECT`) が成立します (`P2PNetworkEngine.Trust.cs`)。
- **オフライン・ホットアップデート (HotSync)**:
  - 接続したPC間で `vision_engine.py` や `settings.json` のSHA-256ハッシュを比較し、新しいバージョンへ自動同期・再起動します。

### (2) 空間ハンドジェスチャー操作 (`vision_engine.py` / `VisionEngineHost`)
MediaPipe HandLandmarker (21関節3Dランドマーク) と幾何学的アルゴリズムにより、画面に触れずに空間操作を行えます。

- **スロー送信 (THROW DECK)**:
  - 送信したい写真やファイルを装填し、カメラの前で「手を握ってチャージ (`THROW_CHARGE`) -> 前方へ押し出しながらパッと開く (`THROW_RELEASE`)」ことで、接続中の相手PCへ直感的に投げ込み送信します (`MainWindow.Deck.cs`)。
- **仮想デスクトップ瞬間切替 (SWIPE)**:
  - 手を開いて左右に払う水平スワイプ (`SWIPE_LEFT` / `SWIPE_RIGHT`) で、Windows の仮想デスクトップ (`Ctrl + Win + Left / Right`) を瞬時に切り替えます。
- **認識品質のリアルタイム診断**:
  - `[ WARN ] 照明が暗すぎます`、`[ WARN ] 手をカメラに近づけてください`、`[ WARN ] 認識が不安定です (逆光を避けてください)` といった認識阻害要因を自動判定し、UI上でフィードバックします。

### (3) OS統合・スマート装填ワークフロー (`SystemHookWatcher` / `WindowsIntegration`)
ジェスチャーだけでなく、日常のマウス・キーボード操作からも最速で共有できる複数の導線を備えています。

- **フォト閲覧からの自動装填 & オートウェイク**:
  - Windows 標準の「フォト」アプリで写真を2秒以上開くと、Recent ショートカット解析により非侵入でファイルパスを特定して THROW DECK に自動装填し、カメラを12秒間だけ自動起動します。
- **多様なファイル装填・送信手段**:
  - 画面上部カプセルへのドラッグ&ドロップ (拡大ドロップゾーン対応)、ファイル参照ダイアログ、複数ファイル・フォルダの自動ZIP圧縮転送に対応。
  - エクスプローラーの右クリックメニュー **「送る (Send to)」** からの直接送信にも対応しています。
- **オンデマンド・クリップボード共有**:
  - ボタン押下またはホットキー (既定 `Ctrl+Alt+Shift+C`) により、テキストや画像を相手PCのクリップボードへ即座に転送します (無限ループ防止機構付き、`MainWindow.Clipboard.cs`)。
- **Copilotキー連携**:
  - 新型PCの Copilot キー (`VK_F23`) 等をフックし、ワンタッチで3連サークルゲージHUDを呼び出せます。

---

## 3. 画面モードとUI/UX設計

作業を妨げないよう、用途に応じてシームレスに切り替わる4つの表示モードを搭載しています (`MainWindow.Modes.cs`)。

```mermaid
stateDiagram-v2
    Full: (1) Full (THROW DECK)<br/>1240 x 780 (最大化対応)
    Hud: (2) ThreeRingHud<br/>330 x 175 (3連サークル計器)
    Capsule: (3) MiniCapsule<br/>400 - 440 x 44 (1行ピル型バー)
    Edge: (4) TopEdgeSensor (完全自動隠蔽)<br/>画面占有 0px (上端接触で即座展開)

    Full --> Capsule: カプセル化ボタン
    Full --> Hud: 右クリック / Copilotキー
    Capsule --> Full: ダブルクリック / 展開ボタン
    Capsule --> Hud: リングボタン
    Hud --> Capsule: カプセル化ボタン
    Hud --> Full: 展開 / 全画面ボタン
    Capsule --> Edge: マウス離脱 3.5秒後
    Hud --> Edge: マウス離脱 3.5秒後
    Edge --> Capsule: 画面上端(または下端)にマウス接触
    Edge --> Hud: 画面上端に接触 (直前がHUD時)
```

| モード名 | 基準サイズ | 特徴・主な役割 |
| :--- | :---: | :--- |
| **(1) Full (`THROW DECK`)** | 1240 x 780 | 21関節ハンドレーダー描画、THROW DECK プレビュー、近接ピア一覧、通信・電力テレメトリ、設定パネルを統合したメインコンソール。 |
| **(2) ThreeRingHud** | 330 x 175 | 「通信」「ファイル」「手認識」の3つの状態をスマートウォッチ風リングゲージ (`RingGaugeHost`) と1行ヒントで表示するコンパクトHUD。 |
| **(3) MiniCapsule** | 400 - 440 x 44 | 画面上端 (または下端) にスマートスナップする1行ピル型バー。カプセル単体でのクイックPC接続リスト展開、拡大ドロップゾーン、ミニ承認、受信カード表示が可能。 |
| **(4) TopEdgeSensor** | 完全自動隠蔽 | 格納中はウィンドウを完全に非表示 (`Hide`) にし、ブラウザのタブ操作等を一切邪魔しません。専用スレッドの `EdgeRevealHook` により画面端へのマウス接触を検知して0秒で復帰します。 |

- **マルチモニター & ディスプレイ構成変更への追従** (`MainWindow.MultiMonitor.cs`):
  - どのモニターの上端に触れてもそのモニターへ展開し、複製・拡張の切り替えや解像度変更時 (`WM_DISPLAYCHANGE`) にも自動で画面内へ再配置されます。
- **仮想デスクトップ追従** (`MainWindow.VirtualDesktop.cs`):
  - コンパクト表示中は全仮想デスクトップに常駐し、Full 表示中も仮想デスクトップ切り替え時に現在のデスクトップへ自動追従します。

---

## 4. システムアーキテクチャ & 極限省電力技術

C# WPF メインプロセスと Python ビジョンエンジンを分離し、ローカル UDP (ポート `50060` / `50061`) で連携する2プロセス構成を採用しています。

```mermaid
flowchart LR
    subgraph CSharp ["C# WPF メインプロセス (.NET 10)"]
        UI["MainWindow / 4段階UI\n(DrawingVisual ゼロアロケーション描画)"]
        P2P["P2PNetworkEngine\n(BLE / RFCOMM / Wi-Fi Direct)"]
        HOOK["SystemHookWatcher\n(WinEvent / LowLevel Hook)"]
        PWR["PowerMonitor & EcoQoS\n(Eコア固定 / 効率モード)"]
    end

    subgraph Python ["Python ビジョンエンジン (vision_engine.py)"]
        CAM["OpenCV DirectShow\n(320x240 / 適応型FPS)"]
        MP["MediaPipe HandLandmarker\n(1スレッド推論 / モーションゲート)"]
        WAIT["OSカーネル凍結待機\n(カメラ物理切断 + recvfrom)"]
    end

    UI <-->|"UDP 50060 / 50061\n(エッジトリガー通信)"| Python
    HOOK --> UI
    P2P <-->|"Bluetooth / Wi-Fi Direct"| PEER["近接 Windows PC"]
```

### 省電力を支える10の技術要素
1. **カメラ物理切断 & OSカーネル凍結**: 手未検出から10秒経過で `cap.release()` によりUSBカメラの給電を物理切断し、ソケットのブロッキング待機 (`recvfrom`) に入ることで待機時 CPU 0.00%・推定消費電力 **0.02W** を達成。
2. **EcoQoS (効率モード) 二重適用**: C#側 (`EcoQos.cs`) とPython側の双方から `IDLE_PRIORITY_CLASS` と `ProcessPowerThrottling` を適用し、CPUの不要なクロック上昇を抑制。
3. **高効率コア (Eコア) アフィニティ固定**: ハイブリッドCPU環境でバックグラウンド推論をEコアに限定。
4. **推論1スレッド厳格制限**: OpenMP / TensorFlow / OpenCV のスレッド数を `1` に固定し、CPUパッケージのC-State (省電力睡眠) を維持。
5. **適応型フレームレート & モーションゲート**: アクティブ時 15FPS、手が静止中は 7.5FPS、手未検出時は 5FPS + 80x60 差分モーションゲートにより静止画での推論をスキップ。
6. **エッジトリガーIPC**: 手が写っていない間はUDPパケットを一切送信せず、UIスレッドのディスパッチ負荷をゼロに維持。
7. **WPF ゼロアロケーション描画**: `AllowsTransparency="False"` を厳守し、`HandRadarHost` や `RingGaugeHost` は Freeze 済みブラシと `StreamGeometry` で毎フレームのメモリアロケーションをゼロに抑制。
8. **片側カメラ起動の原則**: 送信側PCのみカメラを起動し、受信側PCではカメラを起こさない (`wakeCamera: false`)。
9. **モダンスタンバイ連動**: ディスプレイOFFやスリープ移行 (`GUID_CONSOLE_DISPLAY_STATE`) を検知すると、即座にカメラ・探索・計測タイマーを停止 (`MainWindow.Power.cs`)。
10. **ランタイム外部プロセス呼び出しゼロ**: `cmd` や `PowerShell`、`netsh` 等の重い外部プロセスをランタイム中に一切起動せず、すべて Win32 P/Invoke (`NativeMethods.cs`)・WinRT・COM API で直接処理。

---

## 5. 配布・導入・メンテナンス基盤

エンドユーザーが特別な環境構築なしで導入・運用できる仕組みが整えられています。

- **スタンドアロン配布とインストーラー**:
  - .NET 10 単一ファイルパブリッシュ (Tiered PGO有効) に加え、`prepare_python_runtime.bat` による埋め込み Python ランタイム同梱、`make_velopack_release.bat` による **Velopack インストーラー (`Setup.exe`) およびポータブル版** の生成に対応。
- **GitHub Releases 自動更新 (`AppUpdater.cs`)**:
  - 周期ポーリングを行わず、起動時・ネットワーク接続復帰時・手動確認時のみ GitHub Releases を確認し、バックグラウンドで差分ダウンロード&再起動適用を実行。
- **ファイアウォール自動診断 (`FirewallInspector.cs`)**:
  - Wi-Fi Direct 通信時にパブリックネットワークの着信が Windows ファイアウォールでブロックされている場合、COM API で非侵入診断を行い、同梱の `firewall_allow.bat` による許可設定を分かりやすく案内します。
- **GUI設定パネル (`MainWindow.Settings.cs`)**:
  - ジェスチャー感度プリセット (高感度 / 標準 / 誤反応防止)、カメラ選択、保存先フォルダ、Windowsスタートアップ登録、「送る」メニュー登録、信頼済みPCリセットなどをアプリ内からワンクリックで設定可能です。

---

## 6. 主要ソースファイル構成

| ファイル名 | 役割 |
| :--- | :--- |
| `App.xaml` / `App.xaml.cs` | エントリポイント、Velopack フック、単一インスタンス制御、「送る」パイプ連携 |
| `MainWindow.xaml` / `MainWindow.xaml.cs` | メインウィンドウ制御、IPC連携、状態管理 |
| `MainWindow.Modes.cs` | 4段階表示モード (Full / ThreeRingHud / MiniCapsule / TopEdgeSensor) とスマートスナップ |
| `MainWindow.MultiMonitor.cs` | 完全自動隠蔽 (`EdgeRevealHook`)、マルチモニター・ディスプレイ構成変更追従 |
| `MainWindow.VirtualDesktop.cs` | 仮想デスクトップピン留め・追従制御 |
| `MainWindow.Deck.cs` | THROW DECK のファイル装填・プレビュー・スロー送信制御 |
| `MainWindow.Received.cs` | 受信ファイルカード表示・即時オープン処理 |
| `MainWindow.Clipboard.cs` | オンデマンド・クリップボード送受信 |
| `MainWindow.Settings.cs` | GUI設定画面・プリセット反映・環境設定保存 |
| `MainWindow.Update.cs` / `AppUpdater.cs` | Velopack 自動更新確認・ダウンロード・適用制御 |
| `MainWindow.Power.cs` / `PowerMonitor.cs` | バッテリー放電計測、モダンスタンバイ連動 |
| `P2PNetworkEngine.cs` | P2P通信コア、TCP 制御/データ転送、HotSync |
| `P2PNetworkEngine.Bluetooth.cs` | BLE アドバタイズ/パッシブ監視、Bluetooth RFCOMM サーバー/クライアント |
| `P2PNetworkEngine.WiFiDirect.cs` | Wi-Fi Direct Out-of-Band 昇格・ペアリング・フォールバック制御 |
| `P2PNetworkEngine.Trust.cs` | 信頼済みピア管理 (`trusted_peers.json`) と自動リンク (`AUTO_CONNECT`) |
| `FirewallInspector.cs` | Windows ファイアウォール COM 診断 |
| `VisionEngineHost.cs` / `VisionFrame.cs` | Python ビジョンエンジンのプロセス管理・UDP パケット解析 |
| `vision_engine.py` | OpenCV + MediaPipe ジェスチャー認識、動的FPS、カーネル凍結待機 |
| `HandRadarHost.cs` / `RingGaugeHost.cs` | `DrawingVisual` によるゼロアロケーション描画ホスト |
| `SystemHookWatcher.cs` / `EdgeRevealHook.cs` | WinEvent フック (フォト検知)、低レベルキーボード・マウスフック |
| `EcoQos.cs` / `NativeMethods.cs` | EcoQoS 適用、Eコアアフィニティ計算、Win32 P/Invoke 集約 |
| `AppSettings.cs` / `AppPaths.cs` | `settings.json` シリアライズ (Source Generator)、パス解決 |

