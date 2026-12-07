param(
 [ValidateSet('Install','InstallExperimental','RevalidateExperimental','Restore')][string]$Action='Install',
 [string]$ExpectedTermsrvHash=''
)
$env:PSModulePath=[IO.Path]::Combine($PSHOME,'Modules')
$ErrorActionPreference='Stop'
try{[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);$OutputEncoding=[Text.UTF8Encoding]::new($false)}catch{}
if(!([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Open AgentDesk first-run setup and approve its administrator prompt.'}
$base=Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)) 'MultiSessionSeat'
$stateFile=Join-Path $base 'state.json'
$serviceKey='SYSTEM\CurrentControlSet\Services\TermService\Parameters'
$serverKey='SYSTEM\CurrentControlSet\Control\Terminal Server'
$policyKey='SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
$wrapper=Join-Path $base 'TermWrap.dll'
$target=Join-Path ([Environment]::SystemDirectory) 'termsrv.dll'
$vendorRoot=$PSScriptRoot
$machineWriters=@('S-1-5-18','S-1-5-32-544','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
$backendDirectorySddl='O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;BU)(A;OICI;FRFX;;;NS)(A;OICI;RC;;;OW)'
function Assert-NoReparse([string]$Path,[switch]$AllowHardLink){
 $current=[IO.Path]::GetFullPath($Path)
 $allowedLeaf=if($AllowHardLink -and $current -eq $target){$current}else{$null}
 while($current){
  try{
   $item=Get-Item -LiteralPath $current -Force -ErrorAction Stop
   if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or ($current -ne $allowedLeaf -and $item.LinkType -eq 'HardLink')){throw 'Linked paths are not accepted for backend maintenance.'}
  }catch [System.Management.Automation.ItemNotFoundException]{}
  $current=[IO.Path]::GetDirectoryName($current)
 }
}
function Assert-ProtectedItem([string]$Path){
 Assert-NoReparse $Path
 $acl=Get-Acl -LiteralPath $Path
 $descriptor=[Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(),0)
 if($null -eq $descriptor.DiscretionaryAcl){throw 'Backend location has no access restrictions.'}
 $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
 $rules=@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
 $ownerLimited=$false
 $write=[Security.AccessControl.FileSystemRights]::WriteData -bor [Security.AccessControl.FileSystemRights]::AppendData -bor [Security.AccessControl.FileSystemRights]::WriteExtendedAttributes -bor [Security.AccessControl.FileSystemRights]::WriteAttributes -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor [Security.AccessControl.FileSystemRights]::ChangePermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership -bor [Security.AccessControl.FileSystemRights]::Delete
 foreach($rule in $rules){
  if($rule.IdentityReference.Value -eq 'S-1-3-4' -and $rule.AccessControlType -eq 'Allow' -and
     ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -eq 0 -and
     ($rule.FileSystemRights -band $write) -eq 0){$ownerLimited=$true}
  if($rule.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
    ($rule.FileSystemRights -band $write) -ne 0 -and $rule.IdentityReference.Value -notin $machineWriters){throw 'Existing backend location permits an untrusted writer.'}
 }
 if($owner -notin $machineWriters -and ([IO.Directory]::Exists($Path) -or !$ownerLimited)){
  throw 'Backend location has a non-administrative owner with control of its access rules.'
 }
}
function Assert-ProtectedDirectory([string]$Path){
 Assert-ProtectedItem $Path
 if(![IO.Directory]::Exists($Path)){throw 'Expected a protected backend directory.'}
}
function Initialize-BackendDirectory{
 Assert-NoReparse $base
 if(![IO.Directory]::Exists($base)){
  # Windows creates the new directory with this DACL in the same operation.
  $security=[Security.AccessControl.DirectorySecurity]::new()
  $security.SetSecurityDescriptorSddlForm($backendDirectorySddl)
  $null=[IO.Directory]::CreateDirectory($base,$security)
 }
 Assert-ProtectedDirectory $base
 foreach($leaf in @('state.json','TermWrap.dll','Zydis.dll','backend.log','.install.lock')){
  $existing=Join-Path $base $leaf
  Assert-NoReparse $existing
  if(Test-Path -LiteralPath $existing){
   if(![IO.File]::Exists($existing)){throw 'Expected an ordinary backend file.'}
   Assert-ProtectedItem $existing
  }
 }
}
function Save-State($State){
 $temp=Join-Path $base ('state-'+[guid]::NewGuid().ToString('N')+'.tmp')
 $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($State|ConvertTo-Json -Depth 12))
 try{
  $stream=[IO.File]::Open($temp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
  try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
  Assert-ProtectedItem $temp
  Assert-NoReparse $stateFile
  if([IO.File]::Exists($stateFile)){
   [IO.File]::Replace($temp,$stateFile,[System.Management.Automation.Language.NullString]::Value)
  }else{[IO.File]::Move($temp,$stateFile)}
 }finally{if([IO.File]::Exists($temp)){[IO.File]::Delete($temp)}}
}
function Read-Reg([string]$Path,[string]$Name){
 $key=[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($Path)
 try{
  $exists=$null -ne $key -and $key.GetValueNames() -contains $Name
  if($exists){return [pscustomobject]@{path=$Path;name=$Name;exists=$true;kind=$key.GetValueKind($Name).ToString();value=$key.GetValue($Name,$null,[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)}}
  return [pscustomobject]@{path=$Path;name=$Name;exists=$false;kind=$null;value=$null}
 }finally{if($key){$key.Dispose()}}
}
function Write-Reg($Record){
 if($Record.exists){$key=[Microsoft.Win32.Registry]::LocalMachine.CreateSubKey([string]$Record.path)}
 else{$key=[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey([string]$Record.path,$true)}
 try{
  if(!$Record.exists){if($key){$key.DeleteValue([string]$Record.name,$false)}}
  else{
   $kind=[Enum]::Parse([Microsoft.Win32.RegistryValueKind],[string]$Record.kind)
   $value=$Record.value
   if($kind -eq [Microsoft.Win32.RegistryValueKind]::DWord){$value=[int]$value}
   $key.SetValue([string]$Record.name,$value,$kind)
  }
 }finally{if($key){$key.Dispose()}}
 $actual=Read-Reg $Record.path $Record.name
 if(!(Test-SameRecord $actual $Record)){throw "Registry readback mismatch: $($Record.path) / $($Record.name)"}
}
function Test-SameRecord($Left,$Right){
 return $Left.exists -eq $Right.exists -and (!$Left.exists -or ($Left.kind -eq $Right.kind -and $Left.value -ceq $Right.value))
}
function Get-InstalledRecord($Original){
 if($Original.path -eq $serviceKey -and $Original.name -eq 'ServiceDll'){
  return [pscustomobject]@{path=$serviceKey;name='ServiceDll';exists=$true;kind='ExpandString';value=$wrapper}
 }
 return [pscustomobject]@{path=$Original.path;name=$Original.name;exists=$true;kind='DWord';value=0}
}
function Get-OptionalProperty($Object,[string]$Name){
 if($null -eq $Object){return $null}
 $prop=$Object.PSObject.Properties[$Name]
 if($null -eq $prop){return $null}
 return $prop.Value
}
function Set-StateProperty($State,[string]$Name,$Value){
 if($State.PSObject.Properties[$Name]){$State.$Name=$Value}
 else{$State|Add-Member -MemberType NoteProperty -Name $Name -Value $Value}
}
function Assert-RestorableSnapshot($State){
 $allowed=@(($serviceKey+'|ServiceDll'),($serverKey+'|fDenyTSConnections'),($serverKey+'|fSingleSessionPerUser'),($policyKey+'|fSingleSessionPerUser'))
 if($State.version -ne 1 -or $State.status -notin @('Prepared','InstalledPendingReboot','Restoring','RestoredPendingReboot') -or
    $State.wrapper -ne $wrapper -or $State.termsrvHash -notmatch '^[0-9a-fA-F]{64}$' -or @($State.original).Count -ne 4){
  throw 'Restore snapshot schema is invalid.'
 }
 $mode=Get-OptionalProperty $State 'installMode'
 $opted=Get-OptionalProperty $State 'userOptedExperimental'
 $actualHash=Get-OptionalProperty $State 'actualTermsrvHash'
 if($null -ne $mode -and $mode -notin @('verified','experimental')){throw 'Snapshot installMode is invalid.'}
 if($null -ne $opted -and $opted -isnot [bool]){throw 'Snapshot userOptedExperimental flag is invalid.'}
 if($mode -eq 'experimental' -and $opted -ne $true){throw 'Experimental snapshot must record explicit user opt-in.'}
 if($mode -eq 'verified' -and $opted -eq $true){throw 'Verified snapshot cannot mark experimental opt-in.'}
 if($null -ne $actualHash -and ($actualHash -notmatch '^[0-9a-fA-F]{64}$' -or $actualHash -ine $State.termsrvHash)){throw 'Snapshot actualTermsrvHash mismatch.'}
 $seen=@()
 foreach($record in @($State.original)){
  $key=[string]$record.path+'|'+[string]$record.name
  if($key -notin $allowed -or $key -in $seen){throw 'Restore snapshot contains an unexpected registry target.'}
  $seen+=$key
  if($record.exists -isnot [bool]){throw 'Restore registry existence flag is invalid.'}
  if($key -eq ($serviceKey+'|ServiceDll')){
   if(!$record.exists -or $record.kind -notin @('String','ExpandString') -or $record.value -isnot [string]){throw 'Original Windows service provider is invalid.'}
   $expanded=if($record.kind -eq 'ExpandString'){[Environment]::ExpandEnvironmentVariables($record.value)}else{$record.value}
   if(![IO.Path]::IsPathRooted($expanded) -or $expanded -ne $target){throw 'Original Windows service provider is not the native DLL.'}
  }elseif(!$record.exists){
   if($null -ne $record.kind -or $null -ne $record.value){throw 'Absent registry value has invalid restore data.'}
  }elseif($record.kind -eq 'DWord'){
   if(($record.value -isnot [int] -and $record.value -isnot [long]) -or
       $record.value -lt [int]::MinValue -or $record.value -gt [int]::MaxValue){throw 'Restore DWORD is invalid.'}
  }elseif($record.kind -notin @('String','ExpandString') -or $record.value -isnot [string]){
   throw 'Restore registry type is invalid.'
  }
 }
}
function Get-RestoreChanges($State){
 Assert-RestorableSnapshot $State
 foreach($record in @($State.original)){
  $current=Read-Reg $record.path $record.name
  if(Test-SameRecord $current $record){continue}
  if(!(Test-SameRecord $current (Get-InstalledRecord $record))){throw "The registry value changed outside setup. Kept $($record.path) / $($record.name)."}
  $record
 }
}
function Restore-Records($State){
 # Check every target before writing, then check each value again at the point of use.
 $changes=@(Get-RestoreChanges $State)
 foreach($record in $changes){
  $current=Read-Reg $record.path $record.name
  if(Test-SameRecord $current $record){continue}
  if(!(Test-SameRecord $current (Get-InstalledRecord $record))){throw 'The registry changed while restoring. Keep the snapshot and retry after review.'}
  Write-Reg $record
 }
}
function Complete-Restore($State){
 $null=@(Get-RestoreChanges $State)
 $State.status='Restoring'
 Save-State $State
 Restore-Records $State
 foreach($record in @($State.original)){
  if(!(Test-SameRecord (Read-Reg $record.path $record.name) $record)){throw 'The registry changed during restore verification. Preserve the snapshot.'}
 }
 $State.status='RestoredPendingReboot'
 Save-State $State
}
function Read-Snapshot{
 if(![IO.File]::Exists($stateFile) -or ([IO.FileInfo]::new($stateFile)).Length -gt 32768){throw 'No valid installation snapshot is available.'}
 $snapshot=Get-Content -LiteralPath $stateFile -Raw -Encoding UTF8|ConvertFrom-Json
 Assert-RestorableSnapshot $snapshot
 return $snapshot
}
function Copy-VerifiedComponent([string]$Name,[string]$Expected){
 $source=Join-Path $vendorRoot "x64\$Name"
 Assert-NoReparse $source
 $destination=Join-Path $base $Name
 if([IO.File]::Exists($destination)){
  if((Get-FileHash -LiteralPath $destination).Hash -ne $Expected){throw "Existing $Name has different contents and was preserved."}
  return
 }
 $temp=Join-Path $base ('component-'+[guid]::NewGuid().ToString('N')+'.tmp')
 try{
  # Inherit the protected service-readable destination ACL even if the source
  # is a private administrator-only staging file.
  $inputFile=[IO.File]::OpenRead($source)
  try{
   $outputFile=[IO.File]::Open($temp,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
   try{$inputFile.CopyTo($outputFile);$outputFile.Flush($true)}finally{$outputFile.Dispose()}
  }finally{$inputFile.Dispose()}
  if((Get-FileHash -LiteralPath $temp).Hash -ne $Expected){throw "Backend copy verification failed: $Name"}
  Assert-ProtectedItem $temp
  [IO.File]::Move($temp,$destination)
 }finally{if([IO.File]::Exists($temp)){[IO.File]::Delete($temp)}}
}
function Read-BackendManifest{
 $manifestPath=Join-Path $vendorRoot 'backend-manifest.json'
 foreach($leaf in @($manifestPath,(Join-Path $vendorRoot 'x64\TermWrap.dll'),(Join-Path $vendorRoot 'x64\Zydis.dll'))){
  Assert-NoReparse $leaf
  if(![IO.File]::Exists($leaf)){throw 'Backend package component missing.'}
 }
 return (Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8|ConvertFrom-Json)
}
function Get-VerifiedTermsrvHashes($Manifest){
 $list=[Collections.Generic.List[string]]::new()
 if($Manifest.PSObject.Properties['termsrvHash'] -and $Manifest.termsrvHash){$list.Add(([string]$Manifest.termsrvHash).ToUpperInvariant())}
 if($Manifest.PSObject.Properties['verifiedTermsrvHashes'] -and $Manifest.verifiedTermsrvHashes){
  foreach($h in @($Manifest.verifiedTermsrvHashes)){
   if($h){$upper=([string]$h).ToUpperInvariant();if(!$list.Contains($upper)){$list.Add($upper)}}
  }
 }
 return @($list.ToArray())
}
function Assert-WindowsTermsrv([string]$DllPath,[string]$RequiredExpectedHash){
 # Inbox Windows System32 binaries are legitimately hard-linked into WinSxS,
 # so reject reparse points (symlinks/junctions) while allowing WinSxS hard links.
 Assert-NoReparse $DllPath -AllowHardLink
 if(![IO.File]::Exists($DllPath)){throw 'Original Windows termsrv.dll was not found.'}
 $stream=[IO.File]::Open($DllPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
 try{
  $reader=[IO.BinaryReader]::new($stream)
  try{
   if($stream.Length -lt 64 -or $reader.ReadUInt16() -ne 0x5A4D){throw 'Invalid Windows PE file.'}
   $stream.Position=0x3C
   $offset=$reader.ReadInt32()
   if($offset -lt 0 -or $offset -gt ($stream.Length - 6)){throw 'Invalid Windows PE headers.'}
   $stream.Position=$offset
   if($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664){throw 'Expected an x64 Windows DLL.'}
   $stream.Position=0
   $actualHash=(Get-FileHash -InputStream $stream -Algorithm SHA256).Hash.ToUpperInvariant()
   $sig=Get-AuthenticodeSignature -LiteralPath $DllPath
   if($sig.Status -ne 'Valid' -or !$sig.IsOSBinary){throw 'Original Windows DLL signature is not valid.'}
  }finally{$reader.Dispose()}
 }finally{$stream.Dispose()}
 if($RequiredExpectedHash){
  if($RequiredExpectedHash -notmatch '^[0-9a-fA-F]{64}$'){throw 'Expected termsrv.dll hash parameter is invalid.'}
  if($actualHash -ine $RequiredExpectedHash){throw 'Windows termsrv.dll changed before elevation completed. Installation refused.'}
 }
 return $actualHash
}
function Get-SystemBootTimeUtc{
 return (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime()
}
function Read-SystemOsSummary{
 $osVer=[Environment]::OSVersion.Version
 $regKey=$null
 try{
  $regKey=[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SOFTWARE\Microsoft\Windows NT\CurrentVersion')
  $build=if($regKey){$regKey.GetValue('CurrentBuildNumber',$null)}else{$null}
  $ubr=if($regKey){$regKey.GetValue('UBR',$null)}else{$null}
  if($build){return "$($osVer.Major).$($osVer.Minor).$build.$ubr"}
 }finally{if($regKey){$regKey.Dispose()}}
 return "$($osVer.Major).$($osVer.Minor).$($osVer.Build)"
}
function Build-ComponentMap($Manifest){
 $map=[ordered]@{}
 foreach($entry in @($Manifest.files)){
  $name=[IO.Path]::GetFileName([string]$entry.path)
  if($name -notin @('TermWrap.dll','Zydis.dll')){throw 'Unexpected backend component name.'}
  $map[$name]=([string]$entry.sha256).ToUpperInvariant()
 }
 if($map.Count -ne 2){throw 'Backend manifest must list both TermWrap.dll and Zydis.dll.'}
 return $map
}
function Install-Backend([bool]$Experimental,[string]$RequiredExpectedHash){
 if(![Environment]::Is64BitOperatingSystem -or ![Environment]::Is64BitProcess){throw 'This backend requires 64-bit x64 Windows.'}
 $manifest=Read-BackendManifest
 $actualHash=Assert-WindowsTermsrv $target $RequiredExpectedHash
 $verifiedHashes=Get-VerifiedTermsrvHashes $manifest
 $matchesVerified=$actualHash -in $verifiedHashes
 if(!$Experimental -and !$matchesVerified){throw 'This Windows DLL differs from the tested build. Explicit experimental opt-in is required.'}
 $policyDeny=Read-Reg $policyKey 'fDenyTSConnections'
 if($policyDeny.exists -and ($policyDeny.kind -ne 'DWord' -or $policyDeny.value -ne 0)){throw 'Remote Desktop is disabled by policy. This installer does not override it.'}
 $current=Read-Reg $serviceKey 'ServiceDll'
 if(!$current.exists -or $current.kind -notin @('String','ExpandString') -or $current.value -isnot [string]){throw 'Current Remote Desktop service provider is not recognized.'}
 $expandedCurrent=if($current.kind -eq 'ExpandString'){[Environment]::ExpandEnvironmentVariables($current.value)}else{$current.value}
 if($expandedCurrent -ine $target){throw 'Existing third-party Remote Desktop provider detected. Installation refused.'}
 $bootTime=Get-SystemBootTimeUtc
 if([IO.File]::Exists($stateFile)){
  $prior=Read-Snapshot
  if($prior.status -ne 'RestoredPendingReboot'){throw 'The existing installation snapshot was preserved. Use Restore in AgentDesk first-run setup before installing again.'}
  $written=[IO.File]::GetLastWriteTimeUtc($stateFile)
  if($bootTime -le $written){throw 'Previous restore is still pending a Windows restart. Save work and restart Windows first.'}
 }
 $original=@($current,(Read-Reg $serverKey 'fDenyTSConnections'),(Read-Reg $serverKey 'fSingleSessionPerUser'),(Read-Reg $policyKey 'fSingleSessionPerUser'))
 $boot=$bootTime.ToString('o')
 $componentMap=Build-ComponentMap $manifest
 $fileInfo=[Diagnostics.FileVersionInfo]::GetVersionInfo($target)
 $mode=if($Experimental){'experimental'}else{'verified'}
 $acceptance=if($Experimental){'pending_local_selftest'}else{'verified_profile'}
 $componentVersion=if($manifest.PSObject.Properties['componentVersion'] -and $manifest.componentVersion){[string]$manifest.componentVersion}else{'TermWrap v0.7'}
 $state=[pscustomobject]@{
  version=1
  status='Prepared'
  installMode=$mode
  userOptedExperimental=[bool]$Experimental
  acceptanceStatus=$acceptance
  preparedAt=(Get-Date).ToString('o')
  boot=$boot
  termsrvHash=$actualHash
  actualTermsrvHash=$actualHash
  termsrvFileVersion=[string]$fileInfo.FileVersion
  osBuild=(Read-SystemOsSummary)
  componentVersion=$componentVersion
  componentHashes=[pscustomobject]$componentMap
  wrapper=$wrapper
  original=$original
 }
 Assert-RestorableSnapshot $state
 foreach($entry in @($manifest.files)){
  $name=[IO.Path]::GetFileName([string]$entry.path)
  if($name -notin @('TermWrap.dll','Zydis.dll')){throw 'Unexpected backend component name.'}
  Copy-VerifiedComponent $name $entry.sha256
 }
 Save-State $state
 try{
  foreach($record in $original){
   if(!(Test-SameRecord (Read-Reg $record.path $record.name) $record)){throw 'The registry changed during installation. The original snapshot was preserved.'}
   Write-Reg (Get-InstalledRecord $record)
  }
  $state.status='InstalledPendingReboot'
  Save-State $state
 }catch{
  $failure=$_.Exception.Message
  try{Complete-Restore $state}catch{Write-Error "Rollback needs attention: $_" -ErrorAction Continue}
  throw "Install failed: $failure. Keep $stateFile and reopen AgentDesk first-run setup for recovery."
 }
 if($Experimental){
  Write-Host 'Experimental backend registered. Save work and restart Windows normally, then complete local self-test in AgentDesk.'
 }else{
  Write-Host 'Backend registered. Save work and restart Windows normally, then reopen AgentDesk.'
 }
}
function Revalidate-ExperimentalBackend([string]$RequiredExpectedHash){
 if(![Environment]::Is64BitOperatingSystem -or ![Environment]::Is64BitProcess){throw 'This backend requires 64-bit x64 Windows.'}
 $manifest=Read-BackendManifest
 $actualHash=Assert-WindowsTermsrv $target $RequiredExpectedHash
 $policyDeny=Read-Reg $policyKey 'fDenyTSConnections'
 if($policyDeny.exists -and ($policyDeny.kind -ne 'DWord' -or $policyDeny.value -ne 0)){throw 'Remote Desktop is disabled by policy. Revalidation refused.'}
 $prior=Read-Snapshot
 if($prior.status -ne 'InstalledPendingReboot'){throw 'Only a completed installation can be revalidated after a Windows update.'}
 foreach($record in @($prior.original)){
  $current=Read-Reg $record.path $record.name
  if(!(Test-SameRecord $current (Get-InstalledRecord $record))){throw "Registry diverges from recorded installation ($($record.path) / $($record.name)). Preserved original snapshot."}
 }
 $componentMap=Build-ComponentMap $manifest
 foreach($name in $componentMap.Keys){
  $installedPath=Join-Path $base $name
  Assert-NoReparse $installedPath
  if(![IO.File]::Exists($installedPath) -or (Get-FileHash -LiteralPath $installedPath -Algorithm SHA256).Hash -ine $componentMap[$name]){
   throw "Installed backend component failed integrity verification: $name"
  }
 }
 $fileInfo=[Diagnostics.FileVersionInfo]::GetVersionInfo($target)
 $componentVersion=if($manifest.PSObject.Properties['componentVersion'] -and $manifest.componentVersion){[string]$manifest.componentVersion}else{'TermWrap v0.7'}
 Set-StateProperty $prior 'installMode' 'experimental'
 Set-StateProperty $prior 'userOptedExperimental' $true
 Set-StateProperty $prior 'acceptanceStatus' 'pending_local_selftest'
 Set-StateProperty $prior 'termsrvHash' $actualHash
 Set-StateProperty $prior 'actualTermsrvHash' $actualHash
 Set-StateProperty $prior 'termsrvFileVersion' ([string]$fileInfo.FileVersion)
 Set-StateProperty $prior 'osBuild' (Read-SystemOsSummary)
 Set-StateProperty $prior 'componentVersion' $componentVersion
 Set-StateProperty $prior 'componentHashes' ([pscustomobject]$componentMap)
 Set-StateProperty $prior 'revalidatedAt' ((Get-Date).ToString('o'))
 Assert-RestorableSnapshot $prior
 Save-State $prior
 Write-Host 'Experimental record updated for the current Windows build while preserving the original snapshot. Reopen AgentDesk and run local self-test.'
}

Assert-NoReparse $PSCommandPath
if($Action -in @('InstallExperimental','RevalidateExperimental') -and $ExpectedTermsrvHash -notmatch '^[a-fA-F0-9]{64}$'){
 throw 'Experimental maintenance requires the SHA-256 shown before elevation.'
}
if($Action -eq 'Restore' -and ![IO.File]::Exists($stateFile)){throw 'No recorded installation to restore.'}
Initialize-BackendDirectory
$maintenanceLock=[IO.File]::Open((Join-Path $base '.install.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try{
 $null=Start-Transcript -LiteralPath (Join-Path $base 'backend.log') -Append
 try{
  if($Action -eq 'Restore'){
   Complete-Restore (Read-Snapshot)
   Write-Host 'Original service provider and recorded policies restored. Save work and restart Windows normally.'
   $exitCode=4
  }elseif($Action -eq 'RevalidateExperimental'){
   Revalidate-ExperimentalBackend $ExpectedTermsrvHash
   $exitCode=0
  }else{
   Install-Backend ($Action -eq 'InstallExperimental') $ExpectedTermsrvHash
   $exitCode=4
  }
 }finally{$null=Stop-Transcript}
}finally{$maintenanceLock.Dispose()}
exit $exitCode
