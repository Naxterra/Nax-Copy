<#
  Builds a native Explorer extension with the Visual Studio C++ tools (x64, static CRT).
  Usage: pwsh tools/Build-ShellExt.ps1 -Name probe
#>
param([string]$Name = 'probe', [string]$OutputName = 'NaxCopyProbe')
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$source = Join-Path $root "shellext\$Name"
$output = Join-Path $source 'bin'
New-Item -ItemType Directory -Force $output | Out-Null

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio C++ build tools not found.' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'

$cpp = (Get-ChildItem $source -Filter *.cpp | ForEach-Object { "`"$($_.FullName)`"" }) -join ' '
$def = (Get-ChildItem $source -Filter *.def | Select-Object -First 1).FullName
$libs = 'shlwapi.lib shell32.lib ole32.lib user32.lib advapi32.lib'
$cl = "cl /nologo /LD /O2 /MT /EHsc /W4 /WX /permissive- /std:c++20 /DUNICODE /D_UNICODE /Fo`"$output\\`" $cpp " +
      "/link /DEF:`"$def`" $libs /OUT:`"$output\$OutputName.dll`" /IMPLIB:`"$output\$OutputName.lib`""

cmd /c "set `"PATH=$(Split-Path $vswhere);%PATH%`" && `"$vcvars`" >nul && $cl"
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
Get-Item "$output\$OutputName.dll" | Select-Object FullName, Length, LastWriteTime
