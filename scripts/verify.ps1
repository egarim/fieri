#!/usr/bin/env pwsh
# Restore, build and test Fieri.slnx, then report the SDK, OS, architecture and commit.
# Usage, from the repository root: pwsh -File scripts/verify.ps1
# Exits nonzero as soon as restore, build or test fails.
#
# T-FIE-67: whether it passes or fails, it also writes artifacts/verify-report.json (schemaVersion 1):
#   schemaVersion, platform (e.g. linux-x64, macos-arm64, windows-x64), os, arch, status ("passed" or "failed"),
#   sdk, commit, commands (each command that ran, with its exit code) and
#   tests { passed, failed, skipped, total }, summed from the summary lines `dotnet test` printed.
# The counts are null when no test summary was printed (restore or build failed, or the test host crashed).
# `fieri matrix-row artifacts/verify-report.json` turns the report into a docs/VERIFICATION-MATRIX.md row.
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

if ($IsWindows -or $env:OS -eq 'Windows_NT') {
    $osName = 'Windows'
    $platformOs = 'windows'
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
} else {
    $osName = (& uname -s).Trim()
    $arch = (& uname -m).Trim()
    $platformOs = switch ($osName) { 'Linux' { 'linux' } 'Darwin' { 'macos' } default { $osName.ToLowerInvariant() } }
}
$platformArch = switch -regex ($arch) {
    '^(x86_64|amd64|X64)$' { 'x64'; break }
    '^(aarch64|arm64|Arm64)$' { 'arm64'; break }
    default { $arch.ToLowerInvariant() }
}
$platform = "$platformOs-$platformArch"
$sdk = try { (& dotnet --version).Trim() } catch { 'unknown' }
$commit = try { (& git rev-parse --short HEAD).Trim() } catch { 'unknown' }

$commands = [System.Collections.Generic.List[object]]::new()
$tests = [ordered]@{ passed = $null; failed = $null; skipped = $null; total = $null }

# Sums the per-assembly summary lines of `dotnet test`, either the classic
#   "Passed!  - Failed:     0, Passed:   675, Skipped:    11, Total:   686, ..."
# or the terminal logger's "Test summary: total: 686, failed: 0, succeeded: 675, skipped: 11, ...".
# Leaves the counts null if neither appears.
function Measure-Tests {
    param([string[]] $Lines)
    $p = 0; $f = 0; $s = 0; $t = 0; $found = $false
    foreach ($line in $Lines) {
        if ($line -match 'Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)') {
            $f += [int]$Matches[1]; $p += [int]$Matches[2]; $s += [int]$Matches[3]; $t += [int]$Matches[4]; $found = $true
        }
    }
    if (-not $found) {
        foreach ($line in $Lines) {
            if ($line -match '[Tt]est summary:\s*total:\s*(\d+),\s*failed:\s*(\d+),\s*succeeded:\s*(\d+),\s*skipped:\s*(\d+)') {
                $t += [int]$Matches[1]; $f += [int]$Matches[2]; $p += [int]$Matches[3]; $s += [int]$Matches[4]; $found = $true
            }
        }
    }
    if ($found) {
        $tests.passed = $p; $tests.failed = $f; $tests.skipped = $s; $tests.total = $t
    }
}

function Write-Report {
    param([string] $Status)
    $reportDir = Join-Path $repoRoot 'artifacts'
    New-Item -ItemType Directory -Force -Path $reportDir | Out-Null
    $report = [ordered]@{
        schemaVersion = 1
        platform = $platform
        os = $osName
        arch = $arch
        status = $Status
        sdk = $sdk
        commit = $commit
        commands = @($commands)
        tests = $tests
    }
    $json = $report | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText((Join-Path $reportDir 'verify-report.json'), $json + "`n")
    Write-Host 'Report: artifacts/verify-report.json'
}

# Runs one step, records it in the report, and on failure writes a failed report and exits with its code.
function Invoke-Step {
    param([string[]] $Arguments)
    $command = "dotnet $($Arguments -join ' ')"
    Write-Host "==> $command"
    if ($Arguments[0] -eq 'test') {
        $lines = [System.Collections.Generic.List[string]]::new()
        # Merged stderr lines must not stop the script; the exit code decides.
        $ErrorActionPreference = 'Continue'
        & dotnet @Arguments 2>&1 | ForEach-Object { $text = "$_"; Write-Host $text; $lines.Add($text) }
        $code = $LASTEXITCODE
        Measure-Tests -Lines $lines
    } else {
        & dotnet @Arguments
        $code = $LASTEXITCODE
    }
    $commands.Add([ordered]@{ command = $command; exitCode = $code })
    if ($code -ne 0) {
        Write-Host "FAILED (exit $code): $command"
        Write-Report -Status 'failed'
        exit $code
    }
}

Invoke-Step @('restore', 'Fieri.slnx')
Invoke-Step @('build', 'Fieri.slnx', '-c', 'Release', '--no-restore')
Invoke-Step @('test', 'Fieri.slnx', '-c', 'Release', '--no-build')

# A run whose test summary could not be read, or that reports a failed test, is not a pass.
if ($null -eq $tests.total -or $tests.failed -ne 0) {
    Write-Host 'FAILED: dotnet test exited 0 but its summary was missing or reported failed tests.'
    Write-Report -Status 'failed'
    exit 1
}
Write-Report -Status 'passed'

Write-Host ''
Write-Host "SDK: $sdk"
Write-Host "OS: $osName"
Write-Host "Architecture: $arch"
Write-Host "Commit: $commit"
Write-Host "Tests: $($tests.passed) passed, $($tests.skipped) skipped, $($tests.failed) failed, $($tests.total) total"
exit 0
