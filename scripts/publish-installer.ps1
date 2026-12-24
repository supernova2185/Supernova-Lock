param([string]$RestoredArtifacts)
$restoreOptions = @()
if ($RestoredArtifacts) { $restoreOptions = @('--no-restore', '--artifacts-path', $RestoredArtifacts) }
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
# 每次发布使用新目录，保留已有程序、文档和用户加入的文件。
$buildRoot = Join-Path $root ('artifacts\build-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $buildRoot -ErrorAction Stop | Out-Null
$stage = Join-Path $buildRoot 'installer\stage'
$setupTemp = Join-Path $buildRoot 'installer\setup-temp'
$zipPath = Join-Path $buildRoot 'SupernovaSetup-05-review.zip'

foreach ($path in @($stage, $setupTemp)) {
    New-Item -ItemType Directory -Path $path -Force | Out-Null
}

# 业务程序仍为非单文件发布，避免杀软误报；安装引导本身打成一个 exe
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=false', '-o', $stage)

dotnet publish (Join-Path $root 'src\Supernova.App\Supernova.App.csproj') @common @restoreOptions -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'Supernova.UI 发布失败' }

dotnet publish (Join-Path $root 'src\Supernova.Cli\Supernova.Cli.csproj') @common @restoreOptions -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'snv 发布失败' }

dotnet publish (Join-Path $root 'src\Supernova.Setup\Supernova.Setup.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $setupTemp @restoreOptions -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'Supernova.Setup 发布失败' }

$setupExe = Join-Path $setupTemp 'Supernova.Setup.exe'
if (-not (Test-Path -LiteralPath $setupExe)) { throw '未找到 Supernova.Setup.exe' }
Copy-Item -LiteralPath $setupExe -Destination $stage -Force

# 按内容识别说明文档，避免脚本中的中文字面量在 PowerShell 5.1 ANSI 读取下乱码
$manual = Get-ChildItem -LiteralPath $root -File -Filter '*.md' | Where-Object {
    $text = [System.IO.File]::ReadAllText($_.FullName, [System.Text.Encoding]::UTF8)
    $text.StartsWith('# Supernova Lock /') -and $_.Name -ne 'AGENTS.md'
} | Select-Object -First 1
if (-not $manual) { throw '未找到根目录使用说明文档' }
Copy-Item -LiteralPath $manual.FullName -Destination $stage -Force

$release = [ordered]@{}
Get-ChildItem -LiteralPath $stage -File -Recurse -Force | ForEach-Object {
    $release[$_.FullName.Substring($stage.Length+1)] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
}
$release | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stage 'snv-release.json') -Encoding UTF8

$zipParent = Split-Path -Parent $zipPath
New-Item -ItemType Directory -Path $zipParent -Force | Out-Null
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host "Installer package ready: $zipPath"
