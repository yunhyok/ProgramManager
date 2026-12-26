[CmdletBinding()]
param([string]$InnoCompiler = '', [switch]$Force)

# Builds sample installers and lets the desktop checks install them, read what they wrote and remove them.
# This changes the machine it runs on and needs administrator rights, so it is meant for CI runners. Run tools\build.ps1 first.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -and !$Force) {
    throw 'This check installs and removes sample programs. It runs on CI runners; use -Force only on a disposable test machine.'
}
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$InnoCompiler) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )
    $InnoCompiler = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (!$InnoCompiler -or !(Test-Path -LiteralPath $InnoCompiler -PathType Leaf)) {
    throw 'Install Inno Setup 6, or provide -InnoCompiler with the full ISCC.exe path.'
}
$checks = @(
    (Join-Path $repoRoot 'tests\ProgramManager.DesktopChecks\bin\Release\net8.0-windows\ProgramManager.DesktopChecks.exe'),
    (Join-Path $repoRoot 'tests\ProgramManager.DesktopChecks\bin\Release\net48\ProgramManager.DesktopChecks.exe')
)
foreach ($check in $checks) { if (!(Test-Path -LiteralPath $check -PathType Leaf)) { throw "Desktop checks are not built: $check" } }
# Any program file serves as the installed one because it is never started. One from the build output is used
# rather than a Windows tool: the 32-bit compiler would be redirected away from System32.
$payload = $checks[1]
$output = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts\detection-fixture'))
if ([IO.Path]::GetDirectoryName($output) -ne [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts'))) { throw "Unexpected output directory: $output" }
if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
New-Item -ItemType Directory -Path $output -Force | Out-Null
$script = Join-Path $repoRoot 'tests\ProgramManager.DesktopChecks\Fixtures\DetectionFixture.iss'

# Three ways of installing, each recorded by Windows in another place: for the current user (HKEY_CURRENT_USER), and for
# all users with administrator rights, which Inno Setup requires by default (HKEY_LOCAL_MACHINE, in the 32-bit view or,
# for a setup that installs in 64-bit mode, in the 64-bit view). The names and ids are the ones InstallDetectionChecks expects.
$variants = @(
    @{ Stem = 'DetectionSample';            Id = '6F0B8E0E-5D0B-4F62-9C61-6F1B5E7B2A11'; Defines = @() },
    @{ Stem = 'DetectionSample-AllUsers';   Id = '6F0B8E0E-5D0B-4F62-9C61-6F1B5E7B2A12'; Defines = @('/DAllUsers') },
    @{ Stem = 'DetectionSample-AllUsers64'; Id = '6F0B8E0E-5D0B-4F62-9C61-6F1B5E7B2A13'; Defines = @('/DAllUsers', '/DBits64') }
)
foreach ($variant in $variants) {
    $common = @('/Q', "/DAppGuid=$($variant.Id)", "/DOutputDir=$output", "/DPayload=$payload") + $variant.Defines
    # 2.0.0 is packaged with a version that was not raised (1.4.0), the compiler's default record title and no icon.
    & $InnoCompiler @common '/DAppVersion=1.4.0' "/DOutputName=$($variant.Stem)-Setup-2.0.0" $script
    if ($LASTEXITCODE -ne 0) { throw "Sample installer $($variant.Stem) 2.0.0 compilation failed." }
    # 2.1.0 spells out the localized "<name> version <version>" title and adds an icon and a second program file.
    & $InnoCompiler @common '/DAppVersion=2.1.0' "/DOutputName=$($variant.Stem)-Setup-2.1.0" '/DTitleWithWord' '/DWithIcon' '/DHelper' $script
    if ($LASTEXITCODE -ne 0) { throw "Sample installer $($variant.Stem) 2.1.0 compilation failed." }
}

$env:PROGRAM_MANAGER_REAL_INSTALL_CHECK = '1'
try {
    foreach ($check in $checks) {
        & $check --install-detection-check $output
        if ($LASTEXITCODE -ne 0) { throw "Install detection check failed: $check" }
    }
} finally {
    Remove-Item Env:\PROGRAM_MANAGER_REAL_INSTALL_CHECK -ErrorAction SilentlyContinue
}
Write-Host 'PASS install detection against real setup programs (.NET 8 and .NET Framework 4.8)'
