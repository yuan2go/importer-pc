#requires -Version 7.0
param([Parameter(Mandatory)][string]$Media,[Parameter(Mandatory)][string]$Output,[string]$Dotnet='dotnet')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'verification-evidence.ps1')
if (!$IsWindows) { throw 'This built-in component fixture requires Windows' }
$repo = Split-Path $PSScriptRoot -Parent
$medium = Open-FrozenWindowsMedium $Media $Output $repo
$Output = $medium.Output
$references = @(Get-FrozenRuntimeReferences $medium @('Ipc.*.dll') @(
    'Ipc.Assembly.dll','Ipc.Platform.dll','Ipc.Application.Contracts.dll','Ipc.Drivers.Hikrobot.Mvs.dll','Ipc.Integrations.SportmasterRcs.dll'))
$seed = Get-FrozenFile $medium 'desktop/config/business.json'
New-Item -ItemType Directory -Path $Output | Out-Null
Export-FrozenFixture $repo $medium.SourceCommit 'tests/FrozenMedia/BuiltInComponentsVerification.cs' (Join-Path $Output 'Program.cs')
Export-FrozenFixture $repo $medium.SourceCommit 'global.json' (Join-Path $Output 'global.json')
$xml = ($references | ForEach-Object {
    '<Reference Include="' + $_.BaseName + '"><HintPath>' + [Security.SecurityElement]::Escape($_.FullName) + '</HintPath></Reference>'
}) -join "`n"
$project = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup><ItemGroup><Using Include="System.IO"/>' + $xml + '</ItemGroup></Project>'
$projectPath = Join-Path $Output 'Components.csproj'
[IO.File]::WriteAllText($projectPath, $project)
& $Dotnet run --project $projectPath -- $medium.Root $seed (Join-Path $Output 'synthetic') *> (Join-Path $Output 'RUN.log')
$code = $LASTEXITCODE
Assert-FrozenWindowsMedium $medium
$passes = @(Select-String -LiteralPath (Join-Path $Output 'RUN.log') -Pattern '^PASS BUILT-IN ').Count
$passed = $code -eq 0 -and $passes -eq 5
[ordered]@{
    Status=if ($passed) {'PASS'} else {'FAIL'}
    SourceCommit=$medium.SourceCommit
    FixtureCommit=$medium.SourceCommit
    MediumInventorySha256=$medium.Hash
    Passed=$passes
    UnchangedMedium=$true
    ExitCode=$code
    Scope='Frozen built-in component registration and external deployment input rejection; no device or signature verification'
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Output 'RESULT.json') -Encoding utf8NoBOM
if (!$passed) { throw 'Frozen built-in component verification failed; original log retained' }
