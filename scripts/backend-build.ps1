param([string]$OutputRoot)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
if (!$OutputRoot) { $OutputRoot = $source }
$release = Join-Path $OutputRoot 'backend/release-v09'
$project = Join-Path $source 'native/src/AiDesktopSeat/AiDesktopSeat.csproj'
$profile = Join-Path $source 'native/rdp-connect.json'
$rdp = Get-Content -Raw -LiteralPath $profile | ConvertFrom-Json
if (@($rdp.PSObject.Properties.Name | Where-Object { $_ -notin 'Server','Port','EnableCredSsp' }).Count -or
    ![Net.IPAddress]::IsLoopback([Net.IPAddress]::Parse($rdp.Server)) -or
    $rdp.EnableCredSsp -isnot [bool] -or !$rdp.EnableCredSsp -or $rdp.Port -ne 3389) {
    throw 'Expected a local RDP profile with CredSSP and port 3389.'
}
& dotnet publish $project -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugSymbols=false -p:DebugType=None -p:NuGetAudit=false --nologo -o $release
if ($LASTEXITCODE -ne 0) { throw 'The desktop controller build failed.' }
Copy-Item -LiteralPath $profile -Destination (Join-Path $release 'rdp-connect.json') -Force
