# Publish the new UI build into dist\liquid-preview WITHOUT touching dist\portable
# (the copy that may be running and streaming right now). ASCII only on purpose:
# Windows PowerShell 5.1 reads BOM-less files as ANSI.
#
#   .\publish-preview.ps1            publish + selfcheck
#   .\publish-preview.ps1 -Out dist\x -SelfContained   other folder / runtime bundled (same shape as dist\portable)
#   .\publish-preview.ps1 -Web       rebuild the page (src\HomePodCast.Web\dist\index.html) first; needs the bridge web toolchain
#
# Everything runs at below-normal priority so a live stream on this machine keeps its CPU.
param([switch]$Web, [switch]$SelfContained, [string]$Out = 'dist\liquid-preview')

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { throw "NET 10 SDK not found: $dotnet" }
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
$env:DOTNET_CLI_UI_LANGUAGE = 'en'

function Invoke-Low {
    param([string]$File, [string]$Arguments, [string]$WorkDir, [string]$LogFile)
    $p = Start-Process -FilePath $File -ArgumentList $Arguments -WorkingDirectory $WorkDir -NoNewWindow -PassThru `
        -RedirectStandardOutput $LogFile -RedirectStandardError "$LogFile.err"
    $null = $p.Handle   # keep the handle, or ExitCode comes back empty on Windows PowerShell 5.1
    try { $p.PriorityClass = 'BelowNormal' } catch { }
    $p.WaitForExit()
    Get-Content $LogFile -Encoding UTF8 | Select-Object -Last 12 | ForEach-Object { Write-Host $_ }
    if ((Test-Path "$LogFile.err") -and (Get-Item "$LogFile.err").Length -gt 0) { Get-Content "$LogFile.err" -Encoding UTF8 | Select-Object -Last 12 | ForEach-Object { Write-Host $_ } }
    return $p.ExitCode
}

$logs = Join-Path $root '.artifacts\publish-liquid-preview-logs'
New-Item -ItemType Directory -Force -Path $logs | Out-Null

if ($Web) {
    "=== page ==="
    $code = Invoke-Low -File 'node' -Arguments 'build.mjs' -WorkDir (Join-Path $root 'src\HomePodCast.Web') -LogFile (Join-Path $logs 'web.log')
    if ($code -ne 0) { throw "page build failed ($code)" }
}

$out = Join-Path $root $Out
if ($out -like '*\dist\portable*') { throw 'refusing to publish into dist\portable' }
$proj = Join-Path $root 'src\HomePodCast.App\HomePodCast.App.csproj'
$art = Join-Path $root '.artifacts\publish-liquid-preview'

"=== publish -> $out ==="
$a = "publish `"$proj`" -c Release -r win-x64 --self-contained $("$SelfContained".ToLower()) -p:PublishSingleFile=true -o `"$out`" --artifacts-path `"$art`" --nologo -v minimal"
$code = Invoke-Low -File $dotnet -Arguments $a -WorkDir $root -LogFile (Join-Path $logs 'publish.log')
if ($code -ne 0) { throw "publish failed ($code)" }

# The single-file publish does not always leave the two library pdbs next to the exe: copy the matching ones.
foreach ($n in 'Core', 'Audio') {
    $pdb = Join-Path $art ('bin/HomePodCast.' + $n + '/release/HomePodCast.' + $n + '.pdb')
    if (Test-Path $pdb) { Copy-Item $pdb $out -Force }
}

$exe = Join-Path $out 'HomePodCast.exe'
"{0}  {1:N2} MB  {2:HH:mm:ss}" -f $exe, ((Get-Item $exe).Length / 1MB), (Get-Item $exe).LastWriteTime

"=== selfcheck ==="
$code = Invoke-Low -File $exe -Arguments '--selfcheck' -WorkDir $out -LogFile (Join-Path $logs 'selfcheck.log')
"selfcheck exit code $code"
if ($code -ne 0) { throw 'selfcheck failed' }
