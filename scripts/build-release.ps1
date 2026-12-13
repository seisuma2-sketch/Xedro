<#
.SYNOPSIS
    Xedro (win-x64) のポータブル版 ZIP ビルドと SHA-256 チェックサム生成を自動化するスクリプト。

.DESCRIPTION
    1210M14R10.csproj を Release / win-x64 でパブリッシュし、デバッグシンボル (.pdb) 等の不要ファイルを除外して
    dist/Xedro-v{Version}-win-x64-portable.zip を生成します。
    さらに、生成された ZIP (および Releases/ に既存インストーラーがあればそれらも含む) の SHA-256 を算出し、
    dist/SHA256SUMS.txt と GitHub Releases 貼り付け用 Markdown スニペット (dist/RELEASE_CHECKSUMS.md) を出力します。

.PARAMETER Version
    出力ファイル名に付与するバージョン (例: "1.0.0")。省略時は 1210M14R10.csproj の <Version> を使用します。

.PARAMETER Edition
    ビルド対象エディション ("Standard" 既定 / "Gesture")。

.PARAMETER FrameworkDependent
    指定するとフレームワーク依存 (.NET 10 ランタイム別途必要) でビルドします。既定は自己完結型 (単一ファイル)。

.EXAMPLE
    .\scripts\build-release.ps1
    .\scripts\build-release.ps1 -Version "1.0.0"
#>
[CmdletBinding()]
param(
    [string]$Version = "",
    [ValidateSet("Standard", "Gesture")]
    [string]$Edition = "Standard",
    [switch]$FrameworkDependent
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# リポジトリルート解決
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$CsprojPath = Join-Path $RepoRoot "1210M14R10.csproj"

if (-not (Test-Path $CsprojPath)) {
    throw "プロジェクトファイルが見つかりません: $CsprojPath"
}

# バージョン取得 (省略時は .csproj の <Version> を参照)
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csprojXml = Get-Content -Path $CsprojPath -Raw -Encoding UTF8
    $versionNode = $csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($versionNode)) {
        throw ".csproj に <Version> が定義されていません。-Version 引数を指定してください。"
    }
    $Version = $versionNode.Trim()
}

$DistDir = Join-Path $RepoRoot "dist"
$StageDir = Join-Path $DistDir "_stage_portable"
$ZipFileName = "Xedro-v$Version-win-x64-portable.zip"
$ZipPath = Join-Path $DistDir $ZipFileName

Write-Host "========================================" -ForegroundColor Cyan
Write-Host " Xedro Portable Release Builder" -ForegroundColor Cyan
Write-Host " Version : v$Version" -ForegroundColor Cyan
Write-Host " Edition : $Edition" -ForegroundColor Cyan
Write-Host " Mode    : $(if ($FrameworkDependent) { 'Framework-Dependent' } else { 'Self-Contained (SingleFile)' })" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan

# ステージングフォルダ初期化
if (Test-Path $StageDir) {
    Remove-Item -Path $StageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
New-Item -ItemType Directory -Path $StageDir -Force | Out-Null

# dotnet publish 引数構築
$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
$publishArgs = @(
    "publish", $CsprojPath,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", $selfContained,
    "-p:AppEdition=$Edition",
    "-p:Version=$Version",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-o", $StageDir,
    "--nologo"
)

Write-Host "`n[1/4] dotnet publish を実行中..." -ForegroundColor Yellow
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish が失敗しました (ExitCode: $LASTEXITCODE)"
}

# 不要な開発用ファイル (.pdb, .xml, .dbg 等) を除外
Write-Host "`n[2/4] 不要ファイルの除外と同梱ファイルの配置..." -ForegroundColor Yellow
Get-ChildItem -Path $StageDir -Recurse -File | Where-Object {
    $_.Extension -in @(".pdb", ".dbg", ".xml", ".deps.json") -and $_.Name -ne "settings.json"
} | Remove-Item -Force -ErrorAction SilentlyContinue

# 配布用ドキュメント・フォールバック用スクリプトを同梱 (存在する場合のみ)
$extraFiles = @("THIRD_PARTY_NOTICES.txt", "README_FIRST.txt", "firewall_allow.bat")
foreach ($file in $extraFiles) {
    $src = Join-Path $RepoRoot $file
    if (Test-Path $src) {
        Copy-Item -Path $src -Destination (Join-Path $StageDir $file) -Force
    }
}

# Xedro.exe の存在確認
$exePath = Join-Path $StageDir "Xedro.exe"
if (-not (Test-Path $exePath)) {
    throw "Xedro.exe が生成されませんでした: $exePath"
}

# ZIP 圧縮
Write-Host "`n[3/4] ポータブル ZIP を作成中: $ZipFileName" -ForegroundColor Yellow
if (Test-Path $ZipPath) {
    Remove-Item -Path $ZipPath -Force
}
Compress-Archive -Path (Join-Path $StageDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal

# ステージングフォルダ削除
Remove-Item -Path $StageDir -Recurse -Force

# SHA-256 ハッシュ算出対象を収集 (今回生成したポータブル ZIP のみ。過去ビルド混入を防止)
Write-Host "`n[4/4] SHA-256 ハッシュを算出中..." -ForegroundColor Yellow
$hashTargets = New-Object System.Collections.Generic.List[System.IO.FileInfo]
$hashTargets.Add((Get-Item -Path $ZipPath))

$sumsLines = New-Object System.Collections.Generic.List[string]
$mdLines = New-Object System.Collections.Generic.List[string]
$mdLines.Add("## Checksums (SHA-256)")
$mdLines.Add("")
$mdLines.Add("| File | Size | SHA-256 |")
$mdLines.Add("| :--- | ---: | :--- |")

foreach ($item in $hashTargets) {
    $hash = (Get-FileHash -Path $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $sizeMb = "{0:N2} MB" -f ($item.Length / 1MB)
    $sumsLines.Add("$hash  $($item.Name)")
    $mdLines.Add("| ``$($item.Name)`` | $sizeMb | ``$hash`` |")
}

$SumsPath = Join-Path $DistDir "SHA256SUMS.txt"
$MdPath = Join-Path $DistDir "RELEASE_CHECKSUMS.md"

[System.IO.File]::WriteAllLines($SumsPath, $sumsLines, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllLines($MdPath, $mdLines, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "`n[ OK ] ビルドとチェックサム生成が完了しました！" -ForegroundColor Green
Write-Host "  ZIP       : $ZipPath"
Write-Host "  Checksums : $SumsPath"
Write-Host "  Markdown  : $MdPath"
Write-Host "`n--- GitHub Releases 貼り付け用 Markdown ---" -ForegroundColor Cyan
$mdLines | ForEach-Object { Write-Host $_ }
