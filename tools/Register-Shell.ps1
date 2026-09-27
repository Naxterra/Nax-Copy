<#
  Registers the Nax-Copy Explorer handler for the current user (HKCU) — for development; the installer registers it in HKLM.
  The DLL is copied to a timestamped file, because Explorer keeps a loaded DLL locked.
  -AppPath is what the handler starts when no Nax-Copy is listening. -Unregister removes everything again.
#>
param([string]$AppPath, [switch]$Unregister)
$ErrorActionPreference = 'Stop'

$clsid = '{71612210-29A3-46FA-A753-437108CA15B9}'
$classes = 'HKCU:\Software\Classes'
$types = 'Directory', 'Drive', 'Folder'

foreach ($type in $types) { Remove-Item "$classes\$type\shellex\DragDropHandlers\NaxCopy" -ErrorAction SilentlyContinue }
Remove-Item "$classes\CLSID\$clsid" -Recurse -ErrorAction SilentlyContinue
Remove-ItemProperty 'HKCU:\Software\NaxCopy' -Name AppPath -ErrorAction SilentlyContinue
if ($Unregister) { 'Nax-Copy Explorer handler unregistered (HKCU).'; return }
if (-not $AppPath -or -not (Test-Path $AppPath)) { throw "-AppPath must point to an existing executable." }

$built = Join-Path (Split-Path $PSScriptRoot -Parent) 'shellext\handler\bin\NaxCopyShell.dll'
$folder = Join-Path $env:LOCALAPPDATA 'NaxCopy\shell-dev'
New-Item -ItemType Directory -Force $folder | Out-Null
$dll = Join-Path $folder ("NaxCopyShell-{0:yyyyMMdd-HHmmss}.dll" -f (Get-Date))
Copy-Item $built $dll

New-Item "$classes\CLSID\$clsid" -Force -Value 'Nax-Copy Explorer integration' | Out-Null
(New-Item "$classes\CLSID\$clsid\InprocServer32" -Force -Value $dll).SetValue('ThreadingModel', 'Apartment')
foreach ($type in $types) { New-Item "$classes\$type\shellex\DragDropHandlers\NaxCopy" -Force -Value $clsid | Out-Null }
New-Item 'HKCU:\Software\NaxCopy' -Force | Out-Null
Set-ItemProperty 'HKCU:\Software\NaxCopy' -Name AppPath -Value (Resolve-Path $AppPath).Path
"Registered $dll -> $AppPath"
