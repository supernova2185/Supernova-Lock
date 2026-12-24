# 只运行受隔离约束的自动化用例。真实安装及 HKCU 验收移交专用 Windows 测试账户。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $root 'src\Supernova.sln'
if (-not (Test-Path -LiteralPath $solution -PathType Leaf)) { throw '找不到解决方案' }
Write-Output '隔离回归：不调用本机 snv、不操作真实账本和注册表。注册、安装及托盘实机项需另验。'
dotnet test $solution --configuration Release --filter 'FullyQualifiedName!~StartupServiceTests&FullyQualifiedName!~ContextMenuRegistrationTests.Enable_'
if ($LASTEXITCODE -ne 0) { throw "回归失败，退出码 $LASTEXITCODE" }
