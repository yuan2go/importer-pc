#requires -Version 7.0
param([Parameter(Mandatory)][string]$Media, [Parameter(Mandatory)][string]$Output, [string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
if (-not $IsWindows) { throw 'This fixture uses the actual Windows WPF/DPAPI binaries; run on Windows. It does not provision runtime policy or operate equipment.' }
$repository = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'verification-evidence.ps1')
$medium = Open-FrozenWindowsMedium $Media $Output $repository
$Media = $medium.Root
$Output = $medium.Output
$FixtureCommit = $medium.SourceCommit
$references = @(Get-FrozenRuntimeReferences $medium @('Ipc.*.dll','Microsoft.Data.Sqlite*.dll','SQLitePCLRaw*.dll') @(
    'Ipc.Assembly.dll','Ipc.Platform.dll','Ipc.Application.ParcelFlow.dll','Ipc.Application.Sportmaster.dll',
    'Microsoft.Data.Sqlite.dll','SQLitePCLRaw.core.dll','SQLitePCLRaw.provider.e_sqlite3.dll','SQLitePCLRaw.batteries_v2.dll'))
$nativeSqlite = [Security.SecurityElement]::Escape((Get-FrozenFile $medium 'desktop/e_sqlite3.dll'))
$config = Get-FrozenFile $medium 'desktop/config/business.json'
New-Item -ItemType Directory -Path $Output | Out-Null
foreach ($fixture in @('CommercialProductization.cs','OperatorAdministration.cs','CurrentConfigurationFixture.cs',
    'NonCurrentStorageFixture.cs','CurrentParameterAuthorityChecks.cs','IndustrialLifecycle.cs','IndustrialRollback.cs',
    'SmRoundFixture.cs','CameraRoundHarness.cs')) {
    Export-FrozenFixture $repository $FixtureCommit "tests/Ipc.Application.Verification/$fixture" (Join-Path $Output $fixture)
}
Export-FrozenFixture $repository $FixtureCommit 'tests/FrozenMedia/DeploymentBatchVerification.cs' (Join-Path $Output 'DeploymentBatchVerification.cs')
Export-FrozenFixture $repository $FixtureCommit 'global.json' (Join-Path $Output 'global.json')
$entry = @'
using Ipc.Platform;
using Ipc.Assembly;
using Ipc.Application.ParcelFlow;
var media = Path.GetFullPath(args[0]); var root = Path.GetFullPath(args[1]); var evidence = Path.GetFullPath(args[2]);
var inventory = DeploymentMedia.Inspect(media, "sportmaster");
Directory.CreateDirectory(evidence);
InstallationResourceBoundary.LeaseRootsForVerification = () => [Path.Combine(evidence, "device-leases")];
WindowsStoragePaths.UserRootForVerification = () => Path.Combine(evidence, "synthetic-windows-user");
await OperatorAdministration.Run(root, Path.Combine(evidence, "operator-admin"));
await CommercialProductization.Run(root, evidence);
var lifecycleEvidence = Path.Combine(evidence, "lifecycle-maintenance"); Directory.CreateDirectory(lifecycleEvidence);
IndustrialLifecycle.Run(lifecycleEvidence);
IndustrialRollback.Run(lifecycleEvidence);
if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
var batchConfiguration = Path.Combine(evidence, "batch-synthetic-config"); Directory.CreateDirectory(batchConfiguration);
File.Copy(Path.Combine(root, "tests", "Ipc.Application.Verification", "sportmaster.synthetic.json"), Path.Combine(batchConfiguration, "business.json"));
var request = ParcelStartupServices.Review(inventory, identity.User!.Value, Path.Combine(evidence, "batch-new-data"), batchConfiguration, null, [], false)
    with { Shortcuts = new(false, false) };
var planFile = Path.Combine(evidence, "deployment-plan.json"); File.WriteAllText(planFile, Wire.Encode(DeploymentBatch.Freeze(request)));
var receipt = Path.Combine(evidence, "preflight.json");
if (!DeploymentBatch.Handle(["--deployment-plan", planFile, "--receipt", receipt, "--preflight"]) || Environment.ExitCode != 0) throw new Exception("Frozen media batch preflight failed");
var receiptHash = Wire.FileHash(receipt);
_ = DeploymentBatch.Handle(["--deployment-plan", planFile, "--receipt", receipt, "--preflight"]);
if (Environment.ExitCode == 0 || Wire.FileHash(receipt) != receiptHash) throw new Exception("Batch overwrote original receipt");
Environment.ExitCode = 0;
DeploymentBatchVerification.Run(inventory, Path.Combine(evidence, "batch-regressions"), batchConfiguration);
Console.WriteLine("PASS frozen native batch preflight and duplicate receipt refusal; no installation/device startup");
'@
[IO.File]::WriteAllText((Join-Path $Output 'Program.cs'), $entry)
$xmlReferences = ($references | ForEach-Object {
    '<Reference Include="' + [Security.SecurityElement]::Escape($_.BaseName) + '"><HintPath>' +
    [Security.SecurityElement]::Escape($_.FullName) + '</HintPath><Private>true</Private></Reference>'
}) -join "`n"
$project = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><AssemblyName>Ipc.Application.Verification</AssemblyName><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup><ItemGroup><Using Include="System.IO"/>' + $xmlReferences + '<Content Include="' + $nativeSqlite + '" Link="e_sqlite3.dll" CopyToOutputDirectory="Always"/></ItemGroup></Project>'
[IO.File]::WriteAllText((Join-Path $Output 'MediaVerification.csproj'), $project)
$fixtureWorkspace = Join-Path $Output 'workspace'
New-Item -ItemType Directory -Path (Join-Path $fixtureWorkspace 'config/sportmaster') | Out-Null
Copy-Item -LiteralPath $config -Destination (Join-Path $fixtureWorkspace 'config/sportmaster/business.json')
$syntheticFixtureRoot = Join-Path $fixtureWorkspace 'tests/Ipc.Application.Verification'
New-Item -ItemType Directory -Path $syntheticFixtureRoot -Force | Out-Null
Export-FrozenFixture $repository $FixtureCommit 'tests/Ipc.Application.Verification/sportmaster.synthetic.json' (Join-Path $syntheticFixtureRoot 'sportmaster.synthetic.json')

& $Dotnet run --project (Join-Path $Output 'MediaVerification.csproj') -- $Media $fixtureWorkspace (Join-Path $Output 'synthetic-data') *> (Join-Path $Output 'RUN.log')
$result = $LASTEXITCODE
Assert-FrozenWindowsMedium $medium
$passes = @(Select-String -LiteralPath (Join-Path $Output 'RUN.log') -Pattern '^PASS ').Count
$binaries = @($references | ForEach-Object { [ordered]@{File=$_.Name;Sha256=(Get-FileHash -LiteralPath $_.FullName).Hash} })
[ordered]@{Status=if ($result -eq 0 -and $passes -gt 0) {'PASS'} else {'FAIL'};SourceCommit=$FixtureCommit;FixtureCommit=$FixtureCommit;MediumInventorySha256=$medium.Hash;UnchangedMedium=$true;Passed=$passes;Binaries=$binaries;Scope='SYNTHETIC_APPLICATION_CORE_REAL_PUBLISHED_DLLS';WindowsInstallation='NOT_RUN';Equipment='BLOCKED';ExitCode=$result} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Output 'RESULT.json') -Encoding utf8NoBOM
if ($result -ne 0 -or $passes -eq 0) { throw 'Frozen-medium verification failed; retained RUN.log and original evidence' }
