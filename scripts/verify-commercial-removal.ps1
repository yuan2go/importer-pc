#requires -Version 7.0
param([Parameter(Mandatory)][string]$Media,[Parameter(Mandatory)][string]$Output,[string]$Dotnet='dotnet')
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'verification-evidence.ps1')
if (-not $IsWindows) { throw 'Real Windows sharing-violation verification requires Windows.' }
$repo = Split-Path $PSScriptRoot -Parent
$medium = Open-FrozenWindowsMedium $Media $Output $repo
$Output = $medium.Output
$dll = Get-FrozenFile $medium 'desktop/Ipc.Platform.dll'
New-Item -ItemType Directory -Path $Output | Out-Null
Export-FrozenFixture $repo $medium.SourceCommit 'tests/Ipc.Verification/CommercialRemovalVerification.cs' (Join-Path $Output 'CommercialRemovalVerification.cs')
Export-FrozenFixture $repo $medium.SourceCommit 'global.json' (Join-Path $Output 'global.json')
[IO.File]::WriteAllText((Join-Path $Output 'Program.cs'),'CommercialRemovalVerification.Run(Path.Combine(AppContext.BaseDirectory,"synthetic-removal"));')
$project='<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors><AssemblyName>Ipc.Verification</AssemblyName></PropertyGroup><ItemGroup><Reference Include="Ipc.Platform"><HintPath>'+[Security.SecurityElement]::Escape($dll)+'</HintPath></Reference></ItemGroup></Project>'
[IO.File]::WriteAllText((Join-Path $Output 'Removal.csproj'),$project)
& $Dotnet run --project (Join-Path $Output 'Removal.csproj') *> (Join-Path $Output 'RUN.log')
$result=$LASTEXITCODE
Assert-FrozenWindowsMedium $medium
$passes = @(Select-String -LiteralPath (Join-Path $Output 'RUN.log') -Pattern '^PASS ').Count
[ordered]@{Status=if($result -eq 0 -and $passes -gt 0){'PASS'}else{'FAIL'};SourceCommit=$medium.SourceCommit;MediumInventorySha256=$medium.Hash;FixtureCommit=$medium.SourceCommit;Passed=$passes;PlatformSha256=(Get-FileHash -LiteralPath $dll).Hash;Scope='Internal inventory kernel only; real Windows sharing violation with synthetic restart queue';ProtectedUninstall='NOT_RUN';ActualRebootDeletion='NOT_RUN';ExitCode=$result}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $Output 'RESULT.json') -Encoding utf8NoBOM
if($result -ne 0 -or $passes -eq 0){throw 'Removal verification failed; evidence retained'}
