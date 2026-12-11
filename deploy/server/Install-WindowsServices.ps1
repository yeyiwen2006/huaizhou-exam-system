[CmdletBinding(DefaultParameterSetName = 'Account')]
param(
    [Parameter(Mandatory = $true)][string]$DeploymentDirectory,
    [Parameter(Mandatory = $true, ParameterSetName = 'Account')][PSCredential]$ServiceCredential,
    [Parameter(Mandatory = $true, ParameterSetName = 'System')][switch]$UseLocalSystem,
    [Parameter(ParameterSetName = 'Account')][switch]$GrantPostgresServiceControl
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Run this installer on Windows.' }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this installer in an elevated PowerShell window.' }
$root = [IO.Path]::GetFullPath($DeploymentDirectory)
$serverDirectory = Join-Path $root 'Exam.Server'
$managementDirectory = Join-Path $root 'Exam.Management'
$server = [IO.File]::ReadAllText((Join-Path $serverDirectory 'appsettings.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json
$management = [IO.File]::ReadAllText((Join-Path $managementDirectory 'appsettings.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json
$businessName = [string]$server.ExamServer.WindowsServiceName
$managementName = [string]$management.Management.ServiceName
if ($businessName -ne [string]$management.Management.BusinessServiceName -or $businessName -eq $managementName) {
    throw 'The business service names must match, and management must use a separate service name.'
}
foreach ($name in @($businessName, $managementName)) {
    if ($name -notmatch '^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}$') { throw 'Invalid configured service name.' }
    if (Get-Service -Name $name -ErrorAction SilentlyContinue) { throw "Service already exists; it was not changed: $name" }
}
foreach ($path in @((Join-Path $serverDirectory 'Exam.Server.exe'), (Join-Path $managementDirectory 'Exam.Management.exe'))) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Published executable is missing: $path" }
}
$account = @{}
$sc = Join-Path $env:SystemRoot 'System32/sc.exe'
if ($PSCmdlet.ParameterSetName -eq 'Account') {
    $name = $ServiceCredential.UserName
    if ($name.StartsWith('.\', [StringComparison]::Ordinal)) { $name = [Environment]::MachineName + '\' + $name.Substring(2) }
    $sid = ([Security.Principal.NTAccount]::new($name)).Translate([Security.Principal.SecurityIdentifier])
    $account.Credential = [PSCredential]::new($name, $ServiceCredential.Password)
}
function Grant-ExamServiceAccess([string]$target, [int]$mask) {
    $lines = & $sc sdshow $target
    if ($LASTEXITCODE -ne 0) { throw "Unable to read service permissions: $target" }
    $sddl = ($lines | Where-Object { $_ -match '^D:' } | Select-Object -First 1).Trim()
    $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($sddl)
    $ace = [Security.AccessControl.CommonAce]::new([Security.AccessControl.AceFlags]::None,
        [Security.AccessControl.AceQualifier]::AccessAllowed, $mask, $sid, $false, $null)
    $descriptor.DiscretionaryAcl.InsertAce(0, $ace)
    & $sc sdset $target $descriptor.GetSddlForm([Security.AccessControl.AccessControlSections]::All) | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Unable to grant access to service: $target" }
}
if ($GrantPostgresServiceControl) {
    $postgresName = [string]$management.HighAvailability.PostgresServiceName
    if ($postgresName -notmatch '^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}$' -or $postgresName -in @($businessName, $managementName)) {
        throw 'Configure the independent HighAvailability.PostgresServiceName before granting service control.'
    }
    Get-Service -Name $postgresName -ErrorAction Stop | Out-Null
}
$created = [Collections.Generic.List[string]]::new()
try {
    $service = New-Service -Name $businessName -BinaryPathName ('"' + (Join-Path $serverDirectory 'Exam.Server.exe') + '"') `
        -DisplayName "Huaizhou Exam Business ($businessName)" -StartupType Manual @account
    $created.Add($businessName)
    $service.Dispose()
    $service = New-Service -Name $managementName -BinaryPathName ('"' + (Join-Path $managementDirectory 'Exam.Management.exe') + '"') `
        -DisplayName "Huaizhou Exam Management ($managementName)" -StartupType Automatic @account
    $created.Add($managementName)
    $service.Dispose()
    # Recover from two unexpected process exits. A clean stop and an isolated old
    # business service remain stopped. The empty final action ends the retry sequence.
    & $sc failure $managementName reset= 86400 actions= 'restart/5000/restart/30000//0' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Unable to set management service recovery actions.' }

    # Grant the management account query/start/stop rights on this business service.
    if ($PSCmdlet.ParameterSetName -eq 'Account') {
        Grant-ExamServiceAccess $businessName 0x34
        if ($GrantPostgresServiceControl) { Grant-ExamServiceAccess $postgresName 0x35 }
    }
} catch {
    for ($index = $created.Count - 1; $index -ge 0; $index--) {
        $name = $created[$index]
        & $sc delete $name | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning "Failed to undo the installation of $name (Windows exit $LASTEXITCODE)." }
    }
    throw
}
Write-Output "Installed $businessName (manual) and $managementName (automatic), without starting them."
Write-Output 'The service account needs Log on as a service and access to configured certificates, database, resources, state and log paths.'
