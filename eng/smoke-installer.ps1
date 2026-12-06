# Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
# All rights reserved.

#Requires -Version 7.0

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Leaf })]
    [string] $MsiPath,

    [switch] $VerifyAclRollback,

    [string] $LogDirectory = [IO.Path]::GetTempPath()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [System.Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'The installer smoke test must run from an elevated process.'
}

$resolvedMsi = (Resolve-Path -LiteralPath $MsiPath).Path
$startMenuFolder = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::CommonPrograms)) 'DB Backup Remote Sync'
$dataDirectory = Join-Path $env:ProgramData 'DB Backup Remote Sync'
$programDirectory = Join-Path $env:ProgramFiles 'DB Backup Remote Sync'
if ((Get-Service -Name 'DbBackupRemoteSync' -ErrorAction SilentlyContinue) -or
    (Test-Path -LiteralPath $dataDirectory) -or (Test-Path -LiteralPath $programDirectory) -or
    (Test-Path -LiteralPath $startMenuFolder)) {
    throw 'The smoke test requires a clean machine without DB Backup Remote Sync or its data.'
}

$logRoot = [IO.Path]::GetFullPath($LogDirectory)
[void] [IO.Directory]::CreateDirectory($logRoot)
$scenario = if ($VerifyAclRollback) { 'configured' } else { 'unconfigured' }
$installLog = Join-Path $logRoot "$scenario-install.log"
$uninstallLog = Join-Path $logRoot "$scenario-uninstall.log"
$installed = $false
$destination = $null
$configured = $false

function Invoke-Msi([string] $Operation, [string] $LogPath) {
    $process = Start-Process msiexec.exe `
        -ArgumentList @($Operation, ('"{0}"' -f $resolvedMsi), '/qn', '/norestart', '/l*v!', ('"{0}"' -f $LogPath)) `
        -WindowStyle Hidden -PassThru
    try {
        # The client exit code is the MSI result. Installer descendants may outlive it.
        if (-not $process.WaitForExit(120000)) {
            if (Test-Path -LiteralPath $LogPath -PathType Leaf) {
                Get-Content -LiteralPath $LogPath -Tail 35 -ErrorAction Continue | Out-Host
            }
            throw [TimeoutException]::new("MSI $Operation did not finish within two minutes. Log: $LogPath")
        }

        return $process.ExitCode
    }
    finally {
        $process.Dispose()
    }
}

function Get-DestinationDacl([string] $Path) {
    $acl = Get-Acl -LiteralPath $Path
    $sddl = $acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
    $dacl = [Security.AccessControl.RawSecurityDescriptor]::new($sddl).DiscretionaryAcl
    $bytes = [byte[]]::new($dacl.BinaryLength)
    $dacl.GetBinaryForm($bytes, 0)
    # Windows can refresh auto-inheritance flags when writing a DACL. Compare the ACEs
    # in order and check protection separately so permission changes still fail the test.
    return @{
        Aces = [Convert]::ToBase64String($bytes)
        Protected = $acl.AreAccessRulesProtected
        Sddl = $sddl
    }
}

try {
    Write-Host "Installing MSI for smoke test. Verify ACL rollback: $VerifyAclRollback."
    $installExitCode = Invoke-Msi '/i' $installLog
    Write-Host "MSI installation exited with code $installExitCode."
    if ($installExitCode -notin @(0, 3010)) {
        throw "MSI installation failed with exit code $installExitCode. Log: $installLog"
    }
    $installed = $true

    $service = Get-CimInstance Win32_Service -Filter "Name='DbBackupRemoteSync'"
    if ($null -eq $service) { throw 'The installed Windows service was not found.' }
    if ($service.StartMode -ne 'Auto') { throw "Unexpected service start mode: $($service.StartMode)" }
    if ($service.StartName -ne 'NT SERVICE\DbBackupRemoteSync') {
        throw "Unexpected service identity: $($service.StartName)"
    }

    $serviceRegistry = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\DbBackupRemoteSync'
    if ($serviceRegistry.DelayedAutoStart -ne 1) { throw 'Delayed automatic start was not configured.' }
    if (-not (Test-Path -LiteralPath (Join-Path $programDirectory 'DbBackup.RemoteSync.Service.exe'))) {
        throw 'The service executable was not installed.'
    }
    if (-not (Test-Path -LiteralPath (Join-Path $programDirectory 'DbBackup.RemoteSync.Configuration.exe'))) {
        throw 'The configuration executable was not installed.'
    }

    $startMenuShortcuts = @(Get-ChildItem -LiteralPath $startMenuFolder -Filter '*.lnk' -File)
    if ($startMenuShortcuts.Count -ne 2 -or
        $startMenuShortcuts.Name -notcontains 'Configuration.lnk' -or
        $startMenuShortcuts.Name -notcontains 'Uninstall.lnk') {
        throw 'The Start menu folder must contain Configuration and Uninstall shortcuts.'
    }

    if ($VerifyAclRollback) {
        $destination = Join-Path ([System.IO.Path]::GetTempPath()) "DbBackupRemoteSync-acl-$([guid]::NewGuid().ToString('N'))"
        $directory = New-Item -ItemType Directory -Path $destination
        $acl = Get-Acl -LiteralPath $directory.FullName
        $originalAcl = Get-DestinationDacl $destination
        $serviceSid = [Security.Principal.NTAccount]::new($service.StartName).Translate([Security.Principal.SecurityIdentifier])
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $serviceSid,
            [Security.AccessControl.FileSystemRights]'Modify, Synchronize',
            [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit',
            [Security.AccessControl.PropagationFlags]::None,
            [Security.AccessControl.AccessControlType]::Allow)
        $acl.AddAccessRule($rule)
        Set-Acl -LiteralPath $destination -AclObject $acl
        $grantedAcl = Get-DestinationDacl $destination
        if ($grantedAcl.Aces -ceq $originalAcl.Aces) { throw 'The managed service ACE was not added to the test destination.' }

        $backup = Join-Path $destination 'backup.sql'
        [IO.File]::WriteAllText($backup, 'test backup')
        $backupHash = (Get-FileHash -LiteralPath $backup).Hash
        $settings = Join-Path $dataDirectory 'settings.json'
        @{ schemaVersion = 1; destination = @{ localFolder = $destination }; schedule = @{ enabled = $false } } |
            ConvertTo-Json -Compress | Set-Content -LiteralPath $settings
        $journal = Join-Path $dataDirectory 'pending-destination-cleanup.json'
        Set-Content -LiteralPath $journal -Value '[]'
        $settingsHash = (Get-FileHash -LiteralPath $settings).Hash
        $journalHash = (Get-FileHash -LiteralPath $journal).Hash
        $configured = $true

        # Prevent journal deletion without giving Windows Installer an open handle to shut down.
        $rollbackLog = Join-Path $logRoot 'configured-rollback.log'
        $attributes = [IO.File]::GetAttributes($journal)
        [IO.File]::SetAttributes($journal, $attributes -bor [IO.FileAttributes]::ReadOnly)
        try {
            Write-Host 'Attempting uninstall with a read-only cleanup journal.'
            $attempt = Invoke-Msi '/x' $rollbackLog
            Write-Host "The induced uninstall failure exited with code $attempt."
        }
        finally {
            if (Test-Path -LiteralPath $journal -PathType Leaf) {
                [IO.File]::SetAttributes($journal, $attributes)
            }
        }
        if ($attempt -in @(0, 3010)) {
            $installed = $false
            throw "MSI unexpectedly uninstalled with an undeletable cleanup journal. Log: $rollbackLog"
        }
        $serviceLog = Join-Path $dataDirectory 'service.log'
        $cleanupFailed = (Test-Path -LiteralPath $serviceLog -PathType Leaf) -and
            (Select-String -Quiet -LiteralPath $serviceLog -Pattern 'Uninstall cleanup failed\..*pending-destination-cleanup\.json')
        $dataPreserved =
            (Test-Path -LiteralPath $settings -PathType Leaf) -and (Get-FileHash -LiteralPath $settings).Hash -eq $settingsHash -and
            (Test-Path -LiteralPath $journal -PathType Leaf) -and (Get-FileHash -LiteralPath $journal).Hash -eq $journalHash
        if ($attempt -ne 1603 -or -not (Get-Service -Name 'DbBackupRemoteSync' -ErrorAction SilentlyContinue) -or
            -not $cleanupFailed -or -not $dataPreserved -or
            (Get-DestinationDacl $destination).Sddl -cne $grantedAcl.Sddl) {
            throw "Failed uninstall did not preserve the service, active ACL, settings and journal. Exit code: $attempt. Log: $rollbackLog"
        }
    }
}
catch [TimeoutException] {
    # Windows Installer may still own the transaction, so do not start a second one.
    $installed = $false
    throw
}
finally {
    if ($installed) {
        Write-Host 'Uninstalling MSI and checking cleanup.'
        $exitCode = Invoke-Msi '/x' $uninstallLog
        Write-Host "MSI uninstall exited with code $exitCode."
        if ($exitCode -notin @(0, 3010)) {
            throw "MSI uninstall failed with exit code $exitCode. Log: $uninstallLog"
        }
        if (Get-Service -Name DbBackupRemoteSync -ErrorAction SilentlyContinue) {
            throw 'The Windows service remains after uninstall.'
        }
        if (Test-Path -LiteralPath $dataDirectory) {
            $remaining = @(Get-ChildItem -LiteralPath $dataDirectory -Force | ForEach-Object Name) -join ', '
            throw "The service ProgramData directory remains after uninstall. Remaining entries: [$remaining]. Log: $uninstallLog"
        }
        if (Test-Path -LiteralPath $startMenuFolder) {
            throw 'The Start menu folder remains after uninstall.'
        }
        if ($configured) {
            if (-not (Test-Path -LiteralPath $backup -PathType Leaf)) {
                throw 'The test backup is missing after the uninstall retry.'
            }
            if ((Get-FileHash -LiteralPath $backup).Hash -ne $backupHash) {
                throw 'The test backup changed during the uninstall retry.'
            }
            $afterAcl = Get-DestinationDacl $destination
            if ($afterAcl.Aces -cne $originalAcl.Aces -or $afterAcl.Protected -ne $originalAcl.Protected) {
                throw "Uninstall retry did not restore the original destination ACL. Original: $($originalAcl.Sddl). After granting the service rule: $($grantedAcl.Sddl). After retry: $($afterAcl.Sddl)."
            }
            if ($afterAcl.Sddl -cne $originalAcl.Sddl) {
                Write-Host "Destination ACEs and inheritance protection restored. DACL flags before: $($originalAcl.Sddl). After retry: $($afterAcl.Sddl)."
            }
            [IO.File]::Delete($backup)
            [IO.Directory]::Delete($destination)
        }
    }
}
