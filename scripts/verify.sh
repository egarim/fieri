#!/usr/bin/env bash
# Restore, build and test Fieri.slnx, then report the SDK, OS, architecture and commit.
# Usage, from the repository root: bash scripts/verify.sh
# Exits nonzero as soon as restore, build or test fails.
#
# T-FIE-67: whether it passes or fails, it also writes artifacts/verify-report.json (schemaVersion 1):
#   schemaVersion, platform (e.g. linux-x64, macos-arm64, windows-x64), os, arch, status ("passed" or "failed"),
#   sdk, commit, commands (each command that ran, with its exit code) and
#   tests { passed, failed, skipped, total }, summed from the summary lines `dotnet test` printed.
# The counts are null when no test summary was printed (restore or build failed, or the test host crashed).
# `fieri matrix-row artifacts/verify-report.json` turns the report into a docs/VERIFICATION-MATRIX.md row.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

report_dir="$repo_root/artifacts"
report="$report_dir/verify-report.json"
test_log="$(mktemp)"
trap 'rm -f "$test_log"' EXIT

json_string() {
    local s=$1
    s=${s//\\/\\\\}
    s=${s//\"/\\\"}
    s=${s//$'\t'/\\t}
    s=${s//$'\r'/\\r}
    s=${s//$'\n'/\\n}
    printf '"%s"' "$s"
}

os_name="$(uname -s)"
case "$os_name" in
    MINGW*|MSYS*|CYGWIN*|Windows_NT) os_name="Windows" ;;
esac
arch="$(uname -m)"
case "$os_name" in
    Linux) platform_os="linux" ;;
    Darwin) platform_os="macos" ;;
    Windows) platform_os="windows" ;;
    *) platform_os="$(printf '%s' "$os_name" | tr '[:upper:]' '[:lower:]')" ;;
esac
case "$arch" in
    x86_64|amd64|AMD64) platform_arch="x64" ;;
    aarch64|arm64|ARM64) platform_arch="arm64" ;;
    *) platform_arch="$(printf '%s' "$arch" | tr '[:upper:]' '[:lower:]')" ;;
esac
platform="$platform_os-$platform_arch"
sdk="$(dotnet --version 2>/dev/null || echo unknown)"
commit="$(git rev-parse --short HEAD 2>/dev/null || echo unknown)"

commands_json=""
tests_passed=null
tests_failed=null
tests_skipped=null
tests_total=null

# Sums the per-assembly summary lines of `dotnet test`, either the classic
#   "Passed!  - Failed:     0, Passed:   675, Skipped:    11, Total:   686, ..."
# or the terminal logger's "Test summary: total: 686, failed: 0, succeeded: 675, skipped: 11, ...".
# Leaves the counts null if neither appears.
count_tests() {
    local p=0 f=0 s=0 t=0 found=0 line
    while IFS= read -r line; do
        if [[ $line =~ Failed:[[:space:]]*([0-9]+),[[:space:]]*Passed:[[:space:]]*([0-9]+),[[:space:]]*Skipped:[[:space:]]*([0-9]+),[[:space:]]*Total:[[:space:]]*([0-9]+) ]]; then
            f=$((f + BASH_REMATCH[1])); p=$((p + BASH_REMATCH[2])); s=$((s + BASH_REMATCH[3])); t=$((t + BASH_REMATCH[4])); found=1
        fi
    done < "$test_log"
    if [[ $found -eq 0 ]]; then
        while IFS= read -r line; do
            if [[ $line =~ [Tt]est\ summary:[[:space:]]*total:[[:space:]]*([0-9]+),[[:space:]]*failed:[[:space:]]*([0-9]+),[[:space:]]*succeeded:[[:space:]]*([0-9]+),[[:space:]]*skipped:[[:space:]]*([0-9]+) ]]; then
                t=$((t + BASH_REMATCH[1])); f=$((f + BASH_REMATCH[2])); p=$((p + BASH_REMATCH[3])); s=$((s + BASH_REMATCH[4])); found=1
            fi
        done < "$test_log"
    fi
    if [[ $found -eq 1 ]]; then
        tests_passed=$p; tests_failed=$f; tests_skipped=$s; tests_total=$t
    fi
}

write_report() {
    local status=$1
    mkdir -p "$report_dir"
    {
        printf '{\n'
        printf '  "schemaVersion": 1,\n'
        printf '  "platform": %s,\n' "$(json_string "$platform")"
        printf '  "os": %s,\n' "$(json_string "$os_name")"
        printf '  "arch": %s,\n' "$(json_string "$arch")"
        printf '  "status": %s,\n' "$(json_string "$status")"
        printf '  "sdk": %s,\n' "$(json_string "$sdk")"
        printf '  "commit": %s,\n' "$(json_string "$commit")"
        printf '  "commands": [%s\n  ],\n' "$commands_json"
        printf '  "tests": { "passed": %s, "failed": %s, "skipped": %s, "total": %s }\n' \
            "$tests_passed" "$tests_failed" "$tests_skipped" "$tests_total"
        printf '}\n'
    } > "$report"
    echo "Report: artifacts/verify-report.json"
}

# Runs one step, records it in the report, and on failure writes a failed report and exits with its code.
run() {
    echo "==> $*"
    local code=0
    if [[ $1 == dotnet && $2 == test ]]; then
        "$@" 2>&1 | tee "$test_log" || code=$?
        count_tests
    else
        "$@" || code=$?
    fi
    [[ -n $commands_json ]] && commands_json+=","
    commands_json+=$'\n'"    { \"command\": $(json_string "$*"), \"exitCode\": $code }"
    if [[ $code -ne 0 ]]; then
        echo "FAILED (exit $code): $*"
        write_report failed
        exit "$code"
    fi
}

run dotnet restore Fieri.slnx
run dotnet build Fieri.slnx -c Release --no-restore
run dotnet test Fieri.slnx -c Release --no-build

# A run whose test summary could not be read, or that reports a failed test, is not a pass.
if [[ $tests_total == null || $tests_failed != 0 ]]; then
    echo "FAILED: dotnet test exited 0 but its summary was missing or reported failed tests."
    write_report failed
    exit 1
fi
write_report passed

echo
echo "SDK: $sdk"
echo "OS: $os_name"
echo "Architecture: $arch"
echo "Commit: $commit"
echo "Tests: $tests_passed passed, $tests_skipped skipped, $tests_failed failed, $tests_total total"
