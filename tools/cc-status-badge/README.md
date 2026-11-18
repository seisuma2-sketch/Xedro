# cc-status-badge

Claude Code 拡張機能 (Antigravity / VS Code) のチャット Webview 上部中央に、
`RUNNING` / `IDLE` を示す極小のピル型バッジを表示するパッチ (案1: Webview インジェクション方式)。

## 構成

| ファイル | 役割 |
| --- | --- |
| `badge.js` | バッジ本体。`MutationObserver` で実行中インジケーターを検知し、デバウンス後に表示を切り替える |
| `badge.css` | バッジの見た目 (黒 / 白 / 緑のみ、`pointer-events: none`) |
| `cc-status-badge.ps1` | 適用 / ロールバック / 状態確認の本体 (`-Action Apply / Rollback / Status`) |
| `apply.bat` | ワンクリック適用 |
| `rollback.bat` | ワンクリックで元に戻す |

## 導入手順

1. `apply.bat` をダブルクリックする。
2. エディタでコマンドパレット (`Ctrl+Shift+P`) -> `Developer: Reload Window` を実行する。
3. Claude Code のパネル上部中央に `IDLE` バッジが出る。送信すると `RUNNING` (緑のパルス) に変わる。

元に戻す時は `rollback.bat` -> `Developer: Reload Window`。

対象は次のフォルダにあるすべての `anthropic.claude-code-*` (複数バージョンが残っていても全部に適用):

- `%USERPROFILE%\.antigravity-ide\extensions`
- `%USERPROFILE%\.antigravity\extensions`
- `%USERPROFILE%\.vscode\extensions`

別の場所を対象にする場合:

```
powershell -NoProfile -ExecutionPolicy Bypass -File cc-status-badge.ps1 -Action Apply -ExtensionsRoot "D:\path\to\extensions"
```

## 安全性 (既存コードを壊さない仕組み)

- `webview/index.js` / `webview/index.css` の末尾に、マーカーコメント
  `/*__CC_STATUS_BADGE_BEGIN__*/` ... `/*__CC_STATUS_BADGE_END__*/` で囲んだブロックを追記するだけ。既存の行は 1 バイトも書き換えない。
- 初回適用時に元ファイルを `index.js.ccbadge.bak` / `index.css.ccbadge.bak` としてバックアップする。
- 再適用は冪等 (古いブロックを取り除いてから追記)。
- ロールバックはマーカーブロックだけを除去し、バックアップとサイズが一致しなければバックアップから復元してから `.bak` を削除する。
- ファイルは Latin-1 (1 バイト = 1 文字) で読み書きするため、UTF-8 バンドルが文字コード変換で壊れることはない。書き込みは一時ファイル経由で置き換える。
- 注入 JS は全体を `try/catch` で囲み、ホストのバンドルに例外を投げない。Webview の CSP (`script-src 'nonce-...'`) は既存の `index.js` の読み込みに乗るため変更不要。
- 適用 2 回 -> ロールバックで、元ファイルとハッシュが完全一致することを確認済み (2.1.314 のコピーで検証)。

## 判定ロジック

2.1.314 の Webview バンドルを調べた結果、実行中だけ出現する要素は次の 2 つ:

- `spinnerRow_xxxx > div > (子要素)`: `visiblyBusy` の間だけスピナーの中身が描画される
  (内側の div はチャット側の CSS モジュールに `spinner` キーが無くクラス無しのため、構造で照合する。
  セッション一覧などの別の `spinner_xxxx` は他セッションの動作を拾うので使わない)
- 送信ボタン内の `stopIcon_xxxx`: `busy` の間、`sendIcon_xxxx` の代わりに描画される

CSS Modules のハッシュ (`_07S1Yg` 等) はリリースごとに変わるため、`[class*="spinnerRow_"]` のように接頭辞で照合する。
保険として `button[aria-label="Stop"]` / `button[title="Stop"]` も見る。どれか 1 つでも存在すれば RUNNING。

チャタリング防止:

- DOM 変化 (`childList` / `class` / `aria-label` / `title`) を `MutationObserver` で受け、50ms に 1 回へ間引いて評価する。ポーリングはしない。
- IDLE -> RUNNING は 120ms、RUNNING -> IDLE は 700ms 状態が続いた時だけ確定する (非対称デバウンス)。
  ツール呼び出しの合間にスピナーが一瞬消えても IDLE に戻らない。
- 確定時に再判定し、待機中に状態が戻っていれば確定しない。
- バッジ自身の書き換えで起きた変化は無視する。

## 拡張機能が更新された時

拡張機能の自動更新で新しいバージョンのフォルダが作られると、そこにはパッチが入っていない。
`apply.bat` をもう一度実行して `Developer: Reload Window` すればよい (`-Action Status` で確認できる)。

## DOM 構造が変わってバッジが反応しない時の調査用コマンド

バンドル内の該当クラス名を一覧する (PowerShell ワンライナー):

```
$js = (Get-ChildItem "$env:USERPROFILE\.antigravity-ide\extensions\anthropic.claude-code-*\webview\index.js" | Sort-Object LastWriteTime | Select-Object -Last 1).FullName; [regex]::Matches([IO.File]::ReadAllText($js), '(spinnerRow|stopIcon|sendIcon)\s*:\s*"[^"]+"') | ForEach-Object Value | Sort-Object -Unique
```

実行中の Webview の DOM を調べる: コマンドパレット -> `Developer: Open Webview Developer Tools` -> Console で、
Claude の処理中に次を実行する。

```
[...document.querySelectorAll('[class*="spinner"],[class*="stop"],[class*="busy"],button[aria-label]')].map(e => e.tagName + ' .' + e.className + ' ' + (e.getAttribute('aria-label') || ''))
```

```
__ccStatusBadge.raw()      // 現在の生判定 ('running' / 'idle')
__ccStatusBadge.state()    // 表示中の確定状態
```

見つかった要素に合わせて `badge.js` の `BUSY_SELECTOR` を直し、`apply.bat` を再実行する。
