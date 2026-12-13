# Xedro

**ルーター不要・完全オフライン**で、隣り合う Windows PC 同士を爆速直結する超省電力 P2P ファイル＆テキスト転送ユーティリティです。

- **対象環境**: Windows 10 / 11 (64-bit) 専用
- **通信方式**: Bluetooth（近接探索・認証）＋ Wi-Fi Direct（高速データ転送）
- **セキュリティ**: 接続ごとの ECDH (P-256) + AES-256-GCM による E2EE（平文フォールバック拒否）＋ 受信ファイルへの Mark of the Web 付与
- **常駐省電力**: Windows 11 効率モード（EcoQoS）＋ Eコア固定、転送時のみ Pコア動的解放

---

## 導入方法

### 方法 1：`winget` でインストール（公開後）
PowerShell またはコマンドプロンプトで以下の 1 行を実行するだけで導入できます。

```powershell
winget install Xedro
```

### 方法 2：GitHub Releases からポータブル版をダウンロード（おすすめ・インストール不要）
1. [GitHub Releases](https://github.com/seisuma2-sketch/Xedro/releases/latest) から `Xedro-vX.X.X-win-x64-portable.zip` をダウンロードします。
2. デスクトップやドキュメントなど、**書き込み可能なフォルダ**へ解凍します（`C:\Program Files\` など権限が必要なフォルダは避けてください）。
3. フォルダ内の **`Xedro.exe`** をダブルクリックして起動します（.NET ランタイムの別途インストールは不要です）。

> **ファイアウォールについて**: 初回に Wi-Fi Direct の着信がブロックされた場合、アプリ上に「今すぐファイアウォールを許可する」ボタンが表示されます。1クリック（管理者確認）で自動設定が完了します。

---

## 初回起動時に「Windows によって PC が保護されました」と表示された場合

本アプリは個人開発・無料公開のため、高額な商用コード署名証明書を現時点で取得していません。そのため、初回実行時に Windows Defender SmartScreen の警告画面が表示されることがあります。

以下の **2ステップ** で起動できます：

1. 青い警告画面の左側にある **「詳細情報」** をクリックします。
2. 右下に表示される **「実行」** ボタンをクリックします。

<!-- スクリーンショット画像を配置する場合は以下のコメントを外してパスを差し替えてください -->
<!-- ![SmartScreen 2ステップ案内](docs/images/smartscreen-steps.png) -->

---

## 安全性・透明性の証明

### 1. 完全オフライン動作・テレメトリゼロ
- ファイル・テキストの転送はすべて PC 間の直接通信（Bluetooth / Wi-Fi Direct）で完結します。
- 外部サーバーへのファイルアップロード、利用状況の追跡（テレメトリ）、広告通信は一切行いません（任意設定の GitHub Releases 更新確認のみ無効化可能）。

### 2. VirusTotal スキャン結果・SHA-256 ハッシュ検証
各リリースの配布ファイルは VirusTotal によるマルチエンジン検証および SHA-256 ハッシュを公開しています。

- **VirusTotal スキャン結果**: https://www.virustotal.com/gui/file/ede98fe32447edce5cb3cd133da169b725d63a45d2ce52eb1008f631a44f15c2
- **SHA-256 ハッシュ値の検証コマンド（PowerShell）**:

```powershell
Get-FileHash .\Xedro-v1.0.0-win-x64-portable.zip -Algorithm SHA256
```

出力されたハッシュ値が、GitHub Releases ページまたは `SHA256SUMS.txt` に記載の値と完全一致することを確認してください。
