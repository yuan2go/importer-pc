#requires -Version 7.0
param([Parameter(Mandatory)][string]$Media,[Parameter(Mandatory)][string]$Output,[string]$Dotnet='dotnet')
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'verification-evidence.ps1')
if (-not $IsWindows) { throw 'Run native WPF verification on Windows; it does not provision policy or operate equipment' }
$repo = Split-Path $PSScriptRoot -Parent
$medium = Open-FrozenWindowsMedium $Media $Output $repo
$Output = $medium.Output
$references = @(Get-FrozenRuntimeReferences $medium @('Ipc.*.dll') @(
    'Ipc.Desktop.dll','Ipc.Presentation.Wpf.dll','Ipc.Application.ParcelFlow.Desktop.dll','Ipc.Application.Sportmaster.dll','Ipc.Platform.dll'))
$fontAssembly = Get-FrozenFile $medium 'desktop/Ipc.Presentation.Wpf.dll'
New-Item -ItemType Directory -Path $Output | Out-Null
foreach ($source in @('Typography.cs','ScreenshotCapture.cs','Pr17SetupScreenshots.cs','NativeUiChecks.cs','NativeClientSize.cs')) {
    Export-FrozenFixture $repo $medium.SourceCommit "tests/Ipc.Desktop.UiVerification/$source" (Join-Path $Output $source)
}
Export-FrozenFixture $repo $medium.SourceCommit 'global.json' (Join-Path $Output 'global.json')
$xml = ($references | ForEach-Object {
    '<Reference Include="' + $_.BaseName + '"><HintPath>' + [Security.SecurityElement]::Escape($_.FullName) + '</HintPath></Reference>'
}) -join "`n"
$project = @"
<Project Sdk="Microsoft.NET.Sdk">
 <PropertyGroup>
  <OutputType>Exe</OutputType>
  <TargetFramework>net10.0-windows</TargetFramework>
  <UseWPF>true</UseWPF>
  <Nullable>enable</Nullable>
  <ImplicitUsings>enable</ImplicitUsings>
  <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
 </PropertyGroup>
 <ItemGroup>
  <Using Include="System.IO"/>
  $xml
 </ItemGroup>
</Project>
"@
$projectPath = Join-Path $Output 'NativeMedia.csproj'
[IO.File]::WriteAllText($projectPath, $project)
@"
using System.Reflection;
using System.Windows;
using Ipc.Platform;

static partial class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var evidence = args[1];
        typeof(PresentationPreferences).GetField("UserRootForVerification", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, (Func<string>)(() => Path.Combine(evidence, "user-preferences")));
        using var watchdog = new Timer(_ => Environment.FailFast("Frozen WPF verification timed out."),
            null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new() { Source = new Uri("/Ipc.Presentation.Wpf;component/Themes/Workstation.xaml", UriKind.Relative) });
        var lines = new List<string>();
        app.Startup += async (_, _) =>
        {
            var result = 0;
            try
            {
                await VerifyTypography(evidence, lines);
                File.Move(Path.Combine(evidence, "FONT-RESOLUTION.json"), Path.Combine(evidence, "THEME-FONT-RESOLUTION.json"));
                await VerifyInstallerPages(evidence, lines, args[0]);
            }
            catch (Exception error) { lines.Add(error.ToString()); result = 1; }
            finally { File.WriteAllLines(Path.Combine(evidence, "WINDOWS-WPF.log"), lines); app.Shutdown(result); }
        };
        return app.Run();
    }
}
"@ | Set-Content -LiteralPath (Join-Path $Output 'Program.cs') -Encoding utf8NoBOM
& $Dotnet run --project $projectPath -- $medium.Root $Output *> (Join-Path $Output 'RUN.log')
$result = $LASTEXITCODE
Assert-FrozenWindowsMedium $medium
$log = Join-Path $Output 'WINDOWS-WPF.log'
$passes = if (Test-Path -LiteralPath $log) { @(Select-String -LiteralPath $log -Pattern '^PASS ').Count } else { 0 }
$stages = if (Test-Path -LiteralPath $log) { @(Select-String -LiteralPath $log -Pattern '^PASS INSTALLER (options|review|complete) in (zh-CN|en-US|ru-RU) ' | Select-Object -ExpandProperty Line -Unique).Count } else { 0 }
$fonts = Join-Path $Output 'FONT-RESOLUTION.json'
$fontHash = (Get-FileHash -LiteralPath $fontAssembly).Hash
$verified = $false
if ($result -eq 0 -and $stages -eq 9 -and (Test-Path -LiteralPath $fonts -PathType Leaf)) {
    $fontEvidence = Get-Content -LiteralPath $fonts -Raw | ConvertFrom-Json
    $verified = $fontEvidence.AssemblySha256 -eq $fontHash -and @(Get-ChildItem -LiteralPath $Output -File -Filter 'installer-*.png').Count -ge 10
}
[ordered]@{
 Status = if ($verified) { 'PASS' } else { 'FAIL' }
 SourceCommit = $medium.SourceCommit
 FixtureCommit = $medium.SourceCommit
 MediumInventorySha256 = $medium.Hash
 Scope = 'Frozen published WPF language picker, three-language installer options/review/completion and rendered Noto 400/500; synthetic review and install outcomes'
 Passed = $passes
 InstallerStages = $stages
 FontResolutionSha256 = if ($verified) { (Get-FileHash -LiteralPath $fonts).Hash }
 ExitCode = $result
 Binaries = @([ordered]@{ File = 'Ipc.Presentation.Wpf.dll'; Sha256 = $fontHash })
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $Output 'RESULT.json') -Encoding utf8NoBOM
if (!$verified) {
 Get-Content -LiteralPath (Join-Path $Output 'RUN.log') -Tail 24
 throw 'Frozen WPF typography verification failed'
}
