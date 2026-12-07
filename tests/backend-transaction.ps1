param([string]$HelperFile)
# Run with Windows PowerShell 5.1. Only function definitions are loaded from Backend.ps1.
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot '..\vendor\termwrap\Backend.ps1'
$manifest = Get-Content -LiteralPath (Join-Path (Split-Path $source) 'backend-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
# The fixture owns temporary files under the current non-administrator.
# The shipped script sets its principals itself before any filesystem operation.
$fixtureOwner=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$machineWriters=@('S-1-5-18','S-1-5-32-544',$fixtureOwner)
$backendDirectorySddl="D:P(A;OICI;FA;;;$fixtureOwner)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;BU)(A;OICI;FRFX;;;NS)(A;OICI;RC;;;OW)"
$tokens = $null
$errors = $null
$scriptAst = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw "Cannot parse $source.`n$($errors -join "`n")" }
foreach ($definition in $scriptAst.EndBlock.Statements) {
    if ($definition -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $definition.Name -notin @('Read-Reg', 'Write-Reg')) {
        . ([scriptblock]::Create($definition.Extent.Text))
    }
}

function Assert-Equal($Actual, $Expected, [string]$Description) {
    if ($Actual -cne $Expected) { throw "$Description. Expected [$Expected], found [$Actual]." }
}

function Assert-Rejected([scriptblock]$Operation, [string]$Description) {
    try { & $Operation | Out-Null } catch { return }
    throw "$Description. The operation unexpectedly succeeded."
}

function New-Record([string]$Path, [string]$Name, [bool]$Exists, $Kind, $Value) {
    [pscustomobject]@{ path = $Path; name = $Name; exists = $Exists; kind = $Kind; value = $Value }
}

function Read-Reg([string]$Path, [string]$Name) {
    $record = $script:mockRegistry["$Path|$Name"]
    if ($null -eq $record) { throw "Unrecognized fixture registry key: $Path / $Name" }
    New-Record $Path $Name $record.exists $record.kind $record.value
}

function Write-Reg($Record) {
    $key = "$($Record.path)|$($Record.name)"
    if (!$script:mockRegistry.ContainsKey($key)) { throw "Unrecognized fixture registry key: $key" }
    if ($null -ne $script:mockWriteLimit -and $script:mockWrites.Count -ge $script:mockWriteLimit) {
        throw 'Fixture interruption during registry recovery.'
    }
    $copy = New-Record $Record.path $Record.name $Record.exists $Record.kind $Record.value
    $script:mockRegistry[$key] = $copy
    $script:mockWrites.Add($copy)
}

function New-Snapshot([string]$DllKind) {
    $dllValue = if ($DllKind -eq 'String') { $target } else { $originalDll }
    $original = @(
        (New-Record $serviceKey 'ServiceDll' $true $DllKind $dllValue),
        (New-Record $serverKey 'fDenyTSConnections' $true 'DWord' 1),
        (New-Record $serverKey 'fSingleSessionPerUser' $true 'DWord' 1),
        (New-Record $policyKey 'fSingleSessionPerUser' $false $null $null)
    )
    [pscustomobject]@{
        version = 1; status = 'Prepared'; preparedAt = '2026-12-06T00:01:00Z'; boot = '2026-12-06T00:00:00Z'
        termsrvHash = $manifest.termsrvHash; wrapper = $wrapper; original = $original
    }
}

function Use-PartialSnapshot($Snapshot) {
    $script:mockRegistry = @{}
    $script:mockWrites = [Collections.Generic.List[object]]::new()
    $script:mockWriteLimit = $null
    foreach ($record in $Snapshot.original) {
        $script:mockRegistry["$($record.path)|$($record.name)"] = New-Record $record.path $record.name $record.exists $record.kind $record.value
    }
    $script:mockRegistry["$serviceKey|ServiceDll"] = New-Record $serviceKey 'ServiceDll' $true 'ExpandString' $wrapper
    $script:mockRegistry["$serverKey|fSingleSessionPerUser"] = New-Record $serverKey 'fSingleSessionPerUser' $true 'DWord' 0
}

$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
$base = Join-Path $temp ('agentdesk-backend-' + [guid]::NewGuid().ToString('N'))
$stateFile = Join-Path $base 'state.json'
$wrapper = Join-Path $base 'TermWrap.dll'
$target = Join-Path $base 'System32\termsrv.dll'
# Framework GetTempPath can choose TMP while TEMP names a different runner directory.
# Use a private process variable so ExpandString tests describe this exact fixture.
$fixtureRootVariable = 'AGENTDESK_TRANSACTION_FIXTURE_ROOT'
$previousFixtureRoot = [Environment]::GetEnvironmentVariable($fixtureRootVariable, 'Process')
$originalDll = Join-Path ('%' + $fixtureRootVariable + '%') 'System32\termsrv.dll'
$serviceKey = 'Fixture\Services\TermService\Parameters'
$serverKey = 'Fixture\Control\Terminal Server'
$policyKey = 'Fixture\Policies\Terminal Services'
$fixtureSecurity=[Security.AccessControl.DirectorySecurity]::new()
$fixtureSecurity.SetSecurityDescriptorSddlForm($backendDirectorySddl)
$null=[IO.Directory]::CreateDirectory($base,$fixtureSecurity)

try {
    [Environment]::SetEnvironmentVariable($fixtureRootVariable, $base, 'Process')
    $snapshot = New-Snapshot 'ExpandString'
    Save-State $snapshot
    $saved = Get-Content -LiteralPath $stateFile -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-Equal $saved.status 'Prepared' 'Initial durable state'
    $snapshot.status = 'InstalledPendingReboot'
    Save-State $snapshot
    $saved = Get-Content -LiteralPath $stateFile -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-Equal $saved.status 'InstalledPendingReboot' 'Replacing durable state'
    $snapshot.status = 'RestoredPendingReboot'
    Save-State $snapshot
    $saved = Get-Content -LiteralPath $stateFile -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-Equal $saved.status 'RestoredPendingReboot' 'Second replacement of durable state'
    Assert-Equal $saved.original[0].value $originalDll 'ExpandString payload survives JSON writes'
    Assert-Equal $saved.original[1].value.GetType().FullName 'System.Int32' 'DWord stays numeric across JSON writes'
    Assert-Equal @(Get-ChildItem -LiteralPath $base -Filter 'state-*.tmp').Count 0 'Successful saves leave no temporary state files'

    $aclPath = Join-Path $base 'acl'
    $owner = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $other = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner($owner)
    $acl.SetAccessRuleProtection($true, $false)
    # Save-State creates and atomically replaces child files. Give those files the
    # same fixture principals instead of falling back to the process default DACL.
    $fixtureInheritance = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($owner, 'FullControl', $fixtureInheritance, 'None', 'Allow'))
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($other, 'ReadAndExecute', $fixtureInheritance, 'None', 'Allow'))
    $null = [IO.Directory]::CreateDirectory($aclPath, $acl)
    Assert-ProtectedDirectory $aclPath
    $writablePath = Join-Path $base 'acl-write'
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($other, 'WriteData', 'Allow'))
    $null = [IO.Directory]::CreateDirectory($writablePath, $acl)
    Assert-Rejected { Assert-ProtectedDirectory $writablePath } 'A real ACL granting an untrusted group WriteData must be rejected'

    & {
        $base = Join-Path $base 'initialized'
        # Keep intentionally unsafe fixture files inside this child directory.
        $stateFile = Join-Path $base 'state.json'
        $wrapper = Join-Path $base 'TermWrap.dll'
        Initialize-BackendDirectory
        Initialize-BackendDirectory
        $lock=Join-Path $base '.install.lock'
        $alias=Join-Path $base 'lock-alias'
        [IO.File]::WriteAllText($lock,'fixture')
        $null=New-Item -ItemType HardLink -Path $alias -Target $lock
        try { Assert-Rejected { Initialize-BackendDirectory } 'Maintenance rejects a multiply linked lock file' }
        finally { [IO.File]::Delete($alias) }
        $fileAcl = [Security.AccessControl.FileSecurity]::new()
        $fileAcl.SetOwner($owner)
        $fileAcl.SetAccessRuleProtection($true, $false)
        $fileAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($owner, 'FullControl', 'Allow'))
        $fileAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($other, 'WriteData', 'Allow'))
        $leaf = [IO.File]::Create((Join-Path $base 'state.json'), 4096, [IO.FileOptions]::None, $fileAcl)
        $leaf.Dispose()
        Assert-Rejected { Initialize-BackendDirectory } 'A writable state file inside a protected directory must be rejected'
    }

    foreach ($kind in @('ExpandString', 'String')) {
        $snapshot = New-Snapshot $kind
        Assert-RestorableSnapshot $snapshot
        Use-PartialSnapshot $snapshot
        $script:mockRegistry["$policyKey|fSingleSessionPerUser"] = New-Record $policyKey 'fSingleSessionPerUser' $true 'DWord' 2
        Assert-Rejected { Restore-Records $snapshot } 'An external change to the last value must preflight before writes'
        Assert-Equal $script:mockWrites.Count 0 'Divergent snapshot leaves all records untouched'
        Assert-Equal (Read-Reg $serviceKey 'ServiceDll').value $wrapper 'Preflight must leave the currently staged DLL alone'
        Assert-Equal (Read-Reg $policyKey 'fSingleSessionPerUser').value 2 'The external edit remains in place'

        Use-PartialSnapshot $snapshot
        Restore-Records $snapshot
        Assert-Equal $script:mockWrites.Count 2 'Only the two applied changes are reversed'
        $originalService = Read-Reg $serviceKey 'ServiceDll'
        Assert-Equal $originalService.kind $kind 'ServiceDll registry value kind is preserved'
        Assert-Equal $originalService.value $snapshot.original[0].value 'Original DLL value remains literal'
        $originalSetting = Read-Reg $serverKey 'fSingleSessionPerUser'
        Assert-Equal $originalSetting.kind 'DWord' 'Original policy kind is preserved'
        Assert-Equal $originalSetting.value.GetType().FullName 'System.Int32' 'Original policy value is numeric'
        Assert-Equal $originalSetting.value 1 'Original policy value is restored'
        Assert-Equal (Read-Reg $policyKey 'fSingleSessionPerUser').exists $false 'Untouched absent values are left absent'
        $script:mockWrites.Clear()
        Restore-Records $snapshot
        Assert-Equal $script:mockWrites.Count 0 'Recovery already applied is idempotent'
    }

    $snapshot = New-Snapshot 'ExpandString'
    Use-PartialSnapshot $snapshot
    $script:mockRegistry["$policyKey|fSingleSessionPerUser"] = New-Record $policyKey 'fSingleSessionPerUser' $true 'String' '0'
    Assert-Rejected { Restore-Records $snapshot } 'An unrelated String 0 cannot match an expected DWord 0'
    Assert-Equal $script:mockWrites.Count 0 'Mistyped installed value leaves all records untouched'

    $script:mockRegistry["$policyKey|fSingleSessionPerUser"] = New-Record $policyKey 'fSingleSessionPerUser' $true 'DWord' 0
    Restore-Records $snapshot
    Assert-Equal $script:mockWrites.Count 3 'Recovery reverses an applied policy that was originally absent'
    Assert-Equal (Read-Reg $policyKey 'fSingleSessionPerUser').exists $false 'Recovery restores absence for the applied policy value'

    Use-PartialSnapshot $snapshot
    $script:mockWriteLimit = 1
    Assert-Rejected { Complete-Restore $snapshot } 'A write failure must interrupt recovery'
    Assert-Equal $script:mockWrites.Count 1 'One change was restored before the interruption'
    $interrupted = Read-Snapshot
    Assert-Equal $interrupted.status 'Restoring' 'The snapshot records interrupted recovery'
    $script:mockWriteLimit = $null
    Complete-Restore $interrupted
    Assert-Equal $script:mockWrites.Count 2 'A resumed recovery writes only the remaining change'
    Assert-Equal (Read-Snapshot).status 'RestoredPendingReboot' 'Resumed recovery records completion'

    $invalidCases = @(
        { param($s) $s.version = 7 },
        { param($s) $s.status = 'UnrecognizedState' },
        { param($s) $s.wrapper = Join-Path $base 'other-wrapper.dll' },
        { param($s) $s.original = @($s.original[0], $s.original[0], $s.original[2], $s.original[3]) },
        { param($s) $s.original[0].value = Join-Path $base 'non-inbox.dll' },
        { param($s) $s.original[2].name = 'UntrackedValue' },
        { param($s) $s.original[2].kind = 'Binary' },
        { param($s) $s.original[2].value = '1' },
        { param($s) $s.original[2].exists = 'false' },
        { param($s) $s | Add-Member -MemberType NoteProperty -Name installMode -Value 'experimental' -Force },
        { param($s) $s | Add-Member -MemberType NoteProperty -Name installMode -Value 'experimental' -Force; $s | Add-Member -MemberType NoteProperty -Name userOptedExperimental -Value $false -Force },
        { param($s) $s | Add-Member -MemberType NoteProperty -Name installMode -Value 'verified' -Force; $s | Add-Member -MemberType NoteProperty -Name userOptedExperimental -Value $true -Force },
        { param($s) $s | Add-Member -MemberType NoteProperty -Name installMode -Value 'unknown' -Force },
        { param($s) $s | Add-Member -MemberType NoteProperty -Name actualTermsrvHash -Value ('A' * 64) -Force }
    )
    foreach ($mutate in $invalidCases) {
        $snapshot = New-Snapshot 'ExpandString'
        Use-PartialSnapshot $snapshot
        & $mutate $snapshot
        Assert-Rejected { Assert-RestorableSnapshot $snapshot } 'Unexpected snapshot content must be rejected'
        Assert-Rejected { Restore-Records $snapshot } 'Restore must validate caller-supplied snapshots'
        Assert-Equal $script:mockWrites.Count 0 'Malformed snapshot makes no writes'
    }

    # --- Real Install-Backend & Revalidate-ExperimentalBackend branch tests in isolated fixture ---
    & {
        $vendorFixture = Join-Path $base 'vendor-fixture'
        $x64Dir = Join-Path $vendorFixture 'x64'
        $null = New-Item -ItemType Directory -Path $x64Dir -Force
        $termWrapBytes = [Text.UTF8Encoding]::new($false).GetBytes('synthetic-termwrap-fixture-payload')
        $zydisBytes = [Text.UTF8Encoding]::new($false).GetBytes('synthetic-zydis-fixture-payload')
        [IO.File]::WriteAllBytes((Join-Path $x64Dir 'TermWrap.dll'), $termWrapBytes)
        [IO.File]::WriteAllBytes((Join-Path $x64Dir 'Zydis.dll'), $zydisBytes)
        $twHash = (Get-FileHash -LiteralPath (Join-Path $x64Dir 'TermWrap.dll') -Algorithm SHA256).Hash
        $zyHash = (Get-FileHash -LiteralPath (Join-Path $x64Dir 'Zydis.dll') -Algorithm SHA256).Hash

        $sysDir = Join-Path $base 'System32'
        $null = New-Item -ItemType Directory -Path $sysDir -Force
        $verifiedDll = Join-Path $sysDir 'termsrv.dll'
        [IO.File]::WriteAllBytes($verifiedDll, [Text.UTF8Encoding]::new($false).GetBytes('synthetic-verified-termsrv-v1'))
        $verifiedHash = (Get-FileHash -LiteralPath $verifiedDll -Algorithm SHA256).Hash

        $fixtureManifest = [ordered]@{
            version = 1
            termsrvHash = $verifiedHash
            verifiedTermsrvHashes = @($verifiedHash)
            componentVersion = 'TermWrap v0.7'
            files = @(
                [ordered]@{ path = 'x64/TermWrap.dll'; sha256 = $twHash },
                [ordered]@{ path = 'x64/Zydis.dll'; sha256 = $zyHash }
            )
        }
        [IO.File]::WriteAllText((Join-Path $vendorFixture 'backend-manifest.json'), ($fixtureManifest | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))

        $vendorRoot = $vendorFixture
        $base = Join-Path $base 'install-fixture'
        $null = New-Item -ItemType Directory -Path $base -Force
        $stateFile = Join-Path $base 'state.json'
        $wrapper = Join-Path $base 'TermWrap.dll'
        $target = $verifiedDll
        $script:fixtureBoot = [DateTimeOffset]::Parse('2026-12-06T01:00:00Z')
        $script:fixtureAuthentic = $true

        function Get-SystemBootTimeUtc { return $script:fixtureBoot }
        function Assert-WindowsTermsrv([string]$DllPath, [string]$RequiredExpectedHash) {
            Assert-NoReparse $DllPath -AllowHardLink
            if (![IO.File]::Exists($DllPath)) { throw 'Missing termsrv.dll.' }
            $actual = (Get-FileHash -LiteralPath $DllPath -Algorithm SHA256).Hash.ToUpperInvariant()
            if ($RequiredExpectedHash -and $actual -ine $RequiredExpectedHash) {
                throw 'Windows termsrv.dll changed before elevation completed.'
            }
            if (!$script:fixtureAuthentic) { throw 'Original Windows DLL signature is not valid.' }
            return $actual
        }
        function Reset-CleanRegistry([string]$ProviderValue, $PolicyDenyValue) {
            $script:mockRegistry = @{
                "$serviceKey|ServiceDll" = (New-Record $serviceKey 'ServiceDll' $true 'String' $ProviderValue)
                "$serverKey|fDenyTSConnections" = (New-Record $serverKey 'fDenyTSConnections' $true 'DWord' 1)
                "$serverKey|fSingleSessionPerUser" = (New-Record $serverKey 'fSingleSessionPerUser' $true 'DWord' 1)
                "$policyKey|fSingleSessionPerUser" = (New-Record $policyKey 'fSingleSessionPerUser' $false $null $null)
                "$policyKey|fDenyTSConnections" = if ($null -eq $PolicyDenyValue) { New-Record $policyKey 'fDenyTSConnections' $false $null $null } else { New-Record $policyKey 'fDenyTSConnections' $true 'DWord' $PolicyDenyValue }
            }
            $script:mockWrites = [Collections.Generic.List[object]]::new()
            $script:mockWriteLimit = $null
        }

        # 1. Verified mode succeeds and records verified mode & real hash
        Reset-CleanRegistry $target $null
        Install-Backend $false $verifiedHash
        $savedVerified = Read-Snapshot
        Assert-Equal $savedVerified.status 'InstalledPendingReboot' 'Verified install reaches InstalledPendingReboot'
        Assert-Equal $savedVerified.installMode 'verified' 'Verified install records verified mode'
        Assert-Equal $savedVerified.userOptedExperimental $false 'Verified install does not mark experimental'
        Assert-Equal $savedVerified.termsrvHash $verifiedHash 'Verified install records real termsrv hash'
        Assert-Equal $savedVerified.actualTermsrvHash $verifiedHash 'Verified install records actualTermsrvHash'
        Assert-Equal (Read-Reg $serviceKey 'ServiceDll').value $wrapper 'Verified install registers wrapper'

        # Restore verified install, then simulate post-restore reboot
        Complete-Restore (Read-Snapshot)
        Assert-Equal (Read-Snapshot).status 'RestoredPendingReboot' 'Verified restore reaches RestoredPendingReboot'
        Assert-Equal (Read-Reg $serviceKey 'ServiceDll').value $target 'Verified restore returns native DLL'
        # Before reboot after restore, new install must be rejected
        $script:fixtureBoot = [IO.File]::GetLastWriteTimeUtc($stateFile).AddSeconds(-5)
        Assert-Rejected { Install-Backend $false $verifiedHash } 'Install before rebooting after restore must be rejected'
        $script:fixtureBoot = [IO.File]::GetLastWriteTimeUtc($stateFile).AddSeconds(30)

        # 2. Switch termsrv.dll to an UNVERIFIED Windows build hash
        [IO.File]::WriteAllBytes($target, [Text.UTF8Encoding]::new($false).GetBytes('synthetic-unverified-windows-build-26200'))
        $unverifiedHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        if ($unverifiedHash -eq $verifiedHash) { throw 'Fixture hashes must differ.' }

        # Unverified build refuses default (non-experimental) install
        Reset-CleanRegistry $target $null
        Assert-Rejected { Install-Backend $false $unverifiedHash } 'Unverified build must be refused by default install'
        Assert-Equal $script:mockWrites.Count 0 'Refused default install makes zero registry writes'

        # Concurrent file change (stale expected hash) rejected even in experimental mode
        Assert-Rejected { Install-Backend $true $verifiedHash } 'Concurrent termsrv.dll change across UAC must be rejected'
        Assert-Equal $script:mockWrites.Count 0 'Concurrent file change makes zero registry writes'

        # Group Policy fDenyTSConnections=1 rejected even in experimental mode
        Reset-CleanRegistry $target 1
        Assert-Rejected { Install-Backend $true $unverifiedHash } 'Policy-disabled RDP must be rejected in experimental mode'
        Assert-Equal $script:mockWrites.Count 0 'Policy conflict makes zero registry writes'

        # Third-party provider conflict rejected even in experimental mode
        Reset-CleanRegistry (Join-Path $base 'thirdparty.dll') $null
        Assert-Rejected { Install-Backend $true $unverifiedHash } 'Third-party provider conflict must be rejected in experimental mode'
        Assert-Equal $script:mockWrites.Count 0 'Third-party conflict makes zero registry writes'

        # Invalid Windows DLL Authenticode signature rejected even in experimental mode
        Reset-CleanRegistry $target $null
        $script:fixtureAuthentic = $false
        Assert-Rejected { Install-Backend $true $unverifiedHash } 'Invalid Windows termsrv.dll signature must be rejected in experimental mode'
        Assert-Equal $script:mockWrites.Count 0 'Invalid signature makes zero registry writes'
        $script:fixtureAuthentic = $true

        # 3. Explicit experimental install succeeds even when termsrv.dll is a WinSxS-style HardLink,
        # while backend directory hard links remain rejected!
        $winSxsBacking = Join-Path $base 'WinSxS-termsrv.dll'
        [IO.File]::Copy($target, $winSxsBacking, $true)
        [IO.File]::Delete($target)
        $null = New-Item -ItemType HardLink -Path $target -Target $winSxsBacking
        Assert-NoReparse $target -AllowHardLink
        Assert-Rejected { Assert-NoReparse $target } 'Default Assert-NoReparse must still reject HardLink for backend files'
        Reset-CleanRegistry $target $null
        foreach($leaf in @((Join-Path $vendorRoot 'backend-manifest.json'), (Join-Path $x64Dir 'TermWrap.dll'), (Join-Path $x64Dir 'Zydis.dll'))){
            $secondLink=$leaf+'.linked'
            $null=New-Item -ItemType HardLink -Path $secondLink -Target $leaf
            try {
                Assert-Rejected { Install-Backend $true $unverifiedHash } "Installation must reject a linked package leaf $leaf"
                Assert-Rejected { Assert-NoReparse $leaf -AllowHardLink } 'The native DLL exception cannot apply to another path'
                Assert-Equal $script:mockWrites.Count 0 'Rejected package link leaves registry untouched'
            } finally { [IO.File]::Delete($secondLink) }
        }
        Install-Backend $true $unverifiedHash
        $savedExp = Read-Snapshot
        Assert-Equal $savedExp.status 'InstalledPendingReboot' 'Experimental install reaches InstalledPendingReboot'
        Assert-Equal $savedExp.installMode 'experimental' 'Experimental install records experimental mode'
        Assert-Equal $savedExp.userOptedExperimental $true 'Experimental install records explicit user opt-in'
        Assert-Equal $savedExp.acceptanceStatus 'pending_local_selftest' 'Experimental install starts pending local self-test'
        Assert-Equal $savedExp.termsrvHash $unverifiedHash 'Experimental install records real termsrv hash (never faked)'
        Assert-Equal $savedExp.actualTermsrvHash $unverifiedHash 'Experimental install records actualTermsrvHash'
        Assert-Equal $savedExp.original[0].value $target 'Experimental install preserves original native DLL snapshot'

        # 4. Windows Update drift -> Revalidate-ExperimentalBackend preserves original snapshot & updates real hash
        [IO.File]::WriteAllBytes($target, [Text.UTF8Encoding]::new($false).GetBytes('synthetic-windows-update-build-26201'))
        $updatedHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        Assert-Rejected { Revalidate-ExperimentalBackend $unverifiedHash } 'Revalidation rejects stale expected hash'
        Revalidate-ExperimentalBackend $updatedHash
        $revalidated = Read-Snapshot
        Assert-Equal $revalidated.termsrvHash $updatedHash 'Revalidation records new real termsrv hash'
        Assert-Equal $revalidated.installMode 'experimental' 'Revalidation keeps experimental mode'
        Assert-Equal $revalidated.acceptanceStatus 'pending_local_selftest' 'Revalidation resets acceptance to pending_local_selftest'
        Assert-Equal $revalidated.original[0].value $target 'Revalidation preserves original ServiceDll snapshot'

        # External registry drift must refuse revalidation
        $script:mockRegistry["$serverKey|fSingleSessionPerUser"] = New-Record $serverKey 'fSingleSessionPerUser' $true 'DWord' 9
        Assert-Rejected { Revalidate-ExperimentalBackend $updatedHash } 'Revalidation refuses diverged registry'
        $script:mockRegistry["$serverKey|fSingleSessionPerUser"] = New-Record $serverKey 'fSingleSessionPerUser' $true 'DWord' 0

        # 5. Restore succeeds from experimental snapshot regardless of unknown Windows build
        [IO.Directory]::Move($vendorFixture, $vendorFixture+'.unavailable')
        Complete-Restore (Read-Snapshot)
        Assert-Equal (Read-Snapshot).status 'RestoredPendingReboot' 'Restore from experimental snapshot succeeds'
        Assert-Equal (Read-Reg $serviceKey 'ServiceDll').value $target 'Restore returns original ServiceDll'
        Assert-Equal (Read-Reg $serverKey 'fSingleSessionPerUser').value 1 'Restore returns original fSingleSessionPerUser'
    }

    $helperFile = if ($HelperFile) { $HelperFile } else { Join-Path $PSScriptRoot '..\tools\setup\AgentDesk.BackendSetup.exe' }
    if (![IO.File]::Exists($helperFile)) { throw 'Build AgentDesk.BackendSetup.exe before running this test.' }
    $helper = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($helperFile)).GetType('Program', $true)
    $privateStatic = [Reflection.BindingFlags]'Static, NonPublic'
    # Read-only comparison against the inbox cmdlet using the actual x64 Windows DLL.
    & {
        $target=Join-Path ([Environment]::SystemDirectory) 'termsrv.dll'
        $signatureType=$helper.Assembly.GetType('WindowsSystemBinary',$true)
        $isAuthentic=$signatureType.GetMethod('IsAuthentic',$privateStatic)
        $signature=Get-AuthenticodeSignature -LiteralPath $target
        $trusted=$signature.Status -eq 'Valid' -and $signature.IsOSBinary
        Assert-Equal $isAuthentic.Invoke($null,[object[]]@($target.PSObject.BaseObject)) $trusted 'Framework agrees with the OS signature policy on native termsrv'
        if($trusted){
            $trustedHash=(Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
            Assert-Equal (Assert-WindowsTermsrv $target $trustedHash) $trustedHash 'Transaction authenticates the same signed native DLL'
        }
    }
    # Extend only the private ACL policy of this isolated fixture assembly.
    # Verify first that the production principals exclude the calling account.
    $machineWritersField=$helper.GetField('MachineWriters',[Reflection.BindingFlags]'Static,NonPublic')
    $fixturePrincipals=$machineWritersField.GetValue($null)
    if($fixtureOwner -notin @('S-1-5-18','S-1-5-32-544') -and $fixturePrincipals.Contains($fixtureOwner)){
        throw 'Production ACL check trusts an interactive caller SID.'
    }
    if(!$fixturePrincipals.Contains($fixtureOwner)){
        $productionAcl=$helper.GetMethod('ProtectedAccess',$privateStatic)
        $example=[Security.AccessControl.DirectorySecurity]::new()
        $example.SetOwner([Security.Principal.SecurityIdentifier]::new($fixtureOwner))
        $example.SetAccessRuleProtection($true,$false)
        $example.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($owner,'FullControl','Allow'))
        Assert-Equal $productionAcl.Invoke($null,[object[]]@($example)) $false 'A caller-owned and writable machine directory is rejected'
    }
    $null=$fixturePrincipals.Add($fixtureOwner)
    $trustedSnapshot = $helper.GetMethod('TrustedSnapshot', $privateStatic)
    $protectedAccess = $helper.GetMethod('ProtectedAccess', $privateStatic)
    $rebooted = $helper.GetMethod('RebootedAfterRestore', $privateStatic)
    if (!$trustedSnapshot -or $trustedSnapshot.GetParameters().Count -ne 2 -or !$protectedAccess -or !$rebooted) {
        throw 'Build the current Framework setup helper before testing its snapshot and reboot checks.'
    }

    & {
        $base = $aclPath
        $stateFile = Join-Path $base 'state.json'
        $wrapper = Join-Path $base 'TermWrap.dll'
        # These identifiers are JSON fixture data. Registry access still uses the in-memory mocks.
        $serviceKey = 'SYSTEM\CurrentControlSet\Services\TermService\Parameters'
        $serverKey = 'SYSTEM\CurrentControlSet\Control\Terminal Server'
        $policyKey = 'SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
        $fileAcl = [Security.AccessControl.FileSecurity]::new()
        $fileAcl.SetOwner($owner)
        $fileAcl.SetAccessRuleProtection($true, $false)
        $fileAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($owner, 'FullControl', 'Allow'))
        $file = [IO.File]::Create($stateFile, 4096, [IO.FileOptions]::None, $fileAcl)
        $file.Dispose()
        $pathArguments = [object[]]@($stateFile.PSObject.BaseObject, $target.PSObject.BaseObject)

        foreach ($status in @('Prepared', 'Restoring')) {
            $snapshot = New-Snapshot 'String'
            $snapshot.status = $status
            Save-State $snapshot
            $accepted = $trustedSnapshot.Invoke($null, $pathArguments)
            if ($null -eq $accepted) { throw "Framework helper rejected a protected $status snapshot." }
            $statusField = $accepted.GetType().GetField('Status', [Reflection.BindingFlags]'Instance, Public, NonPublic')
            if (!$statusField) { throw 'Framework helper snapshot is missing its Status field.' }
            Assert-Equal ($statusField.GetValue($accepted)) $status 'Framework helper returns the validated snapshot status'
        }

        $invalidGuiSnapshots = [ordered]@{
            'wrapper path' = { param($s) $s.wrapper = Join-Path $base 'other-wrapper.dll' }
            'hash format' = { param($s) $s.termsrvHash = 'z' * 64 }
            'typed policy value' = { param($s) $s.original[2].value = '1' }
            'typed existence flag' = { param($s) $s.original[2].exists = 'true' }
            'unknown native DLL path' = { param($s) $s.original[0].value = Join-Path $base 'unknown.dll' }
            'experimental without user opt-in' = { param($s) $s | Add-Member -MemberType NoteProperty -Name installMode -Value 'experimental' -Force; $s | Add-Member -MemberType NoteProperty -Name userOptedExperimental -Value $false -Force }
            'verified with experimental flag' = { param($s) $s | Add-Member -MemberType NoteProperty -Name installMode -Value 'verified' -Force; $s | Add-Member -MemberType NoteProperty -Name userOptedExperimental -Value $true -Force }
        }
        foreach ($case in $invalidGuiSnapshots.GetEnumerator()) {
            $snapshot = New-Snapshot 'String'
            & ($case.Value) $snapshot
            Save-State $snapshot
            Assert-Equal ($null -eq $trustedSnapshot.Invoke($null, $pathArguments)) $true "Framework helper rejects invalid $($case.Key)"
        }

        # Framework helper accepts valid experimental snapshot AND legacy v0.9 snapshot
        $expSnap = New-Snapshot 'String'
        $expSnap.status = 'InstalledPendingReboot'
        $expSnap.termsrvHash = '1' * 64
        $expSnap | Add-Member -MemberType NoteProperty -Name installMode -Value 'experimental' -Force
        $expSnap | Add-Member -MemberType NoteProperty -Name userOptedExperimental -Value $true -Force
        $expSnap | Add-Member -MemberType NoteProperty -Name actualTermsrvHash -Value ('1' * 64) -Force
        Save-State $expSnap
        $parsedExp = $trustedSnapshot.Invoke($null, $pathArguments)
        if ($null -eq $parsedExp) { throw 'Framework helper rejected a valid experimental snapshot.' }

        # EvaluatePlan matrix tests on compiled BackendSetup.exe
        $evalPlan = $helper.GetMethod('EvaluatePlan', $privateStatic)
        $planInputsType = $helper.GetNestedType('PlanInputs', [Reflection.BindingFlags]'NonPublic, Public')
        if (!$evalPlan -or !$planInputsType) { throw 'BackendSetup is missing EvaluatePlan/PlanInputs.' }
        function Invoke-Plan([hashtable]$Fields) {
            $obj = [Activator]::CreateInstance($planInputsType)
            foreach ($k in $Fields.Keys) {
                $field = $planInputsType.GetField($k, [Reflection.BindingFlags]'Instance, Public, NonPublic')
                if (!$field) { throw "Missing PlanInputs field: $k" }
                $field.SetValue($obj, $Fields[$k])
            }
            return $evalPlan.Invoke($null, [object[]]@($obj))
        }
        $targetHash = $helper.GetField('TargetHash', [Reflection.BindingFlags]'Static, NonPublic, Public').GetValue($null)
        $unknownHash = 'A' * 64
        $pVerified = Invoke-Plan @{ PackageValid=$true; IsX64=$true; TermsrvExists=$true; TermsrvAuthentic=$true; ActualTermsrvHash=$targetHash; ProviderNative=$true }
        Assert-Equal $pVerified['canInstall'] $true 'EvaluatePlan: verified build allows normal install'
        Assert-Equal $pVerified['canExperimentalInstall'] $false 'EvaluatePlan: verified build does not need experimental branch'
        Assert-Equal $pVerified['supportedBuild'] $true 'EvaluatePlan: verified build sets supportedBuild=true'

        $pUnverified = Invoke-Plan @{ PackageValid=$true; IsX64=$true; TermsrvExists=$true; TermsrvAuthentic=$true; ActualTermsrvHash=$unknownHash; ProviderNative=$true }
        Assert-Equal $pUnverified['canInstall'] $false 'EvaluatePlan: unverified build refuses default install'
        Assert-Equal $pUnverified['canExperimentalInstall'] $true 'EvaluatePlan: unverified build allows explicit experimental opt-in'
        Assert-Equal $pUnverified['supportedBuild'] $false 'EvaluatePlan: unverified build keeps supportedBuild=false'
        Assert-Equal $pUnverified['compatibilityCategory'] 'unverified_experimental_eligible' 'EvaluatePlan: classifies unverified build distinctly'

        foreach ($badField in @('PackageValid','IsX64','TermsrvAuthentic','ProviderNative')) {
            $argsMap = @{ PackageValid=$true; IsX64=$true; TermsrvExists=$true; TermsrvAuthentic=$true; ActualTermsrvHash=$unknownHash; ProviderNative=$true }
            $argsMap[$badField] = $false
            $pBad = Invoke-Plan $argsMap
            Assert-Equal $pBad['canInstall'] $false "EvaluatePlan: $badField=false blocks normal install"
            Assert-Equal $pBad['canExperimentalInstall'] $false "EvaluatePlan: $badField=false blocks experimental install"
        }
        $pPolicy = Invoke-Plan @{ PackageValid=$true; IsX64=$true; TermsrvExists=$true; TermsrvAuthentic=$true; ActualTermsrvHash=$unknownHash; ProviderNative=$true; PolicyBlocksRdp=$true }
        Assert-Equal $pPolicy['canExperimentalInstall'] $false 'EvaluatePlan: policy fDenyTSConnections=1 blocks experimental install'

        # Restore remains available even if vendor payload is missing/corrupt AND Windows updated termsrv.dll!
        $pRestoreMissingPayload = Invoke-Plan @{
            PackageValid=$false; PackageError='Missing payload'; IsX64=$true; TermsrvExists=$true; TermsrvAuthentic=$true
            ActualTermsrvHash=('B' * 64); ProviderInstalled=$true; SnapshotFileExists=$true; SavedSnapshot=$parsedExp
            InstalledComponentsValid=$true; RebootedAfterInstall=$true
        }
        Assert-Equal $pRestoreMissingPayload['canRestore'] $true 'EvaluatePlan: restore stays available without install payload or verified build'
        Assert-Equal $pRestoreMissingPayload['experimentalDeploymentAccepted'] $false 'EvaluatePlan: Windows update drift invalidates experimental deployment'
        Assert-Equal $pRestoreMissingPayload['windowsUpdateDrift'] $true 'EvaluatePlan: detects Windows update drift'

        $pExpReady = Invoke-Plan @{
            PackageValid=$true; IsX64=$true; TermsrvExists=$true; TermsrvAuthentic=$true
            ActualTermsrvHash=('1' * 64); ProviderInstalled=$true; SnapshotFileExists=$true; SavedSnapshot=$parsedExp
            InstalledComponentsValid=$true; InstalledRegistryMatches=$true; RebootedAfterInstall=$true
        }
        Assert-Equal $pExpReady['experimentalDeploymentAccepted'] $true 'EvaluatePlan: accepts consistent experimental installation'
        Assert-Equal $pExpReady['verifiedDeploymentAccepted'] $false 'EvaluatePlan: experimental install is never mislabeled verified'
        Assert-Equal $pExpReady['canRestore'] $true 'EvaluatePlan: experimental install remains restorable'

        foreach($fieldName in @('TermsrvAuthentic','IsX64','RebootedAfterInstall','InstalledRegistryMatches','InstalledComponentsValid','PackageValid')){
            $fields=@{PackageValid=$true; IsX64=$true; TermsrvExists=$true; TermsrvAuthentic=$true;
                ActualTermsrvHash=('1'*64); ProviderInstalled=$true; SnapshotFileExists=$true; SavedSnapshot=$parsedExp;
                InstalledComponentsValid=$true; InstalledRegistryMatches=$true; RebootedAfterInstall=$true}
            $fields[$fieldName]=$false
            $blocked=Invoke-Plan $fields
            Assert-Equal $blocked['experimentalDeploymentAccepted'] $false "Ready flag must honor $fieldName"
            Assert-Equal $blocked['canRestore'] $true "Recovery remains available if $fieldName fails"
        }

        # Reject free-form plan text, unexpected registry values and report file names
        # from the shareable JSON and copied prompt, including values with no known path prefix.
        $canary='UNEXPECTED-PRIVATE-FIXTURE-VALUE'
        $badPlan=[Collections.Generic.Dictionary[string,object]]::new()
        foreach($key in @('reason','blockingReasons','osSummary','termsrvFileVersion','actualTermsrvHash',
                          'compatibilityCategory','installMode','serviceProvider','unexpectedField')) { $badPlan[$key]=$canary }
        $rawRegistry=[Collections.Generic.Dictionary[string,object]]::new()
        foreach($key in @('EditionID','InstallationType','ProductName','DisplayVersion','CurrentBuildNumber','UBR')) { $rawRegistry[$key]=$canary }
        $badPlan['registryWindows']=$rawRegistry
        $reportMethod=$helper.GetMethod('BuildSanitizedReport',$privateStatic)
        $promptMethod=$helper.GetMethod('BuildAdaptationPrompt',$privateStatic)
        $report=$reportMethod.Invoke($null,[object[]]@($badPlan))
        $reportJson=ConvertTo-Json -InputObject $report -Depth 12
        if($reportJson.Contains($canary)){throw 'Free-form diagnostic value leaked into the export'}
        $prompt=$promptMethod.Invoke($null,[object[]]@($badPlan,($canary+'.json')))
        if($prompt.Contains($canary)){throw 'Free-form diagnostic value leaked into the clipboard prompt'}
        $providerMethod=$helper.GetMethod('ReportProvider',$privateStatic)
        Assert-Equal $providerMethod.Invoke($null,[object[]]@($canary)) 'other' 'Unrecognized provider paths never enter a report'

        $openChecked=$helper.GetMethod('OpenCheckedFile', $privateStatic)
        $linkTarget=Join-Path $base 'linked-package-component.bin'
        [IO.File]::WriteAllText($linkTarget,'fixture')
        $alias=$linkTarget+'.alias'
        $null=New-Item -ItemType HardLink -Path $alias -Target $linkTarget
        try {
            Assert-Rejected { $openChecked.Invoke($null,[object[]]@($linkTarget)) } 'Framework rejects linked package/component files at open'
        } finally { [IO.File]::Delete($alias) }

        # Exercise the compiled, payload-independent restore using the real registry API,
        # rooted at a disposable HKCU subtree rather than the machine hive.
        $restore=$helper.GetMethod('RestoreOriginalRegistry',$privateStatic)
        $hiveName='Software\AgentDeskRestoreFixture-'+[guid]::NewGuid().ToString('N')
        $hive=[Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($hiveName)
        try {
            $policyFixture=$hive.CreateSubKey('ReportFixture')
            try {
                $policyFixture.SetValue('fDenyTSConnections',$canary,[Microsoft.Win32.RegistryValueKind]::String)
                $safeDword=$helper.GetMethod('ReportDword',$privateStatic)
                Assert-Equal ($null -eq $safeDword.Invoke($null,[object[]]@($policyFixture,'fDenyTSConnections'))) $true 'Non-DWORD registry text is omitted'
            } finally { $policyFixture.Dispose() }
            $saved=New-Snapshot 'ExpandString'
            $saved.status='InstalledPendingReboot'
            $saved.termsrvHash='7'*64
            Save-State $saved
            foreach($rec in $saved.original){
                $installed=Get-InstalledRecord $rec
                $key=$hive.CreateSubKey($rec.path)
                try { $key.SetValue($rec.name,$installed.value,[Microsoft.Win32.RegistryValueKind]$installed.kind) }
                finally { $key.Dispose() }
            }
            $snapshotDigest=(Get-FileHash -LiteralPath $stateFile -Algorithm SHA256).Hash
            $argsRestore=[object[]]@($hive.PSObject.BaseObject,$base.PSObject.BaseObject,$target.PSObject.BaseObject,('A'*64))
            Assert-Rejected { $restore.Invoke($null,$argsRestore) } 'Restore must stay bound to the pre-UAC snapshot'
            $argsRestore[3]=$snapshotDigest
            $diverged=$hive.OpenSubKey($serverKey,$true)
            try {
                $diverged.SetValue('fSingleSessionPerUser',9,[Microsoft.Win32.RegistryValueKind]::DWord)
                Assert-Rejected { $restore.Invoke($null,$argsRestore) } 'Native restore preflights all records before writing'
                Assert-Equal (Read-Snapshot).status 'InstalledPendingReboot' 'Diverged target preserves original snapshot'
                $diverged.SetValue('fSingleSessionPerUser',0,[Microsoft.Win32.RegistryValueKind]::DWord)
            } finally { $diverged.Dispose() }
            $restore.Invoke($null,$argsRestore)
            $done=Read-Snapshot
            Assert-Equal $done.status 'RestoredPendingReboot' 'Native restore completes without vendor files'
            # Compare fields individually because different JSON serializers may order keys differently.
            foreach($rec in $saved.original){
                $key=$hive.OpenSubKey($rec.path)
                try {
                    Assert-Equal ($key.GetValueNames() -contains $rec.name) $rec.exists 'Native restore preserves existence'
                    if($rec.exists){
                        Assert-Equal $key.GetValueKind($rec.name).ToString() $rec.kind 'Native restore preserves type'
                        Assert-Equal $key.GetValue($rec.name,$null,[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) $rec.value 'Native restore preserves literal value'
                    }
                } finally { $key.Dispose() }
            }
            foreach($record in $saved.original){
                $match=@($done.original | Where-Object { $_.path -eq $record.path -and $_.name -eq $record.name })
                Assert-Equal $match.Count 1 'Native restore keeps the original target'
                Assert-Equal (Test-SameRecord $match[0] $record) $true 'Native restore retains original snapshot data'
            }
        } finally {
            $hive.Dispose()
            [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($hiveName,$false)
        }

        Assert-Equal $protectedAccess.Invoke($null, [object[]]@($fileAcl)) $true 'Framework helper accepts a trusted fixture ACL'
        # Make an in-memory descriptor with a foreign owner. Windows does not let
        # this test process assign that ownership to an actual file.
        $fileAcl.SetOwner($other)
        Assert-Equal $protectedAccess.Invoke($null, [object[]]@($fileAcl)) $false 'Framework helper rejects an untrusted owner'
        $fileAcl.SetOwner($owner)
        $fileAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($other, 'WriteData', 'Allow'))
        [IO.File]::Delete($stateFile)
        $file = [IO.File]::Create($stateFile, 4096, [IO.FileOptions]::None, $fileAcl)
        $content = [Text.UTF8Encoding]::new($false).GetBytes(((New-Snapshot 'String') | ConvertTo-Json -Depth 12))
        $file.Write($content, 0, $content.Length)
        $file.Dispose()
        $actualAcl = [IO.File]::GetAccessControl($stateFile)
        Assert-Equal $protectedAccess.Invoke($null, [object[]]@($actualAcl)) $false 'Fixture snapshot really has a writable leaf ACL'
        Assert-Equal ($null -eq $trustedSnapshot.Invoke($null, $pathArguments)) $true 'Framework helper rejects a writable snapshot leaf in a protected directory'
    }

    $written = [DateTimeOffset]::Parse('2026-12-06T00:05:00Z')
    $observed = $written.AddMinutes(1)
    Assert-Equal $rebooted.Invoke($null, [object[]]@($written.AddSeconds(1), $written, $observed)) $true 'Framework helper accepts a reboot one second after recovery'
    Assert-Equal $rebooted.Invoke($null, [object[]]@($written.AddSeconds(-1), $written, $observed)) $false 'Framework helper keeps recovery pending on the same boot'
    Assert-Equal $rebooted.Invoke($null, [object[]]@($written, $written, $observed)) $false 'Framework helper requires an unambiguous later boot'
    Assert-Equal $rebooted.Invoke($null, [object[]]@($observed.AddSeconds(1), $written, $observed)) $false 'Framework helper rejects future boot data'
    Assert-Equal $rebooted.Invoke($null, [object[]]@($null, $written, $observed)) $false 'Framework helper keeps recovery pending without WMI data'
    Write-Host 'Backend transaction and Framework preflight checks pass in isolated fixtures.'
} finally {
    [Environment]::SetEnvironmentVariable($fixtureRootVariable, $previousFixtureRoot, 'Process')
    $resolved = [IO.Path]::GetFullPath($base)
    if ([IO.Directory]::GetParent($resolved).FullName -ne $temp -or
        [IO.Path]::GetFileName($resolved) -notmatch '^agentdesk-backend-[a-f0-9]{32}$') {
        throw 'Refusing to remove a path outside the temporary fixture directory.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
