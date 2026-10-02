<#
  Registers the logging probe as an Explorer drag-and-drop handler for the current user only (HKCU).
  The DLL is copied to a new timestamped file each time, because Explorer keeps a loaded DLL locked.
  -Takeover makes the probe put its own item as the default (test folders only: the probe copies nothing).
  -Unregister removes every key again.
#>
param([switch]$Unregister, [switch]$Takeover)
$ErrorActionPreference = 'Stop'

$clsid = '{4BC56FA8-DB39-49AD-B4C6-5139135D4CEB}'
$classes = 'HKCU:\Software\Classes'
$targets = 'Directory', 'Drive', 'Folder'

foreach ($type in $targets) {
    Remove-Item "$classes\$type\shellex\DragDropHandlers\NaxCopyProbe" -ErrorAction SilentlyContinue
}
Remove-Item "$classes\CLSID\$clsid" -Recurse -ErrorAction SilentlyContinue
Remove-ItemProperty 'HKCU:\Software\NaxCopy' -Name ProbeTakeover -ErrorAction SilentlyContinue
if ($Unregister) { 'Probe unregistered.'; return }

$built = Join-Path (Split-Path $PSScriptRoot -Parent) 'shellext\probe\bin\NaxCopyProbe.dll'
$folder = Join-Path $env:LOCALAPPDATA 'NaxCopy\probe'
New-Item -ItemType Directory -Force $folder | Out-Null
$dll = Join-Path $folder ("NaxCopyProbe-{0:yyyyMMdd-HHmmss}.dll" -f (Get-Date))
Copy-Item $built $dll

New-Item "$classes\CLSID\$clsid" -Force -Value 'Nax-Copy probe' | Out-Null
$server = New-Item "$classes\CLSID\$clsid\InprocServer32" -Force -Value $dll
$server.SetValue('ThreadingModel', 'Apartment')
foreach ($type in $targets) {
    New-Item "$classes\$type\shellex\DragDropHandlers\NaxCopyProbe" -Force -Value $clsid | Out-Null
}
if (-not (Test-Path 'HKCU:\Software\NaxCopy')) { New-Item 'HKCU:\Software\NaxCopy' | Out-Null } # never -Force: it wipes the key
Set-ItemProperty 'HKCU:\Software\NaxCopy' -Name ProbeTakeover -Value ([int][bool]$Takeover) -Type DWord
"Probe registered: $dll (takeover=$([bool]$Takeover))"
