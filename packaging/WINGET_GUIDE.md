# winget-pkgs 登録用マニフェスト雛形

このフォルダには、Microsoft 公式の [winget-pkgs](https://github.com/microsoft/winget-pkgs) へ `Xedro` を登録・更新するためのマニフェスト雛形（スキーマ `1.6.0`）を格納しています。

## 1. リリースごとの差し替え箇所

以下のプレースホルダーを実際の値に置き換えてください（`dist/SHA256SUMS.txt` の値を参照）。

- `<GITHUB_USER>`: GitHub ユーザー名（例: `seisuma2-sketch`）
- `<REPO_NAME>`: GitHub リポジトリ名（例: `1210M14R10` または `Xedro`）
- `1.0.0`: リリースバージョン（全4ファイルの `PackageVersion`、URL、タグ）
- `<SHA256_UPPERCASE_64_HEX>`: ポータブル ZIP の SHA-256 ハッシュ値（64文字、大文字推奨）

## 2. PR 提出前のローカル検証コマンド

```powershell
# マニフェストの構文・スキーマ検証
winget validate --manifest .\packaging\winget

# 実際にローカルのマニフェストからインストールできるかテスト（要: 管理者または開発者モード）
winget settings --enable LocalManifestFiles
winget install --manifest .\packaging\winget
```

## 3. winget-pkgs への配置パス例

`microsoft/winget-pkgs` リポジトリをフォークし、以下のパスへ4ファイルを配置して PR を作成します（先頭文字が `s` の例）：

```text
manifests/<先頭1文字小文字>/<GITHUB_USER>/Xedro/<PackageVersion>/
  ├── <GITHUB_USER>.Xedro.yaml
  ├── <GITHUB_USER>.Xedro.installer.yaml
  ├── <GITHUB_USER>.Xedro.locale.en-US.yaml
  └── <GITHUB_USER>.Xedro.locale.ja-JP.yaml
```
