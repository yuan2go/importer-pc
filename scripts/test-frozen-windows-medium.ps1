#requires -Version 7.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'verification-evidence.ps1')
$repo = Split-Path $PSScriptRoot -Parent
$source = & git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify checkout' }
$root = Join-Path ([IO.Path]::GetTempPath()) ('frozen-medium-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $root | Out-Null

function New-Medium([string]$Name) {
    $media = Join-Path $root $Name
    $desktop = New-Item -ItemType Directory -Path (Join-Path $media 'desktop')
    $files = @{}
    foreach ($name in @('Ipc.Assembly.dll','Ipc.Assembly.exe','Ipc.Desktop.exe','e_sqlite3.dll')) {
        $file = Join-Path $desktop.FullName $name
        Set-Content -LiteralPath $file -Value "synthetic file: $name"
        $files[$name] = (Get-FileHash -LiteralPath $file).Hash
    }
    @{ApplicationId='sportmaster';SourceCommit=$source;Files=$files} | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $desktop.FullName 'application-release.json')
    @{ApplicationId='sportmaster';SourceCommit=$source;Target='win-x64';EntryPoint='desktop/Ipc.Assembly.dll'
      DesktopEntryPoint='desktop/Ipc.Desktop.exe';OperationsEntryPoint='desktop/Ipc.Desktop.exe';OperationsArguments=@('--operations')} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $media 'ASSEMBLY.json')
    Write-Inventory $media
    $media
}
function Write-Inventory($Media) {
    Get-ChildItem -LiteralPath $Media -File -Recurse | Where-Object Name -ne 'SHA256SUMS' | ForEach-Object {
        (Get-FileHash -LiteralPath $_.FullName).Hash + '  ' + [IO.Path]::GetRelativePath($Media, $_.FullName).Replace('\','/')
    } | Set-Content -LiteralPath (Join-Path $Media 'SHA256SUMS')
}
function Reject([string]$Pattern, [scriptblock]$Check) {
    try { $null = & $Check }
    catch {
        if ($_.Exception.Message -notlike $Pattern) { throw }
        Write-Output "PASS FROZEN rejects $Pattern"
        return
    }
    throw "Expected rejection: $Pattern"
}

$media = New-Medium 'desktop-only'
$output = Join-Path $root 'evidence'
$snapshot = Open-FrozenWindowsMedium $media $output $repo
$refs = @(Get-FrozenRuntimeReferences $snapshot @('Ipc.*.dll') @('Ipc.Assembly.dll','e_sqlite3.dll'))
if ($refs.Count -ne 1 -or $refs[0].DirectoryName -ne $snapshot.Runtime) { throw 'Wrong runtime root' }
Assert-FrozenWindowsMedium $snapshot
Write-Output 'PASS FROZEN desktop-only inventory and top-level references'
Reject '*outside the frozen medium*' { Open-FrozenWindowsMedium $media (Join-Path $media 'inside') $repo }

$extra = Join-Path $snapshot.Runtime 'Unexpected.dll'
Set-Content -LiteralPath $extra -Value 'unlisted'
Reject '*unlisted*Unexpected.dll*' { Assert-FrozenWindowsMedium $snapshot }
Write-Inventory $media
Reject '*differs from the application release*' { Open-FrozenWindowsMedium $media $output $repo }

$media = New-Medium 'manifest-rewritten'
$snapshot = Open-FrozenWindowsMedium $media $output $repo
$manifest = Join-Path $media 'SHA256SUMS'
$lines = @(Get-Content -LiteralPath $manifest)
[array]::Reverse($lines)
Set-Content -LiteralPath $manifest -Value $lines
Reject '*SHA256SUMS changed*' { Assert-FrozenWindowsMedium $snapshot }

$media = New-Medium 'missing'
$snapshot = Open-FrozenWindowsMedium $media $output $repo
Remove-Item -LiteralPath (Join-Path $snapshot.Runtime 'e_sqlite3.dll')
Reject '*missing or duplicate paths*' { Assert-FrozenWindowsMedium $snapshot }

$media = New-Medium 'tampered'
$snapshot = Open-FrozenWindowsMedium $media $output $repo
Add-Content -LiteralPath (Join-Path $snapshot.Runtime 'Ipc.Assembly.dll') -Value 'changed'
Reject '*Medium bytes changed*' { Assert-FrozenWindowsMedium $snapshot }

$media = New-Medium 'traversal'
Add-Content -LiteralPath (Join-Path $media 'SHA256SUMS') -Value (('0' * 64) + '  desktop/../outside.dll')
Reject '*Unsafe or duplicate inventory path*' { Open-FrozenWindowsMedium $media $output $repo }

$media = New-Medium 'linked'
$outside = New-Item -ItemType Directory -Path (Join-Path $root 'outside')
New-Item -ItemType Junction -Path (Join-Path $media 'linked') -Target $outside.FullName | Out-Null
Reject '*Linked medium entry refused*' { Open-FrozenWindowsMedium $media $output $repo }
Write-Output "Evidence: $root"
