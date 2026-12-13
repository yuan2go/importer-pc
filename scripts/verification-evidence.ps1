# Frozen verification bytes and native evidence belong to one recorded attempt.
function Save-VerificationBundle([string]$Root,[string]$Destination) {
 if(Test-Path -LiteralPath $Destination){throw 'Frozen bundle already exists'}
 New-Item -ItemType Directory -Path $Destination -ErrorAction Stop | Out-Null
 $entries=@()
 foreach($item in @(@('application','tests/Ipc.Application.Verification/bin/Release/net10.0'),@('native','tests/Ipc.Desktop.UiVerification/bin/Release/net10.0-windows'),@('desktop','src/Ipc.Desktop/bin/Release/net10.0-windows'))) {
  $source=Join-Path $Root $item[1];$target=Join-Path $Destination $item[0]
  Copy-Item -LiteralPath $source -Destination $target -Recurse -ErrorAction Stop
  foreach($file in Get-ChildItem -LiteralPath $target -File -Recurse){$entries+=@{Path=[IO.Path]::GetRelativePath($Destination,$file.FullName);Hash=(Get-FileHash -LiteralPath $file.FullName).Hash}}
 }
 $entries | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $Destination 'inventory.json') -Encoding utf8
}
function Assert-VerificationBundle([string]$Directory) {
 $entries=@(Get-Content -LiteralPath (Join-Path $Directory 'inventory.json') -Raw | ConvertFrom-Json)
 if($entries.Count -eq 0){throw 'Empty frozen bundle'}
 foreach($entry in $entries){if((Get-FileHash -LiteralPath (Join-Path $Directory $entry.Path)).Hash -ne $entry.Hash){throw ('Frozen verification bytes changed: '+$entry.Path)}}
 if(@(Get-ChildItem -LiteralPath $Directory -File -Recurse).Count -ne $entries.Count+1){throw 'Frozen verification inventory changed'}
}
function Reset-NativeEvidence([string]$Root) {
 $pointer=Join-Path $Root '.artifacts/WINDOWS-WPF-EVIDENCE.txt'
 if(Test-Path -LiteralPath $pointer){Remove-Item -LiteralPath $pointer -ErrorAction Stop}
}
function Read-NativeEvidence([string]$Root) {
 $pointer=Join-Path $Root '.artifacts/WINDOWS-WPF-EVIDENCE.txt'
 if(!(Test-Path -LiteralPath $pointer)){throw 'This invocation produced no native evidence pointer; retain its console log'}
 $directory=(Get-Content -LiteralPath $pointer -Raw).Trim()
 if(!(Test-Path -LiteralPath (Join-Path $directory 'WINDOWS-WPF.log'))){throw 'This invocation produced no native evidence log'}
 return $directory
}

function Assert-PublishedBundle([string]$Published,[string]$Bundle) {
 Assert-VerificationBundle $Bundle
 foreach($file in Get-ChildItem -LiteralPath $Published -File -Recurse){
  $relative=[IO.Path]::GetRelativePath($Published,$file.FullName)
  $frozen=Join-Path (Join-Path $Bundle 'desktop') $relative
  if(!(Test-Path -LiteralPath $frozen) -or (Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $frozen).Hash){throw ('Published bytes differ from frozen Core output: '+$relative)}
 }
}

function Assert-MediumInventory([string]$Root,[hashtable]$Inventory) {
 if($Inventory.Count -eq 0){throw 'Empty medium inventory'}
 $queue=[Collections.Generic.Queue[string]]::new();$queue.Enqueue($Root);$seen=0
 while($queue.Count){
  $directory=$queue.Dequeue()
  if((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Linked medium directory refused'}
  foreach($item in Get-ChildItem -LiteralPath $directory -Force){
   if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or (!$item.PSIsContainer -and $item.LinkType -eq 'HardLink')){throw 'Linked medium entry refused'}
   if($item.PSIsContainer){$queue.Enqueue($item.FullName);continue}
   $name=[IO.Path]::GetRelativePath($Root,$item.FullName).Replace('\','/')
   if($name -ceq 'SHA256SUMS'){continue}
   if(!$Inventory.ContainsKey($name)){throw ('Consumed medium file is unlisted: '+$name)}
   if((Get-FileHash -LiteralPath $item.FullName).Hash -ne $Inventory[$name]){throw ('Medium bytes changed: '+$name)}
   $seen++
  }
 }
 if($seen -ne $Inventory.Count){throw 'Medium inventory contains missing or duplicate paths'}
}

function Assert-UnlinkedVerificationPath([string]$Path) {
 for ($current = $Path; $current; $current = [IO.Path]::GetDirectoryName($current)) {
  if (Test-Path -LiteralPath $current) {
   $item = Get-Item -LiteralPath $current -Force
   if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or (!$item.PSIsContainer -and $item.LinkType -eq 'HardLink')) { throw "Linked verification path refused: $current" }
  }
 }
}

function Open-FrozenWindowsMedium([string]$Media, [string]$Output, [string]$Repository) {
 $root = [IO.Path]::GetFullPath($Media).TrimEnd('\','/')
 $outputPath = [IO.Path]::GetFullPath($Output).TrimEnd('\','/')
 Assert-UnlinkedVerificationPath $root
 Assert-UnlinkedVerificationPath $outputPath
 if ($outputPath -eq $root -or $outputPath.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
     (Test-Path -LiteralPath $outputPath)) { throw 'Choose a new evidence directory outside the frozen medium' }
 $manifest = Join-Path $root 'SHA256SUMS'
 Assert-UnlinkedVerificationPath $manifest
 $manifestHash = (Get-FileHash -LiteralPath $manifest).Hash
 $inventory = @{}
 foreach ($line in Get-Content -LiteralPath $manifest) {
  if ($line -cnotmatch '^([0-9A-Fa-f]{64})  (.+)$') { throw 'Invalid frozen inventory' }
  $hash = $Matches[1]
  $name = $Matches[2]
  if ($name -match '[\\:\x00-\x1f<>"|?*]' -or $name -eq 'SHA256SUMS' -or $inventory.ContainsKey($name) -or
      @($name.Split('/') | Where-Object { $_ -in '', '.', '..' -or $_ -match '[. ]$' }).Count) {
   throw "Unsafe or duplicate inventory path: $name"
  }
  $inventory[$name] = $hash
 }
 $medium = @{ Root=$root; Runtime=(Join-Path $root 'desktop'); Output=$outputPath; Inventory=$inventory; Hash=$manifestHash }
 Assert-FrozenWindowsMedium $medium
 $assembly = Get-Content -LiteralPath (Get-FrozenFile $medium 'ASSEMBLY.json') -Raw | ConvertFrom-Json
 $release = Get-Content -LiteralPath (Get-FrozenFile $medium 'desktop/application-release.json') -Raw | ConvertFrom-Json -AsHashtable
 $source = & git -C $Repository rev-parse HEAD
 if ($LASTEXITCODE -ne 0 -or $release.ApplicationId -cne 'sportmaster' -or $release.SourceCommit -cnotmatch '^[0-9a-f]{40}$' -or
     $source -cne $release.SourceCommit -or $assembly.SourceCommit -cne $source -or $assembly.ApplicationId -cne 'sportmaster' -or
     $assembly.Target -cne 'win-x64' -or $assembly.EntryPoint -cne 'desktop/Ipc.Assembly.dll' -or
     (Test-Path -LiteralPath (Join-Path $root 'app'))) { throw 'Current desktop-only Sportmaster Windows medium required' }
 if ($assembly.DesktopEntryPoint -cnotin 'desktop/Ipc.Desktop.exe','desktop/Ipc.Desktop.Test.exe' -or
     $assembly.OperationsEntryPoint -cne $assembly.DesktopEntryPoint -or
     @($assembly.OperationsArguments).Count -ne 1 -or $assembly.OperationsArguments[0] -cne '--operations') {
  throw 'Frozen Windows entry points differ from the shared runtime contract'
 }
 foreach ($entry in @($assembly.EntryPoint,$assembly.DesktopEntryPoint,'desktop/Ipc.Assembly.exe')) {
  $null = Get-FrozenFile $medium $entry
 }
 $desktopFiles = @($inventory.Keys | Where-Object { $_.StartsWith('desktop/', [StringComparison]::Ordinal) })
 if (!$release.Files -or $desktopFiles.Count -ne ($release.Files.Count + 1)) { throw 'Desktop file set differs from the application release' }
 foreach ($name in $release.Files.Keys) {
  if (!$inventory.ContainsKey("desktop/$name") -or $release.Files[$name] -ne $inventory["desktop/$name"]) {
   throw "Desktop file differs from the application release: $name"
  }
 }
 $medium.SourceCommit = $source
 return $medium
}

function Assert-FrozenWindowsMedium($Medium) {
 Assert-UnlinkedVerificationPath $Medium.Root
 Assert-MediumInventory $Medium.Root $Medium.Inventory
 if ((Get-FileHash -LiteralPath (Join-Path $Medium.Root 'SHA256SUMS')).Hash -ne $Medium.Hash) {
  throw 'Frozen SHA256SUMS changed'
 }
}

function Get-FrozenFile($Medium, [string]$Name) {
 if (!$Medium.Inventory.ContainsKey($Name)) { throw "Required frozen file is missing: $Name" }
 Join-Path $Medium.Root $Name
}

function Get-FrozenRuntimeReferences($Medium, [string[]]$Patterns, [string[]]$Required) {
 foreach ($name in $Required) { $null = Get-FrozenFile $Medium "desktop/$name" }
 foreach ($pattern in $Patterns) {
  $files = @(Get-ChildItem -LiteralPath $Medium.Runtime -File -Filter $pattern)
  if (!$files.Count) { throw "Missing frozen desktop references: $pattern" }
  foreach ($file in $files) {
   $null = Get-FrozenFile $Medium ("desktop/" + $file.Name)
   $file
  }
 }
}

function Export-FrozenFixture([string]$Repository, [string]$Commit, [string]$Source, [string]$Destination) {
 $content = & git -C $Repository show "${Commit}:$Source"
 if ($LASTEXITCODE -ne 0) { throw "Frozen fixture source is unavailable: $Source" }
 [IO.File]::WriteAllLines($Destination, [string[]]$content)
}
