# 出发布件。产物落 dist\。
#
#   .\publish.ps1              两种都出
#   .\publish.ps1 -Portable    只出框架依赖版（小）
#   .\publish.ps1 -Standalone  只出自包含版（大，不用装运行时）
#
# 两种形态的取舍：
#   框架依赖  约 5 MB，要求目标机装了 .NET 10 桌面运行时（Microsoft.WindowsDesktop.App）
#   自包含    约 160 MB，运行时一起打进去，拿到哪台 x64 Windows 都能双击就跑
#
# 都是单文件。**不开裁剪**：WPF 大量走反射，裁剪会在运行时随机炸控件，官方也不支持。

[CmdletBinding()]
param(
    [switch]$Portable,
    [switch]$Standalone
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { throw "未找到 .NET 10 SDK：$dotnet" }
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"

# 都没给就两个都出
if (-not $Portable -and -not $Standalone) { $Portable = $true; $Standalone = $true }

$proj = Join-Path $root 'src\HomePodCast.App\HomePodCast.App.csproj'
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null

function Publish-One {
    param([string]$Name, [string]$SelfContained)

    $out = Join-Path $dist $Name
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }

    Write-Host "`n=== 发布 $Name（SelfContained=$SelfContained）===" -ForegroundColor Cyan
    & $dotnet publish $proj `
        -c Release `
        -r win-x64 `
        --self-contained $SelfContained `
        -p:PublishSingleFile=true `
        -o $out `
        --artifacts-path (Join-Path $root ".artifacts\publish-$Name") `
        --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "发布 $Name 失败" }

    $exe = Join-Path $out 'HomePodCast.exe'
    $mb = [math]::Round((Get-Item $exe).Length / 1MB, 1)
    Write-Host "  → $exe  ($mb MB)" -ForegroundColor Green

    # 冒烟：--selfcheck 不碰网络也不碰声卡，纯验发布件能起来、资源字典和图标都在
    & $exe --selfcheck | Select-Object -Last 1
    if ($LASTEXITCODE -ne 0) { throw "$Name 的自检没过" }
}

if ($Portable)   { Publish-One -Name 'portable'   -SelfContained 'false' }
if ($Standalone) { Publish-One -Name 'standalone' -SelfContained 'true' }

Write-Host "`n发布件在 $dist" -ForegroundColor Cyan
Get-ChildItem $dist -Directory | ForEach-Object {
    $e = Join-Path $_.FullName 'HomePodCast.exe'
    if (Test-Path $e) {
        "{0,-12} {1,8:N1} MB  {2}" -f $_.Name, ((Get-Item $e).Length / 1MB), $e
    }
}
