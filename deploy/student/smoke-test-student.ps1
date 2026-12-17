param(
    [string]$PublishDir = '',
    [int]$StartupTimeoutSeconds = 120,
    [switch]$DedicatedInteractiveTestAccount
)

# Student client smoke test: launches the published Exam.Student.exe exactly the way
# it will run on a fresh exam machine (a dedicated standard test account,
# no .NET SDK/runtime installed on PATH). Each scenario verifies that the WPF
# login window loads on the original desktop without starting an exam process.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File deploy\student\smoke-test-student.ps1 -DedicatedInteractiveTestAccount
# Use a test Windows account: changing LOCALAPPDATA does not isolate Windows known folders.
# Note: Windows Defender may delay the very first start of a freshly built exe; if a
# scenario times out, simply run the script again before drawing conclusions.

$ErrorActionPreference = 'Stop'

$repo = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if (-not $PublishDir) { $PublishDir = Join-Path $repo (Join-Path 'artifacts\student\win-x64' 'publish') }
$PublishDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PublishDir)
$exe = Join-Path $PublishDir 'Exam.Student.exe'
if (-not (Test-Path $exe)) {
    throw "published exe not found: $exe (run publish-student.ps1 first)"
}

$failures = New-Object System.Collections.Generic.List[string]

# ---------------------------------------------------------------------------
# Static layout assertions (same guarantees as the publish script, re-checked here
# because the smoke command must be reusable against any candidate folder).
# ---------------------------------------------------------------------------
function Assert-True([bool]$condition, [string]$message) {
    if (-not $condition) { throw "layout check failed: $message" }
}

# The .NET SDK embeds app.manifest into the exe as a Win32 resource (no separate file).
# asInvoker = runs with a standard account (S16); PerMonitorV2 = sharp at 100/125/150% (S17).
$exeBytes = [System.IO.File]::ReadAllBytes($exe)
$exeText = [System.Text.Encoding]::UTF8.GetString($exeBytes)
Assert-True ($exeText -match 'PerMonitorV2') "embedded manifest lacks PerMonitorV2 (S17 scaling)"
Assert-True ($exeText -match 'asInvoker') "embedded manifest lacks asInvoker (S16 standard account)"
$sqliteCandidates = @(
    (Join-Path $PublishDir 'e_sqlite3.dll'),
    (Join-Path $PublishDir (Join-Path 'runtimes\win-x64\native' 'e_sqlite3.dll'))
) | Where-Object { Test-Path $_ }
Assert-True (@($sqliteCandidates).Count -gt 0) "native SQLite missing"
Assert-True (Test-Path (Join-Path $PublishDir 'PresentationFramework.dll')) "self-contained runtime missing"
Assert-True $DedicatedInteractiveTestAccount.IsPresent "use -DedicatedInteractiveTestAccount in a fresh Windows test account"
Assert-True (-not (Test-Path -LiteralPath (Join-Path $PublishDir 'server.json'))) "use an unconfigured test publish directory; existing server.json must be preserved"

# ---------------------------------------------------------------------------
# Launch scenarios with isolated per-user state.
# ---------------------------------------------------------------------------
function Invoke-Scenario([string]$name, [string[]]$configLines) {
    $configPath = Join-Path $PublishDir 'server.json'
    $configPlaced = $false
    $process = $null
    try {
        if ($configLines) {
            $config = [System.IO.File]::Open($configPath, [System.IO.FileMode]::CreateNew)
            $configPlaced = $true
            try {
                $bytes = [System.Text.Encoding]::UTF8.GetBytes(($configLines -join [Environment]::NewLine))
                $config.Write($bytes, 0, $bytes.Length)
            } finally { $config.Dispose() }
        }

        $process = Start-Process -FilePath $exe -WorkingDirectory $PublishDir -PassThru

        $deadline = [DateTime]::UtcNow.AddSeconds($StartupTimeoutSeconds)
        $windowLoaded = $false
        while ([DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 500
            if ($process.HasExited) { break }
            $process.Refresh()
            $windowLoaded = $process.MainWindowHandle -ne [IntPtr]::Zero -and $process.WaitForInputIdle(1000)
            if ($windowLoaded) { break }
        }

        if ($process.HasExited) {
            $failures.Add("$name : process exited early with code $($process.ExitCode)")
            return
        }
        if (-not $windowLoaded) {
            $failures.Add("$name : login window did not open within $StartupTimeoutSeconds s")
            return
        }
        $examChild = Get-CimInstance Win32_Process -Filter ("ParentProcessId=" + $process.Id) |
            Where-Object { $_.ExecutablePath -eq $exe -and $_.CommandLine -like '*--exam-desktop *' }
        if ($examChild) {
            $failures.Add("$name : exam desktop started before login")
            return
        }
    } finally {
        # The test never submits credentials. End only this test's login process.
        try {
            if ($null -ne $process -and -not $process.HasExited) {
                $process.Kill()
                if (-not $process.WaitForExit(10000)) { throw "$name : test login process did not exit" }
            }
        } finally {
            if ($configPlaced -and (Test-Path -LiteralPath $configPath)) { Remove-Item -LiteralPath $configPath -Force }
        }
    }
    Write-Host "PASS $name (login window loaded; no exam desktop before login)"
}

Invoke-Scenario 'no-config'   $null
Invoke-Scenario 'valid-config' @('{ "formatVersion": 1, "host": "192.0.2.10", "port": 5001, "certificateSha256": "0000000000000000000000000000000000000000000000000000000000000000" }')
Invoke-Scenario 'invalid-config' @('{ "formatVersion": 1, "host": "192.0.2.10", "port": 0 }')

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "FAIL $_" }
    exit 1
}
Write-Host 'smoke test: all scenarios passed'
exit 0
