# Xedro リリース時ルーティン・チェックリスト

未署名・無料配布でもユーザーが安心して導入できるよう、リリースごとに以下の手順を **約10分** で回すためのチェックリストです。

---

## Step 1：バージョン更新とポータブル版ビルド（約2分）
- [ ] `1210M14R10.csproj` の `<Version>`（および `ReleaseNotes.cs`）を更新する。
- [ ] 以下のコマンドでポータブル版 ZIP と SHA-256 チェックサムを自動生成する。
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\scripts\build-release.ps1 -Version "X.Y.Z"
  ```
- [ ] `dist/Xedro-vX.Y.Z-win-x64-portable.zip`、`dist/SHA256SUMS.txt`、`dist/RELEASE_CHECKSUMS.md` が生成されたことを確認する。
- [ ] （任意）Velopack インストーラー版も出す場合は `make_velopack_release.bat X.Y.Z` を実行後、再度 `build-release.ps1` を回してチェックサムへ含める。

---

## Step 2：VirusTotal スキャン（約2分）
- [ ] [VirusTotal](https://www.virustotal.com/) へ `dist/Xedro-vX.Y.Z-win-x64-portable.zip`（および展開後の `Xedro.exe`）をアップロードしてスキャンする。
- [ ] 結果ページのパーマリンク（URL）を控える。

---

## Step 3：Microsoft Defender 開発者クリーン申請（約2分）
未署名バイナリによる Windows Defender の誤検知・隔離を防ぐため、リリースごとに提出します（無料）。
- [ ] [Microsoft Security Intelligence - Submit a file for malware analysis](https://www.microsoft.com/en-us/wdsi/filesubmission) を開く。
- [ ] **「Software developer」** を選択し、`Xedro-vX.Y.Z-win-x64-portable.zip`（または `Xedro.exe`）を提出する。
- [ ] 理由欄に「Self-developed offline Windows P2P file transfer utility (Xedro). False positive prevention for unsigned release.」等と簡潔に記載して送信する。

---

## Step 4：GitHub Releases 公開（約2分）
- [ ] GitHub Releases で新規タグ `vX.Y.Z` を作成し、以下のファイルをアップロードする。
  - `dist/Xedro-vX.Y.Z-win-x64-portable.zip`
  - `dist/SHA256SUMS.txt`
- [ ] リリースノート本文に以下を貼り付ける：
  - 変更点（Changelog）
  - `dist/RELEASE_CHECKSUMS.md` のチェックサム表
  - Step 2 で取得した VirusTotal レポート URL
  - SmartScreen 警告が出た場合の「詳細情報 → 実行」の2ステップ案内
- [ ] リリースを公開（Publish）し、ルート `README.md` の VirusTotal URL / バージョン例も必要に応じ更新する。

---

## Step 5：`winget-pkgs` PR 作成（約2分）
- [ ] `packaging/winget/` の4ファイル（`*.yaml` / `*.installer.yaml` / `*.locale.en-US.yaml` / `*.locale.ja-JP.yaml`）の `PackageVersion`、`InstallerUrl`、`InstallerSha256`（大文字64桁）を更新する。
- [ ] ローカルでマニフェスト検証を実行する：
  ```powershell
  winget validate --manifest .\packaging\winget
  ```
- [ ] フォークした `microsoft/winget-pkgs` リポジトリへ配置して PR を作成する（自動チェックが通れば数時間〜1日程度でマージされます）。
