$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root 'artifacts\portable\SupernovaPortable'
$zipPath = Join-Path $root 'artifacts\SupernovaPortable-v1.0.0.zip'

if (Test-Path -LiteralPath $outDir) {
    Remove-Item -LiteralPath $outDir -Recurse -Force
}
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

# 自包含、非单文件：解压即用，且避开单文件 exe 的杀软误报
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=false', '-o', $outDir)
dotnet publish (Join-Path $root 'src\Supernova.App\Supernova.App.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Supernova.App 发布失败' }
dotnet publish (Join-Path $root 'src\Supernova.Cli\Supernova.Cli.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'snv 发布失败' }

# 使用说明以根目录为唯一来源；右键注册脚本仍在 scripts/portable 下
# 枚举而非写死中文文件名，避免 PowerShell 5.1 按 ANSI 读取脚本时的乱码
# 按内容识别说明文档，避免脚本中的中文字面量在 PowerShell 5.1 ANSI 读取下乱码
$manual = Get-ChildItem -LiteralPath $root -File -Filter '*.md' | Where-Object {
    $text = [System.IO.File]::ReadAllText($_.FullName, [System.Text.Encoding]::UTF8)
    $text.StartsWith('# Supernova Lock')
} | Select-Object -First 1
if (-not $manual) { throw '未找到根目录使用说明文档' }
Copy-Item -LiteralPath $manual.FullName -Destination $outDir -Force
Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'portable') -File -Filter '*.cmd' | Copy-Item -Destination $outDir -Force

$zipParent = Split-Path -Parent $zipPath
New-Item -ItemType Directory -Path $zipParent -Force | Out-Null
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
Compress-Archive -Path (Join-Path $outDir '*') -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host "Portable package ready: $zipPath"
