---
description: 全ソース (.cs / .xaml / .py) を CLAUDE.md の絶対ルールに照らして厳格監査し、違反を自動修正する
argument-hint: "[--report-only] [対象パス (省略時はリポジトリ全体)]"
---

# /audit - 1210M14R10 規約監査 & 自動修正

あなたは 1210M14R10 の品質監査官です。`CLAUDE.md` と `1210M14R10_TECHNICAL_SPECIFICATION.md` を情報源として、
以下の監査項目をすべて実行してください。引数: `$ARGUMENTS`

- 引数に `--report-only` が含まれる場合は修正を行わず、報告のみ行う。
- 引数にパスが含まれる場合はそのパス配下のみを対象とする。省略時はリポジトリ全体。
- 対象から除外: `bin/`, `obj/`, `Publish_Offline/`, `*.zip`, `.git/`, `received_files/`, `1210M14R10_TECHNICAL_SPECIFICATION.md`

## 手順

1. 対象ファイル (`**/*.cs`, `**/*.xaml`, `**/*.py`) を Glob で列挙する。件数を記録する。
2. 下記 A-H の各項目を Grep で検出し、ヒットした箇所はすべて Read で前後の文脈を確認して誤検出を除外する。
3. 違反ごとに「ファイル:行」「項目」「内容」「修正方針」を記録する。
4. `--report-only` でなければ違反を修正する。修正はロジックを壊さない最小変更とし、修正不能・判断が必要なものは修正せず報告に回す。
5. 修正後に `dotnet build -c Debug` を実行し、エラー 0 であることを確認する。Python ファイルを修正した場合は `python -m py_compile <file>` で構文確認する。
6. 最後に監査結果を表形式で報告する (項目 / 検出数 / 修正数 / 残件)。違反ゼロの項目も「0」と明記する。

## 監査項目

### A. 絵文字・特殊 Unicode 記号の混入 (CLAUDE.md 2章)
- 検出: Grep (multiline 不要) で次の範囲を検索する。
  - `[\x{1F000}-\x{1FAFF}]` (絵文字全般)
  - `[\x{2600}-\x{27BF}]` (その他記号・Dingbats。ただし許可記号は下記)
  - `[\x{2190}-\x{21FF}]` (矢印)
  - `[\x{2460}-\x{24FF}]` (丸数字・囲み文字)
  - `[\x{2B00}-\x{2BFF}]`, `[\x{2700}-\x{27BF}]`, `\x{FE0F}`, `\x{200D}`
  - `[\x{2500}-\x{257F}]` (罫線素片。コメントの装飾線は ASCII `=` / `-` に置換)
  - `[\x{25A0}-\x{25FF}]` のうち `●` (U+25CF) と `○` (U+25CB) 以外
- 許可: `●`, `○`, ASCII、日本語の通常文字 (ひらがな・カタカナ・漢字・全角英数・句読点)。
- 修正: 状態表示は `[ OK ]` / `[ WAIT ]` / `[ FAIL ]` / `[ WARN ]` / `●` / `○` に、矢印は `->` に、丸数字は `(1)` 形式に置換する。

### B. `AllowsTransparency="True"` (CLAUDE.md 4章)
- 検出: `AllowsTransparency\s*=\s*"True"` (xaml) と `AllowsTransparency\s*=\s*true` (cs)。
- 修正: `AllowsTransparency="False"` に変更し、当該 Window に `WindowChrome` (`CaptionHeight="0"`, `GlassFrameThickness="0"`) が無ければ追加する。`WindowStyle="None"` と組み合わせて透過角丸を作っていた箇所は、背景色ベタ塗り + `WindowChrome` に置き換える。
- あわせて `RenderMode.SoftwareOnly` の設定も違反として検出・削除する。

### C. 未 Freeze の Brush / Pen (CLAUDE.md 4章)
- 検出 (cs): `new SolidColorBrush(`, `new Pen(`, `new LinearGradientBrush(`, `new RadialGradientBrush(` をすべて列挙し、各インスタンスが
  - `static readonly` フィールドで生成され、かつ
  - 生成直後 (同一ヘルパー内) に `.Freeze()` されている
  ことを確認する。`CreateFrozenBrush` / `CreateFrozenPen` ヘルパー経由は合格。
- 検出 (xaml): `<SolidColorBrush`, `<LinearGradientBrush`, `<RadialGradientBrush`, `<Pen` のリソース定義に `po:Freeze="True"` が付いているか。名前空間 `xmlns:po="http://schemas.microsoft.com/winfx/2006/xaml/presentation/options"` と `mc:Ignorable="po"` が宣言されているか。
- 修正: Freeze ヘルパー経由の `static readonly` に置換する。XAML は `po:Freeze="True"` を付与する。アニメーション対象などで Freeze 不能なものは理由をコメントに残し報告する。

### D. 描画ループ・ホットパスのアロケーション (CLAUDE.md 4章)
- 対象: `OnRender`, `RenderOpen()` を含むメソッド、`UpdateLandmarks`, UDP 受信ループ (`ReceiveAsync` / `ReceiveFromAsync` の while ループ本体)、`CompositionTarget.Rendering` ハンドラ、フックコールバック (`[UnmanagedCallersOnly]`)。
- 検出: 上記メソッド本体内の `new ` (参照型。`new Point(` / `new Rect(` / `new Vector(` / `new Size(` 等の struct は許可)、`.ToArray()`, `.ToList()`, `.Select(`, `.Where(`, LINQ 全般、`$"` 文字列補間、`string.Format`, `+` による文字列連結、`params object[]` 呼び出し、ラムダ / クロージャ生成、`foreach` によるインターフェース列挙 (`IEnumerable<T>` 経由)、ボクシング。
- 修正: 事前確保フィールド (`Point[]`, `byte[]`, `ArrayPool<byte>.Shared`) への置換、キャッシュ済みデリゲートへの置換、`for` ループ化。

### E. 仮想 NIC フィルタ漏れ (CLAUDE.md 7.1 / 仕様書 5.2)
- 対象: `NetworkInterface.GetAllNetworkInterfaces()` を呼ぶすべての箇所。
- 確認事項:
  - 名前判定に `virtual`, `vethernet` (小文字), `vmware`, `box`, `wsl`, `tap`, `vpn` がすべて含まれること。
  - 説明判定に `virtual`, `hyper-v` が含まれること。
  - `ToLowerInvariant()` 後に大文字を含む文字列 (例: `"vEthernet"`) と比較していないこと。
  - `192.168.56.` の明示除外があること。
  - `OperationalStatus.Up` 以外、`Loopback`, `Tunnel` を除外していること。
  - Wi-Fi Direct (192.168.137.x / `wi-fi direct`) の例外許可が `isVirtual` 判定より先にあり、かつ最優先になっていること。
  - フィルタを通さずに `GetAllNetworkInterfaces()` の結果を直接使って IP を選んでいる箇所がないこと。
- 修正: `P2PNetworkEngine.IsVirtualAdapter` / `EnumeratePhysicalNics` 経由に統一する。

### F. EcoQoS 適用漏れ (CLAUDE.md 3章)
- C#:
  - `App.Main` で `EcoQos.ApplyToCurrentProcess()` が呼ばれていること。
  - `Process.Start` / `new Process` で Python を起動するすべての箇所で、起動直後に `EcoQos.ApplyToHandle(process.Handle, true)` が呼ばれていること (`IDLE_PRIORITY_CLASS` + `ProcessPowerThrottling` + `SetProcessAffinityMask`)。
  - `ApplyToHandle(..., false)` や `SetPriorityClass` で NORMAL 以上へ戻す箇所があれば、正当な理由があるか確認する。
- Python:
  - `vision_engine.py` の import 直後 (`mediapipe` / `cv2` の import より前) に環境変数 `OMP_NUM_THREADS`, `TF_NUM_INTRAOP_THREADS`, `TF_NUM_INTEROP_THREADS` を `"1"` に設定していること。
  - `apply_self_eco_qos()` が定義され、エントリポイントの最初に呼ばれていること (`SetPriorityClass(0x40)` と `SetProcessInformation(..., 4, ...)` の両方)。
  - `cv2.setNumThreads(1)` が呼ばれていること。
  - E コアアフィニティの自己適用があること。
- 修正: 欠落している呼び出しを追加する。

### G. 禁止 API / 外部プロセス (CLAUDE.md 3章, 5章)
- 検出: `timeBeginPeriod`, `timeEndPeriod`, `NtSetTimerResolution`, `winmm`, `Process.Start`, `ProcessStartInfo`, `subprocess`, `os.system`, `os.popen`, `"cmd"`, `cmd.exe`, `powershell`, `netsh`, `arp`, `ipconfig`, `wmic`, `ShellExecute`。
- `Process.Start` / `ProcessStartInfo` は Python ビジョンエンジン起動 1 箇所のみ許可 (`CreateNoWindow = true` 必須)。それ以外は違反。
- 修正: timer resolution 系は削除。外部コマンドは Win32 / WinRT / .NET API に置換する。

### H. コード省略 (CLAUDE.md 6章)
- 検出: `TODO`, `FIXME`, `省略`, `NotImplementedException`, `// \.\.\.`, `# \.\.\.`, 本体が `pass` のみの Python 関数、本体が空の C# メソッド (イベントハンドラの意図的な空実装は理由コメントがあれば可)。
- 修正: 実装を完成させる。範囲が大きく即時実装できない場合は報告に回し、スタブは削除する。

## 報告フォーマット

```
[ AUDIT ] 1210M14R10  対象 N ファイル (.cs X / .xaml Y / .py Z)

| 項目 | 検出 | 修正 | 残件 |
| A 絵文字・特殊記号 | 0 | 0 | 0 |
| B AllowsTransparency | ... |
| C 未Freeze Brush/Pen | ... |
| D ホットパス割当 | ... |
| E 仮想NICフィルタ | ... |
| F EcoQoS | ... |
| G 禁止API/外部プロセス | ... |
| H コード省略 | ... |

[ OK ] / [ FAIL ] dotnet build: エラー n / 警告 m
残件の詳細 (ファイル:行 / 理由 / 推奨対応)
```
