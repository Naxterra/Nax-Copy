<#
  Delete benchmark: Explorer's engine (SHFileOperation, permanent, no UI) against nxcopy delete with different worker
  counts. Each run deletes a fresh robocopy clone of a generated tree under -Root.
  The clone is made by a robocopy started through WMI, i.e. by an unrelated process: virus scanners (Bitdefender)
  let a program delete files its own process tree created without the per-file check they do on everything else,
  so a clone made by this script's own robocopy would measure the wrong thing.
  pwsh tools/Bench-Delete.ps1 -Root <empty folder> [-Files 10000] [-Threads 1,16] [-Runs explorer,nxcopy]
#>
param(
    [Parameter(Mandatory)][string]$Root,
    [int]$Files = 10000,
    [int]$PerFolder = 100,
    [int[]]$Threads = @(1, 16),
    [string[]]$Runs = @('explorer', 'nxcopy')
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$cli = Join-Path $repo 'src\NaxCopy.Cli\bin\Release\net11.0-windows10.0.26100.0\win-x64\nxcopy.exe'
if (-not (Test-Path $cli)) { dotnet build (Join-Path $repo 'src\NaxCopy.Cli') -c Release | Out-Null }

Add-Type @'
using System.Runtime.InteropServices;
public static class ShellDelete {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Op { public System.IntPtr hwnd; public uint func; public string from; public string to; public ushort flags; public int aborted; public System.IntPtr mappings; public string title; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref Op op);
    // FO_DELETE without FOF_ALLOWUNDO = permanent; FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI.
    public static int Run(string path) { var op = new Op { func = 3, from = path + "\0", flags = 0x0010 | 0x0004 | 0x0400 }; return SHFileOperationW(ref op); }
}
'@

$template = Join-Path $Root 'template'
if (-not (Test-Path $template)) {
    $rng = [Random]::new(42)
    for ($i = 0; $i -lt $Files; $i++) {
        $dir = Join-Path $template ("d{0:D3}\s{1:D4}" -f [long][Math]::Floor($i / $PerFolder / 20), [long][Math]::Floor($i / $PerFolder))
        if ($i % $PerFolder -eq 0) { [IO.Directory]::CreateDirectory($dir) | Out-Null }
        $buf = [byte[]]::new($rng.Next(1024, 32768)); $rng.NextBytes($buf)
        [IO.File]::WriteAllBytes((Join-Path $dir "f$i.py"), $buf)
    }
}
$items = [Linq.Enumerable]::Count([IO.Directory]::EnumerateFileSystemEntries($template, '*', 'AllDirectories')) + 1
"$items items (files and folders) per run, under $Root"

function Measure-Delete([string]$label, [scriptblock]$delete) {
    $target = Join-Path $Root "run-$label"
    $clone = Invoke-CimMethod Win32_Process -MethodName Create -Arguments @{ CommandLine = "robocopy.exe `"$template`" `"$target`" /E /MT:16 /R:0 /W:0 /NFL /NDL /NJH /NJS /NP" }
    while (Get-Process -Id $clone.ProcessId -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 200 }
    Start-Sleep -Seconds 3
    $sw = [Diagnostics.Stopwatch]::StartNew()
    & $delete $target
    $sw.Stop()
    "{0,-12} {1,7:N1} s  {2,6:N0} items/s  {3}" -f $label, $sw.Elapsed.TotalSeconds, ($items / $sw.Elapsed.TotalSeconds), $(if (Test-Path $target) { 'LEFT OVER' } else { 'gone' })
}

foreach ($run in $Runs) {
    if ($run -eq 'explorer') { Measure-Delete 'explorer' { param($t) [void][ShellDelete]::Run($t) } }
    if ($run -eq 'nxcopy') {
        foreach ($t in $Threads) { Measure-Delete "nxcopy-$t" { param($target) & $cli delete $target --threads $t --quiet | Out-Null }.GetNewClosure() }
    }
}
