$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$source=Get-Content -LiteralPath (Join-Path $root 'Test-CrossSeat.ps1') -Raw -Encoding UTF8
$start=$source.IndexOf('function Api(')
$end=$source.IndexOf('$opened=@()',$start)
if($start -lt 0 -or $end -lt 0){throw 'Could not locate the real checker transport seam.'}
$mock=@'
function Api([int]$Port,[string]$Path,$Body=$null){
 $entry=$state.sessions[$Port]
 switch -Wildcard ($Path){
  '/status' {return [pscustomobject]@{agentOnline=$true;sameAccountDifferentSessions=$true;hostUserSid='test-same-account';childSessionId=($Port-18000)}}
  '/selftest/open' {$entry.clicks=0;$entry.text='';return [pscustomobject]@{buttonX=10;buttonY=10;inputX=100;inputY=100}}
  '/mouse/click' {if($Body.x -eq 10){$entry.clicks++;if($state.leak){foreach($p in $state.sessions.Keys){if($p -ne $Port){$state.sessions[$p].clicks++}}}};return @{}}
  '/keyboard/type' {$entry.text=$Body.text;if($state.leak){foreach($p in $state.sessions.Keys){if($p -ne $Port){$state.sessions[$p].text=$Body.text}}};return @{}}
  '/selftest/read' {return [pscustomobject]@{clicks=$entry.clicks;inputText=$entry.text}}
  '/screenshot*' {return [pscustomobject]@{isAllBlack=$false;imageBase64='AA=='}}
  '/selftest/close' {return @{}}
  default {throw "Unknown simulated API: $Path"}
 }
}
'@
$runtime=Join-Path $PSScriptRoot 'checker-results'
$null=New-Item -Path $runtime -ItemType Directory -Force
$code=$source.Substring(0,$start)+$mock+"`n"+$source.Substring($end)
$code=$code.Replace('$runtime=Join-Path $PSScriptRoot ''runtime''','$runtime=$testOutput')
$testOutput=$runtime
foreach($leak in @($false,$true)){
 $state=@{leak=$leak;sessions=@{19001=@{clicks=0;text=''};19002=@{clicks=0;text=''}}}
 $failed=$false
 try{& ([scriptblock]::Create($code)) -Ports @(19001,19002)}catch{$failed=$true}
 $report=Get-Content -LiteralPath (Join-Path $runtime 'cross-seat-report.json') -Raw -Encoding UTF8|ConvertFrom-Json
 if(!$leak -and ($failed -or !$report.allPassed)){throw 'Real checker rejected isolated simulated transport.'}
 if($leak -and (!$failed -or $report.allPassed)){throw 'Real checker accepted intentionally leaked input.'}
 Write-Host "PASS real cross-seat checker with simulated leak=$leak"
}
Write-Host '2 cross-seat acceptance-checker tests passed (simulated transport only, not a real WTS-session test).'
