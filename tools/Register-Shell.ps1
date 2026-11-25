<#
  Registers the development build of the Nax-Copy Explorer handler for the current user (HKCU). The installer registers the release build in HKLM.
  The DLL is copied to a timestamped file, because Explorer keeps a loaded DLL locked.
  -AppPath is what the handler starts when no Nax-Copy is listening. -Unregister removes everything again.
#>
param([string]$AppPath, [switch]$Unregister)
$ErrorActionPreference = 'Stop'

$clsid = '{71612210-29A3-46FA-A753-437108CA15B9}'
$hookClsid = '{5D2C8A3E-9B47-4E1F-A6D0-7C3B91E4F258}' # copy hook for permanent deletes, same DLL
$commandClsid = '{B6F0D3A1-7C2E-4F59-9A84-2E1D6C5B7F30}' # "Delete with Nax-Copy" context-menu verb, same DLL
$classes = 'HKCU:\Software\Classes'
$verb = "$classes\AllFilesystemObjects\shell\NaxCopy.Delete"
$emptyVerb = "$classes\CLSID\{645FF040-5081-101B-9F08-00AA002F954E}\shell\NaxCopy.Empty"
$emptyBinClsid = '{8A4E91C2-5D1B-47E8-9C63-1F28B74D90E5}' # "Empty Recycle Bin with Nax-Copy" context-menu verb, same DLL
$types = 'Directory', 'Drive', 'Folder'

foreach ($type in $types) { Remove-Item "$classes\$type\shellex\DragDropHandlers\NaxCopy" -ErrorAction SilentlyContinue }
Remove-Item "$classes\CLSID\$clsid" -Recurse -ErrorAction SilentlyContinue
Remove-Item "$classes\Directory\shellex\CopyHookHandlers\NaxCopy" -ErrorAction SilentlyContinue
Remove-Item "$classes\CLSID\$hookClsid" -Recurse -ErrorAction SilentlyContinue
Remove-Item $verb -Recurse -ErrorAction SilentlyContinue
Remove-Item "$classes\CLSID\$commandClsid" -Recurse -ErrorAction SilentlyContinue
Remove-Item $emptyVerb -Recurse -ErrorAction SilentlyContinue
Remove-Item "$classes\CLSID\$emptyBinClsid" -Recurse -ErrorAction SilentlyContinue
Remove-ItemProperty 'HKCU:\Software\NaxCopy' -Name AppPath -ErrorAction SilentlyContinue
if ($Unregister) { 'Nax-Copy Explorer handler unregistered (HKCU).'; return }
if (-not $AppPath -or -not (Test-Path $AppPath)) { throw "-AppPath must point to an existing executable." }

& (Join-Path $PSScriptRoot 'Build-ShellExt.ps1') -Name handler -OutputName NaxCopyShell -Dev | Out-Null # honours HKCU AppPath
$built = Join-Path (Split-Path $PSScriptRoot -Parent) 'shellext\handler\bin\dev\NaxCopyShell.dll'
$folder = Join-Path $env:LOCALAPPDATA 'NaxCopy\shell-dev'
New-Item -ItemType Directory -Force $folder | Out-Null
$dll = Join-Path $folder ("NaxCopyShell-{0:yyyyMMdd-HHmmss}.dll" -f (Get-Date))
Copy-Item $built $dll

New-Item "$classes\CLSID\$clsid" -Force -Value 'Nax-Copy Explorer integration' | Out-Null
(New-Item "$classes\CLSID\$clsid\InprocServer32" -Force -Value $dll).SetValue('ThreadingModel', 'Apartment')
foreach ($type in $types) { New-Item "$classes\$type\shellex\DragDropHandlers\NaxCopy" -Force -Value $clsid | Out-Null }
New-Item "$classes\CLSID\$hookClsid" -Force -Value 'Nax-Copy delete hook' | Out-Null
(New-Item "$classes\CLSID\$hookClsid\InprocServer32" -Force -Value $dll).SetValue('ThreadingModel', 'Apartment')
New-Item "$classes\Directory\shellex\CopyHookHandlers\NaxCopy" -Force -Value $hookClsid | Out-Null
New-Item "$classes\CLSID\$commandClsid" -Force -Value 'Nax-Copy delete command' | Out-Null
(New-Item "$classes\CLSID\$commandClsid\InprocServer32" -Force -Value $dll).SetValue('ThreadingModel', 'Apartment')
$verbKey = New-Item $verb -Force
$verbKey.SetValue('MUIVerb', 'Mit Nax-Copy löschen (dev)')
$verbKey.SetValue('MultiSelectModel', 'Player')
$verbKey.SetValue('Icon', "$((Resolve-Path $AppPath).Path),0")
(New-Item "$verb\command" -Force).SetValue('DelegateExecute', $commandClsid)
New-Item "$classes\CLSID\$emptyBinClsid" -Force -Value 'Nax-Copy empty Recycle Bin command' | Out-Null
(New-Item "$classes\CLSID\$emptyBinClsid\InprocServer32" -Force -Value $dll).SetValue('ThreadingModel', 'Apartment')
$emptyVerbKey = New-Item $emptyVerb -Force
$emptyVerbKey.SetValue('MUIVerb', 'Papierkorb mit Nax-Copy leeren (dev)')
$emptyVerbKey.SetValue('Icon', "$((Resolve-Path $AppPath).Path),0")
(New-Item "$emptyVerb\command" -Force).SetValue('DelegateExecute', $emptyBinClsid)
if (-not (Test-Path 'HKCU:\Software\NaxCopy')) { New-Item 'HKCU:\Software\NaxCopy' | Out-Null } # never -Force: it wipes the key
Set-ItemProperty 'HKCU:\Software\NaxCopy' -Name AppPath -Value (Resolve-Path $AppPath).Path
"Registered $dll -> $AppPath"
