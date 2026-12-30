# Pictures of every window at several screen scales, and a check that nothing runs off the screen (needs an NVIDIA GPU and
# administrator rights; reads the GPU, changes nothing). ui-shots.ps1 -Out <folder> [-Cases "300:2560x1520", ...]
# A case is <Windows scale>:<free screen area in pixels>. It can't be bigger than this PC's own screen, so a big screen is
# (<start>-<then>:<area> = opened at the first scale, then moved to a screen with the second one)
# tried as a smaller one with the same room: 4K at 300 % = 1280x720 "96-dpi pixels" = 2560x1440 at 200 %.
param([Parameter(Mandatory)][string]$Out, [string[]]$Cases = @("100:1366x728", "100:1920x1040", "110:1920x1040", "125:1920x1032", "150:1920x1008", "160:2560x1500", "175:2560x1516", "200:2560x1344", "300:2560x1500", "125-175:2560x1516", "200-100:2560x1500"))
$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path (Split-Path -Parent $dir) "src"
$tmp = Join-Path $env:TEMP ("GpuCurveLab-ui-" + [guid]::NewGuid().ToString("N"))
$data = Join-Path $tmp "GpuCurveLab"
New-Item -ItemType Directory -Force $data | Out-Null
try {
    $real = Join-Path $env:ProgramData "GpuCurveLab"
    if (Test-Path $real) { Get-ChildItem $real -File | Copy-Item -Destination $data }
    foreach ($j in "scan-journal", "mem-journal") { if (Test-Path "$data\$j.txt") { Copy-Item "$data\$j.txt" "$data\$j-dry.txt" -Force } }   # --dryscan reads these
    $exe = Join-Path $tmp "shots.exe"
    & (Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe") /nologo /platform:x64 /warn:4 /warnaserror+ /codepage:65001 /main:GpuLab.UiShots /win32manifest:"$src\app.manifest" /out:"$exe" `
        /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Management.dll (Join-Path $src "*.cs") (Join-Path $dir "UiShots.cs")
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
    # All cases at the same time, each on its own copy of the data.
    $runs = foreach ($c in $Cases) {
        $s, $a = $c.Split(":"); $from, $to = $s.Split("-"); $more = if ($to) { " --rescale $to" } else { "" }; $o = Join-Path $Out "$s-$a"; New-Item -ItemType Directory -Force $o | Out-Null
        $root = Join-Path $tmp "$s-$a"; New-Item -ItemType Directory -Force $root | Out-Null; Copy-Item $data $root -Recurse
        $p = Start-Process $exe -ArgumentList ('"{0}" "{1}" --shot --dryscan --demopower --openpoints --uiscale {2} --uiscreen {3}{4}' -f $root, $o, $from, $a, $more) -NoNewWindow -PassThru -RedirectStandardOutput "$root.txt" -RedirectStandardError "$root.err"
        $null = $p.Handle   # without this, ExitCode stays empty
        [pscustomobject]@{ Case = $c; Proc = $p; Log = $root }
    }
    $failed = @(); $end = (Get-Date).AddSeconds(60)
    foreach ($r in $runs) {
        if (-not $r.Proc.WaitForExit([Math]::Max(1, [int]($end - (Get-Date)).TotalMilliseconds))) { $r.Proc.Kill(); $r.Proc.WaitForExit(); "  BAD $($r.Case) hung, stopped" }
        "$($r.Case.Replace(':', ' % on '))"; Get-Content "$($r.Log).txt" -Encoding Default; Get-Content "$($r.Log).err"
        if ($r.Proc.ExitCode -ne 0) { $failed += $r.Case }
    }
    if ($failed.Count) { throw "Does not fit: $($failed -join ', ')" }
    "ALL OK"
} finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
