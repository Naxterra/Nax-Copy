<#
  Turns the per-language MSIs into one: the base (English) MSI gets each other language as an embedded language
  transform, a substorage named after the decimal LCID, and lists all LCIDs in the Summary Information "Template".
  Windows Installer then applies the matching transform by itself, so German Windows shows the German setup UI.
  (Undocumented but long-standing Windows Installer behaviour; see installsite.org "Multi-Language MSI Packages
  without Setup.exe Launcher". WiX has no built-in support: wixtoolset/issues#7544.)
  All MSIs must come from the same build with the same ProductCode, or the transform would change it.

  pwsh tools/Merge-LanguageMsi.ps1 -Base en-US.msi -Languages @{ 1031 = 'de-DE.msi' } -Output NaxCopy-Setup-x64.msi
#>
param(
    [Parameter(Mandatory)][string]$Base,
    [Parameter(Mandatory)][hashtable]$Languages,
    [Parameter(Mandatory)][string]$Output,
    [int]$BaseLanguage = 1033,
    [string]$Platform = 'x64'
)
$ErrorActionPreference = 'Stop'

function Release($object) {
    if ($null -ne $object) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($object) }
}

$installer = New-Object -ComObject WindowsInstaller.Installer
$Base = (Resolve-Path $Base).Path
$Output = [IO.Path]::GetFullPath($Output)
$work = Join-Path ([IO.Path]::GetTempPath()) ("naxcopy-msi-" + [guid]::NewGuid())
New-Item -ItemType Directory $work | Out-Null

try {
    # 1. One transform per language, generated against the untouched base.
    $transforms = @{}
    $baseDb = $installer.OpenDatabase($Base, 0)
    foreach ($lcid in $Languages.Keys) {
        $transform = Join-Path $work "$lcid.mst"
        $languageDb = $installer.OpenDatabase((Resolve-Path $Languages[$lcid]).Path, 0)
        if (-not $languageDb.GenerateTransform($baseDb, $transform)) { throw "The $lcid MSI does not differ from the base." }
        # Suppress nothing, validate nothing: a language transform belongs to exactly this package.
        $languageDb.CreateTransformSummaryInfo($baseDb, $transform, 0, 0)
        Release $languageDb
        $transforms[$lcid] = $transform
    }
    Release $baseDb

    # 2. Copy the base, embed the transforms and declare the languages, in one transaction.
    Copy-Item $Base $Output -Force
    $outputDb = $installer.OpenDatabase($Output, 1) # msiOpenDatabaseModeTransact
    $view = $outputDb.OpenView('SELECT `Name`, `Data` FROM `_Storages`')
    $view.Execute()
    foreach ($lcid in $transforms.Keys) {
        $record = $installer.CreateRecord(2)
        $record.StringData(1) = "$lcid"
        $record.SetStream(2, $transforms[$lcid])
        $view.Modify(3, $record) # msiViewModifyAssign
        Release $record
    }
    $view.Close()
    Release $view
    $summary = $outputDb.SummaryInformation(20)
    $summary.Property(7) = "$Platform;" + ((@($BaseLanguage) + @($transforms.Keys | Sort-Object)) -join ',') # Template
    $summary.Persist()
    Release $summary
    $outputDb.Commit()
    Release $outputDb

    $check = $installer.OpenDatabase($Output, 0)
    $checkSummary = $check.SummaryInformation(0)
    "Languages (Template): " + $checkSummary.Property(7)
    Release $checkSummary
    Release $check
} finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
