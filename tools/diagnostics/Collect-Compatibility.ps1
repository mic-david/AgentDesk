#Requires -Version 5.1
param([string]$OutputPath)
$ErrorActionPreference='Stop'
$expectedHash='78A3819896BD4A43D696E41A7E7610213E2B4E686D27D5B092869DBCB36910C7'
$errors=[Collections.Generic.List[string]]::new()
# Report values are projected by type and vocabulary. Never embed helper stderr,
# arbitrary registry strings, provider paths or unknown JSON keys in a shared report.
function SafeError([string]$Message){ return 'read_failed' }
function SafeInt($Value){
 if($Value -is [int] -or $Value -is [long]){if($Value -ge 0 -and $Value -le [int]::MaxValue){return [int]$Value}}
 return $null
}
function SafeHash($Value){
 if($Value -is [string] -and $Value -cmatch '^[A-Fa-f0-9]{64}$'){return $Value.ToUpperInvariant()}
 return $null
}
function SafeEnum($Value,[string[]]$Allowed){
 if($Value -is [string] -and $Allowed -ccontains $Value){return $Value}
 return 'unknown'
}
function SafeVersion($Value){
 if($Value -is [string] -and $Value -match '^([0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6})(?: |$)'){return $Matches[1]}
 return $null
}
function SafeWindows($Value){
 $o=[ordered]@{}
 foreach($key in @('CurrentBuild','CurrentBuildNumber','UBR','major','minor','build')){
  $v=$Value.$key
  if($v -is [string] -and $v -cmatch '^[0-9]{1,9}$'){$v=[int]$v}
  if($null -ne $v){$o[$key]=SafeInt $v}
 }
 $o['EditionID']=SafeEnum $Value.EditionID @('Professional','ProfessionalN','Enterprise','EnterpriseN','Education','EducationN','Core','CoreN','ServerStandard','ServerDatacenter')
 $o['InstallationType']=SafeEnum $Value.InstallationType @('Client','Server','Server Core')
 $o['DisplayVersion']=if($Value.DisplayVersion -is [string] -and $Value.DisplayVersion -cmatch '^[0-9]{2}H[12]$'){$Value.DisplayVersion}else{'unknown'}
 return $o
}
function SafeProvider($Value){
 if($Value -isnot [string]){return 'unknown'}
 $expanded=[Environment]::ExpandEnvironmentVariables($Value)
 if($expanded -ieq (Join-Path ([Environment]::SystemDirectory) 'termsrv.dll')){return 'native'}
 $data=[Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)
 if($expanded -ieq (Join-Path $data 'MultiSessionSeat\TermWrap.dll')){return 'agentdesk'}
 return 'other'
}
function SafeReport($Value){
 $o=[ordered]@{}
 if($null -eq $Value){return $o}
 $states=@('unknown','unverifiedBuild','configurationRequired','legacyConfigured','nativeHostDetected','experimentalConfigured','experimentalPendingSelfTest','experimentalVerified','restartPending','recoveryReview','unsupported','InstalledPendingReboot','Installed','InstallFailed','RestoredPendingReboot','Restored','RestoreFailed','passed','failed','pending_local_selftest','not_run','capacity_pending','configuration_blocked','single_seat_verified','drift_detected')
 foreach($key in @('status','acceptanceStatus')){if($null -ne $Value.$key){$o[$key]=SafeEnum $Value.$key $states}}
 foreach($key in @('compatibilityMode','installMode','mode')){if($null -ne $Value.$key){$o[$key]=SafeEnum $Value.$key @('unknown','native','legacy','verified','experimental','review','unverified')}}
 foreach($key in @('packageValid','supportedBuild','termsrvExists','termsrvAuthentic','isX64','canInstall','canExperimentalInstall','canRestore','installed','experimental','userOptedExperimental','selfTestVerified','updateDrift','currentTermsrvMatchesSnapshot','installedComponentsValid','installedRegistryMatches','rebootedAfterInstall','experimentalDeploymentAccepted','verifiedDeploymentAccepted','singleSeatVerified','twoSeatVerified','allocationGated')){
  if($Value.$key -is [bool]){$o[$key]=$Value.$key}
 }
 foreach($key in @('nativeBuild','registryBuild','requiredSeatCount','verifiedSeatCount')){if($null -ne $Value.$key){$o[$key]=SafeInt $Value.$key}}
 foreach($key in @('termsrvHash','actualTermsrvHash','expectedTermsrvHash')){if($null -ne $Value.$key){$o[$key]=SafeHash $Value.$key}}
 if($null -ne $Value.termsrvFileVersion){$o['termsrvFileVersion']=SafeVersion $Value.termsrvFileVersion}
 foreach($key in @('nativeWindows','registryWindows')){if($null -ne $Value.$key){$o[$key]=SafeWindows $Value.$key}}
 return $o
}
function RegistryValues([string]$Path,[string[]]$Names){
 $result=[ordered]@{}
 $key=$null
 try {
  $key=$script:machine.OpenSubKey($Path)
  foreach($name in $Names){$result[$name]=if($key){$key.GetValue($name,$null,[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)}else{$null}}
 }catch{$errors.Add((SafeError $_.Exception.Message))}finally{if($key){$key.Dispose()}}
 return $result
}
function InspectFile([string]$Path){
 try {
  if(!(Test-Path -LiteralPath $Path -PathType Leaf)){return [ordered]@{exists=$false}}
  $info=[Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
  $sha=Get-FileHash -LiteralPath $Path -Algorithm SHA256
  $sig=Get-AuthenticodeSignature -LiteralPath $Path
  return [ordered]@{
   exists=$true;fileVersion=(SafeVersion $info.FileVersion);productVersion=(SafeVersion $info.ProductVersion);sha256=(SafeHash $sha.Hash)
   bytes=(Get-Item -LiteralPath $Path).Length;signatureStatus=(SafeEnum $sig.Status.ToString() @('Valid','NotSigned','HashMismatch','NotTrusted','NotSupportedFileFormat','UnknownError','Incompatible'));isOsBinary=[bool]$sig.IsOSBinary
  }
 }catch{return [ordered]@{error=(SafeError $_.Exception.Message)}}
}
function ReadHelper([string]$App,[string]$Name,[string[]]$Arguments){
 $exe=Join-Path $App ('tools\setup\'+$Name)
 if(!(Test-Path -LiteralPath $exe -PathType Leaf)){return [ordered]@{available=$false}}
 try {
  $start=[Diagnostics.ProcessStartInfo]::new($exe)
  $start.UseShellExecute=$false;$start.CreateNoWindow=$true
  $start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
  $start.WorkingDirectory=$App
  $start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
  $start.StandardOutputEncoding=[Text.UTF8Encoding]::new($false)
  $start.StandardErrorEncoding=[Text.UTF8Encoding]::new($false)
  # Only fixed read-only arguments from this script are accepted.
  $start.Arguments=[string]::Join(' ',$Arguments)
  $runtime=Join-Path $App '.runtime'
  if(Test-Path -LiteralPath (Join-Path $runtime 'dotnet.exe')){
   $start.EnvironmentVariables['DOTNET_ROOT_X64']=$runtime
   $start.EnvironmentVariables['DOTNET_ROOT']=$runtime
  }
  $child=[Diagnostics.Process]::Start($start)
  try {
   $stdout=$child.StandardOutput.ReadToEndAsync();$stderr=$child.StandardError.ReadToEndAsync()
   if(!$child.WaitForExit(20000)){
    # Terminate only the exact read-only helper created above, never a desktop or service.
    try{$child.Kill();$null=$child.WaitForExit(3000)}catch{}
    return [ordered]@{available=$true;error='Read-only helper timed out.'}
   }
   $text=$stdout.GetAwaiter().GetResult();$err=$stderr.GetAwaiter().GetResult()
   if($text.Length -gt 65536 -or $err.Length -gt 65536){throw 'Helper report exceeded the size limit.'}
   $parsed=$null
   if($text.Trim()){try{$parsed=ConvertFrom-Json -InputObject $text -ErrorAction Stop}catch{}}
   return [ordered]@{available=$true;exitCode=$child.ExitCode;report=(SafeReport $parsed);stderrPresent=([bool]$err.Trim())}
  }finally{$child.Dispose()}
 }catch{return [ordered]@{available=$true;error=(SafeError $_.Exception.Message)}}
}
Write-Host 'AgentDesk compatibility check - read only'
Write-Host 'No install, DLL replacement, registry writes, service changes or restart.'
$machine=$null
$windows=[ordered]@{};$service=[ordered]@{};$policy=[ordered]@{};$groupPolicy=[ordered]@{};$listener=[ordered]@{}
try {
 $machine=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine,[Microsoft.Win32.RegistryView]::Registry64)
 $windows=RegistryValues 'SOFTWARE\Microsoft\Windows NT\CurrentVersion' @('ProductName','EditionID','InstallationType','DisplayVersion','CurrentBuild','CurrentBuildNumber','UBR')
 $service=RegistryValues 'SYSTEM\CurrentControlSet\Services\TermService\Parameters' @('ServiceDll')
 $policy=RegistryValues 'SYSTEM\CurrentControlSet\Control\Terminal Server' @('fDenyTSConnections','fSingleSessionPerUser')
 $groupPolicy=RegistryValues 'SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services' @('fDenyTSConnections','fSingleSessionPerUser')
 $listener=RegistryValues 'SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' @('PortNumber')
}catch{$errors.Add(('Registry: '+(SafeError $_.Exception.Message)))}finally{if($machine){$machine.Dispose()}}
$rtl=$null
try {
 Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class AgentDeskReadOnlyOsVersion {
 [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
 public struct VersionInfo {
  public int Size,Major,Minor,Build,Platform;
  [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)]public string ServicePack;
 }
 [DllImport("ntdll.dll",CharSet=CharSet.Unicode)]private static extern int RtlGetVersion(ref VersionInfo version);
 public static int[] Read(){var value=new VersionInfo();value.Size=Marshal.SizeOf(typeof(VersionInfo));int code=RtlGetVersion(ref value);if(code!=0)throw new InvalidOperationException("RtlGetVersion failed: "+code);return new[]{value.Major,value.Minor,value.Build};}
}
'@
 $v=[AgentDeskReadOnlyOsVersion]::Read()
 $rtl=[ordered]@{major=$v[0];minor=$v[1];build=$v[2]}
}catch{$errors.Add(('Native Windows version: '+(SafeError $_.Exception.Message)))}
$dll=InspectFile (Join-Path ([Environment]::SystemDirectory) 'termsrv.dll')
$kernel=InspectFile (Join-Path ([Environment]::SystemDirectory) 'kernel32.dll')
$app=$null
$parent1=Split-Path $PSScriptRoot -Parent
$parent2=if($parent1){Split-Path $parent1 -Parent}else{$null}
foreach($candidate in @($PSScriptRoot,$parent1,$parent2,(Join-Path $PSScriptRoot 'AgentDesk'))){
 if($candidate -and (Test-Path -LiteralPath (Join-Path $candidate 'tools\setup\AgentDesk.BackendSetup.exe') -PathType Leaf)){$app=$candidate;break}
}
$setup=$null;$backend=$null;$profile=$null
if($app){
 $setup=ReadHelper $app 'AgentDesk.Setup.exe' @('--preflight','--json')
 $backend=ReadHelper $app 'AgentDesk.BackendSetup.exe' @('--inspect')
 $manifest=Join-Path $app 'vendor\termwrap\backend-manifest.json'
 if(Test-Path -LiteralPath $manifest){try{$profile=Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json}catch{$errors.Add((SafeError $_.Exception.Message))}}
}
$snapshot=[ordered]@{exists=$false;status=$null;installMode=$null;userOptedExperimental=$null;termsrvHash=$null;acceptanceStatus=$null}
$state=Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)) 'MultiSessionSeat\state.json'
if(Test-Path -LiteralPath $state -PathType Leaf){
 $snapshot.exists=$true
 try{
  if((Get-Item -LiteralPath $state).Length -gt 65536){throw 'Existing state file is too large.'}
  $saved=Get-Content -LiteralPath $state -Raw | ConvertFrom-Json
  $snapshot.status=(SafeReport $saved).status
  if($saved.PSObject.Properties['installMode']){$snapshot.installMode=(SafeReport $saved).installMode}
  if($saved.PSObject.Properties['userOptedExperimental']){$snapshot.userOptedExperimental=(SafeReport $saved).userOptedExperimental}
  if($saved.PSObject.Properties['termsrvHash']){$snapshot.termsrvHash=(SafeReport $saved).termsrvHash}
  if($saved.PSObject.Properties['acceptanceStatus']){$snapshot.acceptanceStatus=(SafeReport $saved).acceptanceStatus}
 }catch{$snapshot['readError']=SafeError $_.Exception.Message}
}
$selfTest=[ordered]@{exists=$false;status=$null;termsrvHash=$null;singleSeatVerified=$null;twoSeatVerified=$null;verifiedAtUtc=$null}
$receipt=Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'AgentDesk\experimental-verification.json'
if(Test-Path -LiteralPath $receipt -PathType Leaf){
 $selfTest.exists=$true
 try{
  if((Get-Item -LiteralPath $receipt).Length -gt 65536){throw 'Self-test receipt is too large.'}
  $parsedReceipt=Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json
  $selfTest.status=(SafeReport $parsedReceipt).status
  $selfTest.termsrvHash=(SafeReport $parsedReceipt).termsrvHash
  $selfTest.singleSeatVerified=(SafeReport $parsedReceipt).singleSeatVerified
  $selfTest.twoSeatVerified=(SafeReport $parsedReceipt).twoSeatVerified
  $selfTest.verifiedAtUtc=if($parsedReceipt.verifiedAtUtc -is [string] -and $parsedReceipt.verifiedAtUtc -cmatch '^20[0-9]{2}-[0-9]{2}-[0-9]{2}T[0-9:.]+(?:Z|[+-][0-9:]+)$'){$parsedReceipt.verifiedAtUtc}else{$null}
 }catch{$selfTest['readError']=SafeError $_.Exception.Message}
}
$targetHash=if($profile -and (SafeHash $profile.termsrvHash)){SafeHash $profile.termsrvHash}else{$expectedHash}
$windows=SafeWindows $windows
$service=[ordered]@{kind=(SafeProvider $service.ServiceDll)}
foreach($settings in @($policy,$groupPolicy,$listener)){
 foreach($key in @($settings.Keys)){$settings[$key]=SafeInt $settings[$key]}
}
$report=[ordered]@{
 schemaVersion=3;collectedAt=[DateTimeOffset]::Now.ToString('o');readOnly=$true
 process64Bit=[Environment]::Is64BitProcess;operatingSystem64Bit=[Environment]::Is64BitOperatingSystem
 registryWindows=$windows;nativeWindows=$rtl;termsrv=$dll;kernel32=$kernel
 expectedTermsrvSha256=$targetHash;termsrvMatchesProfile=($dll.sha256 -and $dll.sha256 -eq $targetHash)
 serviceProvider=$service;terminalServer=$policy;groupPolicy=$groupPolicy;listener=$listener
 appLocated=($null -ne $app);preflight=$setup;backendInspection=$backend
 existingBackendState=$snapshot;experimentalSelfTest=$selfTest
 errors=@($errors.ToArray())
}
$out=if($OutputPath){$OutputPath}else{Join-Path $PSScriptRoot 'AgentDesk-Compatibility-Report.json'}
$json=ConvertTo-Json -InputObject $report -Depth 16
[IO.File]::WriteAllText($out,$json,[Text.UTF8Encoding]::new($false))
Write-Host ('Registry build: '+$windows.CurrentBuildNumber+'.'+$windows.UBR)
if($rtl){Write-Host ('Native Windows: '+$rtl.major+'.'+$rtl.minor+'.'+$rtl.build)}
Write-Host ('termsrv.dll: '+$dll.fileVersion)
Write-Host ('Matches historical verified profile: '+$report.termsrvMatchesProfile)
if($setup -and $setup.report){Write-Host ('Preflight status: '+$setup.report.status)}
if($backend -and $backend.report){Write-Host ('Backend install mode: '+$backend.report.installMode)}
Write-Host ('Report saved: '+$out)
Write-Host 'This report uses typed, allowlisted fields. Review it before sharing.'
