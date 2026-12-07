param([string]$OutputRoot, [switch]$SyncHashes)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$env:DOTNET_CLI_HOME=Join-Path $root '.dotnet-home'
$vendor=Join-Path $root 'vendor\termwrap'
$programCs=Join-Path $root 'src\AgentDesk.BackendSetup\Program.cs'

$expectedConstants=[ordered]@{
 'ScriptHash'   = (Get-FileHash -LiteralPath (Join-Path $vendor 'Backend.ps1') -Algorithm SHA256).Hash
 'ManifestHash' = (Get-FileHash -LiteralPath (Join-Path $vendor 'backend-manifest.json') -Algorithm SHA256).Hash
 'TermWrapHash' = (Get-FileHash -LiteralPath (Join-Path $vendor 'x64\TermWrap.dll') -Algorithm SHA256).Hash
 'ZydisHash'    = (Get-FileHash -LiteralPath (Join-Path $vendor 'x64\Zydis.dll') -Algorithm SHA256).Hash
}
$manifest=Get-Content -LiteralPath (Join-Path $vendor 'backend-manifest.json') -Raw -Encoding UTF8|ConvertFrom-Json
$expectedDlls=@{'x64/TermWrap.dll'=$expectedConstants.TermWrapHash; 'x64/Zydis.dll'=$expectedConstants.ZydisHash}
if(@($manifest.files).Count -ne $expectedDlls.Count){throw 'Unexpected backend manifest components.'}
foreach($entry in @($manifest.files)){
 $path=[string]$entry.path
 if(!$expectedDlls.ContainsKey($path) -or $entry.sha256 -ine $expectedDlls[$path]){
  throw "Backend manifest hash or path mismatch: $path"
 }
 $expectedDlls.Remove($path)
}
$sourceText=[IO.File]::ReadAllText($programCs,[Text.UTF8Encoding]::new($false))
$updatedText=$sourceText
foreach($key in $expectedConstants.Keys){
 $actualHash=$expectedConstants[$key]
 $pattern='(internal const string '+$key+' = ")([0-9A-Fa-f]{64})(";)'
 $match=[regex]::Match($updatedText,$pattern)
 if(!$match.Success){throw "Missing integrity constant $key in $programCs"}
 if($match.Groups[2].Value -ine $actualHash){
  if($SyncHashes){
   $updatedText=[regex]::Replace($updatedText,$pattern,('${1}'+$actualHash+'${3}'),1)
   Write-Host "Synced $key => $actualHash"
  }else{
   throw "Integrity constant $key in Program.cs ($($match.Groups[2].Value)) differs from actual file hash ($actualHash). Run Build-BackendSetup.ps1 -SyncHashes after intentional updates."
  }
 }
}
if($SyncHashes -and $updatedText -cne $sourceText){
 [IO.File]::WriteAllText($programCs,$updatedText,[Text.UTF8Encoding]::new($false))
}

$hostExe=(Get-Command dotnet.exe).Source
$compiler=& $hostExe --list-sdks | ForEach-Object {
 if($_ -match '^(8\.0\.\d+) \[(.+)\]$'){
  [pscustomobject]@{Version=[version]$matches[1];Path=(Join-Path $matches[2] ($matches[1]+'\Roslyn\bincore\csc.dll'))}
 }
} | Sort-Object Version -Descending | Select-Object -First 1
if(!$compiler){throw 'A .NET 8 SDK is required only on the build host.'}
$framework=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if(!$OutputRoot){$OutputRoot=$root}
$output=Join-Path $OutputRoot 'tools\setup'
$null=New-Item -ItemType Directory -Path $output -Force
$arguments=@($compiler.Path,'/nologo','/noconfig','/nostdlib+','/target:winexe','/platform:x64','/deterministic+','/optimize+','/codepage:65001')
foreach($name in @('mscorlib','System','System.Core','System.Management','System.Windows.Forms','System.Drawing','System.Web.Extensions')){
 $arguments+=('/reference:'+(Join-Path $framework ($name+'.dll')))
}
$arguments+=('/win32icon:'+(Join-Path $root 'assets\brand\agentdesk.ico'))
$arguments+=('/out:'+(Join-Path $output 'AgentDesk.BackendSetup.exe'))
$arguments+=$programCs
$arguments+=(Join-Path $root 'src\AgentDesk.BackendSetup\WindowsSystemBinary.cs')
& $hostExe @arguments
if($LASTEXITCODE -ne 0){throw 'Backend setup build failed.'}
