#Requires -Version 7.2
param([string]$OutputRoot, [switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') { throw 'Build in Windows x64 PowerShell.' }
if (!$OutputRoot) { $OutputRoot = $source }
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:MSBuildEnableWorkloadResolver = 'false'
function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program exited with $LASTEXITCODE ($($Arguments -join ' '))" }
}

$components = [ordered]@{
    'AgentDesk.Broker' = 'release/broker-v09'
    'AgentDesk.Mcp' = 'release/mcp-v06'
    'AgentDesk.Launcher' = 'release/launcher'
    'AgentDesk.Setup' = 'tools/setup'
}
Push-Location -LiteralPath $source
try {
    foreach ($name in $components.Keys) {
        Invoke-Checked dotnet @('publish',"src/$name/$name.csproj",'-c','Release','--no-self-contained',
            '-p:NuGetAudit=false','-p:DebugSymbols=false','-p:DebugType=None','--nologo','-o',(Join-Path $OutputRoot $components[$name]))
    }
    & (Join-Path $PSScriptRoot 'backend-build.ps1') -OutputRoot $OutputRoot
    & (Join-Path $PSScriptRoot 'Build-BackendSetup.ps1') -OutputRoot $OutputRoot
    $sdkVersion = (& dotnet --version).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Could not find the selected SDK.' }
    $dotnetRoot = Split-Path (Get-Command dotnet.exe).Source -Parent
    $roslyn = Join-Path $dotnetRoot "sdk/$sdkVersion/Roslyn/bincore/csc.dll"
    $framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
    Invoke-Checked dotnet @($roslyn,'/nologo','/noconfig','/nostdlib+','/target:winexe','/platform:x64',
        '/optimize+','/deterministic+','/codepage:65001',"/reference:$framework/mscorlib.dll","/reference:$framework/System.dll",
        "/win32icon:$source/assets/brand/agentdesk.ico","/out:$OutputRoot/AgentDesk.exe",'src/AgentDesk.Bootstrap/Program.cs')
    if (!$SkipTests) {
        $projects = @('native/tests/Tests.csproj','acceptance/FixtureBuild/FixtureBuild.csproj') +
            @(Get-ChildItem 'tests/*/*.csproj' | Sort-Object FullName | ForEach-Object FullName)
        # One restore/build graph avoids repeating the broker and core builds for every test runner.
        $work = Join-Path $source '.build/public-release-tests'
        [IO.Directory]::CreateDirectory($work) | Out-Null
        $sln = Join-Path $work 'Tests.sln'
        [IO.File]::WriteAllText($sln,"Microsoft Visual Studio Solution File, Format Version 12.00`r`nGlobal`r`nEndGlobal`r`n")
        $references = @('native/src/AiDesktopSeat.Core/AiDesktopSeat.Core.csproj') +
            @('Broker','Core','PagefileTrial','RendererTrial','Setup' | ForEach-Object { "src/AgentDesk.$_/AgentDesk.$_.csproj" })
        Invoke-Checked dotnet (@('sln',$sln,'add') + $projects + $references)
        Invoke-Checked dotnet @('build',$sln,'-c','Release','-m:1','--disable-build-servers','-p:NuGetAudit=false','--nologo')
        foreach ($project in $projects) {
            $name = [IO.Path]::GetFileNameWithoutExtension($project)
            if ($name -like '*HttpHarness' -or $name -eq 'FixtureBuild') { continue }
            Invoke-Checked dotnet @('run','--project',$project,'-c','Release','--no-build','--no-restore')
        }
        $broker = Join-Path $OutputRoot 'release/broker-v09/AgentDesk.Broker.dll'
        $mcp = Join-Path $OutputRoot 'release/mcp-v06/AgentDesk.Mcp.exe'
        $native = Join-Path $OutputRoot 'backend/release-v09/MultiSessionSeatHost.exe'
        Invoke-Checked python @('-B','native/tests/TestPublishedHost.py',$native,'--expect-protocol','6','--expect-operator')
        Invoke-Checked python @('-B','tests/broker_http.py',$broker)
        Invoke-Checked python @('-B','tests/launcher_current.py',$OutputRoot)
        Invoke-Checked python @('-B','tests/startup_reuse.py',$OutputRoot)
        Invoke-Checked python @('-B','tests/agent_integration.py',$broker,$mcp)
        Invoke-Checked python @('-B','tests/broker_http.py','tests/AgentDesk.CleanupHttpHarness/bin/Release/net8.0/AgentDesk.CleanupHttpHarness.dll')
        Invoke-Checked python @('-B','src/AgentDesk.Mcp/tests/smoke.py',$mcp,'--broker',$broker)
        Invoke-Checked python @('-B','src/AgentDesk.Mcp/tests/wake_http.py',$mcp,'tests/AgentDesk.WakeHttpHarness/bin/Release/net8.0/AgentDesk.WakeHttpHarness.dll')
        Invoke-Checked powershell.exe @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File','tests/backend-transaction.ps1','-HelperFile',(Join-Path $OutputRoot 'tools/setup/AgentDesk.BackendSetup.exe'))
        Invoke-Checked powershell.exe @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File','tests/diagnostics-privacy.ps1')
        Invoke-Checked python @('-B','tests/test_source_package.py')
        Invoke-Checked python @('-B','tests/test_portable_package.py')
        $monitorTests = @(Get-ChildItem -File 'tests/monitor-*.test.cjs' | Sort-Object Name | ForEach-Object FullName)
        Invoke-Checked node (@('--test') + $monitorTests)
    }
} finally { Pop-Location }
$publicVersion = (Get-Content -LiteralPath (Join-Path $source 'VERSION') -Raw).Trim()
Write-Host "AgentDesk v$publicVersion built in $OutputRoot"
