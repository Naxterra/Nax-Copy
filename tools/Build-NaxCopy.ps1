#requires -Version 7.4
<#
.SYNOPSIS
    Tests, publishes (self-contained win-x64), builds the Explorer DLL and packages Nax-Copy into an English and a German MSI.
.DESCRIPTION
    Outputs:
      artifacts\win-x64\                                  Nax-Copy.exe, nxcopy.exe (CLI), NaxCopyShell.dll, runtime
      artifacts\installer\NaxCopy-Setup-x64.msi          the installer; setup UI in English, or German on German Windows
    Needs the .NET 11 SDK and Visual Studio Build Tools with the C++ workload (for the Explorer DLL).
#>
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version = '0.1.18',
    [switch]$SkipTests,
    # A folder on another fixed NTFS drive for the cross-drive tests. Without it, the first such drive is used, and the
    # build fails when there is none: a release must not skip the moves between drives.
    [string]$SecondVolume,
    [switch]$AllowDirty
)

$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
$appProject = Join-Path $workspaceRoot 'src\NaxCopy\NaxCopy.csproj'
$cliProject = Join-Path $workspaceRoot 'src\NaxCopy.Cli\NaxCopy.Cli.csproj'
$testsProject = Join-Path $workspaceRoot 'tests\NaxCopy.Core.SmokeTests\NaxCopy.Core.SmokeTests.csproj'
$installerProject = Join-Path $workspaceRoot 'installer\NaxCopy\NaxCopy.Installer.wixproj'
$artifacts = Join-Path $workspaceRoot 'artifacts'
$publishDirectory = Join-Path $artifacts 'win-x64'
$installerDirectory = Join-Path $artifacts 'installer'

function Reset-Directory([string]$Path) {
    $resolvedWorkspace = [IO.Path]::GetFullPath($workspaceRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $resolved = [IO.Path]::GetFullPath($Path)
    if (-not $resolved.StartsWith($resolvedWorkspace + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a directory outside the workspace: $resolved"
    }
    if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}

Push-Location $workspaceRoot
try {
    if (-not $SkipTests) {
        $tempDrive = [IO.Path]::GetPathRoot([IO.Path]::GetTempPath())
        if (-not $SecondVolume) {
            $SecondVolume = [IO.DriveInfo]::GetDrives() |
                Where-Object { $_.DriveType -eq 'Fixed' -and $_.IsReady -and $_.DriveFormat -eq 'NTFS' -and $_.AvailableFreeSpace -gt 2GB -and $_.Name -ne $tempDrive } |
                Select-Object -First 1 -ExpandProperty Name
            if (-not $SecondVolume) { throw 'The cross-drive tests need a second fixed NTFS drive with 2 GB free; pass -SecondVolume <folder>.' }
        }
        if ([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($SecondVolume)) -eq $tempDrive) {
            throw '-SecondVolume must be on another drive than the temporary folder.'
        }
        & dotnet run --project $testsProject -c Release -- --second-volume $SecondVolume
        if ($LASTEXITCODE -ne 0) { throw 'Smoke tests failed.' }
    }

    # The file version gets a fourth part, the number of commits: Windows Installer keeps a file of the same version,
    # so a rebuilt package of the same release left the old binaries in place (review 2026-10-28).
    # Only a committed state gets a release version: two builds of one commit with different uncommitted changes would
    # share the number. -AllowDirty is for local experiments only.
    $commitCount = git -C $workspaceRoot rev-list --count HEAD 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $commitCount) { throw 'git could not count the commits; the build needs them for the file version.' }
    if (-not $AllowDirty -and (git -C $workspaceRoot status --porcelain)) { throw 'The working tree has uncommitted changes. Commit first, or pass -AllowDirty.' }
    $commits = [int]$commitCount
    $fileVersion = "$Version.$commits"

    Reset-Directory $publishDirectory
    & dotnet publish $appProject -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:Version=$Version -p:FileVersion=$fileVersion -o $publishDirectory
    if ($LASTEXITCODE -ne 0) { throw 'App publish failed.' }
    # The CLI shares the app's self-contained runtime in the same folder.
    & dotnet publish $cliProject -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:Version=$Version -p:FileVersion=$fileVersion -o $publishDirectory
    if ($LASTEXITCODE -ne 0) { throw 'CLI publish failed.' }

    & (Join-Path $PSScriptRoot 'Build-ShellExt.ps1') -Name handler -OutputName NaxCopyShell -Version $fileVersion | Out-Null
    Copy-Item (Join-Path $workspaceRoot 'shellext\handler\bin\NaxCopyShell.dll') $publishDirectory
    # The license and the third-party notices travel with every package: the MSI harvests this folder and the portable zip is made from it.
    foreach ($legal in 'LICENSE', 'THIRD-PARTY-NOTICES.txt') {
        $legalSource = Join-Path $workspaceRoot $legal
        if (-not (Test-Path -LiteralPath $legalSource)) { throw "$legal is missing in the repository root." }
        Copy-Item -LiteralPath $legalSource -Destination $publishDirectory
    }
    foreach ($required in 'Nax-Copy.exe', 'nxcopy.exe', 'NaxCopyShell.dll', 'LICENSE', 'THIRD-PARTY-NOTICES.txt') {
        if (-not (Test-Path (Join-Path $publishDirectory $required))) { throw "$required missing in $publishDirectory" }
    }
    # Guard against the CLI publish overwriting the app (case-insensitive names): Nax-Copy.exe must be the WinUI app.
    $appHost = (Get-Item (Join-Path $publishDirectory 'Nax-Copy.exe')).VersionInfo
    if ($appHost.OriginalFilename -ne 'Nax-Copy.dll') { throw "Nax-Copy.exe in $publishDirectory is not the app ($($appHost.OriginalFilename))." }

    Reset-Directory $installerDirectory
    $productCode = [guid]::NewGuid().ToString('B').ToUpperInvariant()
    & dotnet build $installerProject -c Release -p:NaxCopyVersion=$Version -p:NaxCopyProductCode=$productCode
    if ($LASTEXITCODE -ne 0) { throw 'MSI build failed.' }

    $english = Join-Path $installerDirectory 'en-US\NaxCopy-Setup-x64.msi'
    $german = Join-Path $installerDirectory 'de-DE\NaxCopy-Setup-x64.msi'
    if (-not (Test-Path $english) -or -not (Test-Path $german)) { throw "English and German MSIs were not both built under $installerDirectory." }

    # One MSI: English base with the German UI embedded as a language transform (applied automatically on German Windows).
    $single = Join-Path $installerDirectory 'NaxCopy-Setup-x64.msi'
    & (Join-Path $PSScriptRoot 'Merge-LanguageMsi.ps1') -Base $english -Languages @{ 1031 = $german } -Output $single
    Remove-Item (Join-Path $installerDirectory 'en-US'), (Join-Path $installerDirectory 'de-DE') -Recurse -Force
    Write-Host "Installer: $single"
} finally {
    Pop-Location
}
