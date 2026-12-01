param(
    [string]$Output = '.artifacts/win-x64',
    [ValidateSet('formal','test')][string]$Channel = 'formal',
    [ValidateSet('supply-station','tote-station')][string]$DefaultPage
)
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')
. ./scripts/project-environment.ps1
$arguments = @('scripts/package-application.py', '--application', 'sportmaster', '--target', 'win-x64', '--output', $Output, '--channel', $Channel)
if ($DefaultPage) { $arguments += @('--default-page', $DefaultPage) }
python @arguments
exit $LASTEXITCODE
