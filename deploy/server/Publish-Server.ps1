param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidateSet('win-x64', 'linux-x64', 'linux-arm64')][string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$destination = [IO.Path]::GetFullPath($OutputDirectory)
foreach ($component in @('Exam.Server', 'Exam.Management')) {
    $output = Join-Path $destination $component
    if (Test-Path -LiteralPath (Join-Path $output 'appsettings.json')) {
        throw "Publish to a new directory to preserve the existing deployment configuration: $output"
    }
}
foreach ($component in @('Exam.Server', 'Exam.Management')) {
    $output = Join-Path $destination $component
    & dotnet publish (Join-Path $repository "src/$component/$component.csproj") `
        --configuration Release --runtime $Runtime --self-contained true -p:RestoreLockedMode=true --output $output
    if ($LASTEXITCODE -ne 0) { throw "Publishing $component failed." }
}
if ($Runtime -like 'linux-*') {
    $files = @(
        'deploy/server/install-systemd.sh', 'deploy/server/linux.md',
        'deploy/server/appsettings.cluster.linux.example.json',
        'deploy/server/appsettings.business.linux.example.json',
        'deploy/server/appsettings.management.linux.example.json',
        'deploy/server/service-configuration.linux.example.json',
        'deploy/postgresql/scripts/archive-wal.sh', 'deploy/postgresql/scripts/initialize-standby.sh',
        'deploy/server-capacity.example.json', 'deploy/student-failover.example.json',
        'deploy/management/Export-AdminConnection.ps1', 'docs/high-availability-management.md',
        'docs/backup-and-failover-runbook.md', 'docs/cli-usage.md', 'docs/operations/single-server.md',
        'docs/database-migrations.md', '部署指南.md', '故障排查.md'
    )
    foreach ($relative in $files) {
        $target = Join-Path $destination $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $repository $relative) -Destination $target
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'linux.md') -Destination (Join-Path $destination '部署说明.md')
}
Write-Output "Published $Runtime server programs to $destination. Configure both appsettings.json files before installing services."
