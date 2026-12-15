#requires -Version 7.0
param([Parameter(Mandatory)][string]$Media,[Parameter(Mandatory)][string]$Output,[string]$Dotnet='dotnet')
$ErrorActionPreference='Stop'
if(-not $IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') { throw 'Only the disposable hosted Windows CI runner may perform this real installation fixture' }
. (Join-Path $PSScriptRoot 'verification-evidence.ps1')
$repo = Split-Path $PSScriptRoot -Parent
$medium = Open-FrozenWindowsMedium $Media $Output $repo
$Media = $medium.Root
$Output = $medium.Output
if (-not $Output.StartsWith('D:\', [StringComparison]::OrdinalIgnoreCase)) { throw 'A new D evidence directory is required' }
$references = @(Get-FrozenRuntimeReferences $medium @('Ipc.*.dll','Microsoft.Extensions.*.dll','Microsoft.Data.Sqlite*.dll','SQLitePCLRaw*.dll') @(
    'Ipc.Assembly.dll','Ipc.Platform.dll','Ipc.Application.Contracts.dll','Microsoft.Data.Sqlite.dll',
    'SQLitePCLRaw.core.dll','SQLitePCLRaw.provider.e_sqlite3.dll','SQLitePCLRaw.batteries_v2.dll'))
$native = [Security.SecurityElement]::Escape((Get-FrozenFile $medium 'desktop/e_sqlite3.dll'))
New-Item -ItemType Directory -Path $Output | Out-Null
foreach ($entry in @(@('tests/Ipc.Application.Verification/MaintenanceHelperWindows.cs','MaintenanceHelperWindows.cs'),
    @('tests/Ipc.Application.Verification/sportmaster.synthetic.json','synthetic.json'),@('global.json','global.json'))) {
    Export-FrozenFixture $repo $medium.SourceCommit $entry[0] (Join-Path $Output $entry[1])
}
[IO.File]::WriteAllText((Join-Path $Output 'Program.cs'),'if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(); await MaintenanceHelperWindows.Run(args[0],args[1],args[2]);')
$xml=($references|Sort-Object FullName -Unique|ForEach-Object{'<Reference Include="'+$_.BaseName+'"><HintPath>'+[Security.SecurityElement]::Escape($_.FullName)+'</HintPath><Private>true</Private></Reference>'}) -join "`n"
$project='<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><DefineConstants>FROZEN_MAINTENANCE_BOUNDARY</DefineConstants><AssemblyName>Ipc.Application.Verification</AssemblyName><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup><ItemGroup>'+$xml+'<Content Include="'+$native+'" Link="e_sqlite3.dll" CopyToOutputDirectory="Always"/></ItemGroup></Project>'
[IO.File]::WriteAllText((Join-Path $Output 'MaintenanceBoundary.csproj'),$project)
& $Dotnet run --project (Join-Path $Output 'MaintenanceBoundary.csproj') -- $Media (Join-Path $Output 'synthetic') (Join-Path $Output 'synthetic.json') *> (Join-Path $Output 'RUN.log')
$result = $LASTEXITCODE
Assert-FrozenWindowsMedium $medium
$log = Join-Path $Output 'RUN.log'
$assertions = @(Select-String -LiteralPath $log -Pattern '^PASS PROTECTED HELPER (H[0-9]{2}) ' | ForEach-Object { $_.Matches[0].Groups[1].Value })
$completed = @(Select-String -LiteralPath $log -Pattern '^COMPLETE PROTECTED HELPER$').Count
$removal = Join-Path $Output 'synthetic/REMOVAL-RECEIPT.json'
$passed = $result -eq 0 -and ($assertions -join ',') -ceq 'H01,H02,H03,H04,H05' -and $completed -eq 1 -and (Test-Path -LiteralPath $removal -PathType Leaf)
[ordered]@{
    Status=if ($passed) {'PASS'} else {'FAIL'}
    SourceCommit=$medium.SourceCommit
    FixtureCommit=$medium.SourceCommit
    MediumInventorySha256=$medium.Hash
    UnchangedMedium=$true
    Passed=$assertions.Count
    Assertions=$assertions
    Completed=$completed
    RunLogSha256=(Get-FileHash -LiteralPath $log).Hash
    RemovalReceiptSha256=if (Test-Path -LiteralPath $removal -PathType Leaf) {(Get-FileHash -LiteralPath $removal).Hash}
    Scope='Protected Windows helper: pre-elevation cancellation, protected registration, management authorization, configuration CAS readback and data-retaining uninstall'
    ExitCode=$result
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Output 'RESULT.json') -Encoding utf8NoBOM
if (!$passed) { Get-Content -LiteralPath $log -Tail 32; throw 'Protected maintenance boundary failed; original evidence retained' }
