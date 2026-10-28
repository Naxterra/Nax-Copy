<#
  Builds a native Explorer extension with the Visual Studio C++ tools (x64, static CRT).
  Usage: pwsh tools/Build-ShellExt.ps1 -Name probe
  -Dev builds the development variant into bin\dev: it honours the HKCU values AppPath and DeleteHookTestProcess,
  which the installed DLL ignores. Register-Shell.ps1 registers that variant.
  -Version a.b.c.d gives the DLL a version resource. Windows Installer replaces a versioned file by its version; an
  unversioned DLL was only compared by its hash, so the release build always passes the version.
#>
param([string]$Name = 'probe', [string]$OutputName = 'NaxCopyProbe', [switch]$Dev, [ValidatePattern('^\d+\.\d+\.\d+\.\d+$')][string]$Version)
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$source = Join-Path $root "shellext\$Name"
$output = Join-Path $source ($Dev ? 'bin\dev' : 'bin')
New-Item -ItemType Directory -Force $output | Out-Null

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio C++ build tools not found.' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'

$cpp = (Get-ChildItem $source -Filter *.cpp | ForEach-Object { "`"$($_.FullName)`"" }) -join ' '
$def = (Get-ChildItem $source -Filter *.def | Select-Object -First 1).FullName
$libs = 'shlwapi.lib shell32.lib ole32.lib user32.lib advapi32.lib'

$resource = ''
$rcStep = ''
if ($Version) {
    $parts = $Version -replace '\.', ','
    $rc = Join-Path $output "$OutputName.rc"
    @"
#include <winver.h>
VS_VERSION_INFO VERSIONINFO
 FILEVERSION $parts
 PRODUCTVERSION $parts
 FILEOS VOS_NT_WINDOWS32
 FILETYPE VFT_DLL
BEGIN
 BLOCK "StringFileInfo"
 BEGIN
  BLOCK "040904b0"
  BEGIN
   VALUE "CompanyName", "Naxterra"
   VALUE "FileDescription", "Nax-Copy Explorer integration"
   VALUE "FileVersion", "$Version"
   VALUE "ProductName", "Nax-Copy"
   VALUE "ProductVersion", "$Version"
  END
 END
 BLOCK "VarFileInfo"
 BEGIN
  VALUE "Translation", 0x409, 1200
 END
END
"@ | Set-Content -Path $rc -Encoding ascii
    $res = Join-Path $output "$OutputName.res"
    $rcStep = "rc /nologo /fo `"$res`" `"$rc`" && "
    $resource = "`"$res`""
}

# /utf-8: the sources are UTF-8 without a byte order mark; without it the German texts were read in the ANSI code page.
$defines = '/DUNICODE /D_UNICODE' + ($Dev ? ' /DNAXCOPY_DEV' : '')
$cl = "cl /nologo /LD /O2 /MT /EHsc /W4 /WX /permissive- /std:c++20 /utf-8 $defines /Fo`"$output\\`" $cpp $resource " +
      "/link /DEF:`"$def`" $libs /OUT:`"$output\$OutputName.dll`" /IMPLIB:`"$output\$OutputName.lib`""

cmd /c "set `"PATH=$(Split-Path $vswhere);%PATH%`" && `"$vcvars`" >nul && $rcStep$cl"
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
Get-Item "$output\$OutputName.dll" | Select-Object FullName, Length, LastWriteTime
