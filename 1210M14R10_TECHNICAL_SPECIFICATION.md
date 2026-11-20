# 1210M14R10 システム技術仕様書 & アーキテクチャ引き継ぎ書
## 超省電力（待機 0.02W / 稼働 0.7W）空間ジェスチャー P2P 転送システム

---

## 1. システム概要 & プロダクトコンセプト

### 1.1 プロダクトの目的と中核機能
「**1210M14R10**」は、Windows環境において外部クラウドやインターネット回線を一切介さず、完全ローカル環境で以下の機能を提供するハイテク・ユーティリティアプリケーションです。

1. **空間ハンドジェスチャー操作（THROW DECK & 仮想デスクトップ切替）**:
   - Webカメラで認識した手の動作（21関節ランドマーク）から、写真やファイルを「手で掴んで溜め、前方へ放って送信（スロー送信）」する空間直感操作。
   - 手を開いて左右に払う水平スワイプにより、「Windows仮想デスクトップ（Ctrl + Win + ← / →）」を瞬間切替。
2. **近接P2P高速データ連携（P2PNetworkEngine）**:
   - Bluetooth Low Energy (BLE) Advertisement（Public Bluetooth アドレス交換）と UDPローカルブロードキャスト、ペアリング済みPC一覧によるゼロ設定近接PC自動検知。
   - 接続要求・承認・切断は常に Bluetooth（BLE で探索 / Classic RFCOMM で接続）で行い、LAN や UDP は接続に使わない。
   - 既定（`allow_lan_path = false`）では通常の LAN（ルーター経由の Wi-Fi / Ethernet）を使わず、**Bluetooth（BLE + RFCOMM）と Wi-Fi Direct（`192.168.137.x`）だけ** の近接ダイレクト通信とする。接続後のデータ経路は **Wi-Fi Direct > Bluetooth RFCOMM**（`allow_lan_path = true` の時だけ LAN TCP を最優先に加える）。
   - 学内 Wi-Fi の AP 分離やオフライン環境では、RFCOMM で相手の Wi-Fi Direct 名を受け取り、名前の完全一致で Wi-Fi Direct へ自動昇格して高速転送を行う。Wi-Fi Direct 非対応時や失敗時は RFCOMM だけでファイル転送・クリップボード同期を完結する（5.3）。
   - オフライン・ホットアップデート（HotSync）：接続したPC間で `vision_engine.py` や `settings.json` のSHA-256ハッシュを比較し、最新コードへ自動同期。
     - 2026-11-09 セキュリティ修正: HotSync の対象は `settings.json` だけ (`vision_engine.py` は相手から上書きさせない)。`settings.json` も丸ごとは置き換えず、ジェスチャー / 見た目 / ビジョンの fps としきい値 / 転送モード / 電力の推定値などの安全な項目だけを `AppSettings.MergeSafeHotSyncSettings` で取り込む (Python の実行ファイル / モデル / 更新の取得元 / 受信の保存先 / ポート / サブネット / LAN 経路は常にこの PC の値)。
3. **ゼロ電力イベント駆動型オートウェイク（SystemHookWatcher）**:
   - Windows標準のフォトアプリ等で画像が開かれた瞬間（`EVENT_SYSTEM_FOREGROUND` + Recent `.lnk` 解析）や、クリップボード更新（`WM_CLIPBOARDUPDATE`）を検知し、カメラを必要な12秒間だけ自動起床（オートウェイク）。
   - Copilotキー（`VK_F23 = 0x86` / Win+Shift+F23）を横取りし、3連サークルゲージHUDを展開。
4. **極限省電力設計（0.02W 待機 / 0.7W 稼働）**:
   - Windows 11 EcoQoS（効率モード）、CPUアフィニティマスク（Eコア固定）、推論スレッド数1制限、手未検出時のカメラ物理切断＆OSカーネル凍結（`recvfrom` ブロッキング待機）、適応型FPS（5FPS ⇄ 15FPS）、WPF `DrawingVisual` ゼロアロケーション描画の徹底。

### 1.2 全体アーキテクチャ構成図

```mermaid
graph TD
    subgraph UI_Process ["【C# WPF メインプロセス (net10.0-windows10.0.19041.0)】"]
        UI1["MainWindow (UI表示 / 状態管理 / HUD)"]
        UI2["DrawingVisual Host (ゼロアロケーション ホログラム描画)"]
        UI3["SystemHookWatcher (Win32 WinEventHook / Clipboard / LowLevelKB)"]
        UI4["P2PNetworkEngine (WinRT BLE / Wi-Fi Direct / Bluetooth RFCOMM / TCP Socket)"]
        UI5["PowerMonitor (NtPowerInformation / バッテリー放電監視)"]
    end

    subgraph IPC_Sockets ["【プロセス間通信 (Loopback UDP)】"]
        UDP1["UDP 50060: ジェスチャー・ランドマーク ストリーム (Py -> C#)"]
        UDP2["UDP 50061: カメラ起動/スリープ/モード 制御コマンド (C# -> Py)"]
    end

    subgraph Vision_Process ["【Python ビジョンエンジン (vision_engine.py)】"]
        PY1["Self-EcoQoS Lock (IDLE_PRIORITY_CLASS + ProcessPowerThrottling)"]
        PY2["OpenCV CAP_DSHOW (320x240 @ 15FPS, Buffer=1)"]
        PY3["MediaPipe Tasks HandLandmarker (RunningMode.VIDEO, Float16)"]
        PY4["GestureAnalyzer (動的EMA平滑化, ヒステリシス判定, 幾何演算)"]
        PY5["Kernel Blocking Wait (recvfrom ブロッキング休止: CPU 0.00%)"]
    end

    subgraph OS_Hardware ["【Windows OS & ハードウェア層】"]
        HW1["Webカメラ (DirectShow / USB給電)"]
        HW2["CPU (Intel Hybrid: Pコア睡眠 / Eコア高効率駆動)"]
        HW3["Bluetooth (BLE / Classic RFCOMM) アダプタ"]
        HW6["Wi-Fi アダプタ (802.11 LAN / Wi-Fi Direct Virtual Adapter 192.168.137.x)"]
        HW4["DWM (Desktop Window Manager) / DirectX"]
        HW5["バッテリーコントローラ (ACPI / Smart Battery)"]
    end

    UI1 <-->|コマンド / ストリーム| IPC_Sockets
    IPC_Sockets <--> Vision_Process
    UI3 -->|OSフック| OS_Hardware
    UI4 <-->|BLE 探索 / RFCOMM 接続・Out-of-Band シグナル| HW3
    UI4 <-->|LAN TCP 50055/50056 / Wi-Fi Direct 昇格後の TCP| HW6
    UI5 -->|CallNtPowerInformation| HW5
    PY2 <-->|USBビデオキャプチャ| HW1
    PY1 -.->|Eコア限定 / 効率モード| HW2
    UI2 -->|DirectContext描画| HW4
```

---

## 2. 使用技術スタック一覧 & バージョン詳細

### 2.1 コア基盤 & 言語仕様
| 項目 | 採用技術 / 仕様 | 詳細・バージョン | 採用理由・役割 |
| :--- | :--- | :--- | :--- |
| **言語 / ランタイム** | **C# 13 / .NET 10** | `net10.0-windows10.0.19041.0` | 最新ランタイムによるTiered PGO最適化、ゼロアロケーションAPI、WinRT相互運用。 |
| **UIフレームワーク** | **WPF (Windows Presentation Foundation)** | .NET 10 WPF | DirectX直接合成、柔軟なベクター描画、カスタムWindowChromeによるGPU負荷最小化。 |
| **配布 / 更新** | **Velopack** | Version `1.2.161` | インストーラ作成、デルタ更新、ポータブル単一バイナリ生成。 |
| **ビジョン言語** | **Python 3.10〜3.12** | 64-bit Windows版 | MediaPipe Tasks API および OpenCV の高速ネイティブ推論パイプライン。 |

### 2.2 ライブラリ & 外部コンポーネント
| モジュール名 | バージョン/提供元 | 用途・呼び出し方式 |
| :--- | :--- | :--- |
| **mediapipe** | `mediapipe.tasks.python.vision` | `HandLandmarkerOptions` (RunningMode.VIDEO)、21点3Dランドマーク検出。 |
| **hand_landmarker.task** | MediaPipe 公式 (Float16) | 7.8MBの軽量TFLiteモデル。存在しない場合は自動URLダウンロード。 |
| **opencv-python (cv2)** | 4.8+ | `cv2.VideoCapture(index, cv2.CAP_DSHOW)`、低遅延320x240キャプチャ。 |
| **Windows.Devices.Bluetooth** | Windows 10/11 SDK (WinRT) | `BluetoothLEAdvertisementPublisher` / `Watcher`（近接ビーコン送受信）、`BluetoothAdapter`（Public アドレス取得）、`BluetoothDevice`。 |
| **Windows.Devices.Bluetooth.Rfcomm** / **Windows.Networking.Sockets** | Windows 10/11 SDK (WinRT) | `RfcommServiceProvider` + `StreamSocketListener`（RFCOMM サーバー）、`StreamSocket`（RFCOMM クライアント）。 |
| **Windows.Devices.WiFiDirect** / **Windows.Devices.Enumeration** | Windows 10/11 SDK (WinRT) | `WiFiDirectAdvertisementPublisher`, `WiFiDirectConnectionListener`, `WiFiDirectDevice`, `DeviceWatcher`（Out-of-Band 昇格、相手名完全一致探索、プッシュボタン自動承諾）。無差別探索は行わない（5.3 / 9.5）。 |
| **Windows.Devices.Radios** | Windows 10/11 SDK (WinRT) | 起動時に Bluetooth ラジオが OFF なら ON にする。 |
| **bthprops.cpl** | Win32 (P/Invoke) | `BluetoothFindFirstDevice` / `BluetoothFindNextDevice`、ペアリング済みPCの列挙。 |
| **System.Text.Json** | .NET 標準 | 高速UTF-8 JSONシリアライズ/デシリアライズ。 |
| **System.IO.Compression** | .NET 標準 | `ZipArchive` によるフォルダ丸ごと圧縮転送。 |

### 2.3 ネイティブ Win32 / NT API インポート一覧
本システムは、外部プロセス（PowerShell, cmd, arp, netsh等）をランタイム中に一切呼び出さず、すべてメモリ上のWin32 APIを直接P/Invoke実行します。

```csharp
// 【電源・電力監視】
CallNtPowerInformation(5, ...); // powrprof.dll (SYSTEM_BATTERY_STATE: 放電レートRate, 残容量MWh)
GetSystemPowerStatus(...);       // kernel32.dll (AC電源接続状態, バッテリー残量%)

// 【省電力・プロセス制御】
SetProcessInformation(hProcess, ProcessPowerThrottling, ...); // EcoQoS (効率モード)
SetPriorityClass(hProcess, IDLE_PRIORITY_CLASS);              // アイドル優先度 (タスクマネージャの緑葉っぱに必須)
SetProcessAffinityMask(hProcess, affinityMask);                // Eコア (高効率コア) への強制固定

// 【ウィンドウ合成・最前面表示】
SetWindowPos(hWnd, HWND_TOPMOST, ...); // DWM最前面配置
GetWindowLong / SetWindowLong(...);     // WS_EX_TOOLWINDOW, WS_EX_TOPMOST

// 【空間操作・仮想キー】
keybd_event(VK_CONTROL / VK_LWIN / VK_LEFT / VK_RIGHT, ...); // 仮想デスクトップ高速切替

// 【システムフック (待機電力0W)】
SetWinEventHook(EVENT_SYSTEM_FOREGROUND, ...); // フォトアプリ検知
AddClipboardFormatListener(hWnd);              // クリップボード監視 (WM_CLIPBOARDUPDATE)
SetWindowsHookEx(WH_KEYBOARD_LL, ...);         // 低レベルKBフック (Copilotキー VK_F23 吸収)
```

---

## 3. 省電力技術の徹底解剖（アーキテクチャ・コード根拠）

本プロジェクト最大の強みは、**「常駐待機時の消費電力を極限（0.02W / CPU 0.00%）に抑えつつ、必要な瞬間だけミリ秒単位でフル稼働し、不要になれば即座にカメラと推論を完全切断する」** という徹底した電力管理です。

### 3.1 【実測値検証】待機時（Sleep） vs 稼働時（Active）の電力・CPU対比

実測ログ（`power_consumption_log.csv`）に基づく厳格なファクトデータです。

| 動作状態 | アプリ推定消費 (W) | PC実測放電 (W) | C# CPU (%) | Python CPU (%) | カメラUSB | 無線・ネットワーク状態 |
| :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| **スリープ (OFF)** | **0.02 W** | **5.0 W 〜 7.6 W** | **0.00%** | **0.00%** | **物理切断** | 待機 (ポーリング完全停止) |
| **ミニカプセル** | **0.03 W** | **5.2 W 〜 6.5 W** | **0.25%** | **0.00%** | **物理切断** | 待機 (シグナル待機) |
| **稼働時 (Active 15FPS)** | **0.47 W 〜 0.70 W** | **10.5 W 〜 15.2 W** | **0.42% 〜 1.67%** | **0.43% 〜 2.27%** | **通電** | 待機 / ソケット送受信 |

> [!IMPORTANT]
> **「アプリ消費 0.5W」なのに「PC実測放電が 10W〜15W」になる物理的理由**:
> - ノートPCのベースライン消費（液晶バックライト、マザーボード、DWM、OSバックグラウンド）: **約 5W〜6W**
> - WebカメラのUSBバス給電 ＆ カメラ内部ISP（画像処理プロセッサ）のハードウェア発熱: **約 0.8W〜1.5W**
> - カメラフレームの取り込みと推論によるCPU/GPUクロックの上昇: **約 4W〜7W**
> アプリ単体の純粋な演算負荷は 0.5W〜0.7W ですが、カメラを通電させてフレームを流すだけでハードウェア全体として 10W超に達します。そのため、**「手が写っていない時はUSBカメラを物理切断して待機する」** ことが省電力の絶対条件となります。

---

### 3.2 省電力機構 ①：Windows 11 EcoQoS（効率モード）の二重適用

MediaPipeやOpenCVのようなAI・画像処理プロセスは、放置するとWindowsスケジューラが高負荷と判定し、CPUクロックをTurbo Boost（最大周波数）まで引き上げてしまいます。
本システムでは、**C#側からの外部指定** と **Pythonプロセス自身による内部指定** の両面で EcoQoS を強制適用しています。

```python
# 【vision_engine.py: 起動直後に自己ロック】
def apply_self_eco_qos():
    kernel32 = ctypes.windll.kernel32
    h_proc = kernel32.GetCurrentProcess()
    # IDLE_PRIORITY_CLASS (0x40) がタスクマネージャの「緑の葉っぱ（効率モード）」点灯に必須
    kernel32.SetPriorityClass(h_proc, 0x00000040)

    class PROCESS_POWER_THROTTLING_STATE(ctypes.Structure):
        _fields_ = [("Version", wintypes.DWORD), ("ControlMask", wintypes.DWORD), ("StateMask", wintypes.DWORD)]

    throttle = PROCESS_POWER_THROTTLING_STATE()
    throttle.Version = 1
    throttle.ControlMask = 0x1  # PROCESS_POWER_THROTTLING_EXECUTION_SPEED
    throttle.StateMask = 0x1
    kernel32.SetProcessInformation(h_proc, 4, ctypes.byref(throttle), ctypes.sizeof(throttle))
```

```csharp
// 【MainWindow.xaml.cs: C#側からもプロセスハンドルに対して強制適用】
private static void ApplyEcoQosToHandle(IntPtr hProcess, bool enable)
{
    SetPriorityClass(hProcess, IDLE_PRIORITY_CLASS);
    var throttleState = new PROCESS_POWER_THROTTLING_STATE
    {
        Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
        ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
        StateMask = enable ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0
    };
    SetProcessInformation(hProcess, ProcessPowerThrottling, ref throttleState, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
}
```

---

### 3.3 省電力機構 ②：Eコア（高効率コア）固定アフィニティマスク

Intel第12世代以降（Alder Lake, Raptor Lake, Meteor Lake等）のCPUは、高性能な「Pコア」と省電力な「Eコア」のハイブリッド構成となっています。
推論がPコアで動くと数ワットの電力を消費するため、C#側で論理プロセッサ後半のコア（Eコア）だけに実行を制限するアフィニティマスクを適用しています。

```csharp
// 【MainWindow.xaml.cs: 729〜740行目】
int procCount = Environment.ProcessorCount;
if (procCount >= 4)
{
    long affinityMask = 0;
    int startCore = procCount / 2; // 後半コア (Eコア) を選択
    for (int i = startCore; i < procCount; i++)
    {
        affinityMask |= (1L << i);
    }
    SetProcessAffinityMask(_pythonProcess.Handle, (IntPtr)affinityMask);
}
```

---

### 3.4 省電力機構 ③：推論スレッド数の 1スレッド厳格制限

MediaPipe（TFLite）やOpenCVは、デフォルトでCPUの全論理コア数分のスレッドを生成しようとします。全コアが起床するとCPUパッケージ全体のC-State（省電力睡眠状態）が破壊されます。
本システムでは、Pythonスクリプトの先頭で環境変数およびAPIにより推論スレッドを「1」に固定しています。

```python
# 【vision_engine.py: 18〜21行目, 36行目】
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["TF_NUM_INTRAOP_THREADS"] = "1"
os.environ["TF_NUM_INTEROP_THREADS"] = "1"
cv2.setNumThreads(1)
```

---

### 3.5 省電力機構 ④：カメラ物理切断 & OSカーネル凍結（CPU 0.00%保証）

手が未検出のまま 10〜12秒経過するか、C#から `SLEEP` コマンドを受信すると、Pythonプロセスは以下を実行します。

1. `cap.release()` を呼び出し、**USBカメラデバイスの物理ハンドルを解放**（カメラの通電LEDが消灯、USBバス給電停止）。
2. `cmd_sock.setblocking(True)` に設定し、**`data, _ = cmd_sock.recvfrom(1024)` で無限ブロッキング待機**。
3. OSカーネルレベルでスレッドが実行キューから外れて睡眠状態に入るため、**CPU使用率は測定限界の完全 0.00% に凍結**されます。

```mermaid
sequenceDiagram
    autonumber
    participant CSharp as C# WPF メイン
    participant Py as Python ビジョン
    participant Cam as Webカメラ (USB)
    participant Kernel as Windows カーネル

    Note over CSharp, Py: 【通常稼働中 (Active 15FPS)】
    Py->>Cam: フレーム読み取り
    Py->>CSharp: UDP 50060 (ジェスチャーデータ)

    Note over Py: 手未検出が12秒継続 または SLEEP要求
    Py->>Cam: cap.release() (物理切断・給電OFF)
    Py->>CSharp: UDP 50060 (status: SLEEP)
    Py->>Kernel: cmd_sock.recvfrom() [ブロッキング待機]
    Note over Py, Kernel: ★ スレッド完全凍結 (CPU 0.00% / 電力 0.02W)

    Note over CSharp: 写真を開く / クリップボード更新 / 画面クリック
    CSharp->>Kernel: UDP 50061 (cmd: WAKE)
    Kernel-->>Py: recvfrom 復帰
    Py->>Cam: open_camera_reliably() (DirectShow再初期化)
    Py->>CSharp: UDP 50060 (status: AWAKE)
```

---

### 3.6 省電力機構 ⑤：適応型ダイナミックフレームレート（Adaptive Dynamic FPS）

カメラ稼働中（Active時）であっても、画角に手が写っていない時間（探索モード）に高フレームレートで動かすのは電力の無駄です。
本システムでは、**手の有無に応じてFPSを動的に切り替えます**。

- **手が検出されている瞬間**: **15.0 FPS**（遅延のない快適なジェスチャー操作）
- **手が未検出の間（スリープまでのカウントダウン中）**: **5.0 FPS**（間引き探索モード。CPUとカメラISPの負荷を60%削減）

```python
# 【vision_engine.py: 1143〜1148行目】
dynamic_fps = 15.0 if (landmarks is not None) else 5.0
elapsed = time.time() - frame_start_time
target_interval = 1.0 / dynamic_fps
sleep_needed = target_interval - elapsed
if sleep_needed > 0.002:
    time.sleep(sleep_needed)
```

---

### 3.7 省電力機構 ⑥：手未検出時のUDPパケット抑制（エッジトリガー送信）

毎フレームUDPパケットをローカル送信すると、C#側の `UdpClient.ReceiveAsync` や `Dispatcher.Invoke` が毎秒数十回発火し、WPFのUIスレッド負荷が増大します。
`vision_engine.py` では、手が写っていない間はパケットを垂れ流さず、**「手あり」から「手なし」に変化した最初の1回だけ空パケットを送信し、その後は完全無送信**を維持します。これによりC#側のアイドル時CPU使用率が 0.00% に張り付きます。

---

### 3.8 省電力機構 ⑦：WPF `DrawingVisual` によるゼロアロケーション描画

旧バージョンのWPF実装では、Canvas上に 105個以上のShape要素（`Line` 63本、`Ellipse` 42個）を配置し、毎フレームそれらの座標プロパティを更新していました。これはWPFのDependencyProperty通知とLayout Passを大量に発生させ、DWM（Desktop Window Manager）とGPUのクロックを吊り上げていました。

現行コードでは、**単一の `DrawingVisual` と `StreamGeometry` による直接レンダリングへ刷新**されています。

```csharp
// 【MainWindow.xaml.cs: 256〜321行目, 1932〜1967行目】
// 事前にフリーズ（Freeze）された再利用ブラシ・ペン (通知オーバーヘッド0)
private static readonly SolidColorBrush s_brushPalmPolygon = CreateFrozenBrush(Color.FromArgb(24, 132, 204, 22));
private static readonly Pen s_penPalmOutline = CreateFrozenPen(Color.FromArgb(80, 163, 230, 53), 1.0);
private readonly StreamGeometry _reusablePalmGeometry = new();
private readonly Point[] _radarPts = new Point[21]; // 毎フレームのnewを禁止

using (var dc = _radarVisualHost.Visual.RenderOpen())
{
    // 1. 手のひらポリゴン描画
    _reusablePalmGeometry.Clear();
    using (var ctx = _reusablePalmGeometry.Open())
    {
        ctx.BeginFigure(_radarPts[0], true, true);
        ctx.LineTo(_radarPts[5], true, true);
        ctx.LineTo(_radarPts[9], true, true);
        ctx.LineTo(_radarPts[13], true, true);
        ctx.LineTo(_radarPts[17], true, true);
    }
    dc.DrawGeometry(s_brushPalmPolygon, s_penPalmOutline, _reusablePalmGeometry);

    // 2. 21ボーン二重線描画
    for (int i = 0; i < HandConnections.Length; i++)
    {
        dc.DrawLine(glowPen, _radarPts[HandConnections[i].Item1], _radarPts[HandConnections[i].Item2]);
        dc.DrawLine(corePen, _radarPts[HandConnections[i].Item1], _radarPts[HandConnections[i].Item2]);
    }
    // 3. 関節リング描画
    ...
}
```

---

### 3.9 省電力機構 ⑧：片側カメラ起動の原則（One-Side Camera Wake）

P2P通信で相手PCから写真やファイルを受信した際、受信側PCのカメラを勝手に起動すると相手の電力まで消費してしまいます。
本システムでは、**「スロー送信を行う側（送信側）のPCでのみカメラを12秒起動し、受信側PCではカメラを休止状態（0.00W）のまま維持する」** という厳格なポリシー（`wakeCamera: false`）を徹底しています。

---

### 3.10 省電力機構 ⑨：多段階省電力UIモード & 自動エッジ格納

画面の専有面積や描画頻度を減らすため、4段階の表示モードを用意しています。

| モード名 | サイズ (px) | 用途・特徴 | 待機電力 |
| :--- | :---: | :--- | :---: |
| **Full (THROW DECK)** | 1240 × 780 | 写真プレビュー、P2Pピア管理、操作ガイド、HUD統合画面 | 約 0.03W |
| **ThreeRingHud** | 330 × 175 | 3連サークルゲージ（通信 / ファイル / 手認識）+ 1 行ヒント、常駐コンパクトHUD | 約 0.02W |
| **MiniCapsule** | 430 - 470 × 44 | 画面上部 (スナップ先) に浮かぶ1行ピル型バー。普段の最小化形態 | **0.02W** |
| **TopEdgeSensor** | 320 × 8 | 最上部中央に極小バーとして潜伏。マウスホバーで即座にカプセル展開 | **0.01W** |
| **FloatingOrb** | 72 × 72 (本体 50) | デスクトップに常駐する 1 等星のオーブ。クリックでカプセル、ダブルクリックで Full (2026-11-04 追加) | **0.01W** |

- **フローティングオーブ (FloatingOrb) / カラーテーマ / 右クリック メニュー** (2026-11-04、ユーザー指示。`MainWindow.Orb.cs` / `MainWindow.CompactMenu.cs` / `CapsuleTheme.cs`):
  - 自動格納の形: ピン留め OFF のカプセル / リングがマウス離脱から 3.5 秒で格納される時、`ui.idle_form` が `"edge"` (既定) なら従来どおり画面の端へ完全に隠し、`"orb"` なら直径 50 px のオーブを残す。右クリック メニューからいつでもオーブにもできる。
  - 格納しない条件: ピン留め ON、送受信中 (`_throwSending` / `_receiving`)、承認待ち、受信カードの表示中、ドロップ中、カメラ起床中。オーブ表示中に承認要求が来たら即座に MiniCapsule へ展開して承認させ (期限切れの拒否を防ぐ)、受信カードもカプセルへ展開して出す。
  - 2026-11-09 の改訂 2 (天体アストロラーベ & 高精細 1 等星オーブ、オーブ直接切替ボタン。下の記述と食い違う点はこちらを正とする):
    - Full のタイトルバー (3連リング | カプセル | オーブ | 最大化 | 閉じる)、3連リングのヘッダー、ミニカプセルの右端のボタン列に「オーブ」(1 クリックで FloatingOrb) を追加。アイコンは正円のリング + 中心の四芒星の Path。カプセルの幅は 430 - 470 px。
    - 背景 (`GlassRadial`) はディープ・コスモスの 4 段 (0.0 = Mix(glassTop, accent, 0.28) / 0.55 = Mix(glassBottom, glassTop, 0.65) / 0.85 = Mix(glassTop, accent, 0.45) / 1.0 = Mix(accent, 白, 0.15))。その上に左上から右下へのバイカラーの星雲のヴェール (`NebulaBrush`、副色 = Mix(accent, #8B5CF6, 0.45)、アルファ 0x38 -> 0x00)。
    - 天体アストロラーベ: 衛星の軌道リング (半径 - 8、0.75 px、アルファ 0x38)、-30 度 / +60 度に傾けた天球の楕円 2 本 (長半径 0.72、短半径 0.26、0.7 px、アルファ 0x2E の純白 -> テーマ色)、外周の 12 方向の目盛り (半径 - 5.5 から - 3.0、0.8 px、アルファ 0x50)。黄金角で並べた 14 個の星屑 (半径 0.7 - 1.3、白 / テーマの淡い色)。
    - 光条は二次ベジェ曲線の凹んだダイヤモンド (中心の近くはふくよかで、先端へ針のように細い)。待機中 (常駐) も 8 方向の光条・純白のコアライン・恒星ハローをすべて描く (長さ = 半径の 78%、明るさ 0.82)。1 等星は長さ 92%、外側に第 2 の光輪。深夜は明るさ 0.5。コアは 0.0 - 0.28 を純白、0.55 でコア色、1.0 で透明。
    - 衛星ドット (周辺 PC) は伴星: 外側のにじみ + 光彩リング (半径 4.4) + 純白 (接続中の相手はアクセント色) の中心核 (半径 2.1) + 片側 4.5 px の極細の十字フレア。
    - どれも Frozen の Brush / Pen / Geometry をサイズが変わった時だけ作り、待機中は状態が変わった時に 1 回だけ描く (0 FPS)。
  - 2026-11-09 の改訂 (UI_REDESIGN_FOR_CLAUDE.md 2.3.1 / Step 2.5。下の 1.3.6 までの記述と食い違う点はこちらを正とする):
    - ウィンドウは本体と同じ 78 x 78 の正円 (`CreateEllipticRgn(0, 0, size + 1, size + 1)`) だけに抜く。円の外へ十字のひし形 (`CreatePolygonRgn`) を突き出すのをやめた (透明へ消える光条の先端にウィンドウ背景の黒が出て、白い背景の上で黒い針 / 突起に見えたため)。
    - `OrbRoot` の不透明度は常に 1.0。待機中 0.48 / 深夜 0.35 へのフェードは廃止 (AllowsTransparency = False のウィンドウで子要素の不透明度を下げると、デスクトップではなくウィンドウ背景の黒が混ざって濁るため)。待機中 / 1 等星 / 深夜の違いは星の明るさと大きさだけ (待機中: 光条の明るさ 0.42・コア半径 7.5、深夜: 0.22・6.0、1 等星: 1.0・11)。
    - 外周リングは Margin 0 / CornerRadius 39 / 太さ 2.5 (装填中 3.0) で円の最外周まで覆う (楕円の領域の階段状の境界に暗いガラスを出さない)。
    - オーブのガラスは黒へ落とさない 3 段の放射状 (0.0 = Mix(accent, 白, 0.42) / 0.62 = Mix(glassTop, accent, 0.65) / 1.0 = Mix(glassTop, accent, 0.38))。三日月の光沢は描かない。内側の縁はアルファ 0x18。
    - 1 等星は 8 方向: 光条はすべて円の内側 (1 等星 = 半径の 88%、2 等星 = 58%)。重ね描きの順は コロナ -> 恒星ハロー (コア半径 x 1.45 の極細の光輪、1 等星だけ) -> 斜め 45 度の副光条 2 本 (半幅 2.0、長さ 48%) -> 縦横の主光条のグロー (半幅 3.8) -> 縦横の純白のコアライン (半幅 1.2、長さ 78%) -> 恒星コア。ジオメトリはサイズが変わった時だけ作って Freeze する。
  - 1.3.6 の改訂 (2026-11-04、ユーザー指示。下の 1.3.5 までの記述と食い違う点はこちらを正とする):
    - オーブのツールチップ (ホバーで出る説明の帯) を出さない。
    - オーブ内の M14 の文字は出さない (待機 / 接続中 / 装填中は星だけ)。送受信中の進捗 % とオート変換中の ... の間だけ文字を出し、終われば TextBlock ごと Collapsed に戻す。
    - **スクショ即装填は機能ごと停止している** (2026-11-12 ユーザー指示。`FeatureFlags.EnableAutoLoadScreenshot = false`、`ui.auto_load_screenshot` の既定も false)。false の間は、クリップボードに画像が入っても (Win + Shift + S / PrtScn 等) 通知を購読せず、PNG の書き出しも THROW DECK への装填も行わない。右クリックの「スクショを自動で装填する」も出さない。利用者の settings.json に `auto_load_screenshot = true` が残っていても動かない。`WM_CLIPBOARDUPDATE` の登録は、テキストの履歴 (`ui.recent_clipboard`) が ON の時だけになる。24 時間より古い `screenshots\` の一時ファイルの起動時の削除は続ける (以前に保存した分を残さないため)。以下は true に戻した時の動作:
    - スクショ即装填 (`ui.auto_load_screenshot`、右クリックで切り替え): クリップボードに画像が入ったら (Win + Shift + S / PrtScn 等)、350 ms 待って 1 回だけ読み、PNG 形式があればそのまま、無ければ CF_DIB を不透明にして PNG にし、データフォルダの `screenshots\snip_yyyyMMdd_HHmmss.png` へ一時ファイル -> Flush(true) + Dispose -> 最終の名前の順に書いてから装填する。自動送信はしない。オーブは装填のシアンになり 1 回キラッと瞬く。同じ内容の 2 回目の通知と送信中は装填しない。WM_CLIPBOARDUPDATE はこの設定が ON の間だけ登録する。24 時間より古いスクショは起動時に消す。
    - オーブのクリック: 接続中で未送信の装填があればそのまま送信する (それ以外は従来どおりカプセルへ展開)。
    - **スマホ瞬間転送 (Phone Drop Portal) は削除済み (廃止)**: 1.6.0 の時点でアプリ本体に実装は無い (TCP 50070 の一時サーバー / QR の表示 / オーブの中クリックと右クリックの「スマホから転送 (QRコード)」/ `phone_drop` の設定 / `FeatureFlags.EnablePhoneDropText` のいずれも無い)。ダウンロード サイトからも 2026-11-19 に撤去した。以下はかつての版の動作の記録として残す (現行の仕様ではない): オーブの中クリック / 右クリックの「スマホから転送 (QRコード)」で開閉する。LAN の IPv4 (物理 Wi-Fi > 物理 Ethernet、ゲートウェイのある方。仮想 NIC / 169.254 / 192.168.56 は除く) の TCP 50070 (使用中なら空きポート) で一時サーバーを立て、`http://アドレス:ポート/128 ビットのトークン/` を自己完結の QR (バイト モード、レベル M、型番 1 - 6) にして 220 x 260 のポップアップ (AllowsTransparency なし + WindowChrome) に出す。スマホのページ (#101214 / #84CC16、外部の読み込みなし) で選んだファイルを 1 つずつ本文のまま送り、データフォルダの `phone_received` に一時ファイル -> Flush(true) + Dispose -> 最終の名前の後、その回に受け取った全部を装填する (自動送信はしない。送信中は保存だけ)。ポップアップを閉じる / スマホが送り終える / 10 分何も届かない、で即座に待ち受けと接続を閉じる。指示書は HttpListener だが、localhost 以外での待ち受けには URL ACL の登録 (netsh = 外部プロセス) か管理者権限が要るため、同じ .NET 標準の TcpListener に最小限の HTTP/1.1 を実装する。P2P の通信エンジンとは別の待ち受けで、`allow_lan_path` に関係なく利用者が開いた間だけ LAN を使う。
  - 1.3.5 の改訂 (2026-11-04、ユーザー指示。下の 1.3.4 までの記述と食い違う点はこちらを正とする):
    - オーブを拡大: 本体の直径 78 px、ウィンドウ 112 x 112、外周リング 2.2 (装填中 2.6)、M14 は 13 pt。光条の半分の太さ 3.4、コア半径 13 (1 等星) / 8.5 (待機中)、待機中の光条の明るさ 0.28。炭酸の気泡 24 個 (半径 1.2 - 3.0)、衛星ドット半径 3.2 (にじみ 6.5)。
    - 待機中 (マウスが離れている) の不透明度 0.48 (深夜 0.35)、マウスが重なると 1.0。このアプリがアクティブかどうかでは 1 等星にしない (クリック後にマウスを離せば待機中へ戻る)。FloatingOrb 以外へ移る時にホバー / 押下 / ドロップ受け入れの状態を消す。
    - 本体のガラス・コア・光条・コロナは常に選んだテーマの色 (未接続・未装填でバッテリー低下なら赤色巨星)。装填中 / ドロップ受け入れ中 (#00E5FF) と接続中 (#84CC16) は外周リングと底面の液面・炭酸・衛星ドットの色だけで表す。オーブのガラスはアクセント色を中心 58% / 外周 18% 混ぜた明るさにし、コロナも濃くする。
    - 重なり順は ApplyWindowZOrder だけで決める (コンパクト表示へ移る時に一旦最前面にしない)。「下にする」でコンパクト表示 (TopEdgeSensor 以外)、承認の要求なしの時は、他のアプリへ移った瞬間 (Deactivated) に HWND_BOTTOM へ下げる。
    - オート変換の実行中はオーブの中央を「...」にし、成功で終わったらオーブ表示中は光条を 1 回キラッと瞬かせて M14 に戻す。
  - 1.3.4 の改訂 (2026-11-04、ユーザー指示。下の 1.3.3 までの記述と食い違う点はこちらを正とする):
    - 待機中の光は 3 等星ではなく 2 等星: 不透明度 0.7、ウィンドウの端までの 72% の長さの淡い光条 (明るさ 0.55)、ほどほどのコロナ、コア半径 6。ウィンドウの形も等級の光条の長さに合わせて抜く。1 等星は不透明度 1.0、端まで届く光条、強いコロナ、コア半径 8。
    - 状態の色の優先順位: 送受信中 (炭酸) > 装填中 (#00E5FF) > 接続中 (#84CC16) > 未接続の待機中 (テーマ / PC バイタル)。
    - PC バイタル連動 (`ui.orb_vitals`、既定 true、右クリックで切り替え): バッテリー駆動中で残量 20% 以下なら未接続・未装填のオーブを赤色巨星 (#FF3B30 -> #991B1B) に。AC につないだ時 / 充電で 100% に届いた時に 1 等星の光条を 1.2 秒だけキラッと瞬かせる (Freeze 済みのキーフレーム + ワンショット タイマー)。23:00 - 05:00 の 2 等星の待機中は不透明度 0.45。電源の通知 (`PBT_APMPOWERSTATUSCHANGE` / `GUID_ACDC_POWER_SOURCE`) とオーブの見た目の更新の時だけ反映し、周期的には確認しない (時刻の変化だけでは更新しない)。
    - ドロップ・オートアクション (万能変換炉、`AutoActionConverter`): Shift を押しながらオーブ / カプセルへドロップすると、ドロップの完了後に変換のメニューを出す (修飾キーなしのドロップは従来どおり無加工)。右クリックの「オート変換して再装填」は装填中の項目が対象。スマート背景透過 (四隅の色を背景とみなし、外周からつながる近い色だけを透明にした PNG)、軽量リサイズ圧縮 (長辺 1920 / JPEG 品質 82)、PNG 変換、JPG 変換 (透明は白)、ZIP 化、クリップボードから装填 (画像 -> .png / テキスト -> .txt)。WIC と System.IO.Compression だけを使い、元のファイルは FileShare.ReadWrite で読むだけ。出力はデータフォルダの `auto_actions` に一時ファイルで書き、Flush(true) + Dispose の後に最終の名前へ移してから装填する。24 時間より古い出力は起動時に消す。Shift ドロップの結果は接続中ならそのまま送信する。
    - カラーテーマ 10 種 (サンセットオレンジ / ホットピンクを追加)。
  - 1.3.3 の改訂 (2026-11-04、ユーザー指示。下の 1.3.2 までの記述と食い違う点はこちらを正とする):
    - 光の等級: 待機中 (マウスが離れている) は 3 等星 = 不透明度 0.45、控えめなコロナと小さなコアだけで、ウィンドウは本体の円だけに抜く。マウスが重なる / クリック / ドラッグ / ドロップの受け入れ / 送受信中 / アプリがアクティブの間は 1 等星 = 150 ms のイージングで 1.0、強いコロナと純白の十字の光条を出し、ウィンドウを円 + 光条の形に抜く。
    - 状態の色: 未接続 = 選んだテーマ、近接 PC と接続中 = Cyber Lime #84CC16、ファイル装填中 / ドロップの受け入れ中 = Electric Cyan #00E5FF (装填中を接続中より優先)。オーブへのドロップは装填し、接続中ならそのまま送信、未接続ならカメラを起こさずオーブのまま待つ。
    - 送受信中のオーブ: 重い波ではなく炭酸 (進捗まで満ちる薄い液の中を、直径 1.5 - 3.5 px の気泡 16 個が立ち昇り、水面で輪になって弾ける)。気泡は固定長の配列と自前の擬似乱数で動かし、描画ループで割り当てない。
    - MiniCapsule: オーロラ等のグラデーションを外し、元のミニマルなガラス (縦グラデーション + 上半分の淡い艶 + 内側のハイライトの縁) と単色の 2 重の波に戻す。
    - カラーテーマ 8 種: EmeraldGreen (既定) / CyanBlue / CrimsonRed / VioletPurple / AmberGold / LimeNeon / DeepAzure / PlatinumWhite。1.3.x の名前は近い色として読む。
    - 重なり順 `ui.z_order_mode` (アプリ全体): `Topmost` (既定、上にする = 常に最前面) / `Normal` (下にする = 他のアプリを触ると背面へ回り、クリックで前面に出る)。Full は常に通常のウィンドウ、TopEdgeSensor は常に最前面。承認の要求を表示している間はどの設定でもコンパクト表示を最前面にする。右クリック メニューの「常に最前面に表示 (上にする)」で切り替える。1.3.2 の `ui.orb_z_order` は廃止。
  - 1 等星 (2026-11-04 改訂、ユーザー指示): ウィンドウは 72 × 72 で、`CreateEllipticRgn` (中央の直径 50 の本体) + `CreatePolygonRgn` (中心で太さ 4.4 DIP、端で尖る十字の光条のひし形 2 つ) の和集合の形に抜き、光条だけを本体の円の外のデスクトップの上まで突き出す。光条は中心の純白からテーマの光条色を経て先端で透明へ、中心に純白のコア、外周の内側にテーマのネオンのコロナ (`OrbStarHost`)。`AllowsTransparency` を使わないため、円の外へ広がるぼかし (外側コロナ / `DropShadowEffect` の外周グロー) は描けず、コロナは外周の内側に描く。ウィンドウの形が十字に固定されるため、送受信中の光条は回転させずに呼吸するように明滅させる (15 FPS、待機中は 0 FPS)。`M14` / % はコアと重ならないよう中心の少し下に置く。
  - Z-Order (`ui.orb_z_order`): `ghost` (既定・推奨) = 最前面のまま、他のウィンドウを使っている間は不透明度 0.25 まで光を抑え、マウスが重なる / このアプリがアクティブになると 1.0 へ浮き上がる。`desktop` = 最前面にせず他のウィンドウの背面に沈み (待機 0.55)、ホットキーで呼び出すとカプセルへ展開して最前面に出る。どちらでも承認要求が来たら最前面のカプセルへ展開する。トレイ アイコンは持たないため、トレイからの呼び出しは無い。
  - 送受信中の星雲ガス: カプセルはオーロラ (奥 = なだらかな星雲ガスのベール、手前 = 波頭ほど明るい発光層、波頭 = 星の輝線 + にじみ + 瞬く星屑) が投げた向きへ満ち、オーブは中心から球体全体へ満ちる。グラデーションは向きごとにテーマ単位で 1 回だけ作って Freeze する。
  - 形状 (1.3.0): ウィンドウを `CreateEllipticRgn` + `SetWindowRgn` で正円に抜く (`AllowsTransparency` は使わない)。背景は `CapsuleLiquidHost` のリキッドグラス、外周はテーマのアクセント色のリング (接続状態で色が変わる)、中央は `M14` (送受信中は進捗の %)。
  - 操作: 左ドラッグで移動 (`DragMove`)。放した位置を最も近いモニターの作業領域に収め、`ui.orb_edge_magnet` (既定 true) なら端から 24 DIP 以内で端 (余白 6) へ吸着させ、settings.json の `ui.orb_x` / `ui.orb_y` に保存する (2026-11-04 ユーザー指示。settings.json は HotSync で相手の PC へも同期されるが、出す時に必ず最も近いモニターの作業領域へ収めるため画面外には出ない)。クリックはダブルクリックの間隔 (`GetDoubleClickTime`) だけ待ってから MiniCapsule へ、ダブルクリックは Full へ。ファイルのドロップは MiniCapsule と同じく装填し、接続中ならそのまま送信する。
  - 見た目の動き: 待機中は不透明度 0.55 (透過ウィンドウではないため背景が透けるのではなくウィンドウ背景へ沈む)、ホバー / ドラッグ中 / 送受信中は 200 ms のイージング付きフェードで 1.0。中心のやや左上に恒星コアの煌めき (#E0F2FE)、外周の少し内側に衛星ドット (発見済みの PC、最大 6。直径 4.5 px + にじみ。接続中の相手はテーマのネオン) を描く。送受信中だけ 15 FPS で波・外周リング (幅 1.6) のパルス・接続中の衛星のパルスを描き、待機中は 0 FPS (接続中の衛星は点灯のまま)。中央の文字は純白 + 微小な影 (`DropShadowEffect`、Freeze 済み)。電力の計測はオーブ中は止める (TopEdgeSensor と同じ扱い)。
  - カラーテーマ (`ui.capsule_theme`、2026-11-04 に星・宇宙モチーフへ刷新。黒潰れしないよう中心が明るい放射状グラデーション + 上半面に三日月状の光沢 #50FFFFFF): `StarlightCosmic` (シリウス星雲。既定。中心 #312E81 -> 外周 #1E1B4B / ネオン #38BDF8 / コア #FFFFFF / 光条 #7DD3FC、高速経路は #FDE047)、`CrimsonSupernova` (ベテルギウス。#DC2626 -> #450A0A / #FF2E4D / コア #FFE4E8 / 光条 #FF2E4D)、`CyberEmerald` (深碧星。#059669 -> #06281E / #84CC16・#22C55E / コア #A7F3D0 / 光条 #84CC16)、`SolarGold` (アルデバラン。#D97706 -> #451A03 / #FBBF24 / コア #FEF08A / 光条 #FBBF24)。1.3.0 の `CrimsonWine` は CrimsonSupernova、`NeonCyber` は StarlightCosmic として読む。カプセルの減光の文字 / アイコンも明るめにした (#9AA3AD / 不透明度 0.6)。カプセルの背景・縁・装填チップ、カプセル / オーブの波、オーブのリングに連動する。色はテーマごとに 1 つだけ作った Freeze 済みの Brush / Pen を使い、切り替えは参照の差し替えだけ (描画ループで new しない)。要求中 / 承認待ちのアンバーは全テーマ共通。
  - 右クリック メニュー (MiniCapsule / オーブ): 表示モード (Full / MiniCapsule / ThreeRingHud / FloatingOrb)、カラーテーマ、自動格納の形、ピン留め、画面端マグネット吸着 (オーブ)、終了。Win32 のポップアップ メニュー (`TrackPopupMenuEx`) で出す (WPF の ContextMenu は Popup = 透過ウィンドウで描かれるため使わない)。選んだ設定はその場で反映して settings.json に保存する。

- **Full の大きさと全画面** (2026-10-23 追加、ユーザー指示):
  - Full の基準サイズは 1240 × 780。作業領域（タスクバーを除く画面）がこれより小さい場合（低解像度 / 高い表示倍率 / 縦横比の違うモニター）は、作業領域に収まる大きさに縮め、位置も作業領域内に戻す。
  - Full のタイトルバー右上の `[ 全画面 ]`（またはタイトルバーのダブルクリック）で最大化し、`[ 元のサイズ ]` で戻す。ThreeRingHud の `[ 全画面 ]` は Full へ展開して最大化する。
  - 最大化中は、WindowChrome のウィンドウがサイズ枠の分だけ画面外へはみ出す分（`SystemParameters.WindowResizeBorderThickness`）だけ内側に寄せ、端が見切れないようにする。
  - 承認バー（接続 / ファイル / HotSync）は、右カラム（ステータス欄）全体をレイアウト スロットとする下端オーバーレイ（`VerticalAlignment="Bottom"`、`Panel.ZIndex="100"`）に表示する（1.2.1、2026-10-29 ユーザー指示。以前は NETWORK 欄の下の Auto の行に置いており、上の欄で高さを使い切ると行の切り抜きで `[ 承認 ]` `[ 拒否 ]` が切り落とされていた）。
    - 中は `DockPanel` で `[ 承認 ]` `[ 拒否 ]` の行を下端に先に確保し、文章が長くても押し出さない（文章側を切り取る）。
    - ウィンドウの下端がモニターの作業領域より下にはみ出す時だけ、はみ出し分 + 8 px だけ上へずらす。文章を全部出した高さが見える範囲に入らない時は詳細の行を畳み、タイトルとボタンを優先する（畳んだ詳細は ToolTip に残す）。
    - SYSTEM / POWER / VISION / NETWORK / PEERS はスクロール領域（`VerticalScrollBarVisibility="Auto"`）に入れ、16:9 ノートの 125% / 150% 表示や最小サイズでも全項目を操作できるようにする。承認バーはスクロール領域の外に置いて常に見える位置に出し、表示中はその高さ分の余白をスクロール領域の末尾に足して、隠れた欄もスクロールで出せるようにする。
    - MiniCapsule のミニ承認の表示中は、カプセル幅を上限の 440 にして `[ 承認 ]` `[ 拒否 ]` がピルの右端で見切れないようにする。
- **MiniCapsule の表示** (2026-10-25 刷新、ユーザー指示):
  - 形状: 400 × 44 のピル形状。ウィンドウを `CreateRoundRectRgn` (半径 = 高さの半分、実ピクセルは `GetWindowRect`) + `SetWindowRgn` で切り抜き、内側の Border (`CornerRadius="22"`) で縁取る (`AllowsTransparency` は使わない。DWM の角丸は `DWMWCP_DONOTROUND` にして重ねない)。表示倍率の違うモニターへ移った時は領域を作り直し、他のモードでは領域を外す。
  - 並び: `[Link + 相手の PC 名]` `[Camera + FPS]` `[BOX + 装填数]` `[ボルト + 推定 W]` と、右端に 24 px 前後のアイコンボタン `[展開]` `[リング]` `[ピン]`。
    - 接続: 未接続 = 減光、要求中 / 承認待ち / 接続中 = アンバー、接続完了 = ネオンライム + 相手の PC 名。
    - カメラ: スリープ = `--` (減光)、起動中 = FPS (受信前は `ON`)、エラー = アンバーの `ERR`。
    - 装填数: THROW DECK に装填中の項目数 (未装填は `0` を減光)。
    - ピン: ON の間はアイコンを不透明にし、背景と縁をライムで発光させる。
  - アイコン: `iloveimg-converted/` の 2048 px 原画 (Link / Camera / BOX / Boruto / tenkai / ring / Pin) の白背景を透過し、暗い本体を明るい灰色 (#5A636E) に上げて、40 × 40 px に縮小した `assets/capsule/*.png` (各 2 - 4 KB) を WPF のリソースとして埋め込み、`DecodePixelWidth="40"` で読み込む。
  - 進捗バー: 下端に高さ 2 px のネオンライムのバー。送信中 / 受信中の間だけ表示し、1% 刻みの進捗通知の時だけ更新する (アニメーションなし)。
  - ドラッグ: ファイルをカプセルの上へドラッグしている間は縁を `BrushAccent` (2 px) にする。
  - ミニ承認: MiniCapsule 表示中 (上端に格納中で直前がカプセルの場合を含む) に接続 / ファイル / HotSync の承認要求が来たら、Full へ展開せず、カプセルの表示を `● <相手名> から接続要求` / `● <相手名> から受信要求 <ファイル名> (<サイズ>)` + `[ 承認 ]` `[ 拒否 ]` に切り替える (縁はアンバー、要求中は自動格納しない)。ThreeRingHud / Full 表示中は従来どおり Full の承認バーで承認する。
  - 周期処理: なし。状態・進捗・電力の通知があった時だけ書き換える。
- **MiniCapsule の改善** (2026-10-26、ユーザー指示の UI 改善計画書 C-A1 - C-A7。上の 2026-10-25 版と食い違う点はこちらを正とする):
  - チップ化: 各状態を半透明の角丸ミニバッジ (背景 `#0FFFFFFF`、縁 `#1FFFFFFF`、角丸 11) に分け、`[Link 未接続 v]` `[Camera 待機中]` `[BOX 0件]` `[ボルト 0.02W]` `|` `[展開]` `[リング]` `[ピン]` と並べる。記号だけの表示をやめ、日本語ラベル (`未接続` / `接続要求中` / `承認待ち` / `接続中` / 相手の PC 名、`待機中` / `起動中` / `<n>fps` / `認識中` / `エラー`、`<n>件`、`0.00W`) と日本語ツールチップにする。絵文字は使わず (CLAUDE.md 2)、アイコンは既存の `assets/capsule/*.png`、開閉の矢印はベクター (Path) で描く。
  - スマート幅: チップを幅の制約なしで測った合計で 430 - 470 px (2026-11-09 にオーブ表示ボタンを足して 400 - 440 から 30 px 広げた) の間で伸縮する。それでも収まらない PC 名は末尾省略し、ツールチップでフルネームを出す。送受信中は広げる方向だけ反映し、終わった時に縮める (幅が 1% ごとに揺れないように)。
  - ボタン: 右端のアイコンボタンのヒットテスト領域を 28 × 36 px にし、ホバーで直径 28 の丸い `#14FFFFFF` のハイライトを出す。
  - ドロップゾーン: ファイルをカプセルの上へドラッグした瞬間に中身を `BOX + ここにファイルをドロップして装填` に切り替え、縁 (`BrushLinked`、2 px) と背景 (`#FF1E2A10`) をネオンライムで強調する。DragLeave (ポインタがカプセルの外へ出た時のみ) / Drop で即座に戻す。
  - クイックピア接続リスト: 接続チップを押すと、Full に戻らずにカプセルの直下 (下側配置では直上) に発見済み PC の一覧を開閉し、`[ 接続 ]` で接続を要求する (Full の PEERS と同じ表示行)。透過ウィンドウ / Popup は使わず、開いている間だけウィンドウの高さを伸ばし、ピル (`CreateRoundRectRgn`) とリスト (角丸 10) を `CombineRgn(RGN_OR)` した領域を `SetWindowRgn` で掛ける。接続完了 / 承認要求の表示 / モード変更で閉じる。
  - 送受信表示: 送受信中はファイルチップを `送信 45% (12MB/s)` / `受信 45% (...)` に切り替え (速度は進捗通知ごとに開始からの平均を計算)、下端の進捗バーを 3 px にする。
  - スマートスナップ: ドラッグ移動 (DragMove) が終わった時、そのモニターの作業領域 (`MonitorFromPoint` + `GetMonitorInfo`) の上端 / 下端 (タスクバー上部) の左・中央・右のうち 64 DIP 以内の位置へ吸着し、それ以外は自由配置とする (左右は端から 8 DIP、下端は 6 DIP 空ける)。スナップ先と位置は `ui_state.json` (DataDirectory、settings.json とは別で HotSync しない) に記憶し、次回起動時もそこへ出す。下側配置 (下端スナップ / 画面の下半分の自由配置) ではリストを上へ開き、TopEdgeSensor も作業領域の下端 (カプセルの中心の位置) に置く。
- **ThreeRingHud の改善** (2026-10-26、ユーザー指示の UI 改善計画書 R-A1 - R-A6):
  - レイアウト: ヘッダー 28 / リング / 見出し + 状態 34 / 1 行ヒント 20 (合計 175)。
  - 日本語化: 見出しは `【 通 信 】` `【 ファイル 】` `【 手認識 】`。状態は通信 `PC未接続` / `周辺PC <n>台` / `接続要求中` / `承認待ち` / `接続中` / `接続完了`、ファイル `未装填` / `装填済` / `送信OK` / `溜め中...` / `送信中` / `受信中` / `完了` / `送信失敗`、手認識 `待機中` / `起動中` / `カメラ良好(<n>fps)` / `エラー`。
  - リング中央 (スマートウォッチ風計器): `RingGaugeHost` が空洞にアイコン (link / box / camera の PNG、DecodePixelWidth 40、Freeze 済み) と主要な値を描く。通信 = 相手の PC 名 (未接続時は `未接続`)、ファイル = `<n>件` または転送進捗 `45%`、手認識 = `認識中` / `待機`。文字の FormattedText は内容・DPI・大きさが変わった時だけ作り直す。
  - リングの挙動: 通信 = 未接続は消灯、要求中 / 承認待ち / 接続中はアンバーで 1/3・1/2・3/4 の角度、接続完了はネオンライム全周 + グロー。ファイル = 未装填 0%、装填済はベースリングを暗いライム (#3F6212) で点灯、チャージ中はチャージ率で円弧が伸び、送受信中は転送バイトの進捗率。手認識 = スリープ / 待機はグレー、カメラ稼働中はベースリング点灯、手を認識した瞬間にネオンライム全周 + グロー。いずれも状態が変わった時だけ再描画し、回転などのアニメーションは持たない。
  - ヘッダーボタン: テキストボタンをやめ、`[カプセル化]` (ピル形の Path) `[通常展開]` (expand.png) `[全画面]` (四隅の括弧の Path) `[最前面ピン留め]` (pin.png) のアイコンボタン (ヒットテスト 32 × 28) に日本語ツールチップを付ける。
  - 1 行ヒント: 状態に応じて `ヒント: ファイルをドラッグ&ドロップして装填できます` / `ヒント: 手を前へ押し出すと相手PCへ送信されます` などの操作案内を出す。
  - フォント: カプセルとリングの日本語ラベルは `Segoe UI Variable Display, Yu Gothic UI, Consolas` (App.xaml の `FontUi`)、数字は `Typography.NumeralAlignment="Tabular"` で桁幅を揃える (7.2 の Consolas 指定はこの 2 つの表示では FontUi に置き換える)。
- **自動格納タイマー**: ミニカプセル表示中にピン留めがOFFでカメラスリープ中の場合、マウス離脱後 **3.5秒** で自動的に上端エッジバー（`TopEdgeSensor`）へ滑らかに格納されます。
- **アプリの外枠** (2026-10-26、ユーザー指示): アプリの境界が背景に埋もれないよう、Full / ThreeRingHud の外枠 (`OuterBorder`) を 2 px にし、未接続の間は緑 (`BrushFrame` = `#4D7C0F`) で表示する。要求中 / 承認待ち / 接続中はアンバー (`#F59E0B`)、接続完了はネオンライム (`#A3E635`) に変わる (常に同じ緑にすると「接続完了」の合図と区別できないため、未接続の緑は一段暗くする)。MiniCapsule の縁 (1 px) とクイックピア接続リストの縁も同じ色の規則に従う (ドラッグ中のネオンライム 2 px / 承認待ちのアンバー 2 px はそちらを優先)。
- **完全自動隠蔽 (Auto-Hide)** (2026-10-26、ユーザー指示。下の「拡張モニターの TopEdgeSensor」の極小バーより優先する):
  - 理由: 320 × 8 の TopEdgeSensor やカプセルが、最大化したブラウザのタブバーの中央に重なってタブ操作を妨げていたため。
  - 格納 (TopEdgeSensor) 中はウィンドウを隠し (`Hide`)、画面に何も残さない。代わりに低レベル マウス フック `WH_MOUSE_LL` (`EdgeRevealHook`) で、各モニターの最上行 (Y = モニター上端) の `ui.edge_reveal_width` (既定 320 DIP) の幅に触れたことを検出し、触れたモニターへ直前のモード (カプセル / リング) を展開する。カプセルが下側配置なら作業領域の下端 (タスクバーの上) の 3 DIP の帯で検出する。
  - 展開までの待ち: 上端は `ui.edge_reveal_delay_ms` (既定 0 = 触れた瞬間)。下端はタスクバーへ向かうだけで通過するため、設定に関係なく最低 300 ms とどまった時だけ展開する。待っている間に領域を出たら取り消す (ワンショット タイマー)。
  - 検出領域の位置はカプセルの中心の真上 (既定の上端中央スナップなら画面上部中央)、直前がリングなら上端中央。辺の外側に別のモニターが接している辺は除く (すべて除かれた場合は除外せずに作る)。
  - 入力は一切吸収しない (コールバックは座標の比較だけで必ず `CallNextHookEx` を返す) ため、クリック / ドラッグはそのまま下のウィンドウへ届く。
  - フックは格納中だけ専用スレッド (`THREAD_PRIORITY_TIME_CRITICAL` + `GetMessage` 待機、Per-Monitor v2 の DPI 認識) で登録し、展開したら外す。領域に入った / 出た時だけ UI スレッドへ知らせ、マウスが止まっている間は何も動かない (周期処理なし)。
  - 展開後は従来どおりマウスが離れて 3.5 秒で再び完全に隠す (ピン留め OFF、カメラ休止中、承認待ち / 受信カード / ドラッグ中でない時)。展開時は `ShowActivated = false` で表示し、前面のアプリからフォーカスを奪わない。
  - ファイルをドラッグしたまま上端に触れても展開し、そのままカプセルへドロップできる。
  - フックを登録できない環境だけ、従来の 320 × 8 の極小バー (下記) で待つ。
- **アプリ呼び出しキー** (2026-10-31、ユーザー指示): `ui.toggle_hotkey` (既定 `Alt+Shift+C`、空 = 登録しない) を `RegisterHotKey` (`MOD_NOREPEAT`、ID 0x1211) で登録する。キー入力の監視や LL フックは使わない。
  - 隠れている / 格納中 / 最小化 / 非アクティブの時: 格納中なら直前のモード (カプセル / リング) へ展開し、最小化なら元に戻し、現在の仮想デスクトップへ移してから一時的に最前面にして `Activate` する (コンパクト表示は最前面のまま、Full は最前面を戻す)。ホットキーで出したコンパクト表示は、他のウィンドウへフォーカスが移るかマウスが一度入るまで 3.5 秒の自動格納をしない。
  - 表示中でアクティブな時: カプセル / リングは格納 (完全自動隠蔽)、Full は最小化する。承認待ちの間は隠さない。
  - 他のアプリが同じキーを使っていれば `[ WARN ] UI hotkey ... is used by another app` を記録して続行する。設定画面で変更でき、[ 保存 ] で登録し直す。
- **拡張モニターの TopEdgeSensor** (2026-10-26、ユーザー指示。完全自動隠蔽を使えない時の代替):
  - カプセル / リングを格納している間だけ、メインウィンドウのセンサーが無い各モニターにも 320 × 8 のセンサー (`EdgeSensorWindow`) を置く。位置はメインのセンサーと同じ規則 (復帰するカプセルの中心の真上。既定の上端中央スナップなら画面上部中央、下側配置なら作業領域の下端、直前がリングなら上端中央)。表示中 (格納していない間) は置かない。
  - どのモニターのセンサーにマウスが入っても、そのモニターへ直前のモード (カプセル / リング) で即座に復帰する。カプセルはスナップ先を保ったまま (自由配置は作業領域内の相対位置を保ったまま) そのモニターへ移し、`ui_state.json` に記憶する。
  - センサーの辺のすぐ外側に別のモニターが接している (上下に並べた配置) モニターには置かない (ポインタが端で止まらず横切るだけで誤って復帰するため)。
  - センサーは AllowsTransparency を使わず WindowChrome (CaptionHeight 0) で枠を外し、`WS_EX_NOACTIVATE` + `WS_EX_TOOLWINDOW` でフォーカスを奪わず Alt+Tab にも出さない。
  - モニターの接続・切断 / 解像度 / タスクバーの移動 (`WM_DISPLAYCHANGE` / `WM_SETTINGCHANGE` の `SPI_SETWORKAREA`) の時だけ置き直す。マウスフックや周期的なカーソル位置の確認は使わない (待機電力を増やさない)。格納中以外の置き直しは下の「ディスプレイ構成の切り替え」を参照。
- **モード切り替え時のモニター** (2026-10-26、ユーザー指示): Full / ThreeRingHud / MiniCapsule を切り替えた時は、ウィンドウが今あるモニター (`MonitorFromWindow`) に切り替え後のモードを出す。ThreeRingHud はそのモニターの上端中央、MiniCapsule はスナップ先を保ったまま (自由配置は作業領域内の相対位置を保ったまま) そのモニターへ移して `ui_state.json` に記憶し、Full は記憶した位置をそのモニターの作業領域内の相対位置へ移す。Full の大きさの調整と作業領域内への戻しも、主モニターではなく表示するモニターの作業領域で行う (以前は Full に戻すと主モニターへ引き戻されていた)。格納中のセンサーからの復帰は、センサーを置いたモニターに出す。
- **ディスプレイ構成の切り替え (複製 / 拡張 / 単一画面)** (1.1.6、2026-10-28 ユーザー指示):
  - 理由: 以前は `WM_DISPLAYCHANGE` の置き直しを格納中 (TopEdgeSensor) だけで行っていたため、Full / MiniCapsule / ThreeRingHud の表示中に複製と拡張を切り替えると、画面外の座標や古いピル形状の領域 (`SetWindowRgn`) のまま見えなくなっていた。格納中に切り替えると、隠れたまま見失っていた。
  - `WM_DISPLAYCHANGE` と `WM_SETTINGCHANGE` (`SPI_SETWORKAREA`) を受け取ったら、どの表示モードでも置き直す。続けて届く通知は `DispatcherPriority.Background` でまとめて 1 回にする。
  - Full: 今あるモニター (無くなっていれば最も近いモニター) の作業領域で `FitFullSizeToWorkArea` と `KeepFullWindowInsideWorkArea` を行い、はみ出していれば内側へ戻す (最大化中は OS に任せる)。MiniCapsule: 幅 (400 - 440)・スナップ先の位置を新しい作業領域で決め直し、ピル形状の領域を作り直す。ThreeRingHud: HUD のモニターの上端中央へ置き直す。
  - TopEdgeSensor: 完全自動隠蔽で隠れている時に `WM_DISPLAYCHANGE` が届いたら、直前のコンパクト表示 (カプセル / リング) を新しい画面の上端に一度展開し、その後は通常の自動格納 (マウスが離れて 3.5 秒) に任せる。作業領域だけが変わった時 (`SPI_SETWORKAREA`) は展開せず、検出領域を作り直す。
  - GPU ドライバのモニター再構成と DPI の確定には数百ミリ秒かかるため、`WM_DISPLAYCHANGE` の時は 500 ms 後にもワンショットの `DispatcherTimer` で 1 回だけ置き直す (常時動くタイマーは使わない)。
- **仮想デスクトップへの追従** (1.1.6、2026-10-28 ユーザー指示):
  - 理由: メインウィンドウは通常のウィンドウとして最初の仮想デスクトップに属するため、別のデスクトップへ切り替える (追加して切り替えた時を含む) と DWM に隠され (Cloak)、見えなくなっていた。表示中は上端の検出 (`EdgeRevealHook`) も動いていないため、上端に触れても反応しなかった。
  - コンパクト表示 (MiniCapsule / ThreeRingHud / TopEdgeSensor) では `WS_EX_TOOLWINDOW` を付けて `WS_EX_APPWINDOW` を外し、どの仮想デスクトップにもそのまま表示する。Full に戻す時は元の拡張スタイルに戻してタスクバーへ出す。WPF が `WindowStyle` の切り替えで拡張スタイルを作り直しても外れないよう、`WM_STYLECHANGING` (`GWL_EXSTYLE`) で維持する。表示中に切り替える時は、タスクバーと仮想デスクトップの扱いを確実に変えるため、フォーカスを奪わずに一度隠して出し直す。
  - Full 等が現在のデスクトップに無い時 (公開 COM インターフェース `IVirtualDesktopManager.IsWindowOnCurrentVirtualDesktop`。使えない環境では `DwmGetWindowAttribute(DWMWA_CLOAKED)` の `DWM_CLOAKED_SHELL`) は、前面ウィンドウの `GetWindowDesktopId` が取れればそのデスクトップへ `MoveWindowToDesktop` で移す。取れない (空のデスクトップ) / 移らない時は、`ShowActivated = false` で `Hide` -> `Show` して OS に現在のデスクトップへ置き直させる。
  - 確かめる時 (周期的な確認はしない): 仮想デスクトップの切り替え (Ctrl + Win + 左右のキーボード フック検出 / 水平スワイプ ジェスチャーで送出した時。`DispatcherPriority.Background` と 150 ms 後のワンショット タイマー)、他のウィンドウの前面化 (`EVENT_SYSTEM_FOREGROUND`。タスクビューからの切り替え等)、上端の検出領域 / 拡張モニターのセンサーからの展開、Copilot キー、承認要求、ファイル受信。別のデスクトップにあるウィンドウを `Activate` すると OS がそのデスクトップへ切り替えてしまうため、承認要求 / 受信 / Copilot キーでは `Activate` の前に移す。
- **MiniCapsule の拡張パネル** (2026-10-26、ユーザー指示): ピルの下 (下側配置では上) に、クイックピア接続リスト / 受信カード (5.6) / 拡大ドロップゾーンのどれか 1 つだけを出す (`CapsuleExtensionHost`)。いずれも開いている間だけウィンドウの高さを伸ばし、角丸 10 の領域として `CombineRgn` で切り抜く。
  - ファイルの参照 (2026-10-26、ユーザー指示): Full の THROW DECK に `[ 参照 ]` を置き、プレビュー枠 (未装填時は「クリックで選択 / またはドロップ」) のクリックでも同じファイル選択ダイアログ (複数選択可) を開く。MiniCapsule のファイルチップのクリックでも開く (チップの上ではドラッグ移動を始めない)。いずれもドラッグ &amp; ドロップと同じく装填だけを行い (送信は `[ 送信 ]` / THROW)、送信側のカメラを起こす。ダイアログを開いている間は自動格納しない。
  - 拡大ドロップゾーン: ファイルをカプセルへドラッグした瞬間に幅を 440 に広げ、高さ 72 の「ここで放すと THROW DECK に装填」を出す (小さなピルへ狙って放さなくてよい)。カプセルへのドロップは装填し、接続中ならそのまま相手へ送信する (未接続なら送信側のカメラを起こす)。

### 3.11 省電力機構 ⑩：Windows のモダンスタンバイ (画面 OFF / カバー閉じ) との連動 (2026-10-26、ユーザー指示)

- `RegisterPowerSettingNotification(GUID_CONSOLE_DISPLAY_STATE)` で画面の表示状態の変化だけを `WM_POWERBROADCAST` (`PBT_POWERSETTINGCHANGE`) で受け取る。`PBT_APMSUSPEND` (スリープ移行) も同じ扱い。周期的な確認はしない。
- 画面 OFF (Data = 0) / スリープ移行の瞬間:
  - カメラを強制的に休止 (SLEEP) させ、オートウェイク (フォト検知 / 装填 / クリック) を受け付けない (`VisionEngineHost.SetWakeSuppressed`)。
  - 未接続なら BLE の発信 (Publisher) と受信 (Watcher)、`allow_lan_path = true` の時の UDP 50057 の探索を一時停止する。Windows の BLE Publisher は発信間隔を変える API を持たないため、250 ms -> 2000 ms のような間引きではなく一時停止とする。接続中 (要求中を含む) は相手との存在確認に BLE を使うため止めず、画面 OFF のまま切断された時点で止める。
  - 電力の計測タイマー (5 秒) も止める。
- 画面 ON (Data = 1) / 減光 (Data = 2、まだ利用者が近くにいるため ON 扱い): 探索を再開し、カメラの起床を受け付ける状態へ戻す (カメラは自動では起こさない)。スリープからの復帰 (`PBT_APMRESUME*`) 直後は画面がまだ OFF のことがあるため、続けて届く画面の状態通知で戻す。

---

## 4. ジェスチャー認識エンジン詳細仕様 (`vision_engine.py`)

### 4.1 キャプチャ仕様
- **解像度**: `320 x 240`（`frame_width: 320`, `frame_height: 240`）
  - ※解像度を 640x360 から 320x240 に最適化したことで、USBバス帯域とMediaPipe入力リサイズ負荷を半減させ、0.8W〜1.0W の低消費電力を達成。
- **DirectShow強制**: `cv2.VideoCapture(cam_index, cv2.CAP_DSHOW)` によりWindows標準の低遅延パイプラインを確立。バッファサイズは `1` に固定（遅延蓄積の完全排除）。
- **鏡像反転**: `cv2.flip(frame, 1)` を適用し、ユーザーから見て直感的な鏡面操作を提供。

### 4.2 幾何学的ジェスチャー判定アルゴリズム

MediaPipeの21点ランドマーク（手首: 0, 親指: 1-4, 人差し指: 5-8, 中指: 9-12, 薬指: 13-16, 小指: 17-20）の相対距離・面積・時系列変化を評価します。

```mermaid
graph TD
    LM["21点 3Dランドマーク"] --> P1["人差し指先端(8) 動的EMA平滑化 (α=0.35〜0.85)"]
    LM --> P2["親指(4) - 人差し指(8) 距離: ヒステリシス判定 (0.048 / 0.068)"]
    LM --> P3["親指(4) - 中指(12) 距離 / ダブルフィスト判定"]
    LM --> P4["4本指の屈曲度 & 伸展指本数判定"]
    LM --> P5["手のひら中心(9) 水平移動速度 (SWIPE履歴: 0.25秒バッファ)"]
    LM --> P6["手の面積比率 & 掌スケール急拡大 (PUSH/THROW履歴)"]

    P2 -->|接近| G_PINCH["PINCH / PINCH_LEFT_CLICK"]
    P3 -->|接近 or 0.6s内グーパーグー| G_MID["MIDDLE_PINCH / RIGHT_CLICK_POSE"]
    P4 -->|4本指完全伸展| G_OPEN["OPEN_PALM (基準手サイズ更新)"]
    P4 -->|4本指完全握り込み| G_FIST["GRAB_FIST (ドラッグ) / FIST"]
    P5 -->|dx >= 0.22 かつ dx > 2*dy| G_SWIPE["SWIPE_LEFT / SWIPE_RIGHT (仮想デスクトップ切替)"]
    P6 -->|握り込み溜め ➔ 前方拡大/上方振出パッ| G_THROW["THROW_CHARGE ➔ THROW_RELEASE (スロー送信)"]
```

#### 各ジェスチャーの判定基準詳細
1. **POINT (ポインティング)**:
   - 人差し指先端（8）の座標を利用。静止時は振動を抑え（α=0.35）、素早く動かした時は遅延をなくす（α=0.85）**動的EMAフィルタ**を適用。
2. **PINCH (ピンチ / 左クリック)**:
   - 親指先端（4）と人差し指先端（8）のユークリッド距離が `0.048` 未満でON、`0.068` 超過でOFFとなるヒステリシス構造（チャタリング防止）。
3. **MIDDLE_PINCH / RIGHT_CLICK_POSE (右クリック)**:
   - パターンA: 親指先端（4）と中指先端（12）が接近（`< 0.048`）し、0.25秒安定維持。
   - パターンB: 0.6秒以内に「グー ➔ パー ➔ グー」と素早く2回連続で握った瞬間（ダブルフィスト）。
4. **OPEN_PALM (パー / 基準サイズ更新)**:
   - 4本指（8, 12, 16, 20）が手首から外側へ真っ直ぐ伸びている状態。この時の手のバウンディングボックス面積を `baseline_hand_size` として動的学習（100%基準）。
5. **GRAB_FIST (グー / 掴みドラッグ)**:
   - 4本指すべてが手のひら中心に強く引き込まれ、手の面積比率が基準サイズの 70% 以下に収縮した状態。
6. **SWIPE_LEFT / SWIPE_RIGHT (水平スワイプ)**:
   - 手を開いた状態で、中指基部（9）のX座標が 0.25秒以内に `0.22` 以上移動し、かつ水平移動量が垂直移動量の2倍以上（`|dx| > 2*|dy|`）のときに発火。
7. **THROW_CHARGE ➔ THROW_RELEASE (スロー操作)**:
   - **Step 1 (CHARGE)**: 手を開いた状態からギュッと握り込む（`GRAB_FIST`）。
   - **Step 2 (RELEASE)**: 握った状態から手を前（拡大率 >= 1.25）または上（dy >= 0.08）へ振り出しながらパッと開いた瞬間。

### 4.3 プロセス間通信パケット仕様 (UDP 50060: JSON)

```json
{
  "hand": true,
  "x": 0.5124,
  "y": 0.4321,
  "raw_x": 0.5140,
  "raw_y": 0.4310,
  "gesture": "THROW_RELEASE",
  "is_pinch": false,
  "is_middle_pinch": false,
  "is_fist": false,
  "is_open_palm": true,
  "is_grab_fist": false,
  "is_throw_charge": false,
  "is_throw_release": true,
  "is_throw": true,
  "is_swipe_left": false,
  "is_swipe_right": false,
  "is_swipe_l": false,
  "is_swipe_r": false,
  "hand_size_ratio": 1.2850,
  "scale": 0.1650,
  "mode": 1,
  "fps": 15.0,
  "timestamp": 1771567200.123,
  "landmarks": [[0.512, 0.432], [0.520, 0.440], ...]
}
```

### 4.4 認識しにくい理由のフィードバック (暗所・逆光・遠い手) (2026-10-26、ユーザー指示)

- `vision_engine.py` の `QualityMonitor` が、カメラ稼働中に次の理由を判定する。
  - `DARK`: 80 x 60 のグレー縮小画像の平均輝度 (0 - 255) が `vision.dark_brightness_threshold` (既定 45) 未満。輝度は 1 秒に 1 回だけ測る (約 0.1 ms)。
  - `FAR`: 手を追跡中で、手の外接矩形の長辺 (正規化座標) が `vision.far_hand_size_threshold` (既定 0.14) 未満。
  - `LOW_CONFIDENCE`: 手を追跡中で、直近 5 フレームの MediaPipe handedness スコアの平均が `vision.low_confidence_threshold` (既定 0.70) 未満 (強い逆光など)。
  - 優先順位は DARK > FAR > LOW_CONFIDENCE。新しい理由は 1 秒続いた時だけ採用する (1 フレームのノイズで表示をちらつかせない)。
- 理由が変わった時だけ (エッジトリガー) ステータス パケット `{"status": "QUALITY", "reason": "DARK" | "FAR" | "LOW_CONFIDENCE" | "OK", "mode": 1, "timestamp": ...}` を送る。フレームの JSON には足さない。スリープで判定をやり直し、C# 側もカメラが止まったら表示を消す。
- 表示 (絵文字は使わない): Full のレーダー右上と ThreeRingHud の 1 行ヒントに `[ WARN ] 照明が暗すぎます` / `[ WARN ] 手をカメラに近づけてください` / `[ WARN ] 認識が不安定です (逆光を避けてください)` (アンバー)、MiniCapsule の手認識チップに `暗すぎ` / `近づけて` / `不安定` (ツールチップで全文)。

---

## 5. P2P通信 & 近接共有エンジン詳細仕様 (`P2PNetworkEngine.cs`)

### 5.1 近接ピアの自動探索（BLE + UDP + ペアリング済みPC）
1. **Bluetooth の初期化（起動時に1回）**:
   - `Windows.Devices.Radios` で Bluetooth ラジオが OFF の場合は ON に切り替える（切り替えた場合は BLE の Watcher / Publisher を作り直す）。
   - `BluetoothAdapter.GetDefaultAsync()` で自機の **Public Bluetooth アドレス**（`BluetoothAddress`, `ulong`）を取得する。
   - Classic Bluetooth 非対応のアダプタでは RFCOMM 経路を使わない（BLE / UDP の探索は継続）。
2. **Bluetooth LE (BLE) Advertisement**:
   - `BluetoothLEAdvertisementPublisher` を使用し、カンパニーID `0x1210`（4624, `ble_manufacturer_id`）でビーコンを発信。
   - **20バイト厳格制限**: WindowsのBLE Advertisement仕様上、ペイロードが31バイトを超えると `Aborted` 例外が発生するため、ManufacturerData のペイロードは20バイト以内とする。
   - Windows の BLE Advertisement の送信元アドレスは Random アドレスで RFCOMM 接続に使えないため、ペイロードで本物の Public アドレスを交換する（ペイロード版 4）:

     | オフセット | サイズ | 内容 |
     | :--- | :--- | :--- |
     | `[0]` | 1 | 上位4bit: ペイロード版 (`4`) / 下位4bit: 接続状態 |
     | `[1..6]` | 6 | 自機の Public Bluetooth アドレスの下位6バイト（リトルエンディアン。取得前は 0） |
     | `[7]` | 1 | PC名のバイト長 |
     | `[8..19]` | 12以内 | 自PC名（UTF-8、文字境界で12バイト以内に切り詰め） |

     - 識別用のマジックはカンパニーIDが兼ねる（ペイロード内に別途入れると20バイトを超えるため）。
     - 受信側は6バイトを8バイトへ広げて `ulong` に復元し、ピアの RFCOMM 接続先（表示形式 `BLE:<12桁HEX>`）として登録する。
   - `BluetoothLEAdvertisementWatcher` を `BluetoothLEScanningMode.Passive` で常時受信（RSSIしきい値フィルタなし）。
   - BLE が10秒途絶えたピアは一覧から消去する（Bluetooth 経路で接続中の相手なら接続も閉じる）。
     - ただし Bluetooth 経路で接続中の相手は、次の間は BLE が途絶えても消去・切断しない（2026-10-29 追加、ユーザー指示。VAIO_WATERFALL との実機ログで、Wi-Fi Direct の昇格の失敗 / 受付期限切れの直後に `LINK lost (BLE signal timeout)` で切れていたため）: RFCOMM が通じている（転送中 / 最後の通信から30秒 `RfcommLinkGrace` 以内）/ データ経路の切り替え中（自分の昇格処理、`WFD_LISTEN_REQ` / `WFD_REQ` / `LAN_REQ` の受付中）/ 切り替えが終わってから `WfdUpgradeWindow`（60秒）+ `RfcommLinkGrace`（30秒）以内。切り替えの終了（成功・失敗・受付期限切れ・切り戻し）と Wi-Fi Direct のアンテナの集中の終了の時に、RFCOMM の生存猶予も起点し直す。周期的な生存確認（ポーリング / RFCOMM のプローブ）は行わない。
3. **UDP ローカルブロードキャスト相互発見**:
   - ポート `50057` に対し、0.5秒周期でLAN内ブロードキャストを発信。自PC名および自IPアドレスを重複除外。
   - UDP は探索（HELLO）と相手の LAN IPv4 の把握だけに使い、接続要求のシグナルは送らない（接続は Bluetooth RFCOMM のみ。5.3）。旧版の `SIG` パケットは無視する。
4. **ペアリング済みPC**:
   - `bthprops.cpl` の `BluetoothFindFirstDevice` / `BluetoothFindNextDevice`（`fIssueInquiry = FALSE`: 電波での探索なし）で Windows にペアリング済みのデバイスを列挙し、Class of Device の Major Class が `0x01`（コンピューター）のものをピア一覧へ追加する（表示 `PAIRED`）。
   - ペアリング済みPCはタイムアウトで消去しない。BLE で同じ Public アドレスの PC が見つかった場合は PC 名のエントリへ統合する。

### 5.2 物理NIC最優先取得 & 仮想NICの徹底排除ロジック
PC内にインストールされた仮想環境（VMware, VirtualBox, Hyper-V, WSL, VPN, TAP等）のアダプタを誤選択するとP2P接続が破綻します。本エンジンでは厳密なフィルタリングを行います。

```csharp
// 【P2PNetworkEngine.cs: 仮想アダプタ除外フィルタ】
string name = nic.Name.ToLowerInvariant();
string desc = nic.Description.ToLowerInvariant();

bool isVirtual = name.Contains("virtual") || name.Contains("vEthernet") ||
                 name.Contains("vmware") || name.Contains("box") ||
                 name.Contains("wsl") || name.Contains("tap") ||
                 name.Contains("vpn") || desc.Contains("virtual") ||
                 desc.Contains("hyper-v");

// 192.168.56.x (VirtualBox ホストオンリー) も明示的除外
// 物理Wi-Fi (Wireless80211) および Wi-Fi Direct (192.168.137.x) を最優先選択
```

### 5.3 ハイブリッド接続ステートマシン & 役割固定（競合防止）

P2P接続で最も発生しやすい「お互いが同時に接続要求を送り合ってデッドロックする」問題を回避するため、**役割を厳格に固定**しています。

```mermaid
stateDiagram-v2
    [*] --> Idle: 起動・探索開始
    Idle --> Requesting: 接続ボタン押下 / 信頼済みピアの自動接続 (AUTO_CONNECT)
    Idle --> WaitingApproval: RFCOMM で相手から要求受信 (承認モーダル表示。信頼済みなら自動承認)

    Requesting --> Connected: RFCOMM で APPROVED 受信 (自分=Client/要求側 固定、Bluetooth 経路)
    WaitingApproval --> Connected: 自分が承認 (自分=GroupOwner/承認側 固定、Bluetooth 経路)

    Connected --> Connected: データ経路を LAN TCP / Wi-Fi Direct へ切り替え / 切断で Bluetooth へ切り戻し
    Connected --> Idle: 切断ボタン押下 / 相手切断検知 (DISCONNECT, BLE 途絶, TCP 切断後に RFCOMM も不可)
```

- **接続（要求・承認・切断）は Bluetooth だけで行う**:
  - 探索とアドレス交換は BLE（5.1）、接続要求・承認は Bluetooth Classic（RFCOMM）で行う。LAN TCP と UDP は接続には使わない。UDP 50057 の HELLO（探索と相手の LAN IPv4 の把握）は `allow_lan_path = true` の時だけ動かす。
  - 要求側は、BLE / ペアリング済み一覧で得た相手の Public Bluetooth アドレスへ RFCOMM で `CONNECT_REQ` を送り、相手側の `[ 承認 ]` / `[ 拒否 ]`（信頼済みなら自動承認）の結果 `APPROVED` / `REJECTED` を待つ。`APPROVED` で LINKED（データ経路はまず Bluetooth）。
  - 相手の Bluetooth アドレスが不明（BLE で見えていない、かつペアリング済みでない）場合や、この PC で RFCOMM が使えない場合は接続しない。
  - TCP 50055 に届いた接続要求は受け付けない（`CONNECT_BUSY`）。
- **データ経路の優先順位**: 既定（`allow_lan_path = false`）は **Wi-Fi Direct > Bluetooth RFCOMM**。`allow_lan_path = true` の時だけ **LAN TCP > Wi-Fi Direct > Bluetooth RFCOMM**。LINKED の後、要求側が RFCOMM で合図（Out-of-Band）を送ってデータ経路を切り替える。LINKED の瞬間から RFCOMM で送受信でき、Wi-Fi Direct は裏で確立できた時点で自動で昇格する。
  1. **LAN TCP**（`allow_lan_path = true` の時だけ）: 要求側が RFCOMM で `LAN_REQ` を送り、承認側は自分の物理 LAN（Wi-Fi / Ethernet）の IPv4 を `LAN_READY:<IPv4>` で返して、15秒間だけ TCP 50055 での切り替えを受け付ける。要求側はその IPv4 の TCP 50055 へ接続し（上限 **1.5秒**）、`CONNECT_REQ:<PC名>` -> `CONNECT_ACK` で切り替える。以後は TCP 50055 / 50056。
  2. **Wi-Fi Direct**: LAN TCP が届かない（AP 分離 / ファイアウォール / 別ネットワーク）、または承認側に LAN が無い場合は、後述の Out-of-Band 昇格を行う。
  3. **Bluetooth RFCOMM**: どちらも使えなければ RFCOMM のまま継続する。
  - LAN TCP / Wi-Fi Direct の制御チャネルやリンクが切れた場合（相手の `DISCONNECT` / ローカルの切断以外）は、セッションを閉じずに RFCOMM 経路へ切り戻す。
- **同時要求**: 同じ相手へ双方が要求した場合、PC名の序数比較で大きい側が要求を取り下げ承認側（GroupOwner）へ回る。
- **RFCOMM エンドポイントの事前解決（Pre-Cache）**: BLE / ペアリング済み一覧でピアの Public アドレスが判明した時点で、裏で `BluetoothDevice` と RFCOMM サービスを解決してキャッシュする（Cached -> Uncached。ペアリング済み一覧のみで見えている PC は Cached のみ）。接続・送信時は `ConnectAsync` だけを行い、キャッシュで失敗した場合だけ Uncached で解決し直す。相手のアプリの再起動 / 更新でキャッシュが古くなると `ConnectAsync` は `0x80070002` (ERROR_FILE_NOT_FOUND。.NET では `FileNotFoundException`) で失敗するため、これも接続の失敗として扱ってキャッシュを捨てる (1.0.6 で修正。1.0.5 以前はこの例外が外へ漏れて解決し直さず、こちらから相手への接続要求と送信がすべて失敗していた)。失敗したアドレスは 1分から倍々（上限30分）の間隔を空け、次の発見イベントで再試行する（周期処理はしない）。
- **信頼済みピア（Trusted Peers）と自動リンク**:
  - 接続が成立した相手の PC 名と Public Bluetooth アドレスを、実行フォルダの `trusted_peers.json` に保存する。
  - 信頼済みピアを BLE / UDP で発見し、自分も相手も未接続（IDLE）なら自動で接続要求を出す（`AUTO_CONNECT`）。信頼済みピアからの要求は承認バーを出さずに自動承認する。未知の PC だけ `[ 接続 ]` -> `[ 承認 ]` の確認を出す。
  - ユーザーが `[ 切断 ]` した相手（相手側ユーザーが切断した場合も含む）は自動リンク / 自動承認を一時停止し、手動の `[ 接続 ]` または手動の `[ 承認 ]` で接続が成立するまで再開しない（停止状態も保存する）。
  - 自動リンクは発見イベントと Idle への遷移時だけ評価し、同じ相手への再試行は20秒以上空ける。
  - 照合: 接続要求は RFCOMM でだけ届くため、送信元の Bluetooth アドレスで照合する（アドレスが一致しない同名の PC は別の PC とみなす）。
  - 自動接続は、相手の Public Bluetooth アドレスが分かっている時だけ行う。
- **Wi-Fi Direct への昇格（Out-of-Band シグナリング）**:
  1. RFCOMM で LINKED になり、LAN TCP への切り替え（`LAN_REQ`）ができなかった要求側（Client）が、RFCOMM で `WFD_REQ` を送る。
     - Wi-Fi ラジオの確認（2026-10-27 追加、ユーザー指示）: 要求側は `WFD_REQ` / `WFD_LISTEN_REQ` を送る前に、承認側は Publisher を起動する前に、`Windows.Devices.Radios.Radio.GetRadiosAsync()` で `RadioKind.WiFi` を確認し、`RadioState.Off` なら `SetStateAsync(RadioState.On)` で ON にする（Bluetooth ラジオと同じ仕組み。On になるまで `StateChanged` で最大5秒待つ）。ON にできない（機内モード / ハードウェアスイッチ等の `Disabled`、Wi-Fi ラジオが無い）場合は昇格せず、承認側は `REJECTED` を返す。ラジオへのアクセスが拒否された場合は判断できないため従来どおり試す。
  2. 承認側（GroupOwner）は `WiFiDirectAdvertisementPublisher` を **自律 GroupOwner + Legacy AP**（`IsAutonomousGroupOwnerEnabled = true`、SSID `wifi_direct_ssid_prefix` + 4桁16進、ランダムなパスフレーズ）で起動し、`WiFiDirectConnectionListener` で待つ（受付は60秒）。アダプタが自律 GroupOwner に対応しない場合は Listen（GO Negotiation）で起動し直す。そのうえで `WFD_READY:<SSID>:<Passphrase>:<自分の Public Bluetooth アドレス>:<Wi-Fi Direct の IPv4 または ->:<DNS ホスト名>|<NetBIOS 名>` を返す（RFCOMM は暗号化された接続）。
     - Publisher の `StatusChanged` が `Aborted` になった場合（2026-10-27 追加、ユーザー指示）: 置き換え済みの古い Publisher からの遅延イベントは破棄する（ハンドラを `Stop()` の前に解除し、現在の Publisher と同じインスタンスかも確かめる）。`Error` が `Success` の `Aborted` は停止の指示や OS による正常な終了であり、自律 GroupOwner の失敗とはみなさない（Listen への切り替えや「自律 GroupOwner 非対応」の記録をしない）。現在の Publisher がこれで止まった場合は、相手へ通知済みの SSID / パスフレーズのまま同じ手順で1回だけ起動し直す（新しい要求ごとに1回まで）。`Success` 以外の `Error` で自律 GroupOwner が止まった場合だけ、従来どおり Listen で受付を続ける。
       - 理由: 2026-10-27 の実機ログ（16:18:20）で、起動し直した直後の `Aborted`（`Error = Success`）を失敗と誤認し、自律 GroupOwner の要求に Listen のまま応じていた。
       - 接続遷移中は起動し直さない（2026-10-28 追加、ユーザー指示）: 受け入れ処理（`AcceptWiFiDirectDeviceAsync`）の実行中、セッションに `WiFiDirectDevice` がある間、データ経路が Wi-Fi Direct の間、要求側の接続処理の実行中は、Publisher が `Aborted` になっても（`Error` に関係なく）新しい Publisher / Listener を起動しない（止まった Publisher を外すだけ）。理由: Windows が P2P の接続遷移に伴って Publisher を止めた時に裏で2つ目の Publisher を起動し、接続と衝突して「競合が見つかりました: Wi-Fi Direct application は Wi-Fi Direct application と共に使用することができないため、開始できません」のシステム通知が出て失敗していた。
     - 承認側の受付の手順（2026-10-28 追加、ユーザー指示。同じ PC で2つの Wi-Fi Direct セッションを重ねないため）: `WFD_LISTEN_REQ` / `WFD_REQ` は1件ずつ処理し、Publisher を起動する前に次を行う。
       1. 受付中（`WfdUpgradePending`）を先に立てる（この PC の送信前昇格は、これを見て自分からは昇格しない）。
       2. 自分の昇格処理の実行中なら、まだ自分の要求を送っていない、または PC 名の比較で相手を優先する場合は中断させて終わるまで待つ（上限5秒）。双方とも送り済みでこちらが優先される場合は `BUSY`。
       3. 実行中の受け入れ処理を取り消して終わるまで待ち（上限5秒）、前回の要求で受け入れた `WiFiDirectDevice` が残っていれば `Dispose()` する。
       4. 別の手順の Publisher が動作中なら止め、直前の解放（`WiFiDirectDevice.Dispose()` / Publisher の停止 / 失敗した接続の手順）から8秒（`WfdReleaseSettle`）経つまで待ってから Publisher を起動する。
       5. `publisher.Start()` の後、`StatusChanged` が `Started`（または `Aborted`）になるのを `TaskCompletionSource` で待つ（上限3秒、ポーリングしない）。待ってから自分の Wi-Fi Direct の IPv4 を取得して `WFD_READY` に載せる。
       - 1 台の PC で Publisher の稼働と要求側の探索 / 接続（`JoinWiFiDirectPeerAsync`）は同時に行わない（どちらも同じロックの内側で相手の状態を確認し、Publisher の動作中は接続処理を始めず、接続処理の実行中は Publisher を起動せず `BUSY` を返す）。
       - 要求側は承認側の上記の待ちを含めて `WFD_READY` を待つ（`HandshakeTimeout` 10秒 + 5秒 x 2 + Wi-Fi ラジオ 5秒 + 8秒 + 3秒 = 36秒）。
  3. 要求側は受け取った名前と**完全一致**（大文字小文字は区別しない）する Wi-Fi Direct デバイスだけを `DeviceWatcher` で探す（上限**30秒**、一致した時点で打ち切る。2026-10-27 変更、ユーザー指示: Windows のチャネル巡回を確実に含む 25 - 30 秒）。名前は AQS で絞り込まず、`Added` / `Updated` の両方で照合する（後から名前が付くエントリーを取りこぼさないため）。`DeviceInformation.Name` が空で通知されるエントリー（自律 GroupOwner の相手で起きる）に備え、表示名 `System.ItemNameDisplay` も同じ名前と完全一致で照合する（2026-10-27 追加）。前方一致（`DIRECT-1210-` で始まる機器を候補にする等）は、周囲の別の 1210M14R10 を誤って選ぶため行わない（CLAUDE.md 7.5）。名前が一致しない機器（`DIRECT-xx-...` のプリンター / テレビ等）は一切選ばない。無差別探索（`FindAllAsync` の全件から選ぶ処理や「最初の候補」の採用）は行わない。
     - アンテナの集中（2026-10-27 追加、ユーザー指示）: 要求側は探索とペアリング / 接続の間、BLE の受信（Watcher）と別ピアの RFCOMM エンドポイントのバックグラウンド解決を止める（Wi-Fi と Bluetooth が同じ無線チップのため）。BLE の Publisher は止めない。止めている間と再開後 `PeerTimeout`（10秒）の間は、BLE の途絶によるピアの期限切れ判定（Bluetooth 経路の接続相手の切断を含む）を行わない。集中を終えた時は、無線チップの切り替えで止まった BLE の Watcher（`Stopped` / `Aborted`）を作り直し、自分の Publisher が止まっていれば（`Stopped` / `Aborted` / 未作成）発信し直す（2026-10-29 追加、ユーザー指示。画面 OFF の一時停止中は除く）。
  4. GroupOwnerIntent は要求側 0 / 承認側 15 の GO Negotiation で接続する（プッシュボタン確認は自動承諾、上限30秒）。承認側は受付中のセッションがある時だけ接続要求を受け入れる。
     - ペアリング手順（2026-10-23 変更、ユーザー指示）: 相手が Listen（`WFD_READY` の SSID が空）なら `PreferredPairingProcedure = GroupOwnerNegotiation`、自律 GroupOwner + Legacy AP（SSID あり）なら `Invitation` を使う。
       - 理由: 自律 GroupOwner として起動済みの相手は GO Negotiation の WPS に応答せず、要求側のペアリングが30秒で時間切れになった（2026-10-23 の実機ログ `WIFI-DIRECT PAIR SUDO: timeout`）。
     - 要求側: 未ペアリングなら `DeviceInformationCustomPairing.PairAsync(ConfirmOnly | ProvidePin | DisplayPin, Default, <接続パラメーター>)` でペアリングし、その後は接続パラメーターを渡さずに `WiFiDirectDevice.FromIdAsync(<ID>)` で接続する。ペアリング済みなら最初から `FromIdAsync(<ID>)` だけを呼ぶ。
       - 理由: ペアリング完了後に同じ接続パラメーターで `FromIdAsync(<ID>, <パラメーター>)` を呼ぶと、Wi-Fi Direct スタックがペアリング / グループ形成をやり直そうとして `0x8007001F` を返した（2026-10-23 の実機ログ）。Microsoft のサンプルと同じ順序にする。
     - 承認側: `WiFiDirectConnectionListener.ConnectionRequested` の要求には `PairAsync` を呼ばず、`request.DeviceInformation.Id` で `WiFiDirectDevice.FromIdAsync` だけを呼んで受け入れる（上限30秒）。プッシュボタン確認（`ConfirmOnly`）が届いた場合に備え、受け入れの間だけ自動承諾の `PairingRequested` ハンドラを登録し、終わったら解除する。
       - Listen（GO Negotiation）で受付中は、`FromIdAsync(<ID>, <GroupOwnerIntent 15 / GroupOwnerNegotiation の接続パラメーター>)` で受け入れる（2026-10-28 変更、ユーザー指示。それまでは intent 15 の定数が未使用のまま ID だけで受け入れていた）。自律 GroupOwner で受付中は既に親機のため `FromIdAsync(<ID>)` のまま。
       - 要求元の名前（`Name`、空なら `System.ItemNameDisplay`）が取得できた場合は、RFCOMM で接続中の相手の PC 名、または同じ Public Bluetooth アドレスで BLE に見えている PC 名と照合し（大文字小文字無視、切り詰め名の前方一致を含む）、一致しなければ拒否する（2026-10-28 追加）。
       - 受け入れ処理は同時に1件だけとし、受け入れの間は要求側と同じくアンテナを集中させる（BLE の受信を止める。2026-10-28 追加）。
       - 理由: 承認側も自分から `PairAsync` を呼ぶと要求側のペアリングと競合し、要求側の PAIR が時間切れになった。
       - Listen（GO Negotiation）で着信した未ペアリングの相手にも `PairAsync` を呼ばない（2026-10-27 再確認、ユーザー指示）。一時期、Listen の未ペアリングの要求に限って承認側からも `PairAsync`（intent 15）を呼んでいたが、2台の実機ログの突き合わせで、承認側のペアリングが約50 ms で `Failed` になり、要求側は `0x80045701` / 時間切れになっていたため廃止した。
     - ペアリングの確認方式（2026-10-27 追加、ユーザー指示）: `PairAsync` に渡す種別は `ConfirmOnly | ProvidePin | DisplayPin` とし、プッシュボタン / PIN の環境差で即座に拒否されないようにする。`PairingRequested` の自動承諾は、`ConfirmOnly` / `DisplayPin` は `Accept()`、`ProvidePin` は既定の PIN `00000000` で `Accept(pin)` とする。接続パラメーターの `PreferenceOrderedConfigurationMethods` はプッシュボタンのままとし、PIN は相手 / 環境から求められた時だけ使う。
     - `WiFiDirectDevice.FromIdAsync` が `0x8007001F`（ERROR_GEN_FAILURE）/ `0x800705B4`（ERROR_TIMEOUT、`TimeoutException` を含む）/ `0x80070288` / `0x80004005`（E_FAIL）で失敗した場合は、2秒待って1回だけ再試行する（要求側 / 承認側とも。`0x80070288` と `0x80004005` は 2026-10-29 追加、ユーザー指示: VAIO_WATERFALL との実機ログで承認側の受け入れが再試行せずに失敗していた）。
     - 承認側の受け入れが最終的に失敗した場合（取り消しを除く）、半端なペアリング（`info.Pairing.IsPaired = true`）が残っていれば解除する（2026-10-29 追加、ユーザー指示。次回の試行で要求側が `0x80045701` にならないように）。
     - 手順の順番（2026-10-23 変更）: 要求側はまず RFCOMM で `WFD_LISTEN_REQ` を送り、承認側は **Listen（GO Negotiation、承認側 intent 15）** で起動して `WFD_READY`（SSID / パスフレーズは空）を返す。失敗したら要求側は `WFD_REQ` を送り、承認側は **自律 GroupOwner + Legacy AP** で起動し直して再試行する。承認側は要求された手順と違う手順で動作中なら Publisher を止めて起動し直し、受付期間は最後の要求から60秒とする。`WFD_LISTEN_REQ` を断る旧版の相手には最初から `WFD_REQ` を使う。
       - 理由: 2026-10-23 の実機（Intel AX211 同士、要求側は 5 GHz ch44 のインフラ接続中）では、自律 GroupOwner への参加が3回続けて、ペアリング成功後の `FromIdAsync` で `0x8007001F` になり、承認側に接続要求が届かなかった。Listen は Windows の Wi-Fi Direct で最も標準的な手順（Microsoft のサンプルと同じ）のため先に試す。
     - 要求側は相手が既にペアリング済みなら、まずそのまま `FromIdAsync(<ID>)` で接続し、失敗した時だけペアリングを解除して探し直し、ペアリングからやり直す（2026-10-28 変更、ユーザー指示。それまでは無条件に解除して最大30秒の探索をやり直していた）。失敗した手順のペアリングも解除してから次の手順へ進む。
     - `PairAsync` / `FromIdAsync` が時間切れ / 取り消しになった場合は、WinRT の `IAsyncOperation` を `Cancel()` し、未完了の接続操作をドライバに残さない（取り消しと同時に完了していた `WiFiDirectDevice` は `Dispose()` する。2026-10-28 追加）。
     - 要求側は GO Negotiation（`WFD_LISTEN_REQ`）に失敗して自律 GroupOwner（`WFD_REQ`）へ進む前にも、8秒（`WfdReleaseSettle`）待つ（2026-10-28 追加、ユーザー指示。失敗したセッションを Windows の WLAN ドライバが片付ける前に次のセッションを始めると競合の通知が出るため）。
  5. `GetConnectionEndpointPairs()` で相手の IPv4 を得て、TCP 50055 で `CONNECT_REQ:<PC名>` -> `CONNECT_ACK` を交わし（IP 構成待ちのため最大10回再試行、GroupOwner のゲートウェイ `wifi_direct_subnet` + 1 も試す）、データ経路を Wi-Fi Direct へ切り替える。以後は LAN 経路と同じ TCP 50055 / 50056 を使う。
     - 制御チャネルが確立してデータ経路が Wi-Fi Direct に切り替わった時点で、承認側の Publisher / ConnectionListener を止める（確立済みの `WiFiDirectDevice` は維持する。2026-10-28 追加、ユーザー指示）。
     - ファイアウォールの確認（2026-10-27 追加、ユーザー指示）: 2026-10-27 の実機では Wi-Fi Direct のリンクは確立したが、承認側の TCP 50055 が25秒間無応答で時間切れになった（待ち受けていないポートなら即座に拒否が返るため、ファイアウォールによる破棄と判断）。Wi-Fi Direct の接続は Windows ではパブリック ネットワーク扱いのため、パブリックで 1210M14R10 の受信が許可されていないと届かない。
       - 判定は外部プロセスを使わず `HNetCfg.FwPolicy2`（`INetFwPolicy2` / `INetFwRule3` の COM）を読む（`FirewallInspector`。読み取りに管理者権限は不要）。パブリック プロファイルについて、ファイアウォールが無効なら許可、「すべての着信接続をブロック」が有効ならブロック、受信（In）・有効・TCP（または任意）・このプロセスの実行ファイル（またはアプリ指定なし）・ポート 50055 / 50056 を含む規則のうち、ブロックの規則があればブロック、許可の規則があれば許可、どちらも無ければ既定の受信動作（通常はブロック）に従う。サービス専用 / ストアアプリ（AppContainer、`LocalUserOwner` あり）専用 / IPsec 認証付き / ユーザーや相手を限定した規則 / アドレスを限定した規則（`*` と `LocalSubnet` 以外）/ LAN・リモートアクセス専用のインターフェース種別の規則は判定に使わない。他社製ファイアウォールは判定できない。
       - 承認側（受信側）: 起動時に1回（周期的には確認しない）と、`WFD_LISTEN_REQ` / `WFD_REQ` を受けた時に判定する。ブロックしていれば `[ WARN ] FIREWALL ...` と、許可の手順（Windows セキュリティ -> ファイアウォールとネットワーク保護 -> ファイアウォールによるアプリケーションの許可 -> 設定の変更 で 1210M14R10 の「パブリック」にチェック）をログに記録し、ステータス欄に表示する（手順は ToolTip）。要求を受けた時は画面を前面に出して知らせる。同じ警告は60秒間重ねて出さない。判定が外れている可能性があるため、要求は断らずに続ける。規則の追加には管理者権限が必要なため、アプリからは変更しない。ステータス欄は `[ WARN ] ファイアウォールでパブリック通信がブロックされています` で始め、`firewall_allow.bat` の実行を案内する（2026-10-27 変更、ユーザー指示）。
       - 配布物に `firewall_allow.bat` を同梱する（2026-10-27 追加、ユーザー指示。`make_velopack_release.bat` / `配布用フォルダを最新に更新.bat` が 1210M14R10.exe の隣へ置く）。利用者が実行するバッチで、アプリからは起動しない（5 章の外部プロセス禁止はアプリのランタイムが対象）。管理者でなければ UAC で管理者として起動し直し、同じ実行ファイルの受信規則（Windows の確認画面を取り消した時に作られるブロックの規則を含む。ブロックは許可より優先されるため）と同名の規則を削除してから、次の2つを全プロファイルで登録する: `netsh advfirewall firewall add rule name="1210M14R10 P2P" dir=in action=allow protocol=TCP localport=50055,50056 profile=any enable=yes` / `netsh advfirewall firewall add rule name="1210M14R10 App" dir=in action=allow program="<1210M14R10.exe のパス>" profile=any enable=yes`。
       - 要求側（送信側）: リンク確立後に制御ポートへ届かなかった場合、RFCOMM で `WFD_FW_QUERY` を送って承認側の判定を問い合わせる（応答 `FW_OK` / `FW_BLOCKED:<理由>` / `FW_UNKNOWN`。旧版は `REJECTED`）。`FW_BLOCKED` なら、大きなファイルの中止の通知を `[ WARN ] ROUTE <ファイル名>: 相手 PC の Windows ファイアウォールが 1210M14R10 の受信をブロックしているため送信を中止しました (相手 PC の 1210M14R10 のフォルダにある firewall_allow.bat を実行してください)` とする（Wi-Fi の確認を促す通常の文言は、この場合は原因と食い違うため使わない）。
  6. 非対応 / Wi-Fi OFF / 相手が旧版 / 探索・ペアリング・接続の失敗時は `[ WARN ] Wi-Fi Direct not supported, falling back to Bluetooth RFCOMM` 等を記録し、RFCOMM 経路のまま継続する。
  7. Wi-Fi Direct のリンク消失や制御チャネルの切断（相手の `DISCONNECT` / ローカルの切断以外）では、セッションを閉じずに RFCOMM 経路へ切り戻す。
     - 解放後の待機 (2026-10-28 追加、ユーザー指示): `WiFiDirectDevice.Dispose()` (切断 / 切り戻し / 終了のすべての経路) の後、Windows はしばらくグループと仮想アダプタを片付けている。要求側は直前の解放から8秒 (`WfdReleaseSettle`) 経つまで、`WFD_LISTEN_REQ` / `WFD_REQ` を送る前に1回の `Task.Delay` で待つ (ポーリングしない)。承認側も Publisher を起動する前に同じく待つ (手順2、2026-10-28 追加)。理由: 転送中に手動で切断し、3秒後に接続し直して送ったところ、探索で相手が見つからなかった (2026-10-28 の実機ログ)。
  8. 切断・エラー・受付期限切れ・終了時は `WiFiDirectDevice` のイベント解除と `Dispose()`、Publisher / Listener の停止を必ず行う。
- **大きなファイルは Wi-Fi Direct で送る**（2026-10-23 追加、ユーザー指示）:
  - Bluetooth RFCOMM 経路で接続中にファイル / フォルダ（ZIP）を送る時、次のどちらかに当てはまれば、送る前に Wi-Fi Direct へ切り替える。
    - サイズが `wifi_direct_min_file_bytes`（0 以下で無効）以上（2026-10-23 追加、ユーザー指示: 1MB 未満は Bluetooth、1MB 以上は Wi-Fi Direct。当時の既定は 1048576 バイト = 1 MiB。2026-10-28 以降は同梱の settings.json と AppSettings の既定とも **1** = 全ファイル、5.4 の Wi-Fi Direct の常時維持）。
    - Bluetooth での所要時間の見込み（サイズ / Bluetooth の転送速度）が `wifi_direct_large_transfer_seconds`（既定 **300秒 = 5分**、0 以下で無効）以上。
    - 理由（1 MiB の条件）: 接続直後は Wi-Fi Direct の制御チャネルの確立まで約25秒かかることがあり、その間に送った数 MB のファイルが Bluetooth（約30 KB/s）で送られていた。所要時間だけの条件（実測 30 KB/s で約9 MB 以上）では、数 MB の写真や動画が Bluetooth のままになる。
    - 対象はファイル / フォルダの送信だけ。クリップボード同期と HotSync は対象外（現在の経路で送る）。
    1. データ経路の切り替えが進行中（自分の昇格処理、相手からの `WFD_LISTEN_REQ` / `WFD_REQ` / `LAN_REQ` の受付中、制御チャネルの確立待ち）なら、完了を待つ（上限90秒。待ち合わせはイベント駆動でポーリングしない）。
    2. まだ Bluetooth のままなら、その場で Wi-Fi Direct への昇格（上記の Out-of-Band 昇格）を送信側から行う。要求側 / 承認側の役割は問わない。完了を待つ上限は90秒（大きなファイルの判定と、相手側の受付の待ちそれぞれ）。
    3. 切り替えられなかった場合（2026-10-27 変更、ユーザー指示: 2.91 GB のファイルが Bluetooth で送られ始め、約17時間の見込みのまま1時間半後に `0x80072745` で破綻してバッテリーを大きく消費した。2026-10-29 変更、ユーザー指示: 中止の基準を `wifi_direct_min_file_bytes` から分離）:
       - `wifi_direct_min_file_bytes` は「送る前に Wi-Fi Direct への昇格を試す閾値」であり、中止の基準ではない。理由: `route always`（1 B）で 347.9 KB（Bluetooth の見込み8秒）のファイルまで中止され、Wi-Fi Direct がつながらない PC 同士では 1対1 の送信がまったくできなくなった（2026-10-29 の VAIO_WATERFALL との実機ログ）。
       - サイズが **25 MiB 以上**（`WfdAbortFallbackMinBytes`）**かつ** Bluetooth での見込みが **10分以上**（`WfdAbortFallbackMinEstimate`）のファイル / フォルダ（ZIP）だけは **Bluetooth RFCOMM では送らずに中止する**。ログとステータス欄に `[ WARN ] ROUTE <ファイル名>: Wi-Fi Direct への接続に失敗したため送信を中止しました (相手のWi-FiがONか確認してください)` と表示する（相手が `WFD_FW_QUERY` にファイアウォールでブロックしていると答えた場合は、ファイアウォールの文言にする。5.3 の手順4）。Wi-Fi Direct / LAN で送っている途中に経路が切れた場合も、同じ基準（25 MiB 以上かつ見込み10分以上）のファイルは Bluetooth RFCOMM では送り直さずに中止する（セッションは RFCOMM へ切り戻して維持する）。それ以外は RFCOMM で送り直す。
       - それ以外のファイルと、`wifi_direct_enabled = false` の時は、理由を `[ WARN ] ROUTE <ファイル名>: could not switch to WIFI-DIRECT (<理由>), falling back to BLUETOOTH RFCOMM` と PATH 行に記録し、Bluetooth RFCOMM へフォールバックして最後まで送る。クリップボード共有は対象外（従来どおり現在の経路で送る）。
    - 待っている間、THROW DECK の状態表示は `● SWITCHING TO WIFI-DIRECT  (BT EST <見込み時間>)` とする。ROUTE ログの所要時間には切り替えの待ちを含める。
  - 転送速度の見込みは、初期値 `bluetooth_estimated_bytes_per_second`（既定 50000 バイト / 秒）から始め、256KB 以上かつ 0.5秒以上の RFCOMM 転送の実測値で置き換える（以後は前回の見込みとの平均）。送信側は本体の書き込み開始から受信側の `OK` まで、受信側は本体の受信時間で測る（送信側の書き込み完了は OS のバッファへ渡した時点のため、それだけでは速く見えすぎる）。
  - 双方が同時に昇格を要求した場合（両方から大きなファイルを送る等）、昇格処理の実行中に相手から要求を受けた側は、PC 名の序数比較で自分が優先される場合だけ `BUSY` を返して自分の昇格を続ける。断られた側は、相手の昇格（自分は受付側）の完了を待ってから経路を決める。
  - 接続直後の要求側の自動昇格と、送信前昇格が双方で同時に走る場合（2026-10-28 追加、ユーザー指示）: 相手の `WFD_LISTEN_REQ` / `WFD_REQ` を受付中（`WfdUpgradePending`）の間と、自分の Publisher の動作中は、自分からは昇格を始めず相手の昇格の完了を待つ（要求を送る直前にも確認する）。自分の要求を送る前に相手の要求が届いた場合は、PC 名の比較に関係なく自分の要求側の処理（ラジオの確認 / 解放後の待機 / 探索 / 接続）を取り消して承認側に徹する（双方で Publisher を立て合わない）。「送り始めた」の記録と受付中の判定は同じロックの内側で行い、片方だけが要求側になる。

### 5.4 通信プロトコル仕様

#### LAN 経路 / Wi-Fi Direct 経路（TCP、データ経路のみ）
- Wi-Fi Direct 経路は、Wi-Fi Direct の IPv4（既定 `192.168.137.x`）上で LAN 経路と同じ TCP 50055 / 50056 を使う。
- **制御ポート (TCP 50055)**:
  - 行指向テキストプロトコル（UTF-8、改行区切り）。接続中は常時接続を維持し、切断は OS の TCP KeepAlive で検知する。
  - コマンド例: `CONNECT_REQ:<MachineName>`, `CONNECT_ACK`, `CONNECT_BUSY`, `FILE_START:<Name>:<Size>`, `FILE_ACK`, `CLIPBOARD_SYNC`, `HOTSYNC_TRIGGER`, `DISCONNECT`
  - TCP の `CONNECT_REQ` は接続要求ではなく、データ経路の切り替えにだけ使う。RFCOMM で接続中の相手が `LAN_REQ` / `WFD_REQ` で予告したうえで `CONNECT_REQ:<MachineName>` を送り、承認側は PC 名を照合して `CONNECT_ACK` を返す（再承認は不要）。予告の無い `CONNECT_REQ`（未接続の相手からの接続要求を含む）には `CONNECT_BUSY` を返す。
- **データ転送ポート (TCP 50056)**:
  - ゼロアロケーション・ストリーム転送。`ArrayPool<byte>.Shared.Rent(65536)` を使用した64KBチャンク単位の高速バイナリ転送。本体の後に SHA-256 (32バイト) を付けて検証する。
  - 送信はディスク読み出し + SHA-256 と、ソケットへの書き込みを有界チャネル (64KB チャンク 32 個 = 2 MiB。2026-10-31 は 8 個、2026-11-02 に 32 個へ拡大) でつないで並行させる (2026-10-31、ユーザー指示)。TCP 50056 のデータ接続は送受信バッファを 2 MB にし (接続前 / 待ち受け開始前に設定)、`NoDelay = true` とする。
  - 受信も同じ形で、ソケットの読み出し + SHA-256 と、ディスクへの書き込みを有界チャネル (64KB チャンク 32 個 = 2 MiB、`ArrayPool<byte>.Shared`) でつないで並行させ、ディスク側はチャネルに溜まったチャンクを最大 1 MiB まとめて 1 回で書く (チャンクの大きさ 64KB は変えない。フラッシュは全データの書き込み後に 1 回だけ)。受信開始時に一時ファイルを `SetLength(size)` で全体分確保し (NTFS のクラスタ継ぎ足しと断片化を避ける)、`FileStream` のバッファは 64KB とする。無通信の監視 (30 秒) はソケットの読み出し中だけ数える (2026-11-01、ユーザー指示)。
  - TCP 50056 の送信 (`StreamFileAsync`) と受信 (`ReceivePayloadAsync`) の間だけ、C# 自プロセスの EcoQoS (IDLE_PRIORITY_CLASS + EXECUTION_SPEED) と E コアアフィニティ固定を外し、システムの全コア (P コアを含む) のアフィニティマスクを適用する (`EcoQos.BeginTransferBoost`、参照カウント。最後の転送の終了で必ず転送前の E コアアフィニティと EcoQoS へ戻す。Python プロセスはそのまま。3.2 / 3.3 の例外、2026-10-31 ユーザー指示)。`network.transfer_boost_enabled = false` なら外さない (1.2.3)。

#### Bluetooth 経路（RFCOMM）
- **サービス UUID**: `4F46B374-DAAE-4089-AD19-0BCD9F1C426E`（1210M14R10 専用）
  - 以前の `B9C18435-360D-411D-8DE1-841B25D35EC8` は DynamicCapsule と共有していたため、同じ PC で両方が動くと相手からの RFCOMM 接続が DynamicCapsule に届いていた（2026-10-23 に変更）。他アプリと UUID を共有しないこと。
  - JSON ヘッダーの `App` が `1210M14R10` でない接続は `REJECTED` で断る。
- **サーバー**: `RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(UUID))` + `StreamSocketListener.BindServiceNameAsync(..., SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)` + `StartAdvertising(listener, true)` で常時待ち受ける（開始失敗時は最大3回まで再試行）。
- **クライアント**:
  1. 事前解決済みのエンドポイント（5.3 Pre-Cache）があれば `StreamSocket.ConnectAsync` だけを行う。解決中なら完了を待つ
  2. キャッシュが無い / キャッシュでの接続に失敗した場合だけ解決し直す: `BluetoothDevice.FromBluetoothAddressAsync(address)`（最大3回）-> `GetRfcommServicesForIdAsync(UUID)`（キャッシュ無しは Cached -> Uncached、キャッシュ失敗後は Uncached -> Cached）-> `GetRfcommServicesAsync(Cached)` の全件から UUID で探す
  3. `StreamSocket.ConnectAsync(ConnectionHostName, ConnectionServiceName, BluetoothEncryptionAllowNullAuthentication)`（上限20秒）
  4. 送信側の RFCOMM 接続は同時に1本だけ開く（前の操作の接続を閉じるまで次の接続を待たせる）。同じ相手へ2本同時に接続すると `0x80072740`（WSAEADDRINUSE）で後の接続が失敗するため（2026-10-23 の実機で、ファイル送信と同時に送った `WFD_LISTEN_REQ` が届かなかった）。それでも `0x80072740` になった場合（相手からの接続と重なった等）は1秒待って1回だけ再接続する。
- **1接続 = 1操作**のシンプルなプロトコル（常時接続の制御チャネルは持たない）:
  1. 1行目: UTF-8 の JSON ヘッダー + 改行
     `{ "App": "1210M14R10", "SenderName": "...", "Type": "...", "FileName": "...", "TotalBytes": 12345 }`
  2. 続けて `TotalBytes` バイトのペイロード（64KB チャンク）
  3. 受信側が応答を1行返して閉じる

  | Type | 用途 | ペイロード | 応答 |
  | :--- | :--- | :--- | :--- |
  | `CONNECT_REQ` | 接続要求（受信側で `[ 承認 ]` / `[ 拒否 ]` を表示。信頼済みなら自動承認） | なし | `APPROVED` / `REJECTED` / `BUSY` |
  | `FILE` | ファイル送信（`.zip` のみ受信側で承認、それ以外は自動受信） | ファイル本体（`READY` の後） | `READY` -> `OK` / `FAIL`、または `REJECTED` |
  | `IMAGE`（FileName あり） | 写真（画像拡張子のファイル）送信（自動受信） | ファイル本体（`READY` の後） | `READY` -> `OK` / `FAIL`、または `REJECTED` |
  | `IMAGE`（FileName なし） | クリップボード画像 (PNG) 同期 | PNG | `OK` / `REJECTED` |
  | `TEXT` | クリップボードテキスト同期 | UTF-8 | `OK` / `REJECTED` |
  | `DISCONNECT` | 切断通知 | なし | `OK` |
  | `LAN_REQ` | データ経路の LAN TCP への切り替え要求（Out-of-Band、5.3） | なし | `LAN_READY:<IPv4>` / `REJECTED`（LAN なし） |
  | `WFD_REQ` | Wi-Fi Direct への昇格要求（Out-of-Band、5.3） | なし | `WFD_READY:<SSID>:<Passphrase>:<BTアドレス>:<IPv4 または ->:<名前>\|<名前>` / `REJECTED` |
  | `WFD_LISTEN_REQ` | Wi-Fi Direct への昇格要求（Listen / GO Negotiation で起動。要求側が最初に送る、5.3） | なし | `WFD_READY:::<BTアドレス>:<IPv4 または ->:<名前>\|<名前>`（SSID / パスフレーズは空）/ `REJECTED` |
  | `WFD_FW_QUERY` | 承認側のファイアウォールの判定の問い合わせ（Wi-Fi Direct のリンク確立後に制御ポートへ届かなかった時、5.3） | なし | `FW_OK` / `FW_BLOCKED:<理由>` / `FW_UNKNOWN` / `REJECTED`（旧版） |

  - `BUSY`（別の相手と処理中）、`FAIL`（保存失敗）、`DISCONNECT`（常時接続を持たない RFCOMM 経路で切断を伝える）、`LAN_REQ` / `WFD_REQ`（データ経路の切り替え）は補助の応答 / 種別。未知の Type には `REJECTED` を返すため、切り替えられない相手とは RFCOMM のまま継続する。
  - ファイル（FILE / IMAGE の FileName あり）は2段階で応答する。受信側は受信を決めた時点（`.zip` は承認後、それ以外は即時）で `READY` を返し、送信側は `READY` を受けてから本体を書く。拒否時は `REJECTED` を返して閉じる。保存後に `OK`（失敗時は `FAIL`）を返す。
    - 理由: 以前は承認を待たずに本体を書き始めていたため、`.zip` の承認待ちで受信側が読まない間に RFCOMM の送信が失敗していた（2026-10-23 修正）。
  - 送信側は本体を書き終えてから最終応答行を読む（書き込み中に応答を並行して読まない）。
  - 途中で切れたファイル送信の再試行と再開（2026-10-23 追加）:
    - 送信側は FILE / IMAGE（FileName あり）のヘッダーに送信 1 件ごとの `TransferId`（32桁16進）を付ける。接続 / 本体 / 応答の段階で RFCOMM が切れたら、2秒空けて同じ `TransferId` で送り直す（初回を含め最大3回）。初回の承認待ちの失敗と `REJECTED` は送り直さない。
    - 受信側は `TransferId` 付きで途中まで受けた一時ファイルを10分間残す。同じ送信元・名前・サイズ・`TransferId` の再試行には承認を繰り返さず `READY:<受信済みバイト数>` を返し、送信側はその位置から本体を送る。受信・保存まで終わった後に同じ `TransferId` が届いた場合（送信側が `OK` を受け取れなかった）は `READY:<TotalBytes>` -> `OK` だけを返し、二重に保存しない。
    - `TransferId` を送らない / 知らない旧版との間では従来どおり `READY` で最初から送る。
  - 接続の維持: Bluetooth 経路で接続中の相手は、BLE のアドバタイズが10秒届かなくても、RFCOMM の転送中、または30秒以内に RFCOMM で通信できていれば切断しない（大きな転送や Wi-Fi Direct の探索中は同じ無線チップの BLE スキャンが止まりがちなため）。接続中のはずの相手から `CONNECT_REQ` が届いた場合は、相手側で接続が切れているとみなして古いセッションを閉じ、要求を受け直す（`BUSY` を返さない）。
  - RFCOMM の転送中は Wi-Fi Direct への昇格（5.3）を始めず、転送が終わるまで待つ（上限2分。Wi-Fi と Bluetooth が同じ無線チップでは Wi-Fi Direct の探索・グループ形成の間 Bluetooth の通信が大きく妨げられるため）。
  - FILE / IMAGE / TEXT / DISCONNECT / LAN_REQ / WFD_REQ は接続中（Connected, Bluetooth 経路）の相手からのみ受け付ける。
  - HotSync（5.5）は LAN / Wi-Fi Direct 経路のみ対応（Bluetooth 経路では行わない）。

#### 共通
- 受信の承認: 接続（LINKED）済みの相手からの単一ファイル（画像・文書・動画等）は承認なしで受信する。`.zip`（フォルダ送信・複数項目の一括送信で作る一時 ZIP を含む）と HotSync のみ受信側で承認する。
- 受信ファイルは `receive.save_directory` のフォルダに自動保存する (既定 `"downloads"` = この PC のダウンロード フォルダ (`SHGetKnownFolderPath`)、空 = データフォルダの `received_files`、それ以外は環境変数を展開した絶対パス。ダウンロード フォルダを取得できない / 作れない時だけ `received_files`。2026-11-02 に既定を `received_files` からダウンロード フォルダへ変更)。同名ファイルが存在する場合は `(1)`, `(2)` 形式で安全にリネーム保存。HotSync の上書き先はこの設定に関係しない。
- 受信側 PC ではカメラを起動しない（3.9）。
- **Wi-Fi Direct の常時維持** (2026-10-28、ユーザー指示。同梱の settings.json の既定の運用): データ経路は常に Wi-Fi Direct を使い、Bluetooth RFCOMM は接続の確立 (要求・承認・切断) と Wi-Fi Direct への昇格の合図だけに使う。同梱の settings.json は `wifi_direct_idle_teardown_seconds = 0.0` (接続直後に昇格し、セッション終了まで維持。アイドルでの破棄なし) と `wifi_direct_min_file_bytes = 1` (1 バイト以上のすべてのファイル / フォルダが昇格の対象。Wi-Fi Direct に切り替えられなければ Bluetooth RFCOMM へフォールバックして送る。中止するのは 25 MiB 以上かつ Bluetooth の見込み10分以上のファイルだけ。2026-10-29 変更、5.3) とする。
  - `wifi_direct_min_file_bytes = 0` は「無効」(サイズの条件を使わず Bluetooth でも送る) の意味のため、全ファイルを対象にする値は 1 とする (ユーザーの指示は 0 だったが、意図 = 全ファイルを Wi-Fi Direct で送る を満たす値として 1 を採用)。
  - 両方の PC で `wifi_direct_idle_teardown_seconds = 0` にすること。片方が 20 のままだと、その PC がアイドル 20 秒でリンクを破棄する。既存のインストールの利用者設定 (UserData\settings.json) は更新で置き換わらないため、各 PC で値を変える。
  - 常時維持中にリンクが消失した場合は RFCOMM へ切り戻し (5.3 の手順7)、次のファイルの送信前に昇格し直す。待機電力は Wi-Fi アダプタが動く分だけ増える (3 章の省電力目標より通信の待ち時間の短縮を優先する、利用者の選択)。
- **転送速度モード** (2026-11-02、ユーザー指示。`network.transfer_speed_mode`、Wi-Fi Direct を常時維持する経路で有効):
  - `Stable10M` (安定モード、既定): 送受信パイプライン 64KB x 16 (約 1 MB)、データ接続のソケット バッファ 2 MB。10-15 MB/s を息継ぎなく保つ。
  - `Turbo20M` (超高速ターボ): パイプライン 64KB x 64 (約 4 MB)、ソケット バッファ 4 MB。転送中は `transfer_boost_enabled` に関係なく EcoQoS を外し、プロセスの優先度クラスを ABOVE_NORMAL に上げる (最後の転送の終了で戻す)。
  - どちらの高速モードでも、ファイル / フォルダは大きさに関係なく Wi-Fi Direct / LAN でしか送らない。送信前に Wi-Fi Direct を確立できなければ (直前の切り替えの失敗直後でも 1 回は昇格し直す) Bluetooth RFCOMM では送らずに中止して `[ WARN ]` で知らせ、転送中に経路が切れた時も RFCOMM では送り直さない (サイレント フォールバックの禁止)。HotSync とクリップボードは従来どおり。
  - 送信の開始時にログへ `[ OK ] SENDing <名前> via WFD (Stable)` / `WFD (Turbo)` / `BT (Bluetooth)` を出し、カプセルの転送表示 (`転送中 | WFD (Stable)`) と Full の XFER 行にも経路とモードを出す。
  - 設定画面の通信経路は 安定モード / 超高速ターボ / 省電力 / Bluetooth のみ の 4 択で、[ 保存 ] でその場で反映する (`P2PNetworkEngine.ApplyRouteSettings`。接続中の経路も新しいモードへ合わせる)。
- **転送の診断ログと電波の集中** (2026-11-11、ユーザー指示。TCP 50056 のデータ転送 = LAN / Wi-Fi Direct 経路):
  - 経路とリンク速度: 送信 / 受信の開始時に `[ INFO ] XFER path: LAN TCP (link: 866 Mbps)` / `[ INFO ] XFER path: Wi-Fi Direct (link: 144 Mbps)` を出す。リンク速度はデータ接続のローカル IPv4 を持つアダプタの `NetworkInterface.Speed` (取得できなければ `unknown`)。転送 1 回につき 1 回だけ調べる。
  - 純速度 (送信側): 送信の完了時に、`ROUTE` 行 (総所要時間で割った速度) に加えて `[ OK ] XFER pure speed: 12.4 MB/s (wire: 9.4 s, total: 24.1 s [approval/prep: 14.7 s], size: 116.9 MB)` を出す。`wire` = 相手の `FILE_ACK` の後、最初のフレームをソケットへ書き始めてから最後のフレーム (SHA-256) を書き終えるまで。`total` = 送信の開始 (昇格待ちを含む) から相手の `FILE_DONE` まで。`approval/prep` = `total - wire` (昇格待ち + 相手の承認待ち + 相手の検証と保存の待ち)。`wire` はソケットへ書き終えた時点までのため、送信バッファ (2 MB / 4 MB) に収まる小さなファイルでは実際より速く出る。
  - 純速度 (受信側): 受信の完了時に `[ OK ] XFER pure speed (recv): 12.4 MB/s (wire: 9.4 s, size: 116.9 MB)` を出す (認証済みのデータ接続から本体を読み始めてから末尾の SHA-256 を読み終えるまで。ディスクへの書き込みを含む)。
  - BLE の一時停止: 1 MiB 以上の転送の間は BLE の受信 (Watcher) と発信 (Publisher) を止め、同じ無線チップ (Intel AX211 等) の電波の時間を Wi-Fi に譲る (`[ INFO ] XFER radio focus: ...`)。完了 / 失敗 / 取り消し / 切断のすべての経路で再開し (`[ OK ] XFER radio focus ended: ...`)、止めている間と再開後 10 秒 (PeerTimeout) は BLE の途絶によるピアの期限切れ判定をしない。1 MiB 未満の転送は対象にしない (停止 / 再開の切り替えの方が負担になるため)。発信を止めている間、第三の PC の一覧からはこの PC が一時的に消える。
  - 純速度の書式 (2026-11-11 変更): 送信側 `[ OK ] XFER pure_speed: 10.2 MB/s (min: 3.1, max: 14.0, avg: 10.2) wire: 11.5 s, total: 115.7 s [approval/prep: 104.2 s], size: 116.9 MB`、受信側 `[ OK ] XFER pure_speed (recv): ... (min: ..., max: ..., avg: ...) wire: ..., size: ...`。min / max は 0.5 秒以上の区間ごとの瞬間速度 (送信側はソケットへ書いたバイト数、受信側はソケットから受け取ったバイト数で測る。チャンクごとに時刻を見るだけでタイマーは使わない)。区間の間まったく進まなかった時は min = 0.0。0.5 秒未満で終わる転送は `min: -, max: -`。送信側の max は、送信バッファ (2 MB / 4 MB) を埋める最初の区間で実際の電波より高く出ることがある。avg = size / wire。MB = 1024 x 1024 バイト。
  - 待ち時間の内訳 (2026-11-11 追加): 純速度の次の行に `[ OK ] XFER wait breakdown (send): disk_read_wait_ms=120 (1.0%), socket_write_wait_ms=11200 (97.4%), wire_ms=11500 -> bottleneck: network` (受信側は `(recv): socket_read_wait_ms=... (...%), disk_write_wait_ms=... (...%), wire_ms=... -> bottleneck: ...`) を出す。送信側の disk_read_wait = 読み出し側のチャネルにチャンクが無く待った時間、socket_write_wait = ソケットへの書き込みを待った時間 (同じループで順に起きるため、2 つ + 暗号化の時間 = wire)。受信側の socket_read_wait = ソケットからフレームが届くのを待った時間、disk_write_wait = ファイルへの書き込み (最後のフラッシュを含む) を待った時間 (別々のループで並行して起きるため、それぞれを wire に対する割合で見る)。50% 以上を占めた側を bottleneck に書く (どちらも 50% 未満なら `mixed / cpu`)。
  - 端末間分離の記憶 (2026-11-11 追加): LAN TCP への昇格で、自分の LAN と同じサブネットにいる相手の LAN の IPv4 へ TCP 50055 が 2.5 秒以内に届かなかった時、そのネットワーク (アダプタ ID + 自分の IPv4 / マスク + 既定のゲートウェイ) を端末間分離として記憶する (`[ INFO ] DATA PATH LAN: ... remembered as client-isolated ...`)。つながっている間の LAN の確認は、RFCOMM の `LAN_REQ` も TCP の接続待ちも行わずに省き (`[ INFO ] DATA PATH LAN skipped on ... going straight to Wi-Fi Direct`)、すぐ Wi-Fi Direct へ進む。記憶はメモリだけで、自分の LAN の IPv4 が変わった時とアプリの再起動で忘れる。相手が別のサブネットの時は記憶しない (届かないのはルーティングのためで、端末間分離とは限らない)。相手のファイアウォールで届かなかった場合も同じネットワークでは LAN を試さなくなるが、Wi-Fi Direct で送れるため転送はできる。
  - 切断の診断 (2026-11-11 追加): LAN / Wi-Fi Direct の制御チャネル (TCP 50055) が切れた時、経路の切り戻しの行の前に `[ WARN ] LINK DIAG <経路> control channel to <相手> (<IPv4>) ended: <原因>; link age ..., last line received ... ago, last line sent ... ago, transfer active yes / no, Wi-Fi Direct device <状態>` を出す。原因は、相手の正常な切断 (`FIN: end of stream`)、または例外の型・HResult・SocketError (名前と番号)・Win32 のエラー番号・RST を受けたか・意味 (相手のリセット / キープアライブの時間切れ / ローカルのネットワーク スタックの中断 / アダプタの停止 / ローカルで閉じた)。Windows が Wi-Fi Direct のリンクの切断 (`WiFiDirectDevice.ConnectionStatusChanged`) を先に知らせた場合は、その旨を原因に書く (TCP のエラーより先に電波のリンクが切れた)。
  - 転送中のスリープ抑止と電源モード (1.5.7。`TransferPowerGuard`): 1 MiB 以上の送受信の間だけ、`PowerCreateRequest` + `PowerSetRequest(PowerRequestSystemRequired)` でシステムのスリープ / モダンスタンバイへの移行を止める (画面の消灯は止めない。標準ユーザー権限で動く)。あわせて Windows の電源モード (オーバーレイ) が「最適なパフォーマンス」でなければ、`PowerSetActiveOverlayScheme` で一時的に「最適なパフォーマンス」へ上げ、最後の転送の終わりで元のモードへ戻す (`[ OK ] XFER power mode overlay -> best performance ...` / `restored ...`)。電源プラン全体を有効にし直す `PowerSetActiveScheme` は使わないため、通常の Wi-Fi 接続は切れない。変更の前に元のモードを `UserData\power_overlay_restore.txt` に控え、転送中の異常終了は次の起動時に戻す。権限が無く変えられない環境では、今の電源モードを `[ INFO ]` で 1 回だけ記録して転送を続ける。バッテリー節約機能が ON の時は `[ WARN ] XFER Windows Battery Saver is ON ...` を記録する。転送ブーストや `wifi_power_boost_enabled` の設定に関係なく行う。電源モードの確認と一時変更は `network.power_overlay_boost_enabled` (1.5.8、既定 true、設定画面の ON / OFF) が true の時だけ行い、false の時はスリープの抑止だけを行う。この設定は HotSync で相手から取り込まない (各 PC で決める)。
  - Wi-Fi の省電力モードの変更の有効 / 無効 (1.5.6。`network.wifi_power_boost_enabled`、既定 false): 下の「確立の前からの省電力の解除」と「一時解除」は、この設定が true で、かつ転送ブースト (または超高速ターボ) が有効な時だけ行う。false の時は OS の電源プランを一切変えない。理由: 送信の前後で電源プランを有効にし直す (`PowerSetActiveScheme`) ため、無線ドライバー (Intel AX211 等) によっては送信の後に通常の Wi-Fi 接続が一時的に切れることがある。true の時も、書き換えるのは今使っている電源側 (AC 接続中は AC の値、バッテリー駆動中はバッテリーの値) だけにする (AC 接続中にバッテリー側を書き換えて不要な再適用をしない)。この設定は HotSync で相手から取り込まない (各 PC で決める)。
  - Wi-Fi Direct の確立の前からの省電力の解除 (2026-11-12、ユーザー指示「案 B」。`BeginWfdPowerHold`): 下の「一時解除」と同じ設定の変更を、要求側は昇格の要求を送る直前 (探索 / 接続の前)、承認側は Publisher / Listener を起動する直前から行う (無線ドライバーが接続の確立時にだけ値を読む場合に備える)。最初の 1 MiB 以上の送受信の終わりで戻す。小さな転送 (HotSync の settings.json 等) では戻さない。確立の失敗 / 中止 (`Wi-Fi Direct setup did not complete` / `request not accepted`)、受付期間 (60 秒) の満了、Bluetooth への切り戻し、セッションの終了、確立後 30 秒 (`WfdPowerHoldIdleLimit`) 転送が始まらなかった時は、必ず戻す (ワンショット タイマー。周期タイマーではない)。転送ごとの解除とは参照カウントで重ねるため、確立から転送の終わりまで途中で戻らない。ログは `[ INFO ] XFER Wi-Fi power hold: before the Wi-Fi Direct setup (requesting side / accepting side)` と `[ INFO ] XFER Wi-Fi power hold released (<理由>)`。
  - Wi-Fi Direct の再試行の間隔 (2026-11-12、ユーザー指示): 要求側は、昇格の要求を送った後に失敗した時刻を覚え、次の昇格 (送信前 / 装填時 / 接続直後の再試行 / 経路設定の変更のどこからでも) は失敗から 15 秒 (`WfdRetryDebounce`) が過ぎるまで待ってから要求する (`[ INFO ] WIFI-DIRECT last attempt to <相手> failed ... s ago, waiting ... s before asking again`)。このセッションで相手が Listen (`WFD_LISTEN_REQ`) を受け入れたことがあるのに断られた時は、旧版ではなく相手の Wi-Fi Direct が回復していないとみなし、続けて自律 GroupOwner (`WFD_REQ`) を要求しない。承認側は、Publisher がエラーなしで止まった時も解放の時刻を記録し、次の要求の Publisher は片付け (8 秒) を待ってから起動する。理由: 2026-11-12 12:03 の実機で、失敗の直後に Listen と自律 GroupOwner の要求が 20 秒間に 4 回届き、相手の Publisher が作り直しのたびに止まって送信が中止された。高速モードでは、1 回の送信の中で断られた時はそのまま中止する (送信の中での再試行はしない)。
  - Wi-Fi の省電力モードの一時解除: `network.transfer_boost_enabled = true` (または超高速ターボ) の時、1 MiB 以上の送受信の間だけ、今の電源プランの「ワイヤレス アダプターの設定 - 省電力モード」の AC / バッテリーの値を最大パフォーマンスにする (`WirelessPowerBoost`、powrprof の `PowerWriteACValueIndex` / `PowerWriteDCValueIndex` + `PowerSetActiveScheme`。外部プロセスは使わない。管理者権限は不要)。理由: バッテリー駆動の既定の「省電力 (中)」で、同じ 116.9 MB の Wi-Fi Direct の純速度が 1.1 MB/s に落ちていた (AC 接続では 4 - 5 MB/s)。最初の転送で変え、最後の転送の終了で元の値へ戻す (その間に利用者が値を変えていれば上書きしない)。変える前に元の値を `UserData\wifi_power_restore.txt` に控え、戻した後に消す。転送中に異常終了した場合は次の起動時に元へ戻す。ログは `[ OK ] XFER Wi-Fi power saving -> max performance for the transfer (was AC ... / battery ...)` と `[ OK ] XFER Wi-Fi power saving restored (...)`。変えられなければ `[ WARN ]` を記録して転送を続ける。
  - LAN の再昇格: `allow_lan_path = true` の時、接続直後だけでなく再昇格 (送信前 / 装填時 / 接続直後の再試行 / 経路設定の変更) でも Wi-Fi Direct より先に LAN TCP を試す (要求側のみ。両側から同時に TCP 50055 へ接続し合わないため)。LAN への TCP 50055 の接続の上限は 2.5 秒 (最初の SYN が 1 回失われても再送で届く長さ)。届かなかった相手には、自分の LAN の IPv4 が変わるまで同じセッションで LAN を試し直さない。
- **Wi-Fi Direct の 3 段階の先回り昇格** (2026-11-02、ユーザー指示。`P2PNetworkEngine.Warmup.cs`):
  - 接続完了: 要求側は RFCOMM の確立から 400 ms 置いて LAN / Wi-Fi Direct への昇格を始める (相手側の Bluetooth の後処理と重ねない)。常時維持 (`wifi_direct_idle_teardown_seconds <= 0`) で Wi-Fi Direct に失敗した時は、相手のファイアウォールが原因でなければ 3 秒後に 1 回だけ再試行する。承認側も常時維持の時は、4 秒の間に相手から昇格要求が 1 度も来なければ自分から昇格する。
  - 装填: THROW DECK に装填した時 (フォルダ / 複数項目は合計サイズの集計後、装填してから接続した時は接続時) に `WarmupWiFiDirectForDeck` を呼ぶ。Bluetooth で接続中なら、送信前の昇格と同じ条件 (`wifi_direct_min_file_bytes` / Bluetooth での見込み時間) に当たる時だけ、0.8 秒置いて裏で昇格を始める。Wi-Fi Direct で接続中ならアイドル ティアダウンを 120 秒まで延ばす。
  - 送信: 進行中の昇格 (装填時のものを含む) の完了を待って、その経路で送る。直前のデータ経路の切り替え (相手からの要求の受付を含む) が Bluetooth のまま終わってから 5 秒以上たっていれば、昇格し直す。
- **Wi-Fi Direct のオンデマンド昇格と即時ティアダウン** (2026-10-26、ユーザー指示。`network.wifi_direct_idle_teardown_seconds` > 0 の時。2026-10-28 以降は AppSettings の既定も 0 = 常時維持のため、利用者が 0 より大きい値を設定した時だけ):
  - 接続直後には Wi-Fi Direct へ昇格しない (待機中は Bluetooth RFCOMM / BLE のみ。Wi-Fi アダプタを省電力状態のまま保つ)。
  - 大きなファイル (`wifi_direct_min_file_bytes` / `wifi_direct_large_transfer_seconds`) の送信前と、HotSync (照合 / 送信。TCP 経路が必要) の時だけ、その場で昇格する。
  - Wi-Fi Direct 経路で TCP の転送 (オファーの承認待ちから本体の受信 / 送信の完了まで) と HotSync の照合が 1 件も無いまま `wifi_direct_idle_teardown_seconds` が過ぎたら、リンクを破棄 (`WiFiDirectDevice.Dispose` + Publisher / Listener の停止) して Bluetooth RFCOMM へ戻す (セッションは閉じない)。計時はアイドルになった時だけ動くワンショット タイマーで、転送が始まると止める。
  - 制御チャネルを閉じると相手も RFCOMM へ戻る (相手側は転送が無い間に切れた制御チャネルを「idle, closed by peer」として扱う)。次の大きな転送 / HotSync で再び昇格する。
  - 0 以下なら従来どおり接続直後に昇格し、切断までリンクを維持する。

### 5.6 受信ファイルの即時活用 (2026-10-26、ユーザー指示)
- MiniCapsule / ThreeRingHud / 格納中に受信した時は Full へ展開しない。格納中なら直前のモードで展開し、受信カードを出す:
  - MiniCapsule: 拡張パネルにサムネイル (56 x 42。画像のみ、それ以外は `[ PDF ]` 等の拡張子バッジ)、`● 受信しました`、ファイル名、サイズと送り主と保存先、`[ 開く ]` `[ フォルダ ]` `[ x ]`。
  - ThreeRingHud: リングと見出しの上に重ねて、サムネイル (88 x 66) と同じ内容とボタン。
  - `ui.received_card_seconds` (既定 20 秒) で自動で閉じる (マウスが乗っていれば延長)。出している間は自動格納しない。画像は THROW DECK にも装填する。
- Full 表示中は従来どおり、画像は受信フォトビューアー、それ以外は受信完了カード。どちらにも `[ 開く ]` を追加する。
- `[ 開く ]`: WinRT の `Windows.System.Launcher.LaunchFileAsync` に既定のアプリでの起動を依頼する (このアプリから外部プロセスを直接起動しない。CLAUDE.md 5)。開けなければ保存先をフォルダ表示する。`[ フォルダ ]`: `SHOpenFolderAndSelectItems`。
- Windows のトースト通知は使わない (未パッケージのアプリでボタン付きの通知を出すには AUMID と COM アクティベーターの登録が必要なため、アプリ内のカードで同じ操作を提供する)。

### 5.5 オフライン・ホットアップデート（HotSync）
インターネットのない閉域網や現場環境において、2台のPC間でアプリのスクリプトや設定を自動同期する仕組みです。

1. P2P接続完了後、クライアント側がサーバー側へ `HOTSYNC_CHECK` を送信。
2. 対象ファイル（`vision_engine.py`, `settings.json`）の最終更新時刻およびSHA-256ハッシュ値を照合。
3. 差分が存在する場合、新しい方から古い方へTCPストリームでファイルを転送・上書き。
4. `vision_engine.py` が更新された場合、C#側で `_pythonProcess.Kill()` ➔ `StartPythonVisionEngine()` を自動実行してメモリ上で即座に再起動。

### 5.7 ブロードキャスト送信 (複数台への一括順次送信) (1.2.2、2026-10-29 ユーザー指示)
- 設定: `network.broadcast_mode_enabled` (既定 `false` = 従来の 1 対 1 通信)。設定画面 (8.3) の `[ ● ON: 複数PCへ順番に一括送信 ]` / `[ ○ OFF: 通常の1対1通信 ]` で選び、`[ 保存 ]` で再起動なしに反映する。
- 方式: Bluetooth RFCOMM (`_rfcommOutgoingGate`) と Wi-Fi Direct (単一の GroupOwner / Client、解放後の `WfdReleaseSettle`) は複数台と同時にセッションを張るとドライバが競合する (`0x8007001F` / `0x80072740`) ため、`P2PNetworkEngine` の単一セッション (`_session`) は変えない。UI (`MainWindow.Broadcast.cs`) が選んだ相手へ 1 台ずつ「`RequestConnectionAsync` -&gt; `SendBundleAsync` / `SendFolderAsync` / `SendFileAsync` -&gt; `DisconnectAsync`」を順番に行う。Wi-Fi Direct を解放した後の落ち着き時間は、次の昇格の前にエンジンの既存の仕組みが待つ。
- ON の間:
  - 信頼済みピアへの自動リンク (`TryAutoLink`) を止める (`P2PNetworkEngine.AutoLinkPaused`)。信頼済みピアからの接続要求の自動承認はそのまま (送信先が信頼済みなら、相手側で承認の操作が要らない)。
  - PEERS 一覧とカプセルのクイックピア接続リストの各行のボタンは、接続ではなく送信対象の選択になる (`[ ● 送信対象 ]` ネオンライム / `[ ○ 対象外 ]` 通常色。セッション中の相手の行だけは接続状態を出す)。選択はメモリだけに持ち、圏外になっても残す (送信時は発見済みのものだけを対象にする)。1 台も選んでいなければ、発見済みのすべての PC を対象にする。
  - 表示: NETWORK の大見出しに `● ブロードキャスト待機 (対象 <n> 台)` (未選択なら `/ 未選択: 発見済みすべて` を付ける)、一括送信中は `● 一括送信中 (<現在>/<合計> 台目: <相手PC名>)`。カプセルの接続チップと 3 連リングの通信欄にも短い表記 (`一括待機 (n台)` / `一括 i/n: 相手`) を出す。
  - THROW (`THROW_RELEASE`) / `[ 送信 ]` / カプセルへのドロップ / `AUTO_SEND` は、未接続でも一括送信を始める。
- 一括送信の手順:
  1. 対象を決める。既にどれかの対象と接続していれば、その相手を最初にして接続し直さずに送る。
  2. 1 台ごとに、別の相手とのセッションが残っていれば閉じ、接続を要求する。接続できない / 拒否 / 圏外の相手は `[ WARN ] BROADCAST skipped <PC名> (connection failed/rejected)` を記録して次へ進む。
  3. 接続したら装填中の項目を送り (複数項目 / フォルダの ZIP はエンジンが相手ごとに作る)、成否に関係なく切断してから次へ進む。
  4. 全員の処理が終わったら `[ OK ] BROADCAST SENT <成功>/<対象> peers` (1 台でも失敗なら `[ WARN ]`) をイベント ログとステータス バーに出し、THROW DECK の表示を完了 / 送信失敗にする。
  5. 実行中は `[ 切断 ]` (相手と相手の間の未接続の時も押せる) で残りを取り消す (`[ WARN ] BROADCAST canceled`)。OFF にして保存した時と終了時も取り消す。
- 注意: 送信のたびに切断するため、受信側では「相手が切断した」扱いで送信側への自動リンク / 自動承認が一時停止する (既存の規則)。次のブロードキャストでは、受信側で `[ 承認 ]` が必要になる。

---

## 6. システムフック & デスクトップ連携仕様 (`SystemHookWatcher.cs`)

### 6.1 フォト自動検知（Recentショートカット解析 / Ctrl+C完全不使用）
従来の「画面をキャプチャする」または「仮想キーでCtrl+Cを送信してクリップボードを奪う」という乱暴な方式は一切使用していません。

1. `SetWinEventHook` で `EVENT_SYSTEM_FOREGROUND` を監視（待機CPU 0%）。
2. 最前面ウィンドウのプロセスが `Microsoft.Photos`（フォト）またはウィンドウタイトルが「フォト」であることを検知。
3. `%AppData%\Microsoft\Windows\Recent` フォルダ内の最新 `.lnk` ファイル（最大10件）を COM `IShellLinkW` インターフェース（またはバイナリパーサー）で解析。
4. 直近に開かれた画像（`.jpg`, `.png`, `.webp`, `.mp4` 等）の実体ファイルパスを完全非侵入で取得。
5. C#のメイン画面（THROW DECK）に写真を装填し、**自動的にカメラを12秒間だけ起床（オートウェイク）**。
6. **発火条件の厳格化** (2026-10-26、ユーザー指示): 写真の「閲覧」と「送信意図」を分けるため、同じ写真が `hook.photo_dwell_seconds` (既定 2.0 秒) 以上表示され続けた時だけ 5 を行う。
   - 写真を解決したら、フォトアプリのウィンドウとタイトルを覚えてワンショット タイマー (フォトアプリが前面にある間だけ) を掛ける。
   - 期限にフォトアプリがまだ前面で、タイトル (表示中の写真) が変わっていなければ装填する。タイトルが変わっていれば次の写真へスライドしたとみなし、タイトルのファイル名と既知のフォルダから表示中の写真を求め直して静止の確認をやり直す (スライド閲覧中は発火しない)。
   - フォトアプリから離れたら確認をやめる。0 以下なら従来どおり開いた時点で装填する。

### 6.2 クリップボード共有 (オンデマンド送信) & 無限ループ防止同期
> **利用者が設定画面で ON にした時だけ動作する** (1.6.0。`FeatureFlags.EnableClipboardShare = true` に戻し、実際の ON / OFF は `clipboard.enabled` (既定 false) で選ぶ。基本設定の「クリップボード共有」の `[ ● ON ]` / `[ ○ OFF ]` で切り替え、保存した時点で再起動なしに反映する。PC ごとのプライバシーの設定のため HotSync では同期しない)。OFF (または FeatureFlags が false) の間は次のとおりで、以下のこの節の内容は ON の時だけ動作する (2026-11-12 の封鎖時と同じ扱い):
> - 画面: Full の NETWORK 欄の `[ クリップボード送信 ]` の行と ThreeRingHud のクリップボード アイコンを出さない。
> - ホットキー: `clipboard.send_hotkey` を `RegisterHotKey` で登録しない。
> - 送信: `SendClipboardNowAsync` / `P2PNetworkEngine.SendClipboardTextAsync` / `SendClipboardImageAsync` は何も送らずに戻る。
> - 受信: `ClipboardReceived` を購読せず、相手 (旧版) から届いた `CLIPBOARD_SYNC` は復号も適用もせずに破棄して `[ INFO ] CLIPBOARD from <相手> dropped ...` を記録する。RFCOMM の TEXT / IMAGE (FileName なし) は本体を読まずに `REJECTED` を返す。`SystemHookWatcher.ApplyRemoteText` / `ApplyRemoteFiles` / `ApplyRemoteImagePng` もローカルのクリップボードへ書かない。
> **常時・全自動の同期は行わず、明示的なオンデマンド送信だけとする** (2026-10-26 ユーザー指示。同日の「準備中として封鎖」を置き換える)。
> - 送信: Full の NETWORK 欄の `[ クリップボードを送信 ]`、ThreeRingHud のヘッダーのクリップボード アイコン、または `clipboard.send_hotkey` (既定 `Ctrl+Alt+Shift+C`、`RegisterHotKey` で登録。キー入力の監視はしない) を押した時だけ、その時点の内容を 1 回読み (`SystemHookWatcher.CaptureClipboardNow`)、接続中の相手へ送る。テキスト / 画像は相手のクリップボードへ、エクスプローラーでコピーしたファイルは THROW DECK に装填してファイルとして送る。接続中だけ押せる。
> - 受信: 相手が明示的に送った `CLIPBOARD_SYNC` (LAN / Wi-Fi Direct) / RFCOMM の TEXT・IMAGE をローカルのクリップボードへ適用する (下記 4 の無限ループ防止付き)。
> - 常時同期 (`FeatureFlags.EnableClipboardAutoSync = false`): `AddClipboardFormatListener` を登録せず、コピーのたびにプロセスを起こさない。以下 1 - 3 は常時同期を有効にした場合だけ動作する。

1. `CreateWindowEx` で非表示のメッセージ専用ウィンドウ（`HWND_MESSAGE = -3`）を生成。
2. `AddClipboardFormatListener` を登録し、OSの `WM_CLIPBOARDUPDATE` メッセージを受信。
3. テキスト、画像（PNG圧縮メモリ効率化）、ファイルドロップ（`CF_HDROP`）を自動抽出。
4. **無限ピンポンループ防止**: リモートPCから受信したクリップボードデータをローカルOSに適用する際は、`_isUpdatingFromRemote = true` フラグをセットし、自身のリスナーが再発火して相手に送り送り返される無限ループを 100% 遮断。

### 6.3 低レベルキーボードフック (WH_KEYBOARD_LL)
- `SetWindowsHookEx(WH_KEYBOARD_LL)` による完全イベント駆動監視（キー入力時のみ発火、非押下時の電力は 0.00W）。
- **Windows Copilotキーの吸収**: 新型Windows PCに搭載されているCopilotキー（`Win + Shift + F23: VK_F23 = 0x86`）または代替キー（`Right Ctrl = 0xA3`, `F12 = 0x7B`）の押下を検知した瞬間、OS標準のCopilot起動を阻止するためにイベントを吸収（`return (IntPtr)1`）し、代わりに本アプリの「3連サークルゲージHUD」を即座に展開。
- **仮想デスクトップ切替の検知**: ユーザーがキーボードで `Ctrl + Win + ← / →` を押した際もフックで検知し、DWMウィンドウの再アタッチ処理を実行。

### 6.4 エクスプローラー連携 (「送る」) & Windows スタートアップ (2026-10-26、ユーザー指示)
- **「送る (Send to)」**: 設定画面 (8.3) の `[ 「送る」 ]` で、`%AppData%\Microsoft\Windows\SendTo\1210M14R10 (THROW DECK).lnk` (対象 = 実行ファイル、引数 `--send`) を `IShellLinkW` + `IPersistFile` (COM) で作る / 消す。エクスプローラーは選んだ項目のパスを引数の後ろに付けて起動する。
  - 既に動いている時: 2 つ目のプロセスは単一インスタンスの Mutex で止まり、パスを名前付きパイプ `1210M14R10.SendTo.<セッション ID>` (`PipeOptions.CurrentUserOnly`、1 行 1 パス、最大 1000 件 / 1 MB) で動作中のインスタンスへ渡して終える。待ち受けは `WaitForConnectionAsync` (カーネル待機)。
  - 動いていない時: そのまま起動し、サービスの開始後に装填する。
  - 受け取ったパスは THROW DECK に装填し、接続中ならそのまま送信、未接続なら送信側のカメラを起こす。格納中なら直前のモードで展開して装填を見せる。
- **スタートアップ**: 設定画面の `[ 起動時に起動 ]` で `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` の値 `1210M14R10` = `"<実行ファイル>" --startup` を書く / 消す (`Microsoft.Win32.Registry`。reg.exe 等の外部プロセスは使わない)。`--startup` で起動した時は、中央に Full を出さず、フォーカスを奪わずに MiniCapsule で表示し、通常の自動格納で隠れる。登録済みの値が別の場所を指していれば起動時に今の実行ファイルへ書き直す。

---

## 7. メインUI & 表示モード仕様 (`MainWindow.xaml` / `MainWindow.xaml.cs`)

### 7.1 画面表示モードの遷移設計

```mermaid
stateDiagram-v2
    Full: フルメイン画面 (THROW DECK)<br/>1240 x 780
    Hud: 3連サークルゲージHUD<br/>330 x 175
    Capsule: 1行ミニカプセル (Mini-Pill)<br/>430 - 470 x 44
    Edge: 格納 (完全自動隠蔽)<br/>画面に何も残さない (代替: 320 x 8)

    Full --> Capsule: 「カプセル」ボタン
    Full --> Hud: 右クリック / Copilotキー / 「3連リング」ボタン
    Capsule --> Full: ダブルクリック / 展開ボタン
    Capsule --> Hud: リングボタン
    Hud --> Capsule: ミニボタン
    Hud --> Full: ダブルクリック / 展開ボタン / 全画面ボタン (最大化して展開)
    Full --> Full: 「最大化」/「元のサイズ」ボタン / タイトルバーのダブルクリック (最大化の切り替え)

    Capsule --> Edge: マウス離脱後3.5秒 (ピン留めOFF時)
    Hud --> Edge: マウス離脱後3.5秒 (ピン留めOFF時)
    Edge --> Capsule: 画面上端 (下側配置は下端) に触れる (0秒即座復帰、触れたモニターに展開)
    Edge --> Hud: 直前がHUDだった場合は上端に触れてHUD復帰
```

### 7.2 モダン・ソフトブロック (Bento Card) デザインシステム (2026-11-08 UI 刷新。UI_REDESIGN_FOR_CLAUDE.md)
- **下地の 3 段**: Background `#121519` < Surface `#1A1E24` < SurfaceRaised `#232931`、境界線 Line `#2E3640`。文字 `#DDE1E6` / 補足 `#8A939D`。
- **アクセントカラー (標準)**: `#84CC16` (Cyber Lime Green) / `#A3E635` (Bright Lime)。`ui.sync_ui_with_orb_color` (既定 true) の間は、オーブが今表示している色 (テーマ / 装填中のシアン / 接続中のライム / 低バッテリーの赤色巨星) の組 (`CapsuleThemePalette` の Accent / AccentSoft / AccentDim / FrameEdge / CardEdge / SurfaceTint / RingPens。すべて Frozen) を、App.xaml と同じキー (BrushAccent / BrushAccentBright / BrushAccentDim / BrushFrame / BrushEdgeGlow / BrushChoiceSelected) でウィンドウのリソースへ差し込む (XAML は DynamicResource で参照)。色が変わった時だけ参照を差し替える (周期処理なし)。OFF なら差し込みを外して標準のライムに戻す。PC 負荷オーラはオーブのコロナだけで、画面全体には混ぜない。状態の意味の色 (接続完了のネオンライム `BrushLinked` / 承認待ちのアンバー / 診断のコーラル `#F97366`) はテーマに関係なく固定。
- **UI テーマ** (`ui.ui_theme`、2026-11-09): Dark (上の 3 段) / Light (Background `#F3F4F6` / Surface `#FFFFFF` / 文字 `#1F2328`) / MutedSlate (Background `#23272E` / Surface `#2B3038`)。Full 画面と設定画面のルート (FullRoot) のリソースへ同じキーで差し込む (UiThemes.cs)。
- **タイポグラフィ**: UI は `Segoe UI Variable Text, BIZ UDPGothic, Yu Gothic UI, Meiryo UI` (`FontUi`。英数字は Segoe UI Variable Text、日本語は BIZ UDPGothic) + `Typography.NumeralAlignment="Tabular"` (文字はやわらかく、数字の桁はぶれない)。`Consolas` (`FontMono`) はイベントログ / IP アドレス / ポート / システム状態のテレメトリだけ。
- **ブロック (角丸)**: 大ブロック (ハンドレーダー / THROW DECK / イベント / 右カラムの各ブロック) `CornerRadius 12` (`BlockPanel`)、中ブロック (指標のミニブロック / ピア行 / 承認バー / 受信カード) 8 - 10、ボタン・チップ 6。ボタンは角括弧の表記をやめ、普段から塗りと 1px の枠を持つソフトブロック (`ChromeButton`)。主要な操作 (今すぐ送信 / 承認 / 保存 / 開く) はアクセント枠の `PrimaryButton`。ステータス表示とログの `[ OK ]` 等の ASCII タグは CLAUDE.md 2 章のまま使う。
- **Full 画面の右カラム (幅 420)**: 上から 接続・ピア (接続状態のバナー、送信ボタン、周辺 PC の行) / 通信の診断 (ファイアウォールでの受信ブロック・Wi-Fi Direct への切り替え失敗の時だけ、理由と「firewall_allow.bat の場所を開く」をコーラル枠のカードで出す) / ビジョンと電力 (カメラ・認識の速さ・アプリの推定消費電力・バッテリーの 2 列のミニブロック + 等幅の詳細) / システム稼働ステータス (EcoQoS・アフィニティ・フック・NIC・BLE・BT・UDP・TCP の等幅バッジ)。ハンドレーダーは認識不良の理由 (照明が暗すぎます / 手を近づけてください / 逆光で認識が不安定です) を背景付きの角丸バッジで出し、操作ガイドは日本語の角丸ミニチップ。
- **光沢の撤廃**: カプセル上半分の艶 / オーブの三日月光沢は描かない。内側の縁のハイライトはアルファ 0x18。オーブは 78 x 78 の正円のウィンドウで、不透明度は常に 1.0 (3.10 の 2026-11-09 の改訂)。
- **設定画面の最上段**: 「外観・カラーテーマ」(10 色のボタン、画面全体の色の連動 ON / OFF) と「オーブの色変化・連動エフェクト」(`ui.orb_state_color_sync` / `orb_vitals` / `cpu_ambient_aura` / `orb_edge_magnet` / `idle_form`)。どちらも押した時点で反映して settings.json へ保存する。
- **WindowChrome**: `CaptionHeight="0"`, `GlassFrameThickness="0"`, `AllowsTransparency="False"` に設定。WPFの透過ウィンドウ（AllowsTransparency=True）によるDirectXソフトウェアレンダリングフォールバックとDWM高負荷を回避し、完全なハードウェアアクセラレーションを維持。

---

## 8. 設定仕様 (`settings.json`) & ビルド・デプロイ手順

### 8.1 `settings.json` の全キーパラメータ解説

```json
{
  "application": {
    "name": "1210M14R10",
    "version": "1.0.0",
    "log_level": "INFO"
  },
  "update": {
    "github_repository": "",               // 更新を配る GitHub リポジトリの URL (例: https://github.com/owner/name)。空なら確認しない (8.2)
    "check_on_startup": true,              // 起動時に 1 回だけ新しい版を確認し、裏でダウンロードする
    "include_prerelease": false            // GitHub のプレリリースも対象にするか
  },
  "network": {
    "ble_manufacturer_id": 4624,          // BLE カンパニーID (0x1210)
    "ble_advertisement_interval_ms": 250,  // BLE 発信間隔 (ms)
    "udp_vision_port": 50060,              // Py -> C# ジェスチャーストリームポート
    "udp_command_port": 50061,             // C# -> Py 制御ポート
    "tcp_control_port": 50055,             // P2P 制御コマンドポート
    "tcp_data_port": 50056,                // P2P 高速ファイル転送ポート
    "wifi_direct_subnet": "192.168.137.0/24",  // Wi-Fi Direct アダプタ判定用サブネット (NIC 優先順位の判定と GroupOwner ゲートウェイの推定)
    "wifi_direct_enabled": true,               // RFCOMM で LINKED 後に Wi-Fi Direct へ昇格するか (false: Bluetooth RFCOMM のみ、または LAN TCP)
    "wifi_direct_ssid_prefix": "DIRECT-1210-", // 自律 GroupOwner (Legacy AP) の SSID 接頭辞
    "allow_lan_path": true,                    // 通常の LAN (UDP 50057 / LAN TCP) を使うか (キーが無い時の既定は false。同梱の settings.json は 2026-10-31 ユーザー指示で true: 同じルーターの 5GHz Wi-Fi を 2.4GHz の Wi-Fi Direct より優先する)
    "wifi_direct_large_transfer_seconds": 300.0,   // Bluetooth でこの秒数以上かかる見込みのファイルは Wi-Fi Direct へ切り替えてから送る (0 以下で無効、5.3)
    "wifi_direct_min_file_bytes": 1,               // このバイト数以上のファイル / フォルダは Wi-Fi Direct へ切り替えてから送る (0 以下で無効、5.3。同梱値 1 = 全ファイル、2026-10-28)
    "bluetooth_estimated_bytes_per_second": 50000.0, // 上の見込みに使う Bluetooth 転送速度の初期値 (実測で置き換える)
    "transfer_speed_mode": "Stable10M",             // 高速モードの転送速度 (Stable10M = 安定 / Turbo20M = 超高速ターボ、5.3)
    "wifi_direct_idle_teardown_seconds": 0.0,       // Wi-Fi Direct をオンデマンドで使い、転送後この秒数アイドルなら破棄して RFCOMM へ戻す (0 以下: 接続直後に昇格して維持、5.4。同梱値 0 = 常時維持、2026-10-28)
    "broadcast_mode_enabled": false,                // ブロードキャスト送信 (選んだ複数の PC へ 1 台ずつ接続 -> 送信 -> 切断。自動リンクは停止)。既定 false = 1 対 1 (5.7、1.2.2)
    "transfer_boost_enabled": true,                 // 転送ブースト: TCP 50056 の送受信中だけ自プロセスの EcoQoS を外す (false = 送受信中も省電力のまま、5.4。1.2.3)
    "power_overlay_boost_enabled": true,            // 転送中だけ Windows の電源モードを「最適なパフォーマンス」へ一時的に上げるか (false = 電源モードは変えずスリープの抑止だけ。5.5。1.5.8)
    "wifi_power_boost_enabled": false               // 転送時と Wi-Fi Direct の確立時に電源プランの「ワイヤレス アダプターの省電力モード」を一時的に最大パフォーマンスにするか (既定 false = 電源プランを一切変えない。5.5。1.5.6)
  },
  "vision": {
    "camera_index": 0,                     // 使用カメラデバイス番号 (0: 内蔵/第1カメラ)
    "frame_width": 320,                    // キャプチャ横解像度 (省電力最適化)
    "frame_height": 240,                   // キャプチャ縦解像度 (省電力最適化)
    "target_fps": 15,                      // 通常稼働時目標FPS (15FPS: 約66ms周期)
    "buffer_size": 1,                      // OpenCV内部バッファ (遅延蓄積ゼロ)
    "model_path": "hand_landmarker.task",  // MediaPipe Float16モデルファイル名
    "sleep_timeout_seconds": 10.0,         // 手未検出からカメラ切断までの秒数
    "sleep_fps": 0.0,                      // スリープ時FPS (完全凍結)
    "active_fps": 15.0,                    // 稼働時FPS
    "dark_brightness_threshold": 45.0,     // 平均輝度がこれ未満なら「照明が暗すぎます」(4.4)
    "far_hand_size_threshold": 0.14,       // 手の外接矩形の長辺がこれ未満なら「手を近づけてください」(4.4)
    "low_confidence_threshold": 0.70       // handedness スコアがこれ未満なら「認識が不安定です」(4.4)
  },
  "gesture": {
    "pinch_threshold": 0.048,              // 親指-人差し指ピンチ開始距離
    "pinch_release_threshold": 0.068,      // ピンチ解放距離 (ヒステリシス)
    "middle_pinch_threshold": 0.052,       // 親指-中指ピンチ開始距離
    "middle_pinch_release_threshold": 0.072,// 親指-中指解放距離
    "fist_finger_curl_threshold": 0.095,   // グー判定しきい値
    "push_scale_ratio_threshold": 1.40,    // PUSH急拡大率しきい値
    "swipe_velocity_threshold": 0.75,      // 水平スワイプ速度しきい値
    "throw_cooldown_seconds": 2.0,         // スロー送信後のクールダウン秒数
    "mouse_smoothing_factor": 0.35         // 動的EMA平滑化基準値
  },
  "hook": {
    "alternate_hud_keys_enabled": false,   // 代替キー (Right Ctrl / F12) も HUD 切替に使う
    "photo_dwell_seconds": 2.0             // フォトで同じ写真をこの秒数以上表示した時だけ装填 + オートウェイク (6.1)
  },
  "ui": {
    "edge_reveal_width": 320.0,            // 格納中に上端 (下側配置は下端) のこの幅 (DIP) に触れたら展開する (3.10)
    "edge_reveal_delay_ms": 0,             // 上端に触れてから展開するまでの待ち (0 = 即座。下端は最低 300)
    "received_card_seconds": 20.0,         // 受信カードを自動で閉じるまでの秒数 (0 以下: 自動では閉じない、5.6)
    "toggle_hotkey": "Alt+Shift+C",        // アプリの呼び出し / 格納のショートカット (空 = 登録しない、3.10)
    "capsule_theme": "EmeraldGreen",       // カラーテーマ (EmeraldGreen / CyanBlue / CrimsonRed / VioletPurple / AmberGold / LimeNeon / DeepAzure / PlatinumWhite、3.10)
    "idle_form": "edge",                   // 自動格納の形 ("edge" = 画面の端へ隠す / "orb" = フローティングオーブ、3.10)
    "orb_edge_magnet": true,               // オーブを作業領域の端へ吸着させる (3.10)
    "orb_x": null,                         // オーブの左上 (DIP。null = 未保存、ドラッグを放した時に保存、3.10)
    "orb_y": null,
    "z_order_mode": "Topmost",             // コンパクト表示の重なり順 ("Topmost" = 上にする / "Normal" = 下にする、3.10)
    "orb_vitals": true,                    // オーブの PC バイタル連動 (赤色巨星 / 充電のキラリ / 深夜の減光、3.10)
    "auto_load_screenshot": false,         // スクショ即装填 (画像のコピーを PNG にして THROW DECK へ。現在は FeatureFlags.EnableAutoLoadScreenshot = false で機能ごと停止、3.10)
    "cpu_ambient_aura": true,              // PC 負荷オーラ (オーブ表示中だけ 5 秒ごとに CPU 使用率を見てコロナに暖色を混ぜる)
    "recent_clipboard": true,              // コピーしたテキストを直近の履歴 (最新 3 件、メモリだけ) に入れる
    "sync_ui_with_orb_color": true,        // 画面全体 (Full / 3連リング / 設定画面) のアクセントをオーブ / テーマの色に合わせる (false = 標準のライム)
    "orb_state_color_sync": true,          // オーブ / カプセルの状態連動カラー (接続中ライム / 装填中シアン)。false = 常に選んだテーマの色
    "ui_theme": "Dark"                     // UI テーマ: Dark / Light / MutedSlate (Full 画面と設定画面の下地)
  },
  "receive": {
    "save_directory": "downloads",         // 受信ファイルの保存先 ("downloads" = ダウンロード フォルダ (既定) / "" = received_files / 絶対パス、5.4)
    "photo_save_directory_mode": "pictures", // 受信した写真・画像の保存先 ("pictures" = ピクチャ\photo_sub_folder (既定) / "custom" = photo_custom_directory / "same_as_files" = save_directory と同じ、5.6)
    "photo_sub_folder": "1210M14R10",      // "pictures" の時のサブフォルダ ("1210M14R10/旅行" のような階層も可)
    "photo_custom_directory": "",          // "custom" の時の絶対パス
    "auto_sort_by_peer": false             // 写真を送信元 PC 名のサブフォルダに分ける
  },
  "clipboard": {
    "enabled": false,                      // クリップボード共有 (オンデマンド送受信) を使うか (既定 false。設定画面で ON / OFF、HotSync では同期しない、6.2)
    "send_hotkey": "Ctrl+Alt+Shift+C"      // 今のクリップボードを相手へ送るショートカット (enabled = true の時だけ登録。空 = 登録しない、6.2)
  }
}
```

### 8.2 ビルド & 配布パッケージ作成手順

プロジェクト直下のバッチファイル `配布用フォルダを最新に更新.bat` を実行することで、完全自動でシングルバイナリビルドと連番付きZIP作成が行われます。

```bat
# 手動ビルドコマンド
dotnet publish -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:TieredPGO=true ^
  -o ./Publish_Offline
```

- **成果物構成**:
  - `Publish_Offline/1210M14R10.exe` (.NETランタイム内包の単一実行ファイル)
  - `Publish_Offline/vision_engine.py` (Pythonビジョンエンジン)
  - `Publish_Offline/settings.json` (設定ファイル)
  - `Publish_Offline/hand_landmarker.task` (MediaPipe Tasksモデル)
  - `Publish_Offline/python/` (同梱 Python ランタイム。2026-10-23 追加、ユーザー指示)
  - `Publish_Offline/THIRD_PARTY_NOTICES.txt` (同梱コンポーネントのライセンス一覧)
- **同梱 Python ランタイム** (2026-10-23 追加、ユーザー指示):
  - 配布先 PC に Python / pip を入れなくてもビジョンエンジンが動くよう、python.org 公式の埋め込み版 Python (Windows embeddable package、x64) と固定版のパッケージを `python/` に同梱する。
    - 理由: 2026-10-23 の実機 (SUDO) で、Python はあるが `cv2` / `mediapipe` が無く、`vision_engine.py` が import の時点で落ちて `CRASH_LOOP` になった (`vision_engine.log` も作られない)。配布先の環境に依存させない。
  - Python の版: 3.13.17 (x64)。ダウンロードした ZIP は python.org のリリースファイル一覧の SHA-256 と照合する。
  - パッケージ: プロジェクト直下の `python_requirements.txt` に全依存を完全固定で記載し (`--no-deps`)、`cv2` は `opencv-contrib-python` だけを入れる (`opencv-python` と同じ `cv2` を提供し衝突するため)。
  - `python313._pth` で検索パスを `python313.zip` / `.` / `Lib\site-packages` に限定する (配布先の `PYTHONPATH` とユーザー site を読まない)。
  - 作成: `prepare_python_runtime.bat` (ASCII / CRLF) がプロジェクト直下の `python_runtime/` を作る (埋め込み版のダウンロードと SHA-256 照合、ビルド PC の pip で `--target` / `--platform win_amd64` / `--python-version 3.13` / `--abi cp313` を指定して wheel を展開、同梱 `python.exe` で `cv2` / `mediapipe` の import を確認)。`配布用フォルダを最新に更新.bat` は `/ifneeded` 付きで呼び、Python の SHA-256 か `python_requirements.txt` が変わった時だけ作り直してから `Publish_Offline/python/` へ複製する。ビルド PC には pip の使える Python が必要。
  - 探索順 (`PythonLocator`): `settings.json` の `python_executable` > 実行フォルダの `python\python.exe` (同梱) > PATH (WindowsApps のエイリアスは除外) > `%LocalAppData%\Programs\Python` > `%ProgramFiles%`。
  - EcoQoS / E コアアフィニティ / 推論スレッド 1 の制約は同梱ランタイムでも同じく適用する (起動するのは `vision_engine.py` のまま)。
- **自動更新 (Velopack + GitHub Releases)** (2026-10-23 追加、ユーザー指示):
  - 配布の形は 2 つ。**インストール版** (`Releases/1210M14R10-win-Setup.exe`、または `1210M14R10-win-Portable.zip`) は自動更新に対応する。**ZIP 版** (`Publish_OfflineN.zip`) は自動更新しない (新しい ZIP をダウンロードして入れ替える)。
  - リリースの作成: `make_velopack_release.bat <版>` (ASCII / CRLF、版は `1.0.1` の形)。`Publish_Velopack/` へ `-p:Version=<版>` で publish し、同梱物 (ZIP 版と同じ。ログ・受信ファイル・信頼済みピアは含めない) を揃えて `vpk pack -u 1210M14R10 -v <版> -r win-x64 -e 1210M14R10.exe -o Releases` を実行する。`Releases/` に前の版の full パッケージがあれば差分 (delta) パッケージも作る。
  - 公開: `make_velopack_release.bat <版> /upload https://github.com/<owner>/<name>` で、`vpk download github` (差分用に前の版を取得) -> `vpk pack` -> `vpk upload github --publish --tag v<版>` を行う。トークンは環境変数 `GITHUB_TOKEN` から読み、ファイルには書かない。リポジトリは公開 (public) にする (配布先はトークン無しで Releases を読むため)。
  - 確認: `update.github_repository` の GitHub Releases を、次の 3 つの時だけ確認する。周期的な確認 (タイマー / ポーリング) はしない (CLAUDE.md 3章)。利用者の `settings.json` で空なら同梱の `settings.json` の値を使う。インストール版でない (ZIP 版 / 開発中のビルド) 場合と、URL が空の場合は確認しない。確認は同時に 1 つだけ走らせる。(2026-10-27 追加、ユーザー承認: 2 と 3)
    1. 起動後に 1 回 (`update.check_on_startup`)。
    2. 1 が失敗した場合 (ネットワーク未接続など) だけ、`Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged` を登録し、インターネットに出られる状態 (`NetworkConnectivityLevel.InternetAccess`) になった最初の通知で 1 回だけ確認し直す。通知は再確認を始めた時・確認が成功した時・終了時に解除する。再確認も失敗した場合は、次の起動か 3 まで確認しない (常駐中ずっと待ち受けない)。`check_on_startup = false` なら 1 と同じく行わない。
    3. 設定画面の「アップデート」欄の `[ 更新を確認 ]` を押した時に 1 回。利用者の操作なので `check_on_startup = false` でも確認する。確認中はボタンを押せなくし (GitHub API の未認証の回数制限を連打で使い切らない)、結果 (`[ OK ] 最新の版です` / ダウンロード済み / `[ WARN ] 確認できませんでした`) を欄に出す。ダウンロード済みで未適用の版があれば通信しない。
  - 新しい版があれば裏でダウンロードし、タイトルバーに `[ 更新 v<版> ]` を出す。押すと通常の終了処理の後に適用して再起動する (受信中は適用しない)。押さなかった場合はアプリの終了時に適用し、次の起動から新しい版になる。
  - 確認中の表示とログ (2026-10-28 追加、ユーザー指示): 起動時の確認を始めた時に `[ INFO ] UPDATE checking for a new version (installed v<版>)` を記録し、確認 / ダウンロードの間はタイトルバーに `[ WAIT ] 更新を確認中` を出す (`[ 更新 v<版> ]` を出している間は出さない)。確認が終わる前にアプリを終了した場合は `[ WARN ] UPDATE check interrupted by exit before it finished ...` を記録する。理由: 2026-10-27 の実機で、起動し直した約4秒後に終了したため確認が打ち切られ、ログに何も残らず「起動し直しても更新されない」理由が分からなかった。表示とログは確認の開始時と終了時に1回ずつ更新するだけで、周期的な処理は加えない。
  - 確認の待ち時間 (2026-11-11 変更、ユーザー指示「アプリ内で更新できない」): GitHub Releases への問い合わせ (`CheckForUpdatesAsync`) は 60 秒まで待つ (以前は 10 秒)。Velopack の確認は GitHub API のリリース一覧 (約 140 KB) と `releases.win.json` (別ホストへのリダイレクト付き) の 2 段階で、正常なネットワーク・通常の優先度でも 5.6 - 11.6 秒かかり (実測)、IDLE 優先度 + EcoQoS + E コアで動くアプリと、起動直後に重なる Wi-Fi Direct の接続では 10 秒をほぼ毎回超えて `did not answer within 10 s` (Offline) になっていた。オフラインは先の名前解決の事前確認で見分けるため、待ち時間を延ばしてもオフライン時の待ちは増えない (事前確認は下の「名前解決」を参照)。時間切れのログは `[ WARN ] UPDATE offline (GitHub Releases did not finish the update check within 60 s)`。
  - 名前解決 (2026-11-19 変更、ユーザー指示「更新を確認を押してもインターネットのエラーでできない」): 事前確認と、Velopack の通信 (版の一覧の問い合わせとダウンロード) の名前解決を `ResilientDns` で行う。Velopack へは `GithubSource` に `ResilientHttpFileDownloader` (`HttpClientFileDownloader` の `CreateHttpClient` を上書きし、Velopack 既定のヘッダーと時間切れを写したうえで `SocketsHttpHandler.ConnectCallback` から `ResilientDns` で解決したアドレスへ接続する) を渡す。`ResilientDns` は次の順に試し、最初に答えが返った段階で終える (各 8 秒): 1. Windows の通常の名前解決 / 2. キャッシュを通さない問い合わせ (`DnsQuery_W` + `DNS_QUERY_BYPASS_CACHE`。1 の失敗が否定キャッシュに残っていても、その記憶に当たらない) / 3. 1 秒あけて、キャッシュを通さず TCP だけで問い合わせる (`DNS_QUERY_USE_TCP_ONLY`)。理由: 学内・社内の Wi-Fi (この PC の IT_S1B) で UDP の DNS が遅れる / 捨てられ (8.8.8.8 は 7 秒で時間切れ、ゲートウェイの DNS は 3 秒) 、TCP の DNS は 0.02 秒で答えていたのに、以前の事前確認は通常の名前解決を 2 秒だけ待って諦め、押し直しても否定キャッシュで即座に失敗していた (実測)。どの段階でも解決できない時は、画面に「GitHub の名前解決 (DNS) ができませんでした。このネットワークの DNS が不安定な可能性があります ...」と出し (Wi-Fi の DNS 設定を「自動」に戻す / 別のネットワークでの再試行を案内)、ログに段階ごとの理由を残す。外部プロセスは使わない (dnsapi.dll の P/Invoke と .NET 標準 API)。
  - 適用は Velopack の `Update.exe` が行う (`UpdateManager.WaitExitThenApplyUpdates`)。これは CLAUDE.md 5章の外部プロセス起動禁止の例外とする (2026-10-23 ユーザー承認)。確認とダウンロードはアプリ内の HTTP 通信で行い、外部プロセスを使わない。
  - 利用者のデータの置き場所 (`AppPaths`): インストール版は `<ルート>\current\` から起動され、更新のたびに `current\` が置き換わるため、`settings.json` / `trusted_peers.json` / `received_files\` / `events.log` / `vision_engine.log` / `power_consumption_log.csv` / `crash.log` を `<ルート>\UserData\` (既定 `%LocalAppData%\1210M14R10\UserData\`) に置く。初回起動時に同梱の `settings.json` を複製する。ZIP 版は従来どおり実行フォルダに置く。判定は `current\` の親に `Update.exe` があるかで行う。
  - HotSync の `settings.json` は `UserData` 側を対象にする (2026-11-09 から `vision_engine.py` は HotSync の対象外。安全な項目だけをマージする)。
  - 1.0.0 (2026-10-23 に作成した最初のインストール版) は更新の仕組みを持たないため、1.0.1 以降は Setup.exe で入れ直す。1.0.0 が `current\` に置いた `trusted_peers.json` 等は入れ直しで消える。
- **ZIP生成**:
  - `Publish_Offline25.zip` のように既存の連番を自動検出し、連番+1のZIPアーカイブを即座に出力。このZIPファイルを別PCへそのまま配布可能。

### 8.3 基本設定の画面 (2026-10-26、ユーザー指示)
- Full のタイトルバーの `[ 設定 ]` で、本体の上に不透明の設定画面を重ねて開く (ポップアップ / 透過ウィンドウ / ComboBox は使わず、一覧はボタンで並べる)。ESC / `[ 閉じる ]` で保存せずに閉じる。
- `[ 保存 ]` で settings.json へ書き戻す項目 (書き込めなければ実行中の値も戻す):
  - カメラ: WinRT の `DeviceInformation.FindAllAsync(VideoCapture)` の一覧から `vision.camera_index` を選ぶ (番号は列挙順。多くの PC で OpenCV / DirectShow の番号と一致する)。
  - ジェスチャー感度: `[ 低 ]` (誤動作しにくい) / `[ 標準 ]` (4.2 の既定値) / `[ 高 ]` (反応しやすい) で `gesture` のピンチ / 中指ピンチ / グー / PUSH / スワイプのしきい値をまとめて書き換える。
  - 受信ファイルの保存先: `[ 既定 (ダウンロード) ]` / `[ received_files ]` / `[ 参照... ]` (`OpenFolderDialog`) で `receive.save_directory` を選ぶ。保存先は即座に、カメラと感度はビジョン エンジンの再起動で反映する。
  - 通信経路 (1.2.0、2026-10-28 ユーザー指示。Wi-Fi Direct の使い方。5.3 / 5.4): 次の 3 つのボタンから 1 つを選ぶ。
    - `[ ● 常時高速 (Wi-Fi Direct 維持) ]`: `wifi_direct_enabled = true` / `wifi_direct_min_file_bytes = 1` / `wifi_direct_idle_teardown_seconds = 0.0` (既定。接続直後に昇格し、すべてのファイルを Wi-Fi Direct で送る)。
    - `[ ○ 省電力 (大きいファイルのみ Wi-Fi Direct) ]`: `wifi_direct_enabled = true` / `wifi_direct_min_file_bytes = 1048576` / `wifi_direct_idle_teardown_seconds = 20.0` (1 MiB 以上のファイルの時だけ昇格し、使わない時間が 20 秒続くと RFCOMM に戻す)。
    - `[ ○ Bluetooth のみ (Wi-Fi Direct 無効) ]`: `wifi_direct_enabled = false` (Wi-Fi Direct に対応していない PC 向け。他の 2 つの値は変えない)。
    - 開いた時は settings.json の値から選択状態を決める (無効 = Bluetooth のみ、解除の秒数 > 0 = 省電力、解除なしで 1 バイトから = 常時高速)。どれにも当てはまらない手書きの組み合わせはどれも選択せず、ボタンを選ばずに保存すればその値を保つ。
    - 「両方の PC で同じモードに設定してください」と表示する。P2P エンジンは起動時にこれらの値を読み、2 台の間の切り替えの手順にも関わるため、実行中には切り替えず、アプリの再起動後に反映する (保存時にイベント ログとステータス バーで案内する)。settings.json は HotSync の対象のため、相手へ同じ値の同期を提案できる。
  - ブロードキャスト送信 (1.2.2、2026-10-29 ユーザー指示。5.7): `[ ● ON: 複数PCへ順番に一括送信 ]` / `[ ○ OFF: 通常の1対1通信 ]` で `network.broadcast_mode_enabled` を選ぶ。保存すると再起動なしで反映する (自動リンクの停止 / 再開、PEERS の行のボタンと表示)。OFF にすると実行中の一括送信を取り消す。
  - 転送ブースト (1.2.3、2026-10-31 ユーザー指示。5.4): `[ ● ON ]` / `[ ○ OFF ]` で `network.transfer_boost_enabled` を選ぶ。P2P エンジンは転送を始めるたびに値を読むため、保存した時点で次の転送から反映する (進行中の転送は変えない)。
  - アプリ呼び出しキー (1.2.3、2026-10-31 ユーザー指示。3.10): キー入力欄で `ui.toggle_hotkey` を選ぶ (`[ 既定 (Alt+Shift+C) ]` / `[ 無効 ]`)。保存時に変わっていれば解放して登録し直す。
  - 代替 HUD キー (1.2.0、2026-10-28 ユーザー指示): `[ ● ON ]` / `[ ○ OFF ]` で `hook.alternate_hud_keys_enabled` を選ぶ (Copilot キーが無い PC で Right Ctrl / F12 で 3 連リング HUD を開閉する。既定 OFF)。保存すると `SystemHookWatcher.AlternateHudKeysEnabled` へ即座に反映する。
- 押した時点で反映する項目 (settings.json には書かない): スタートアップ (Run キー) と「送る」のショートカット (6.4)。
- 信頼済み PC (1.2.0、2026-10-28 ユーザー指示): 登録済みの件数 (`P2PNetworkEngine.TrustedPeerCount`) を表示し、`[ 信頼済み PC をリセット ]` で `trusted_peers.json` を空にする (`ClearTrustedPeers`)。誤操作で消さないよう、1 回目は `[ もう一度押すとリセット ]` に変わるだけで、2 回目で消す。接続中のセッションは切らない。以後はどの PC も接続の確認と承認からやり直す (次に承認して接続した時に改めて登録する)。0 件の時はボタンを無効にする。
- Windows ファイアウォール (1.2.0、2026-10-28 ユーザー指示): 設定画面を開いた時に 1 回だけ、`FirewallInspector` でパブリック ネットワークの TCP 50055 / 50056 の受信を裏のスレッドで判定し、`[ OK ] パブリック受信: 許可` / `[ WARN ] パブリック受信: ブロックの可能性` / `[ INFO ] パブリック受信: 判定できません` を表示する (理由は ToolTip)。隣の `[ firewall_allow.bat の場所を開く ]` は、外部プロセスを起動せず `SHOpenFolderAndSelectItems` で実行フォルダの `firewall_allow.bat` を選択した状態でエクスプローラーを開く (受信ファイルの `[ フォルダ ]` と同じ仕組み)。ファイルが無ければ画面に `[ FAIL ]` を出す。
- settings.json は HotSync (5.5) の対象のため、保存すると次に接続した相手へ同期を提案する (相手の承認が必要)。

### 8.4 改訂履歴
- 1.6.3 (2026-11-20)
  - フローティングオーブのドラッグの起点を、ハンドラが動いた時のカーソル位置 (`GetCursorPos`) ではなく、左ボタンを押した時のメッセージの位置 (`GetMessagePos`、マルチモニターの負の座標も符号付きで扱う) から取るようにした。EcoQoS の下で押下からハンドラの実行までがわずかに遅れても、ドラッグの始まりでオーブがカーソルからずれない (3.10)。
  - 更新の確認とダウンロードの名前解決を `ResilientDns` で行うようにした (通常の名前解決 -> キャッシュを通さない問い合わせ -> TCP の DNS、各 8 秒)。UDP の DNS が遅い / 捨てられるネットワークや、1 回目の失敗が否定キャッシュに残った後の [ 更新を確認 ] でも更新できる。DNS が原因の時は画面に対処を案内する (8.2)。
- 1.6.2 (2026-11-19)
  - Drop Shelf (一時ストック棚): 未接続でも画像・ファイル・URL・テキスト断片をドロップして一時的に溜め、各カードから別のアプリへドラッグで取り出す / まとめて THROW DECK へ装填して送る独立ウィンドウ (`DropShelfWindow` / `DropShelfStore`)。
  - ワンアクション・ハンドオフ: `handoff.send_hotkey` (既定 `Ctrl+Alt+Shift+H`) で選択中のテキスト (無ければクリップボードのテキスト) を接続中の相手へ送る。URL / テキストのドロップからも送れる。受け取った側は、制御文字を含まない単一の http / https の URL だけを開く対象にし (`HandoffValidator`)、既定 (`handoff.auto_open_trusted_urls = false`) ではフォーカスを奪わない通知カードから 1 クリックで開く / コピーする。URL は WinRT の `Launcher.LaunchUriAsync` で開く (外部プロセスを直接起動しない)。
  - 送受信ヒストリー: `UserData\transfer_history.json` に原子的に保存する履歴台帳 (`history.enabled` 既定 true、`history.max_entries` 既定 200)。ピン留めした項目はローテーションと「履歴をクリア」で消さず、履歴のウィンドウから再送できる。
  - エッジ・ワープ送信 (`edge_warp.enabled` 既定 false): 接続中かつ ON の間だけ専用スレッドのフックで画面の左右端へのファイルのドラッグを検出し (`edge_warp.dwell_ms` 既定 180 ms の押し当て)、フォーカスを奪わない縦型のドロップ カプセルを出して、落とされたファイルをその場で送る。ウィンドウの移動・スナップ中は反応しない。
  - ジェスチャーの操作モード (`vision.gesture_mode` 既定 `Transfer`): 従来のスロー送信 + 仮想デスクトップ切り替えに加え、プレゼン操作 (スワイプでスライド送り / 戻し) と、メディア & スクロール操作 (再生 / 一時停止・音量・人差し指での縦スクロール)。この 2 つはカメラを動かし続けるため、バッテリー駆動で残量が `vision.media_mode_battery_floor_percent` (既定 20%、5 - 50 に制限) 以下になると `Transfer` へ自動で戻す。
  - ファイアウォールの受信許可を設定画面と診断カードから 1 クリックで登録できるようにした (自分の exe を UAC で `--register-firewall` 付きで起動し、COM API で規則を登録して即終了する。CLAUDE.md 5 章の例外として 2026-11-19 にユーザー承認)。
  - 配布: `make_velopack_release.bat /core` で Python を同梱しない「コア版」を作れるようにした (ジェスチャーパック `vision-runtime-win-x64.zip` を別に作り、アプリが必要な時に GitHub Releases からダウンロードして SHA-256 / ZipSlip の確認後に `UserData\python\` へ配置する。`VisionRuntimeInstaller`)。通常の公開は従来どおり Python 同梱。`M14_SIGN_PARAMS` があれば `vpk pack --signParams` でコード署名する。winget のマニフェスト (`packaging/winget/`) を追加した。
  - 同梱 Python の依存を整理し、使っていない描画 / 音声のパッケージ (matplotlib / fonttools / pillow / contourpy / cycler / kiwisolver / pyparsing / python-dateutil / sounddevice / tzdata) を外した。mediapipe が読み込むだけの `matplotlib` は `vision_engine.py` の最小のスタブで代用する。
  - クリップボード同期とハンドオフの処理を `P2PNetworkEngine.ClipboardAndHandoff.cs` へ分けた。単体テストを追加した (`HandoffValidator` / `TransferHistoryStore`)。
- 1.6.1 (2026-11-19)
  - フローティングオーブのドラッグ移動 (3.10): WPF の `DragMove()` (モーダルのループに入るまでの遅れがある) をやめ、左ボタンを押した時のカーソルとウィンドウの物理座標 (`GetCursorPos` / `GetWindowRect`) を覚えて、マウスの移動のたびに `SetWindowPos` でカーソルへ 1:1 に追従させるようにした。クリックの手ブレと区別するしきい値は 3 物理ピクセル。マウスのキャプチャが外れた時 (`LostMouseCapture`) とオーブ以外の表示へ移る時にもドラッグを確実に終える (1 等星のまま固まらない)。周期タイマーは使わない (マウスのイベントだけで動く)。
  - ドキュメントの整理: 削除済みのスマホ瞬間転送 (Phone Drop Portal) を 3.10 で廃止と明記し、8.1 の settings.json の例から `phone_drop` を除いて `clipboard.enabled` を追記した。ダウンロード サイト (スマホ瞬間転送 QR / スクショ即装填の撤去、クリップボード共有 / オーブ / 保存先 / カプセルの大きさの表記の更新、E2EE と信頼済み PC の自動リンクの紹介) と `APP_OVERVIEW.md` を現行の実装に合わせた。
- 1.6.0 (2026-11-18)
  - Full 画面のタイトルバーに「使い方」を追加し、はじめての利用者向けの操作ガイド (PC の接続 / 送り方 / 表示モードと画面上端センサー / つながらない時) を重ねて表示するようにした。[ 閉じる (ESC) ] か ESC で閉じ、設定画面とは同時に開かない。
  - 「システム稼働ステータス」の詳細 (EcoQoS / アフィニティ / フック / NIC / BLE / BT / UDP / TCP) を既定で折りたたみ、[ 詳細を表示 ] で開閉するようにした。見出し・送信デッキの案内文を一般の利用者向けの言葉にした。
  - HotSync (5.5): 受け取った設定のセクション (gesture / ui / vision / network / power / hook / clipboard) が null の時は、既定値で上書きせずにそのセクションを取り込まないようにした (`AppSettings.MergeSafeHotSyncSettings`)。
  - 同梱の settings.json の `network.allow_lan_path` を仕様どおり false に戻した (新しく導入した PC だけが対象。導入済みの PC の UserData の設定は変えない)。
  - 配布物 (8.2): `README_FIRST.txt` (導入 / 画面上端センサー / 接続 / ファイアウォール / アンインストール) を同梱し、Python の `__pycache__` / `*.pyc` とビルド用の目印ファイルを除き、利用者に不要なファイルを配布フォルダから取り除くようにした。
  - クリップボード共有 (6.2) を設定画面の ON / OFF (`clipboard.enabled`、既定 false) で使えるようにした。OFF の間は 1.5.x と同じく送受信をすべて止め、送信ボタン / HUD のアイコン / ホットキーを出さない。HotSync では同期しない。
  - 内部の整理: P2P の電文の解析・組み立て (`P2PWireProtocol`) と受信ファイルの保存 (`P2PFileReceiver`) を `P2PNetworkEngine` から分離した (電文の形式と動作は変えない)。単体テスト `testsQ0M14R10.Tests` (xUnit) を追加した。
- 1.5.9 (2026-11-18)
  - カラーテーマ (`ui.capsule_theme`) に DeepEmerald (ディープエメラルド) / DeepTeal (ディープティール) / ForestJade (フォレストジェイド) の 3 色を追加し、右クリック メニューの選択肢に加えた。
- 1.5.8 (2026-11-17)
  - `network.power_overlay_boost_enabled` (既定 true) を追加し、設定画面で ON / OFF を切り替えられるようにした。OFF の時は転送中の Windows 電源モードの確認と一時変更を行わず、スリープの抑止だけを行う (5.5)。
- 1.5.7 (2026-11-17)
  - 1 MiB 以上の送受信の間、システムのスリープ / モダンスタンバイへの移行を止め、Windows の電源モードを一時的に「最適なパフォーマンス」へ上げる (`TransferPowerGuard`。終わりと異常終了後の次の起動時に元へ戻す。変えられない環境では今のモードを記録するだけ。5.5)。
- 1.5.6 (2026-11-16)
  - `network.wifi_power_boost_enabled` (既定 false) を追加した。false の時は、転送時と Wi-Fi Direct の確立時に電源プランの「ワイヤレス アダプターの省電力モード」を変えない (送信の後に通常の Wi-Fi 接続が一時的に切れることがあったため)。true の時も、今使っている電源側 (AC / バッテリー) の値だけを変える (5.5)。
  - ほか、1.5.5 の公開後に MainWindow (CompactMenu / Modes / MultiMonitor / Orb / Power / VirtualDesktop / xaml.cs) と P2PNetworkEngine に加えられた変更を含む。
- 1.5.5 (2026-11-12、Wi-Fi Direct の確立の安定化と、クリップボード関連の封鎖)
  - Wi-Fi Direct の昇格に失敗した後、次の要求は 15 秒あけてから送る。相手が Listen を受け入れたことがあるのに断った時は、続けて自律 GroupOwner を要求しない。承認側は Publisher がエラーなしで止まった時も片付け (8 秒) を待ってから次の Publisher を起動する (5.5)。
  - Wi-Fi の省電力モードの解除を、Wi-Fi Direct の確立の直前に前倒しし、最初の 1 MiB 以上の転送の終わりまで保つ (確立の失敗 / 中止 / 切り戻し / セッション終了 / 確立後 30 秒の無転送で戻す。5.5)。
  - クリップボード共有を機能ごと封鎖した (`FeatureFlags.EnableClipboardShare = false`。送信ボタン / HUD のアイコン / ホットキー / 送信 / 受信と適用。6.2)。
  - スクショ即装填を機能ごと停止した (`FeatureFlags.EnableAutoLoadScreenshot = false`、`ui.auto_load_screenshot` の既定 false、右クリック メニューの項目も非表示。3.10)。
- 1.5.4 (2026-11-11、転送の計測と端末間分離の記憶。5.5「転送の診断ログと電波の集中」)
  - 純速度の行を `[ OK ] XFER pure_speed: X MB/s (min: Y, max: Z, avg: X) wire: ..., total: ... [approval/prep: ...], size: ...` に変え、0.5 秒以上の区間ごとの瞬間速度の最小 / 最大を併記する (受信側も同じ)。
  - 送受信の完了時に待ち時間の内訳 `[ OK ] XFER wait breakdown (send / recv): ...` を出す (送信側 disk_read_wait_ms / socket_write_wait_ms、受信側 socket_read_wait_ms / disk_write_wait_ms と wire に対する割合、ボトルネックの判定)。
  - 同じサブネットの相手へ TCP 50055 が届かなかったネットワークを端末間分離として記憶し、つながっている間は LAN の確認を省いて Wi-Fi Direct へ進む (LAN の IPv4 が変わるか再起動で忘れる)。
  - LAN / Wi-Fi Direct の制御チャネルの切断時に `[ WARN ] LINK DIAG ...` (FIN / 例外の型・HResult・SocketError・Win32 のエラー番号・RST の有無、リンクの継続時間、最後の送受信からの時間、Wi-Fi Direct のリンクの状態) を出す。
- 1.5.3 (2026-11-11、バッテリー駆動時の転送速度とアプリ内更新の修正)
  - 転送ブースト (または超高速ターボ) の時、1 MiB 以上の送受信の間だけ電源プランのワイヤレス アダプターの省電力モードを AC / バッテリーとも最大パフォーマンスにし、最後の転送の終了で元の値へ戻す (`WirelessPowerBoost`。異常終了時は次の起動時に戻す。5.5)。バッテリー駆動の「省電力 (中)」で Wi-Fi Direct の純速度が 1.1 MB/s に落ちていたため。
  - 更新の確認 (GitHub Releases への問い合わせ) の待ち時間を 10 秒から 60 秒にした。Velopack の確認は正常なネットワークでも 5.6 - 11.6 秒かかり、10 秒ではほぼ毎回 `did not answer` で失敗していたため (8.2)。1.5.2 以前からこの版への更新の確認は古い 10 秒のままのため、失敗する時は `[ 更新を確認 ]` を押し直すか Setup.exe で入れ直す。
- 1.5.2 (2026-11-11、転送速度の診断と安定化。5.5「転送の診断ログと電波の集中」)
  - 送信の完了時に純速度 `[ OK ] XFER pure speed: ... (wire: ..., total: ... [approval/prep: ...], size: ...)` を出す (昇格待ち / 相手の承認待ち / 相手の検証と保存の待ちを除いた、ソケットへ本体を書いていた時間で割った速度)。受信側も `[ OK ] XFER pure speed (recv): ...` を出す。
  - 転送の開始時に経路とリンク速度 `[ INFO ] XFER path: LAN TCP (link: 866 Mbps)` / `Wi-Fi Direct (link: 144 Mbps)` を出す。
  - 1 MiB 以上の TCP 転送の間は BLE の受信と発信を止め、完了 / 失敗 / 取り消し / 切断で必ず再開する (止めている間と再開後 10 秒はピアの期限切れ判定をしない)。
  - `allow_lan_path = true` の時、再昇格 (送信前 / 装填時 / 再試行 / 経路設定の変更) でも Wi-Fi Direct より先に LAN TCP を試す (要求側のみ)。LAN の TCP 50055 の接続の上限を 1.5 秒から 2.5 秒に延ばし、届かなかった相手には自分の LAN の IPv4 が変わるまで同じセッションで試し直さない。
- 1.5.1 (2026-11-10、テーマカラーの維持)
  - HotSync (settings.json) で外観とテーマを取り込まないようにした: `ui.capsule_theme` / `ui_theme` / `sync_ui_with_orb_color` / `orb_state_color_sync` / `idle_form` / `z_order_mode` は相手の値に関係なく自分の値を保つ (操作感の項目とジェスチャー感度などは従来どおり取り込む)。
  - 画面全体の色の連動 (`ui.sync_ui_with_orb_color`) は、接続状態 (未接続 / 要求中 / 接続済み / 切断)・装填・バッテリー低下・相手からの受信に関係なく、常に選んだカラーテーマで塗る (接続中のライム / 装填中のシアン / 赤色巨星で Full / ThreeRingHud / 設定画面の枠線・見出し・リングを塗り替えない)。接続や装填の合図はオーブの外周リング・カプセルの液面などの局所の表示に留める。
- 1.5.0 (2026-11-10、スマホからのテキスト送信を準備中として封鎖)
  - `FeatureFlags.EnablePhoneDropText` (既定 false) を追加。false の間は、スマホ瞬間転送の `POST /<トークン>/text` と `GET /<トークン>/shortcut` を本文を読まずに 404 で断り、iOS ショートカット用の固定トークン (`phone_drop.shortcut_token`) も受け付けない。スマホのページはメモ欄とショートカット用 URL の欄 (HTML / CSS / スクリプト) を出力せず、1.4.8 と同じ写真・動画の送信だけのページになる。PC の右クリック メニューの「iOS ショートカット用 URL をコピー」も出さない。true に戻すだけで 1.4.9 の動作に戻る (設定の `phone_drop.shortcut_token` はそのまま残す)。
- 1.4.9 (2026-11-10、スマホからのテキスト送信 / iOS ショートカット)
  - スマホ瞬間転送に `POST /<トークン>/text` を追加。本文は UTF-8 (`text/plain`、Content-Type 無し、または `application/json` の文字列 / `{"text": "..."}`)、Content-Length 必須で 1 MiB (`MaxTextBytes`) まで (超えたら 413 `too_large`)。不正な UTF-8 / JSON は 400、ほかの形式 / UTF-8 以外の charset は 415。制御文字 (NULL などの C0 / DEL / C1、タブと改行は残す) と BOM を除き、改行を CR LF にそろえて前後の空白を除く (空なら 400 `empty`)。トークンの照合 (FixedTimeEquals) と直結のサブネットの照合はファイルと同じ。
  - スマホのページの写真の選択の下に「TEXT // メモ送信」(textarea + `[ テキストを送信 ]`) を追加。キーボードのマイクの音声入力の文字もそのまま送れる。送れたら「送信完了」を出して入力欄を空にする (テキストの送信では done を送らないため受付は続く)。外部の CSS / JS / フォントは読み込まない。
  - PC は受け取った文字をクリップボードへ置き (自前の更新として記録し、相手の PC への送信 / スクショ即装填 / 履歴の記録を反応させない)、`[ OK ] PHONE TEXT (文字数: X) -> CLIPBOARD` を記録してステータスに `[ OK ] スマホから文字を受信しました (クリップボードにコピー済み)` を出す。`ui.recent_clipboard` が ON なら 3 連スタックにテキストとして入れる。
  - iOS ショートカット用の固定トークン `phone_drop.shortcut_token` (既定 "" = 使わない) を追加。32 - 128 文字の英数字と - _ の時だけ、受付を開いている間 `POST /<固定トークン>/text` を受け付ける (ページ / ファイル / done / shortcut には使えない)。右クリックの「スマホ連携 (QR)」-「iOS ショートカット用 URL をコピー」で 128 ビットのトークンを作って保存し、URL をクリップボードへコピーする。QR で開いたページにも URL を出す (`GET /<トークン>/shortcut`)。HotSync では同期しない。
- 1.4.8 (2026-11-09、D-01 - D-05: 堅牢性・リソース管理改善)
  - D-01 (鍵の消去 / 借りた配列の返却): RFCOMM の暗号 (`E2ee.RfcommCipher`) を IDisposable にし、セッションの終了 / 引き渡せなかった時 / DISCONNECT の通知の後に向きごとの鍵を `CryptographicOperations.ZeroMemory` で消す (消した後の Seal / Open は失敗させる)。トークンの比較 / HMAC / Wi-Fi Direct の PIN の導出で作る秘密の写しも使用後に消し、復号した制御の行の配列は消してから ArrayPool へ返す。ECDH の共有シークレットと HKDF の出力は従来どおり導出後に消す。TCP のファイル送信でソルト / 認証フレームの送信が失敗した場合と、RFCOMM の受信の開始直後に例外が出た場合に、ArrayPool の配列が返らない経路を直した (借りるのを返却する finally の直前にした)。
  - D-02 (切断時の解放 / ゴーストピア): セッションを閉じる処理の各段階 (CTS のキャンセル、制御チャネル / データの待ち受けの解放、RFCOMM の鍵の消去、`WiFiDirectDevice` の解放、Publisher / Listener の停止) を、前の段階の例外に関係なく必ず行うようにした。`WiFiDirectDevice` / Publisher / Listener のイベント解除で例外が出ても Dispose / Stop と解放時刻の記録を必ず行う。セッションの CTS はキャンセルだけ行い破棄はしない (タイマーも待機ハンドルも持たず、閉じた後も他の処理が Token を参照するため)。ピアのタイムアウト消去で、ロックの外で通知に使っていた共有の作業リストを、ロックの中で写しを取ってから通知するようにした (UDP の受信ループとタイマーから同時に呼ばれると PeerLost が抜け、一覧に消えたピアが残ることがあった)。
  - D-03 (settings.json の原子的な保存): 同じフォルダの `settings.json.tmp.<Guid>` へ書いて Flush(true) し、今の settings.json が健全なら `File.Replace` で置き換えて前の内容を `settings.json.bak` に残す (壊れたファイルでバックアップを上書きしない。File.Replace を使えないボリュームは複写 + 移動)。同じプロセスの中の保存は 1 つずつにする。読み込みで settings.json が壊れている / 0 バイト / null / 無い場合は、健全な settings.json.bak から書き直して使い `[ WARN ] settings.json corrupted, restored from settings.json.bak` を記録する。インストール版の初回の複製は、バックアップがあれば行わない。
  - D-04 (UI スレッドの負荷): EVENTS 欄の表示は、続けて届いたイベントをまとめて 1 回だけ (Background 優先度で) 作り直す。events.log への追記は呼び出し元でファイルを開かず、キューに積んでスレッドプールの 1 つの作業がまとめて書く (順序は維持、終了時に書き切る。周期処理なし)。通信エンジン / ファイルの `await using` の DisposeAsync にも `ConfigureAwait(false)` を付けた (MainWindow の await は UI を触るため UI スレッドへ戻す)。
  - D-05 (スリープ / 復帰): PBT_APMSUSPEND で通信エンジンへ知らせ、未完了のセッション (要求中 / 承認待ち / 接続処理中) を閉じて復帰まで自動リンクを止める。復帰 (PBT_APMRESUMEAUTOMATIC / PBT_APMRESUMESUSPEND の先の 1 回) では、スレッドプールで Bluetooth (ラジオの確認から RFCOMM の待ち受けとエンドポイントのキャッシュまで) と、画面 OFF で止めていなければ BLE の Watcher / Publisher と UDP 50057 のソケット (allow_lan_path = true の時だけ) を作り直し、自動リンクを 1 回評価する。ビジョン エンジンは Error / 終了済みなら RestartAsync、動いていれば PING を 1 回送り 5 秒以内に応答が無ければ RestartAsync する (ワンショット)。画面の状態の通知を登録し直して今の表示状態を受け取り直す (登録できなければ画面 ON とみなす)。
- 1.4.8 (2026-11-09、セキュリティ修正 V-11 - V-14)
  - V-11 (スマホ瞬間転送 / 予約デバイス名): 要求行とヘッダー全体の期限を 5 秒 (`HeaderReadTimeout`、開始時に 1 回だけ掛け、読み取りごとに延長しない) にし、黙った接続や 1 バイトずつ送る接続で同時接続の枠を占有させない。1 ファイルの上限を 16 GiB (`MaxUploadBytes`) とし、超える Content-Length は `413 Payload Too Large` (`{"ok":false,"reason":"too_large"}`) で断る。Windows の予約デバイス名の判定を `AppPaths.IsReservedDeviceName` に統一し (CON / PRN / AUX / NUL / CONIN$ / CONOUT$ / CLOCK$ / COM と LPT + 1 - 9 と上付きの 1 / 2 / 3。拡張子と前後の空白を除いた先頭要素で大文字小文字無視)、P2P / スマホ瞬間転送のファイル名、保存先のフォルダ名、自動変換の出力名のすべてで該当すれば先頭に `_` を付ける。
  - V-12 (AUTO_SEND): `ui.allow_pipe_auto_send` (既定 false) を追加。既定では名前付きパイプ / 引数の `AUTO_SEND|` でも THROW DECK への装填とカメラの起床までで止め、送信はユーザーの操作を必須にする。true でも 1 対 1 で接続中の相手が信頼済み (PC 名 + Bluetooth アドレス) の時だけ自動で送り、未信頼の相手 / ブロードキャスト モードでは装填だけ。HotSync では同期しない。受け付けるパスはローカル ドライブの完全修飾パス (`X:\` の形、正規化後も同じ) で、実在し、再解析ポイント (シンボリック リンク / ジャンクション) でないファイル / フォルダだけ (デバイス パス / UNC / 代替データ ストリームは拒否)。
  - V-13 (ファイアウォール): `firewall_allow.bat` の "1210M14R10 P2P" 規則 (TCP 50055,50056) に `program="%M14_EXE%"` を付け、ほかのプログラムが同じポートで待ち受けても外部から受け付けないようにした (旧のポートだけの規則は従来どおり先に削除される)。
  - V-14 (Mark of the Web): P2P の受信 / スマホ瞬間転送 / 写真の別ドライブへの移動で、最終の名前へ移す前の一時ファイル (.part) に `:Zone.Identifier` (ZoneId=3) を付ける (同じボリュームの移動は代替データ ストリームごと名前を変えるため、最終の名前が見えた時点で既に印が付いている)。移動の後は `MarkOfTheWeb.EnsureApplied` で、印が無い場合だけ付け直す。印の書き込みは他のプロセスの読み取りを妨げない (FileShare.Read)。
- 1.4.8 (2026-11-09、セキュリティ修正 V-06 - V-10)
  - V-06 (PC 名の前方一致): 前方一致で同じ PC とみなすのは、短い側の名前が UTF-8 で 8 バイト以上の時だけにした (`MinNamePrefixLength = 8`、`Encoding.UTF8.GetByteCount`)。"DESK" / "LAPT" / "PC-1" のような短い名前は DESKTOP-* / LAPTOP-* に一致しない。BLE の 12 バイトの切り詰めの同一視は従来どおり。信頼済みの照合は、両方の Bluetooth アドレスが分かっていて違う時は名前が一致しても別の PC とみなす (従来どおり)。
  - V-07 (RFCOMM の保護): OS でペアリング済みの相手には、まず `BluetoothEncryptionWithAuthentication` で接続し、失敗した時と未ペアリングの相手だけ `BluetoothEncryptionAllowNullAuthentication` にする。CONNECT_REQ のヘッダーに ECDH P-256 の鍵交換の行 (`KeyExchange`) を入れ、承認側は `APPROVED:SECURE:<鍵交換の行>` で答える。両端は HKDF-SHA256 で向きごとの鍵と RFCOMM セッション トークン (平文で送ったトークンの代わり) を導出し、以後の RFCOMM の要求はヘッダー全体を AES-256-GCM で封じて `Sealed` に入れる (外側は App / SenderName / Type だけ。連番による再送の拒否、用途を AAD に含める)。WFD_READY (SSID / パスフレーズ) は `WFD_READY_SEALED:`、TEXT / IMAGE の本体も封じる。暗号を持つ相手からの封じていない要求 / 平文の WFD_READY は断る。旧版の相手とは従来の平文のまま。RFCOMM の FILE の本体は対象外 (Bluetooth のリンク層の暗号化のまま。ファイル名と大きさは封じたヘッダーで運ぶ)。
  - V-08 (Wi-Fi Direct): 名前の無い接続要求は `[ WARN ] WIFI-DIRECT request with empty device name rejected` で断る (`IsExpectedWiFiDirectRequester` も空の名前は false)。ペアリングの確認は、昇格トークンがある時だけ ConfirmOnly を承諾し、ProvidePin には昇格トークンの HMAC-SHA256 から導出した 8 桁 (7 桁 + WPS のチェックサム) を返す。固定の PIN "00000000" と DisplayPin の自動承諾は廃止。
  - V-09 (スマホ直結): 直結の URL のトークンを 12 バイト (24 桁の 16 進数) に延長し、全アドレス (IPAddress.Any) で待ち受ける時は 16 バイトにする。直結では接続元とこの PC 側の IPv4 が両方とも直結のサブネット内の接続だけを受け付け、有線 LAN などからの接続は即座に閉じる。
  - V-10 (TCP 50056 の受信の枠): 待ち受けの backlog を 8 にした。送信側はソルトの直後に認証フレーム ("DATA1" + 大きさ 8 バイト、転送の鍵で封じる) を送る。受信側は接続ごとに並行して 10 秒以内に認証し、親鍵で開けること / 承認済みのオファーと大きさが一致すること / ソルトがセッション内で未使用であることを確かめてから、`CompareExchange` でオファーを取り出す。失敗した接続はその接続だけを閉じ、オファーは残す (正規の送信を待ち続ける)。認証待ちの接続は 8 件まで。
- 1.4.8 (2026-11-09、セキュリティ修正 V-01 - V-05)
  - V-02 (RFCOMM のなりすまし): CONNECT_REQ 以外の RFCOMM の要求は、接続元の Bluetooth アドレスがセッションの相手のアドレスと一致することを必須にした (`GetBluetoothSession(name, callerAddress)` / `VerifyRfcommCaller`。不一致は `[ WARN ] BT RFCOMM rejected: sender address mismatch` で REJECTED)。CONNECT_REQ の要求側が 128 ビットのセッション トークン (`RfcommHeader.SessionToken`) を作り、承認側は対応していれば `APPROVED:TOKEN` で答えて両端で保存し、以後の要求 (FILE / IMAGE / TEXT / LAN_REQ / WFD_REQ / WFD_LISTEN_REQ / WFD_FW_QUERY / DISCONNECT) で FixedTimeEquals で照合する (旧版の相手とはアドレスの照合だけ)。
  - V-01 / V-03 (TCP 50055 への昇格の乗っ取り / 未認証の ECDH): LAN_REQ / WFD_REQ / WFD_LISTEN_REQ を送る側が 128 ビットの昇格トークン (`RfcommHeader.UpgradeToken`) を作り、LAN_REQ では自分の LAN の IPv4 (`UpgradeAddress`) も渡す。TCP 50055 の鍵交換の後の CONNECT_REQ は `CONNECT_REQ:<PC 名>:<HMAC-SHA256(トークン, 用途 + 鍵交換のトランスクリプトのハッシュ + PC 名)>`、受付側も `CONNECT_ACK:<HMAC>` で答える (中間者は両側で別のトランスクリプトになり、Bluetooth で共有したトークンを知らない限り正しい HMAC を作れない)。受付側は HMAC の一致に加え、LAN は接続元が `UpgradeAddress` と完全一致、Wi-Fi Direct はそのサブネットからの接続を必須にし、合わなければ `CONNECT_DENY` で断る (受付中の状態は壊さない)。トークンの無い旧形式は LAN で通知された IPv4 と完全一致する時だけ。1.4.7 の相手とは TCP への昇格ができない (Bluetooth のまま)。
  - V-04 (P2P の更新パッケージ): 受け取った -full.nupkg を更新として取り込むのは、(1) GitHub Releases の公式の完全パッケージの SHA-256 (この PC が更新の確認で取得した値) と全桁一致、(2) この PC の 1210M14R10.exe が Authenticode 署名されていて、パッケージ内の 1210M14R10.exe も有効な署名を持ち署名者 (主体者 + 公開鍵) が一致、(3) 未署名で `update.allow_unsigned_peer_update` (既定 false) が true、のどれかの時だけ (WinVerifyTrust の P/Invoke。外部プロセスは使わない)。起動時の復元と適用の直前にも確かめ直す。確認のダイアログには SHA-256 の全 64 桁 (8 桁ごとに空白) と受け入れた根拠を出す (Ctrl + C でコピーできる)。
  - V-05 (受信の承認): ホワイトリスト方式に変更。100 MiB 以下で、拡張子が画像 / 動画・音声 / マクロの無い一般の文書とデータ (.jpg .jpeg .png .webp .bmp .gif .heic .heif .tif .tiff .ico .avif .mp4 .mov .webm .mkv .avi .mp3 .wav .flac .m4a .aac .ogg .txt .md .csv .tsv .json .pdf .docx .xlsx .pptx) の時だけ自動保存し、それ以外はすべて承認を求める。危険な拡張子の一覧 (.zip を含む。.SettingContent-ms .library-ms .search-ms .ps1xml .psd1 .psm1 .docm .xlsm .pptm .iso .img .vhd .vhdx .jar .pyw .chm .appref-ms .application .theme 等を追加) はホワイトリストより優先し、二重拡張子の偽装 (途中に危険な拡張子) / 書式制御文字 (右から左への上書き等) / 末尾の空白・点の名前も承認を求める。
- 1.4.7 (2026-11-09、TCP 経路のエンドツーエンド暗号化)
  - TCP 50055 (制御) / 50056 (データ) を E2EE 化 (P2PSecureChannel.cs)。制御チャネルを開いた直後に、両端がその場で作るエフェメラルな ECDH (NIST P-256) の公開鍵と 32 バイトの乱数を 1 行ずつ交換し、HKDF-SHA256 (ソルト = 両方の公開鍵と乱数の SHA-256) で 制御の鍵 (向きごと) とデータ転送の親鍵を導出する。暗号化した確認行 `E2EE_OK` を交わして同じ鍵になったことを確かめる。鍵は制御チャネルを開くたびに作り直す (前方秘匿性)。
  - 制御の行とデータのチャンクは [平文の長さ 4 バイト][AES-256-GCM の暗号文][認証タグ 16 バイト] のフレーム (長さは AAD、Nonce は 64 ビットの連番)。データ転送は転送ごとの 16 バイトのソルトで親鍵から転送ごとの鍵を作る。64KB のチャンクごとにタグを検証し、改ざん / 順序の入れ替えはその場で中止 (`E2EE_AUTH_FAILED`)。末尾の SHA-256 も同じ形式で送り、完全性の二重確認を維持する。フレーム用の配列は転送ごとに 1 回だけ ArrayPool から借りる。
  - 鍵交換に答えない相手 (1.4.7 より前の版) とは TCP 経路を使わない (受付側は平文の CONNECT_REQ を CONNECT_BUSY で断り、`[ WARN ] ... update 1210M14R10 on the peer to 1.4.7 or later` を記録)。暗号化されていない制御チャネルでは送受信しない。Bluetooth RFCOMM の経路 (接続要求・承認・切断、Bluetooth でのファイル送信) は変えていない。
  - 鍵交換は認証していない (公開鍵の真正性を別経路で確かめていない) ため、盗聴 (受動的な傍受) は防ぐが、同じネットワーク上での能動的な中間者攻撃までは防げない。Wi-Fi Direct の経路は WPA2 でも暗号化される。
- 1.4.7 (2026-11-09、セキュリティ修正)
  - HotSync: 対象を `settings.json` だけにし (`vision_engine.py` を除外)、受け取った設定は安全な項目だけを今の設定へマージして保存する (`AppSettings.MergeSafeHotSyncSettings`。範囲外の数値は捨てる)。`vision.python_executable` はファイル名が `python.exe` のものだけを使い、それ以外 (cmd.exe 等) は警告を出して同梱 / 標準の Python へ切り替える。
  - 受信の承認: 圧縮ファイル (.zip .7z .rar .tar .gz) と実行 / スクリプト / ショートカット / レジストリ / 更新パッケージ (.exe .msi .msix .bat .cmd .ps1 .vbs .vbe .js .jse .wsf .wsh .scr .pif .com .dll .cpl .hta .lnk .url .reg .py .nupkg) は、接続済みの相手からでも必ず承認バーを出す (TCP / Bluetooth RFCOMM の両方)。
  - Mark of the Web: P2P / スマホ瞬間転送で受け取ったファイルに `:Zone.Identifier` (`[ZoneTransfer] ZoneId=3`) を付ける (写真の別ドライブへの移動でも付け直す)。付けられないボリュームでは本体の保存だけ行う。
  - P2P で受け取った更新パッケージは、適用の前に送信元の PC 名と SHA-256 (先頭 12 桁) を示し、利用者が確認した時だけ適用する。
  - 信頼済み PC の自動承認 / 自動リンクは、Public Bluetooth アドレスが分かっていて保存済みのアドレスと一致する時だけ (PC 名の一致だけでは自動承認しない)。
  - ビジョン エンジンの IPC: 起動ごとに 16 バイトのセッション トークン (32 文字の 16 進数) を作り、環境変数 `AGY_IPC_TOKEN` で Python へ渡す。UDP 50060 / 50061 のパケットは先頭 32 バイトがトークンでなければ捨てる。
  - 送信失敗の診断カードに「高速モードで再試行」と「今回だけ Bluetooth で送信する」。タイトルバーの更新の確認 / ダウンロード中の表示を進捗 % 付きのチップにした。
- 1.4.7 (2026-11-09、通信の安定化 / 更新確認の即時応答 / UI テーマ)
  - 送信の受信完了の応答 (FILE_DONE) を待つ時間を、固定 30 秒から「30 秒 + 大きさ / 8 MiB/s (上限 15 分)」に変更 (数 GB の動画で、受信側が保存を終える前に `no response` と判断して経路の切断扱いにしていた)。失敗を分類 (`TransferFailureKind`: 受信開始の応答なし / データポートに届かない / 受信完了の応答なし / 経路の切断) し、理由を具体的にログと診断カードへ出す。診断カードに「ファイアウォール許可スクリプトの実行確認」と「Bluetooth で強制送信する」(利用者の明示の操作の時だけ、高速モードでも Bluetooth RFCOMM で送る。`SendFileAsync` / `SendFolderAsync` / `SendBundleAsync` の `forceBluetooth`) を追加。同じ Wi-Fi / LAN にもつながっていて `network.allow_lan_path` が false なら、LAN 経路を使う設定を案内する (既定で LAN を使わない方針は変えない。CLAUDE.md 0章 / 7.3)。
  - 更新の確認 (`AppUpdater.CheckAsync`: 版の一覧の問い合わせだけ) とダウンロード (`DownloadAsync`: 進捗 % を通知) を分け、確認が終わった時点で「最新の版です」/「新バージョン vX が見つかりました」を出し、ダウンロード中はタイトルバーと設定画面に % を出す。GitHub API ホストの名前解決の事前確認は 2 秒で打ち切る。
  - Ctrl + O (ウィンドウがアクティブな時) でフローティングオーブへ切り替える。
  - オーブに天球儀の極細の同心円の軌道環 (金 / 銀) と光条の延長上の淡いレンズフレアのゴーストを足し、光条を柔らかくした (純白のコアラインを細く、なだらかに消える)。星屑は送受信中だけ微かに漂う (Freeze 済みの平行移動を選ぶだけ。待機中は 0 FPS のまま)。
  - UI テーマ (`ui.ui_theme`: Dark (既定) / Light / MutedSlate、設定画面の「外観・カラーテーマ」で押した時点で反映・保存)。Full 画面と設定画面 (FullRoot) の下地の色をテーマで差し替える (HUD / カプセル / オーブはデスクトップの上の暗い表示のまま)。ライトは白の上で読める暗めのアクセントを使う。UI フォントは `Segoe UI Variable Text, BIZ UDPGothic, Yu Gothic UI, Meiryo UI` (英数字は Segoe UI Variable Text、日本語は BIZ UDPGothic)。
- 1.4.4 (2026-11-09、天体アストロラーベ & 高精細 1 等星オーブ。UI_REDESIGN_FOR_CLAUDE.md 追加実装)
  - Full のタイトルバー / 3連リングのヘッダー / ミニカプセルのボタン列に「オーブ」切替ボタンを追加 (カプセルの幅 430 - 470)。
  - オーブをディープ・コスモスの背景 + 星雲のヴェール + 天体アストロラーベ (軌道リング / 傾いた楕円 / 12 方向の目盛り) + 星屑 + 曲線テーパーの 8 方向 1 等星 (待機中から表示) + 恒星ハロー + 伴星の衛星ドットに刷新 (3.10 の 2026-11-09 の改訂 2)。
- 1.4.3 (2026-11-09、オーブの高画質化。UI_REDESIGN_FOR_CLAUDE.md 2.3.1 / Step 2.5)
  - オーブのウィンドウを 78 x 78 の正円だけにし、円の外の光条の領域を廃止 (白い背景の上の黒い針 / 突起を解消)。不透明度のフェードを廃止して常に 1.0 (待機中の黒い濁りを解消)。外周リングを最外周まで (黒いギザギザの縁を解消)。ガラスを 3 段のディープジュエルの放射状に。1 等星を 8 方向 (主光条のグロー + 純白のコアライン、斜めの副光条、恒星ハロー) に。内側の縁はアルファ 0x18。
- 1.4.2 (2026-11-09、UI 刷新。UI_REDESIGN_FOR_CLAUDE.md)
  - UI をモダン・ソフトブロック (Bento Card) に刷新 (7.2): やわらかい日本語ゴシック (BIZ UDPGothic) + 数字は等幅、角丸のブロック / ボタン、ボタンの角括弧の廃止、下地の 3 段のダークスレート、細いダークのスクロールバー。Full 画面の右カラムを 接続・ピア / 通信の診断 / ビジョンと電力 / システム稼働ステータス の 4 ブロックに再編 (幅 420)。
  - カプセルの艶とオーブの三日月光沢を撤廃 (CapsuleLiquidHost)。内側の縁はアルファ 0x14。
  - `ui.sync_ui_with_orb_color` (既定 true): 画面全体のアクセント (外枠・見出し・選択中のボタン・3連リング) をオーブ / テーマの色に合わせる。`ui.orb_state_color_sync` (既定 true): false でオーブ / カプセルの状態シグナル色 (接続中ライム / 装填中シアン) を使わない。設定画面の最上段に「外観・カラーテーマ」「オーブの色変化・連動エフェクト」のカードを追加 (押した時点で反映・保存)。
  - 通信の診断カード (ファイアウォールでの受信ブロック / Wi-Fi Direct への切り替え失敗) と、ハンドレーダーの認識不良の理由バッジを追加。
- 1.4.1 (2026-11-06)
  - PC 負荷アンビエント・オーラ (`ui.cpu_ambient_aura`、既定 true、右クリックの動作設定): オーブ表示中で画面が点いている間だけ 5 秒ごとに GetSystemTimes で PC 全体の CPU 使用率を出し、50% 以上 (45% 未満で戻る) でコロナにソーラーアンバー (#F59E0B)、80% 以上 (75% 未満で戻る) でフレアオレンジ (#EA580C) を混ぜる (Freeze 済みのコロナを選ぶだけ。段階が変わった時だけ描き直す)。メモリの負荷は使わない。
  - 3連スマート・スタック (RecentItemsStack、最新 3 件の固定長の循環バッファ、メモリの中だけ): 装填したファイル (スクショ即装填は画像) と、コピーしたテキスト (`ui.recent_clipboard`、既定 true。ON の間 WM_CLIPBOARDUPDATE を監視。ExcludeClipboardContentFromMonitorProcessing / CanIncludeInClipboardHistory = 0 のコピーとこのアプリ自身のコピーは入れない) を記録。オーブのホイールで 1 - 3 件目を選んで中央に 1.5 秒「1[F] 名前」等を出し、その間のクリックで再装填。右クリックに「直近の履歴から再装填」(空なら灰色)。ファイルが無ければ `[ WARN ] ファイルが見つかりません` で履歴から外す。テキストは .txt (auto_actions) にしてから装填。自動送信はしない。
- 1.4.0 (2026-11-05)
  - スマホ瞬間転送に「ルーター不要 (Wi-Fi Direct 直結)」: WiFiDirectAdvertisementPublisher の自律 GroupOwner + Legacy AP (SSID `1210M14R10-Direct`、毎回ランダムな英数字 8 文字の WPA2) を QR のポップアップを開いている間だけ起動し、Wi-Fi Direct の仮想アダプタの IPv4 (wifi_direct_subnet、通常 192.168.137.1) を NetworkAddressChanged の通知で待って TCP 50070 で受け付ける (見えなければ全アドレス + URL は 192.168.137.1)。QR は「1. Wi-Fi に接続」(`WIFI:S:1210M14R10-Direct;T:WPA;P:<パスワード>;;`) と「2. ブラウザで開く」(`http://192.168.137.1:50070/<8 文字>/`) の 2 つ。`phone_drop.prefer_direct` (既定 false、ポップアップの切り替え / 右クリックで保存)、または Wi-Fi / LAN が無い時は直結で開く。PC と接続中 (通信エンジンが Wi-Fi Direct を使い得る間) は直結を使わない。起動できなければ `[ WARN ] Wi-Fi Direct not supported, falling back to LAN` で同じ Wi-Fi 経由。ポップアップを閉じる / 送り終える / 10 分何も届かない / 電波が止まった、で受付とダイレクト電波を必ず止める。NetworkOperatorTetheringManager はインターネット共有が前提でオフラインでは使えないため使わない。通信エンジン (P2PNetworkEngine*.cs) は変えない (ダイレクト電波は PhoneDirectHotspot.cs)。
- 1.3.9 (2026-11-05)
  - 右クリック メニューを Windows のダーク テーマで描く (uxtheme の SetPreferredAppMode(ForceDark) #135 / AllowDarkModeForWindow #133 / FlushMenuThemes #136 + SetWindowTheme("DarkMode_Explorer")。序数が無い古い Windows では従来の明るいメニュー)。メニューを「表示モード / カラーテーマ / オート変換して再装填 | スマホ連携 (QR) / 写真・保存フォルダ / 動作設定 (自動格納の形を含む) | 終了」の階層に整理し、「受信ファイルフォルダを開く」を追加。
- 1.3.8 (2026-11-05)
  - スマホ瞬間転送の保存先: 写真・画像 = 写真の保存先 (既定 ピクチャ\1210M14R10) + `phone_drop.phone_sub_folder` (既定 Phone)、その他 = ダウンロード\Phone (作れなければ phone_received)。保存先のフォルダに一時ファイル -> Flush(true) + Dispose -> 最終の名前。
  - `phone_drop.copy_to_clipboard` (既定 true、右クリックで切り替え): 受け取るたびに、その回に受け取ったファイルをクリップボードへ (写真 1 枚 = ファイル + 画像、それ以外 = ファイルの一覧)。SystemHookWatcher.ApplyLocalData (リモート適用と同じシーケンス範囲の記録) と MainWindow の自前コピーのシーケンス記録の 2 重で、その WM_CLIPBOARDUPDATE を同期送信 / スクショ即装填に渡さない。占有中は再試行の後 `[ WARN ] CLIPBOARD busy (skipped)`。右クリックに「スマホ写真フォルダを開く」。
- 1.3.7 (2026-11-04)
  - 受信した写真・画像 (.jpg .jpeg .png .webp .bmp .gif .heic .heif .tif .tiff .ico) を、受信の完了後にピクチャ フォルダ (FOLDERID_Pictures) の `1210M14R10` (または指定フォルダ / 送信元 PC 名ごと) へ移して仕分ける (`receive.photo_save_directory_mode` / `photo_sub_folder` / `photo_custom_directory` / `auto_sort_by_peer`)。その他のファイルは `receive.save_directory` のまま。通信エンジンの受信処理と保存先 (`SetReceivedDirectory`) は変えず、`FileReceived` の後に UI 側で移す (別ドライブへは一時ファイルへコピー -> Flush(true) -> 最終の名前 -> 元を削除)。移せなければ元の場所に残して知らせる。受信カード / 完了カードに「-> ピクチャ (1210M14R10)」と出し、[ フォルダ ] は移した先を選択して開く。右クリックに「写真フォルダを開く」(WinRT Launcher)。設定画面に「写真・画像の保存先」カード。
- 1.3.6 (2026-11-04)
  - オーブのツールチップを削除し、M14 の文字を送受信中の % / 変換中の ... の時だけ出すように。スクショ即装填 (`ui.auto_load_screenshot`)、スマホ瞬間転送 (QR、TCP 50070)、オーブのクリックで未送信の装填を送信 (3.10)。
- 1.3.5 (2026-11-04)
  - オーブを直径 78 px に拡大。テーマ色が状態シグナルで上書きされる不具合、クリック後に 1 等星のまま戻らない不具合、「下にする」で背面へ回らない不具合を修正。オート変換中のオーブ表示 (3.10)。
- 1.3.4 (2026-11-04)
  - オーブの待機中の光を 2 等星に。PC バイタル連動 (`ui.orb_vitals`)、ドロップ・オートアクション (Shift ドロップ / 右クリックの変換)、テーマ 10 種 (3.10)。
- 1.3.3 (2026-11-04)
  - オーブの 3 等星 / 1 等星の切り替え、状態の色 (接続中 = ライム / 装填中 = シアン)、送受信中の炭酸の気泡。カプセルを元のミニマルなガラスに戻した。テーマ 8 種。重なり順 `ui.z_order_mode` (上にする / 下にする) をアプリ全体に (3.10)。
- 1.3.2 (2026-11-04)
  - オーブを 1 等星に刷新 (ウィンドウ 72 × 72 を円 + 十字の光条の形に抜き、光条を円の外まで突き出す。コア / 光条 / コロナ)。送受信中の波をオーロラ / 星雲ガス + 星屑に変え、オーブは中心から満ちる。オーブの Z-Order (`ui.orb_z_order` = ghost / desktop) を追加 (3.10)。
- 1.3.1 (2026-11-04)
  - カラーテーマを星・宇宙モチーフ (StarlightCosmic 既定 / CrimsonSupernova / CyberEmerald / SolarGold) に刷新し全体の明度を上げた。オーブに恒星コアと衛星ドット (発見済みの PC) を追加、待機の不透明度 0.55、位置を settings.json (`ui.orb_x` / `ui.orb_y`) に保存 (3.10)。
- 1.3.0 (2026-11-04)
  - フローティングオーブ (UiMode.FloatingOrb)、カラーテーマ 4 種 (`ui.capsule_theme`)、MiniCapsule / オーブの右クリック メニュー、自動格納の形 (`ui.idle_form`)、オーブの端への吸着 (`ui.orb_edge_magnet`) (3.10)。送受信中は自動格納しない条件に加えた。
- 1.2.9 (2026-11-02)
  - 受信ファイルの既定の保存先を、データフォルダの `received_files` から Windows のダウンロード フォルダ (`receive.save_directory = "downloads"`) に変更 (5.4 / 8.3)。既存のインストールは、1.2.9 で初めて起動した時に 1 回だけ、UserData\settings.json の空の save_directory (旧既定) を "downloads" に書き換え、application.version を実行中の版にする (AppSettings.MigrateFromOlderVersion。わざと received_files を選んでいた場合も変わる)。
- 1.2.8 (2026-11-02)
  - 転送速度モード `network.transfer_speed_mode` (Stable10M = 安定 / Turbo20M = 超高速ターボ)。高速モードではファイルを Wi-Fi Direct / LAN でしか送らず、Bluetooth RFCOMM へ黙ってフォールバックしない (5.3)。
  - 送信ログ / カプセル / XFER 行に経路とモード (WFD (Stable) / WFD (Turbo) / BT (Bluetooth)) を表示。
  - 設定画面の通信経路を 安定 / 超高速ターボ / 省電力 / Bluetooth のみ の 4 択にし、[ 保存 ] でその場で反映 (再起動不要)。
- 1.2.7 (2026-11-02)
  - Wi-Fi Direct の 3 段階の先回り昇格 (接続完了 / 装填 / 送信。5.3)。
  - MiniCapsule を全状態でリキッドグラス (高さ 50 px、角丸 25) に統一。待機 = ガラスの静止画、装填中 = 底面の液面ライン (どちらも 0 FPS)、送受信中 = 2 重の波 (最大 15 FPS)。縁は 未接続 = 暗いエメラルド / Bluetooth = エメラルド / LAN・Wi-Fi Direct = シアン / 要求中・承認待ち = アンバー。Wi-Fi Direct へ昇格中は接続チップに「WFD 昇格中...」。
  - MiniCapsule の右端にリング / ピンのボタン列を固定し、待機 / 装填 / 承認待ち / 送受信中のどの状態でも押せるようにした。ピン ON はネオングリーンの背景と縁。
- 1.2.6 (2026-11-02)
  - 版の表示 (右下 / 設定画面) を実行ファイルに埋め込まれた版から出す。データフォルダの settings.json の `application.version` は更新で書き換わらないため、表示に使わない。
  - P2P による新しい版の配布: 設定画面の [ この版を相手へ送る ] で、この PC の完全パッケージ (`<ID>-<版>-full.nupkg`) を接続中の相手へ通常のファイルとして送る。受け取った側は、同じ ID で今より新しい版の時だけデータフォルダの `p2p_update` へ移し、[ 更新 vX (受信) ] を押した時だけ Velopack へ取り込んで適用・再起動する (終了時の自動適用はしない。相手のアプリを開いたままでも受け取れる。インターネット不要)。
  - MiniCapsule: Full への展開ボタンを廃止し、高さ 44 px のピル形の領域をサイズ確定時に即座に掛ける。送受信中は 2 重のサイン波のリキッド HUD (最大 15 FPS、送受信中のみ) を表示。
  - 更新確認: オフライン / DNS 失敗時は案内文を表示し、確認は 10 秒で打ち切る。
  - TCP 50056 の送受信パイプラインを 64KB x 32 (2 MiB) に拡大し、受信は最大 1 MiB ずつまとめて書く。
- 1.2.5 (2026-11-01)
  - 設定画面を項目ごとのカード (タイトル -> ボタン群 -> 解説 の 3 段) に刷新。選択中のボタンをアクセントの枠と塗りで強調し、負のマージンを廃止 (8.3)。
  - TCP 50056 の受信パイプライン: ソケット読み出し + SHA-256 とディスク書き込みを有界チャネル (64KB x 8) で並行化し、受信ファイルを `SetLength` で事前確保、`FileStream` バッファを 64KB に (5.4)。
- 1.2.4 (2026-10-31)
  - 転送ブーストの拡張: TCP 50056 の送受信中は EcoQoS に加えて E コアアフィニティ固定も外し、全コア (P コアを含む) で動かす。最後の転送の終了で E コアへ戻す (5.4)。
  - 同梱の settings.json の `allow_lan_path` を true に変更。同じルーターの Wi-Fi / LAN (5GHz) を Wi-Fi Direct (2.4GHz) より優先する (8.1。既存の UserData\settings.json は書き換えない)。
- 1.2.3 (2026-10-31)
  - アプリ呼び出しキー `ui.toggle_hotkey` (既定 `Alt+Shift+C`、`RegisterHotKey`)。隠れている / 格納中 / 最小化 / 非アクティブなら最前面に呼び出し、アクティブなら格納 (Full は最小化) する (3.10)。
  - Wi-Fi Direct / LAN の TCP 50056 送信パイプライン: ディスク読み出し + SHA-256 とソケット書き込みを有界チャネル (64KB x 8) で並行化。データ接続の送受信バッファを 2 MB に拡大 (5.4)。
  - 転送ブースト `network.transfer_boost_enabled` (既定 true): 送受信中だけ自プロセスの EcoQoS を外し、最後の転送の終了で元に戻す。設定画面で ON / OFF (5.4 / 8.3)。
- 1.2.2 (2026-10-29): ブロードキャスト送信 (5.7)。
- 1.2.0 (2026-10-28): 設定画面の通信経路 / 代替 HUD キー / 信頼済み PC / Windows ファイアウォール (8.3)。

---

## 9. 引き継ぎ時の厳格チェックポイント & 注意事項

後任者が保守・拡張を行う際に、**絶対に誤認・破壊してはならない厳格な技術的制約事項**です。

### 1. `timeBeginPeriod(1)` は絶対に復活させないこと
過去のコードでミリ秒精度タイマーのために `timeBeginPeriod(1)` が呼ばれていましたが、これはOS全体のタイマー割り込み周期を1msに固定し、CPUのPackage C-State（深い睡眠状態）を阻害してノートPC全体のバッテリー放電を急増させます。本アプリの稼働周期は15FPS（約66.6ms）であり、1msタイマーは不要です。

### 2. 絵文字・環境依存記号の完全禁止
UIのTextBlock、ログ出力、ソースコードのコメントに至るまで、絵文字やUnicode特殊記号（例: 🚀, 🔥, 📷, ⚡）の使用は**完全禁止**です。一部のWindows環境やフォントリンク、Shift-JIS/UTF-8エンコード境界で文字化けやレイアウト崩壊を起こすため、記号は標準的な角括弧 `[ OK ]`, `●`, `○` 等のみを使用してください。

### 3. PythonプロセスへのEcoQoS適用の維持
`vision_engine.py` の先頭にある `apply_self_eco_qos()` および C#側の `ApplyEcoQosToHandle` を無効化してはなりません。これを解除すると、MediaPipeの推論スレッドによりCPUクロックがベースクロック（1.2GHz）からTurbo Boost（4.0GHz超）へと急上昇し、PCの放電電力が一気に **10W以上跳ね上がります**。

### 4. WPFの透過設定 (`AllowsTransparency="True"`) を絶対に使わないこと
WPFで角丸ウィンドウやフローティングカプセルを作成する際、安易に `AllowsTransparency="True"` と `WindowStyle="None"` を組み合わせると、ハードウェアアクセラレーション（DirectXレンダリング）が無効化され、CPUソフトウェアレンダリングにフォールバックします。本アプリでは `AllowsTransparency="False"` のまま `WindowChrome` を使用してGPU合成を行っています。

### 5. 仮想アダプタの除外と、Bluetooth / Wi-Fi Direct 経路の前提に注意すること
開発環境で Docker, WSL, VirtualBox, VMware 等を導入している場合、アダプタ一覧の取得順序によって仮想NICが選ばれてしまうケースがあります。`P2PNetworkEngine.cs` の仮想NIC除外ロジック（`isVirtual` 判定）を不用意に緩めないでください。

接続（要求・承認・切断）は常に **Bluetooth**（BLE で探索、Classic RFCOMM で接続）で行い、LAN TCP / UDP は接続に使いません。LINKED の後、RFCOMM の合図でデータ経路を **Wi-Fi Direct**（`allow_lan_path = true` の時は先に LAN TCP）へ切り替えます（5.3）。既定では通常の LAN を使わず、データ経路は Wi-Fi Direct > Bluetooth RFCOMM です。TCP 50055 で接続要求を受け付ける処理や UDP の接続シグナルを復活させないでください。

かつて Wi-Fi Direct を直結経路にしていた際は、Windows 標準の無差別探索が周囲の無関係なプリンター / テレビ（`DIRECT-xx-...`）を拾い、誤接続していたため一度廃止しました。現在の Wi-Fi Direct は、RFCOMM で LINKED になった相手から名前を受け取る Out-of-Band 方式だけで使っています（実装: `P2PNetworkEngine.WiFiDirect.cs`）。保守時は次の点を守ってください。

**Bluetooth RFCOMM**
- BLE ペイロードは20バイト以内（5.1）。Public Bluetooth アドレスの6バイトを削ると RFCOMM の接続先が分からなくなる。
- BLE の送信元アドレス（`args.BluetoothAddress`）は Random アドレスのため、RFCOMM の接続先に使わないこと。
- RFCOMM 経路は常時接続を持たないため、切断検知は `DISCONNECT` と BLE 途絶（10秒。データ経路の切り替え中とその後の猶予を除く、5.1）で行う。周期的な生存確認（ポーリング）を追加しないこと。
- 未ペアリングの PC へ初めて RFCOMM 接続する際、Windows がペアリング確認を表示する場合がある。

**Wi-Fi Direct**
- 無差別探索を復活させないこと。`DeviceInformation.FindAllAsync` の全件や、名前が一致しない「最初の候補」から接続先を選ばない。接続先は `WFD_READY` で受け取った名前（PC 名 / SSID）と完全一致するデバイスだけに限る。`WFD_READY` の Bluetooth アドレスが RFCOMM の接続相手と一致しない場合は接続しない。
- Publisher / Listener を常時起動しないこと。`WFD_REQ` を受けた時（受付60秒）と Wi-Fi Direct 経路で接続している間だけ動かす。承認側は受付中のセッションが無い接続要求を受け入れない。
- `WiFiDirectDevice` は切断・エラー・受付期限切れ・終了のすべての経路で、イベント解除と `Dispose()` を行うこと（Windows の仮想アダプタのリソースが残ると次回の接続ができなくなる）。
- Wi-Fi Direct のリンク消失時はセッションを閉じずに RFCOMM 経路へ切り戻す。失敗時も RFCOMM のまま継続し、Wi-Fi Direct の失敗を接続全体の失敗にしないこと。
- Wi-Fi 子機が1つの PC では、Wi-Fi Direct のグループ形成中に元の Wi-Fi 接続のチャンネル切り替えや一時的な不安定が起きる場合がある。消費電力も増えるため、不要な環境では `wifi_direct_enabled` を `false` にする。

---

## 10. まとめ

本システム「**1210M14R10**」は、最新の .NET 10 WPF と Python MediaPipe を巧みに連携させ、**「待機時は徹底的にOSカーネルレベルで凍結し（0.02W）、必要な瞬間だけミリ秒でオートウェイクして15FPSで滑らかに動作、操作が終われば即座にカメラを解放する」** という、商用ハイエンド製品に匹敵する極限の省電力アーキテクチャを実現しています。
後任のエンジニアは本書に記載された各設計思想・APIコール・制約事項を遵守し、システムの高い信頼性と省電力性を維持してください。
