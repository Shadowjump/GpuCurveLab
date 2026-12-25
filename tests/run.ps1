# Search simulator: thousands of simulated scans over Search.Next / Search.Apply / Journal.Replay (no GPU access).
# Checks: converges, never tests above the ceiling, step sizes shrink above stock, finds the best reachable clock,
# journal replay == live state, raising / lowering the ceiling after results exist.
$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path (Split-Path -Parent $dir) "src"
$tmp = Join-Path $env:TEMP ("GpuCurveLab-sim-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force $tmp | Out-Null
try {
    $exe = Join-Path $tmp "sim.exe"
    & (Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe") /nologo /platform:x64 /warn:4 /warnaserror+ /nowarn:649 /codepage:65001 /out:"$exe" /r:System.Core.dll `
        (Join-Path $src "Lab.cs") (Join-Path $src "GameClocks.cs") (Join-Path $src "LoadFill.cs") (Join-Path $src "NvCurve.cs") (Join-Path $src "Nvml.cs") (Join-Path $src "MemScan.cs") (Join-Path $src "VramTest.cs") (Join-Path $src "HelperLink.cs") (Join-Path $dir "SearchSim.cs")
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
    # The parts don't depend on each other: all at the same time, each in its own folder (about a minute one after another).
    $parts = "core0", "core1", "mem0", "mem1", "mem2", "mem3", "rest"
    $runs = foreach ($p in $parts) {
        $d = Join-Path $tmp $p; New-Item -ItemType Directory -Force $d | Out-Null
        $proc = Start-Process $exe -ArgumentList ('"{0}" {1}' -f $d, $p) -NoNewWindow -PassThru -RedirectStandardOutput "$d.txt" -RedirectStandardError "$d.err"
        $null = $proc.Handle   # without this, ExitCode stays empty
        [pscustomobject]@{ Name = $p; Proc = $proc; Out = "$d.txt"; Err = "$d.err" }
    }
    $failed = @()
    foreach ($r in $runs) {
        $r.Proc.WaitForExit()
        Get-Content $r.Out; Get-Content $r.Err
        if ($r.Proc.ExitCode -ne 0) { $failed += $r.Name }
    }
    if ($failed.Count) { throw "Simulator FAILED: $($failed -join ', ')" }
    # "Reapply at startup / wake": task, guard marker, shutdown or crash (writes nothing)
    $exe = Join-Path $tmp "reapply.exe"
    & (Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe") /nologo /platform:x64 /warn:4 /warnaserror+ /codepage:65001 /main:GpuLab.ReapplyCheck /out:"$exe" `
        /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Management.dll /r:System.Xml.dll (Join-Path $src "*.cs") (Join-Path $dir "ReapplyCheck.cs")
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw "ReapplyCheck FAILED" }
    # The game overlay's settings, item order and rows (a temp folder only; OverlayCheck.cs --live tries it on a real window)
    $exe = Join-Path $tmp "overlay.exe"
    & (Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe") /nologo /platform:x64 /warn:4 /warnaserror+ /codepage:65001 /main:GpuLab.OverlayCheck /out:"$exe" `
        /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Management.dll (Join-Path $src "*.cs") (Join-Path $dir "OverlayCheck.cs")
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw "OverlayCheck FAILED" }
    "ALL OK ($($parts.Count) parts + reapply + overlay)"
} finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
