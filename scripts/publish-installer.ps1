$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$stage = Join-Path $root 'artifacts\installer\stage'
$setupTemp = Join-Path $root 'artifacts\installer\setup-temp'
$zipPath = Join-Path $root 'artifacts\SupernovaSetup-v1.0.0.zip'

foreach ($path in @($stage, $setupTemp)) {
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
    New-Item -ItemType Directory -Path $path -Force | Out-Null
}

# 图标是产品资产，发布前按脚本重建，保证可复现
& (Join-Path $PSScriptRoot 'generate-icon.ps1')
if (-not $?) { throw '产品图标生成失败' }

# 业务程序仍为非单文件发布，避免杀软误报；安装引导本身打成一个 exe
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=false', '-o', $stage)

dotnet publish (Join-Path $root 'src\Supernova.App\Supernova.App.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Supernova.UI 发布失败' }

dotnet publish (Join-Path $root 'src\Supernova.Cli\Supernova.Cli.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'snv 发布失败' }

dotnet publish (Join-Path $root 'src\Supernova.Setup\Supernova.Setup.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $setupTemp
if ($LASTEXITCODE -ne 0) { throw 'Supernova.Setup 发布失败' }

$setupExe = Join-Path $setupTemp 'Supernova.Setup.exe'
if (-not (Test-Path -LiteralPath $setupExe)) { throw '未找到 Supernova.Setup.exe' }
Copy-Item -LiteralPath $setupExe -Destination $stage -Force

# 按内容识别说明文档，避免脚本中的中文字面量在 PowerShell 5.1 ANSI 读取下乱码
$manual = Get-ChildItem -LiteralPath $root -File -Filter '*.md' | Where-Object {
    $text = [System.IO.File]::ReadAllText($_.FullName, [System.Text.Encoding]::UTF8)
    $text.StartsWith('# Supernova Lock')
} | Select-Object -First 1
if (-not $manual) { throw '未找到根目录使用说明文档' }
Copy-Item -LiteralPath $manual.FullName -Destination $stage -Force

$zipParent = Split-Path -Parent $zipPath
New-Item -ItemType Directory -Path $zipParent -Force | Out-Null
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host "Installer package ready: $zipPath"
