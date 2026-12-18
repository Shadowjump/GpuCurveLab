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
        (Join-Path $src "Lab.cs") (Join-Path $src "NvCurve.cs") (Join-Path $src "Nvml.cs") (Join-Path $src "MemScan.cs") (Join-Path $src "VramTest.cs") (Join-Path $dir "SearchSim.cs")
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
    & $exe $tmp
    if ($LASTEXITCODE -ne 0) { throw "Simulator FAILED" }
} finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
