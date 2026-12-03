#!/usr/bin/env pwsh
# Restore, build and test Fieri.slnx, then report the SDK, OS, architecture and commit.
# Usage, from the repository root: pwsh -File scripts/verify.ps1
# Exits nonzero as soon as restore, build or test fails.
$ErrorActionPreference = 'Stop'

Set-Location (Split-Path -Parent $PSScriptRoot)

function Invoke-Step {
    param([string[]] $Arguments)
    Write-Host "==> dotnet $($Arguments -join ' ')"
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        Write-Host "FAILED (exit $LASTEXITCODE): dotnet $($Arguments -join ' ')"
        exit $LASTEXITCODE
    }
}

Invoke-Step @('restore', 'Fieri.slnx')
Invoke-Step @('build', 'Fieri.slnx', '-c', 'Release', '--no-restore')
Invoke-Step @('test', 'Fieri.slnx', '-c', 'Release', '--no-build')

if ($IsWindows -or $env:OS -eq 'Windows_NT') {
    $osName = 'Windows'
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
} else {
    $osName = (& uname -s).Trim()
    $arch = (& uname -m).Trim()
}

Write-Host ''
Write-Host "SDK: $((& dotnet --version).Trim())"
Write-Host "OS: $osName"
Write-Host "Architecture: $arch"
Write-Host "Commit: $((& git rev-parse --short HEAD).Trim())"
exit 0
