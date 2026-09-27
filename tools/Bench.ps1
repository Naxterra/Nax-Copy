<#
  Small-file benchmark: nxcopy with different worker counts against robocopy /MT.
  Source: a folder of many small files (generate with -Generate). Each run copies into a fresh folder under -DestRoot and removes it afterwards.
  pwsh tools/Bench.ps1 -Source <dir> -DestRoot <dir> [-Threads 1,4,8,16,32] [-Robocopy 16]
#>
param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$DestRoot,
    [int[]]$Threads = @(1, 4, 8, 16, 32),
    [int[]]$Robocopy = @(16),
    [switch]$Generate,
    [int]$Files = 20000
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$cli = Join-Path $root 'src\NaxCopy.Cli\bin\Release\net11.0-windows10.0.26100.0\win-x64\nxcopy.exe'
if (-not (Test-Path $cli)) { dotnet build (Join-Path $root 'src\NaxCopy.Cli') -c Release | Out-Null }

if ($Generate -or -not (Test-Path $Source)) {
    $rng = [Random]::new(42)
    for ($i = 0; $i -lt $Files; $i++) {
        $dir = Join-Path $Source ("d{0:D4}" -f [long][Math]::Floor($i / 100))
        if ($i % 100 -eq 0) { [IO.Directory]::CreateDirectory($dir) | Out-Null }
        $buf = [byte[]]::new($rng.Next(1024, 32768)); $rng.NextBytes($buf)
        [IO.File]::WriteAllBytes((Join-Path $dir "f$i.bin"), $buf)
    }
}
$count = [Linq.Enumerable]::Count([IO.Directory]::EnumerateFiles($Source, '*', 'AllDirectories'))
"source: $count files -> $DestRoot"

function Measure-Run([string]$label, [scriptblock]$run) {
    $dst = Join-Path $DestRoot "bench-$label"
    if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    & $run $dst
    $sw.Stop()
    $copied = [Linq.Enumerable]::Count([IO.Directory]::EnumerateFiles($dst, '*', 'AllDirectories'))
    "{0,-12} {1,7:N1} s  {2,6:N0} files/s  (copied {3})" -f $label, $sw.Elapsed.TotalSeconds, ($count / $sw.Elapsed.TotalSeconds), $copied
    Remove-Item $dst -Recurse -Force
}

foreach ($t in $Threads) {
    Measure-Run "nxcopy-$t" { param($dst) & $cli copy $Source $dst --threads $t --quiet --conflict overwrite | Out-Null }.GetNewClosure()
}
foreach ($t in $Robocopy) {
    Measure-Run "robo-$t" { param($dst) robocopy $Source $dst /E /MT:$t /R:0 /W:0 /NFL /NDL /NJH /NJS /NP | Out-Null }.GetNewClosure()
}
