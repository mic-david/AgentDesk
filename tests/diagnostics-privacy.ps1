#Requires -Version 5.1
$ErrorActionPreference='Stop'
# Load only projection functions; never execute the registry/helper collector.
$path=Join-Path (Split-Path $PSScriptRoot -Parent) 'tools\diagnostics\Collect-Compatibility.ps1'
$tokens=$null;$parseErrors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($path,[ref]$tokens,[ref]$parseErrors)
if($parseErrors.Count){throw 'Diagnostic collector has PowerShell syntax errors.'}
$names=@('SafeError','SafeInt','SafeHash','SafeEnum','SafeVersion','SafeWindows','SafeProvider','SafeReport')
foreach($definition in $ast.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst]},$false)){
 if($names -contains $definition.Name){Invoke-Expression $definition.Extent.Text}
}
function Check($condition,[string]$name){if(!$condition){throw ('Privacy check failed: '+$name)}}
$canary='PRIVATE_DIAGNOSTIC_CANARY'
$bad=[pscustomobject]@{
 status=$canary;installMode=$canary;reason=$canary;stderr=$canary
 termsrvHash=$canary;termsrvFileVersion=$canary;packageValid=$canary
 nativeBuild=$canary;unknownProperty=$canary;userSid=$canary;bootstrapToken=$canary
 registryWindows=[pscustomobject]@{ProductName=$canary;EditionID=$canary;InstallationType=$canary;CurrentBuildNumber=$canary;UBR=$canary;DisplayVersion=$canary}
}
$output=SafeReport $bad | ConvertTo-Json -Depth 8
Check (!$output.Contains($canary)) 'unknown strings and nested values omitted'
Check ((SafeError $canary) -eq 'read_failed') 'errors contain no raw messages'
Check ((SafeProvider ('Z:\private\'+$canary+'\custom.dll')) -eq 'other') 'provider path not exported'
$hash='AB'*32
$good=[pscustomobject]@{status='unverifiedBuild';installMode='experimental';termsrvHash=$hash;termsrvFileVersion='10.0.26100.9949 (WinBuild.160101.0800)';packageValid=$true;nativeBuild=26200;requiredSeatCount=2;verifiedSeatCount=1;allocationGated=$true;registryWindows=[pscustomobject]@{CurrentBuildNumber='26200';UBR=7840;EditionID='Professional';DisplayVersion='25H2';InstallationType='Client'}}
$clean=SafeReport $good
Check ($clean.status -eq 'unverifiedBuild' -and $clean.packageValid -eq $true) 'typed status and boolean survive'
Check ($clean.nativeBuild -eq 26200 -and $clean.registryWindows.UBR -eq 7840) 'numeric versions survive'
Check ($clean.termsrvHash -ceq $hash -and $clean.termsrvFileVersion -ceq '10.0.26100.9949') 'hash and numeric DLL version survive'
Check ($clean.requiredSeatCount -eq 2 -and $clean.verifiedSeatCount -eq 1 -and $clean.allocationGated) 'capacity readiness remains visible'
Check ($null -eq (SafeInt -1) -and $null -eq (SafeHash ('A'*63))) 'invalid typed data omitted'
Write-Host 'Diagnostic privacy projection checks passed (9).'
