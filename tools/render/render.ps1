# Render the device images used by the UI stage: 4 devices x 2 bodies, 8 independent headless Blender runs side by side.
#   .\tools\render\render.ps1 [-Samples 64] [-Threads 3]      (8 x Threads CPU threads in total; the GPU is not used)
# Then: python tools\render\pack.py .artifacts\render\out
param([int]$Samples = 64, [int]$Threads = 3, [string]$Out = '.artifacts\render\out',
      [string]$Blender = 'C:\Program Files\Blender Foundation\Blender 5.1\blender.exe')
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$dir = Join-Path $root $Out
New-Item -ItemType Directory -Force $dir | Out-Null
$t0 = Get-Date
$jobs = foreach ($d in 'homepod', 'mini', 'box', 'speaker') { foreach ($b in 'midnight', 'white') {
    $a = "-b --factory-startup -P `"$PSScriptRoot\render_devices.py`" -- --out `"$dir`" --only $d --body $b --samples $Samples --threads $Threads"
    $p = Start-Process $Blender $a -PassThru -NoNewWindow -RedirectStandardOutput "$dir\$d-$b.log" -RedirectStandardError "$dir\$d-$b.err"
    $null = $p.Handle; try { $p.PriorityClass = 'BelowNormal' } catch { }
    $p } }
$jobs | ForEach-Object { $_.WaitForExit() }
"{0:N0} s" -f ((Get-Date) - $t0).TotalSeconds
$bad = $jobs | Where-Object { $_.ExitCode -ne 0 }
if ($bad) { throw "$(@($bad).Count) render(s) failed, see $dir\*.err" }
$n = (Select-String -Path "$dir\*.log" -Pattern '^DONE').Count
if ($n -ne 8) { throw "expected 8 finished renders, got $n" }
"8 renders ok -> $dir"
