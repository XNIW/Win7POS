#Requires -RunAsAdministrator
#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$VerifiedDirectory,
    [Parameter(Mandatory)][string]$PreviousDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'This installer test requires a disposable GitHub-hosted Windows runner.'
}
$receipt = Get-Content -Raw (Join-Path $VerifiedDirectory 'download-verification.json') | ConvertFrom-Json
if ($receipt.status -cne 'PASS' -or $receipt.commitSha -cne $env:QA_SOURCE_SHA) { throw 'Invalid release receipt.' }
$pack = Join-Path $VerifiedDirectory "Win7POS-$($receipt.buildVersion)-ReleasePack-x86"
$setup = Join-Path $pack "Win7POS-$($receipt.buildVersion)-Setup.exe"
$candidateFiles = Join-Path $pack 'Win7POS'
$priorSetup = Join-Path $PreviousDirectory 'installer/output/Win7POS-1.0.0-dev.c4015dd1d7de-Setup.exe'
$priorFiles = Join-Path $PreviousDirectory 'dist/Win7POS'
$installation = Join-Path ${env:ProgramFiles(x86)} 'Win7POS'
$data = Join-Path $env:ProgramData 'Win7POS'
$registration = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{2C3D8A34-5312-4A1C-90C5-6A6F2D4A9873}_is1'
foreach ($path in $data,$installation,$registration) {
    if (Test-Path -LiteralPath $path) { throw "Expected an unused test machine at $path" }
}
function Digest([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Run-Setup([string]$File, [string]$Stage) {
    $log = Join-Path $env:RUNNER_TEMP "$Stage.log"
    $process = Start-Process -FilePath $File -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`"$log`"" -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "$Stage exited with $($process.ExitCode)" }
}
function Check-Installation([string]$Payload,[string]$Version) {
    if ((Get-ItemPropertyValue -LiteralPath $registration -Name DisplayVersion) -cne $Version) { throw 'Wrong registered version.' }
    $files = @(Get-ChildItem -LiteralPath $Payload -File -Recurse)
    if ($files.Count -eq 0) { throw 'Missing reference payload.' }
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath((Resolve-Path $Payload).Path,$file.FullName)
        if ((Digest (Join-Path $installation $relative)) -cne (Digest $file.FullName)) { throw "Installed file mismatch: $relative" }
    }
    Write-Output "Checked $($files.Count) installed files for $Version"
}
function Remove-TestInstallation([string]$Stage) {
    Run-Setup (Join-Path $installation 'unins000.exe') $Stage
    if ((Test-Path -LiteralPath $installation) -or (Test-Path -LiteralPath $registration)) { throw 'Product files or registration remain.' }
}
if ((Digest $setup) -cne $receipt.setupSha256) { throw 'Installer digest mismatch.' }
Run-Setup $setup clean-install
Check-Installation $candidateFiles $receipt.buildVersion
$startup = & (Join-Path $PSScriptRoot 'Measure-HostedFirstLogin.ps1') -Executable (Join-Path $installation 'Win7POS.Wpf.exe')
Remove-TestInstallation clean-uninstall
Run-Setup $priorSetup baseline-install
Check-Installation $priorFiles '1.0.0-dev.c4015dd1d7de'
New-Item -ItemType Directory -Path $data -Force | Out-Null
$db = Join-Path $data 'pos.db'
$settings = Join-Path $data 'settings.json'
if ((Test-Path -LiteralPath $db) -or (Test-Path -LiteralPath $settings)) { throw 'Unexpected test data already present.' }
@'
import sqlite3, sys
with sqlite3.connect(sys.argv[1]) as db:
    db.execute("create table installer_qa(id integer primary key, total_clp integer not null)")
    db.execute("insert into installer_qa values(1,12345)")
'@ | python - $db
if ($LASTEXITCODE) { throw 'Failed to seed the synthetic SQLite database.' }
Set-Content -LiteralPath $settings -Value '{"shop":"QA","currency":"CLP"}'
$dbHash = Digest $db
$settingsHash = Digest $settings
function Check-OperatorData {
    if ((Digest $db) -cne $dbHash -or (Digest $settings) -cne $settingsHash) { throw 'Operator data changed.' }
    @'
import sqlite3, sys
with sqlite3.connect(sys.argv[1]) as db:
    assert db.execute("pragma integrity_check").fetchall() == [("ok",)]
    assert db.execute("select * from installer_qa").fetchall() == [(1,12345)]
'@ | python - $db
    if ($LASTEXITCODE) { throw 'SQLite integrity or retained row mismatch.' }
}
Run-Setup $setup upgrade
Check-Installation $candidateFiles $receipt.buildVersion
Check-OperatorData
Remove-TestInstallation upgrade-uninstall
Check-OperatorData
$result = [ordered]@{
    status='PASS'; os=[Environment]::OSVersion.VersionString; image=$env:ImageVersion
    commit=$receipt.commitSha; releaseRun=$receipt.runId; version=$receipt.buildVersion; setupSha256=$receipt.setupSha256
    previousSource='c4015dd1d7deac74c38bcb4532532ea511ba1880'; previousRebuiltSetupSha256=Digest $priorSetup
    cleanInstall='PASS'; upgrade='PASS'; uninstall='PASS'; sqliteAndSettingsPreserved='PASS'
    installedOfflineStartup=$startup
}
$json = $result | ConvertTo-Json
Write-Output $json
@('### Installer lifecycle','```json',$json,'```') | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
