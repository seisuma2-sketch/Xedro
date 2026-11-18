---
description: 仕様書 8.2 に従いシングルバイナリを publish し、同梱ファイルを揃えた連番 ZIP 配布パッケージを生成する
argument-hint: "[--skip-audit]"
---

# /publish-offline - オフライン配布パッケージ作成

仕様書 `1210M14R10_TECHNICAL_SPECIFICATION.md` セクション 8.2 に従い、別 PC へそのまま持ち運べる
オフライン配布 ZIP を作成します。引数: `$ARGUMENTS`

## 手順

1. 事前確認
   - `1210M14R10.csproj`, `settings.json`, `配布用フォルダを最新に更新.bat` がプロジェクト直下に存在することを確認する。
   - `vision_engine.py` と `hand_landmarker.task` の有無を確認し、欠けているものを記録する
     (`hand_landmarker.task` は欠けていても `vision_engine.py` が初回起動時に自動ダウンロードするため続行可。
     ただしオフライン配布先ではダウンロードできないため、報告で必ず警告すること)。
   - `settings.json` が純粋な JSON として妥当であることを確認する (コメント・末尾カンマ禁止)。
   - `prepare_python_runtime.bat`, `python_requirements.txt`, `THIRD_PARTY_NOTICES.txt` がプロジェクト直下に存在することを確認する。
     同梱 Python ランタイム (`python_runtime/`) が無い / 古い場合はバッチが python.org と PyPI からダウンロードして作り直すため、
     ビルド PC に pip の使える Python とインターネット接続が必要 (仕様書 8.2)。
   - `Publish_Offline/1210M14R10.exe` が実行中だとクリーンに失敗するため、実行中なら終了してもらう。
2. 監査
   - 引数に `--skip-audit` が無ければ、`/audit --report-only` 相当の監査 (CLAUDE.md の A-H 項目) を実行する。
   - 項目 B (AllowsTransparency), F (EcoQoS), G (timeBeginPeriod / 外部プロセス) に 1 件でも違反があれば publish を中止し、報告する。
3. ビルド & パッケージ生成
   - PowerShell ツールから次を実行する (タイムアウトは 600000ms を指定):

     ```
     & ".\配布用フォルダを最新に更新.bat" /nopause
     ```

   - バッチは内部で以下を実行する:
     - `Publish_Offline` のクリーン
     - `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:TieredPGO=true -o ./Publish_Offline`
     - `vision_engine.py`, `settings.json`, `hand_landmarker.task`, `THIRD_PARTY_NOTICES.txt` の同梱コピー
     - `prepare_python_runtime.bat /nopause /ifneeded` で `python_runtime/` を用意し、`Publish_Offline/python/` へ複製
     - 既存の `Publish_OfflineN.zip` の最大連番 N を検出し、`Publish_Offline(N+1).zip` を生成
   - 終了コードが 0 以外ならログの `[ FAIL ]` 行を抽出して原因を報告し、修正案を示す。
4. 検証
   - `Publish_Offline/` に次が揃っていることを確認する:
     - `1210M14R10.exe` (単一実行ファイル)
     - `vision_engine.py`
     - `settings.json`
     - `hand_landmarker.task`
     - `THIRD_PARTY_NOTICES.txt`
     - `python/python.exe`, `python/python313._pth`, `python/Lib/site-packages/cv2`, `python/Lib/site-packages/mediapipe`
   - `Publish_Offline/python/python.exe -c "import cv2, mediapipe"` が成功することを確認する。
   - 生成された ZIP のファイル名とサイズ、`1210M14R10.exe` のサイズを取得する。
   - ZIP 内のエントリ一覧を確認し、上記のファイルが含まれていることを確認する (PowerShell の `[System.IO.Compression.ZipFile]::OpenRead` で読み取り)。
5. 報告
   - 生成 ZIP 名 / サイズ、同梱ファイルの有無 (`[ OK ]` / `[ WARN ]`)、監査結果の要約、警告事項を報告する。
   - 絵文字は使用しない。

## 注意

- このスキルはビルド時の処理であり、CLAUDE.md 5章 (ランタイム中の外部プロセス禁止) の対象外である。
- 既存の ZIP は削除・上書きしない (常に連番 +1 で新規作成)。
- `Publish_Offline` フォルダはバッチ実行のたびに作り直される。手作業で置いたファイルは消えるため、同梱物は必ずプロジェクト直下に置くこと。
