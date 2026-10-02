<#
  Registers the logging copy-hook probe for the current user only (HKCU). It answers IDYES to everything except
  deletes of folders named naxhookprobe* (HookProbeAnswer: 6 yes, 7 no, 2 cancel). -Unregister removes it again.
#>
param([switch]$Unregister, [int]$Answer = 6, [int]$ChildAnswer = 6, [int]$BinAnswer = 6)
$ErrorActionPreference = 'Stop'

$clsid = '{7E1C5D2A-3B9F-4C61-9A7E-2F4D8B6C1E53}'
$classes = 'HKCU:\Software\Classes'
Remove-Item "$classes\Directory\shellex\CopyHookHandlers\NaxCopyHookProbe" -ErrorAction SilentlyContinue
Remove-Item "$classes\CLSID\$clsid" -Recurse -ErrorAction SilentlyContinue
Remove-ItemProperty 'HKCU:\Software\NaxCopy' -Name HookProbeAnswer, HookProbeChildAnswer, HookProbeBinAnswer -ErrorAction SilentlyContinue
if ($Unregister) { 'Hook probe unregistered.'; return }

$built = Join-Path (Split-Path $PSScriptRoot -Parent) 'shellext\hookprobe\bin\NaxCopyHookProbe.dll'
$folder = Join-Path $env:LOCALAPPDATA 'NaxCopy\probe'
New-Item -ItemType Directory -Force $folder | Out-Null
$dll = Join-Path $folder ("NaxCopyHookProbe-{0:yyyyMMdd-HHmmss}.dll" -f (Get-Date))
Copy-Item $built $dll

New-Item "$classes\CLSID\$clsid" -Force -Value 'Nax-Copy hook probe' | Out-Null
$server = New-Item "$classes\CLSID\$clsid\InprocServer32" -Force -Value $dll
$server.SetValue('ThreadingModel', 'Apartment')
New-Item "$classes\Directory\shellex\CopyHookHandlers\NaxCopyHookProbe" -Force -Value $clsid | Out-Null
if (-not (Test-Path 'HKCU:\Software\NaxCopy')) { New-Item 'HKCU:\Software\NaxCopy' | Out-Null } # never -Force: it wipes the key
Set-ItemProperty 'HKCU:\Software\NaxCopy' -Name HookProbeAnswer -Value $Answer -Type DWord
Set-ItemProperty 'HKCU:\Software\NaxCopy' -Name HookProbeChildAnswer -Value $ChildAnswer -Type DWord
Set-ItemProperty 'HKCU:\Software\NaxCopy' -Name HookProbeBinAnswer -Value $BinAnswer -Type DWord
"Hook probe registered: $dll (answer=$Answer for naxhookprobe* deletes)"
