#!/usr/bin/env bash
# Checks for T-FIE-05: the verify scripts, docs/VERIFICATION-MATRIX.md and the README link.
# Usage, from the repository root: bash scripts/check-verification.sh [--skip-real-run]
# The real run executes scripts/verify.sh against the installed .NET SDK.
# The failure checks put a stub `dotnet` first on PATH; no real command is broken.
set -uo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

failures=0
pass() { echo "PASS: $*"; }
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

matrix=docs/VERIFICATION-MATRIX.md

# README links to the matrix with link text containing "verification matrix".
if grep -Eiq '\[[^]]*verification matrix[^]]*\]\(\.?/?docs/VERIFICATION-MATRIX\.md\)' README.md; then
    pass "README links to $matrix"
else
    fail "README has no relative link to $matrix with text 'verification matrix'"
fi

# Matrix header and exactly the six platform rows.
if [ ! -f "$matrix" ]; then
    fail "$matrix is missing"
else
    header="$(grep -E '^\|' "$matrix" | head -n 1 | tr -d ' ')"
    if [ "$header" = "|Platform|Architecture|Status|SDK|Commit|Tests|Notes|" ]; then
        pass "matrix columns"
    else
        fail "matrix header is '$header'"
    fi

    rows="$(grep -E '^\|' "$matrix" | tail -n +3)"
    actual="$(echo "$rows" | awk -F'|' '{gsub(/^ +| +$/, "", $2); gsub(/^ +| +$/, "", $3); print $2 " " $3}' | sort)"
    expected="$(printf '%s\n' 'Linux ARM64' 'Linux x64' 'Windows ARM64' 'Windows x64' 'macOS ARM64' 'macOS x64' | sort)"
    if [ "$actual" = "$expected" ]; then
        pass "matrix has exactly the six platform rows"
    else
        fail "matrix rows are: $(echo "$actual" | tr '\n' ',')"
    fi

    while IFS='|' read -r _ platform arch status sdk commit tests _notes; do
        trim() { echo "$1" | sed -E 's/^ +| +$//g'; }
        name="$(trim "$platform") $(trim "$arch")"
        status="$(trim "$status")"; sdk="$(trim "$sdk")"; commit="$(trim "$commit")"; tests="$(trim "$tests")"
        case "$status" in
            "Verified natively")
                if [[ "$sdk" =~ ^[0-9]+\.[0-9]+\.[0-9]+ ]] && [[ "$commit" =~ ^\`?[0-9a-f]{40}\`?$ ]] && [[ "$tests" =~ ^[0-9]+ ]]; then
                    hash="${commit//\`/}"
                    if git cat-file -e "$hash^{commit}" 2>/dev/null; then
                        pass "$name verified natively with SDK $sdk, commit $hash, tests $tests"
                    else
                        fail "$name lists commit $hash that is not in this repository"
                    fi
                else
                    fail "$name is Verified natively but lacks SDK, commit or test count"
                fi
                ;;
            "Unverified") pass "$name unverified" ;;
            *) fail "$name has status '$status'" ;;
        esac
    done <<< "$rows"
fi

# A stub dotnet that logs each call and fails the command named in FAIL_AT.
stub_dir="$(mktemp -d)"
trap 'rm -rf "$stub_dir"' EXIT
cat > "$stub_dir/dotnet" <<'STUB'
#!/usr/bin/env bash
echo "$*" >> "$STUB_LOG"
if [ "${1:-}" = "--version" ]; then echo "0.0.0-stub"; exit 0; fi
if [ "${1:-}" = "${FAIL_AT:-}" ]; then exit 3; fi
exit 0
STUB
chmod +x "$stub_dir/dotnet"

expected_order="restore Fieri.slnx
build Fieri.slnx -c Release --no-restore
test Fieri.slnx -c Release --no-build"

check_script() {
    local label="$1"; shift
    local log="$stub_dir/log"

    : > "$log"
    out="$(PATH="$stub_dir:$PATH" STUB_LOG="$log" FAIL_AT="" "$@" 2>&1)"; code=$?
    if [ "$code" -eq 0 ] && [ "$(grep -v -- '--version' "$log")" = "$expected_order" ]; then
        pass "$label runs restore, build, test in order and exits 0"
    else
        fail "$label success run: exit $code, calls: $(tr '\n' ';' < "$log")"
    fi
    for label_name in SDK OS Architecture Commit; do
        if ! echo "$out" | grep -q "^$label_name: "; then fail "$label prints no '$label_name:' line"; fi
    done

    for step in restore build test; do
        : > "$log"
        PATH="$stub_dir:$PATH" STUB_LOG="$log" FAIL_AT="$step" "$@" > /dev/null 2>&1; code=$?
        last="$(tail -n 1 "$log" | cut -d' ' -f1)"
        if [ "$code" -ne 0 ] && [ "$last" = "$step" ]; then
            pass "$label exits $code when $step fails and runs nothing after it"
        else
            fail "$label with failing $step: exit $code, last call '$last'"
        fi
    done
}

check_script "verify.sh" bash scripts/verify.sh
if command -v pwsh > /dev/null 2>&1; then
    check_script "verify.ps1" pwsh -NoProfile -File scripts/verify.ps1
else
    echo "NOTE: pwsh not installed; verify.ps1 not exercised on this machine"
fi

# Real run against the installed SDK: exit 0 and report lines match this machine.
if [ "${1:-}" != "--skip-real-run" ]; then
    out="$(bash scripts/verify.sh 2>&1)"; code=$?
    if [ "$code" -eq 0 ]; then pass "real verify.sh run exits 0"; else fail "real verify.sh run exited $code"; echo "$out" | tail -n 30; fi
    os_name="$(uname -s)"
    case "$os_name" in MINGW*|MSYS*|CYGWIN*|Windows_NT) os_name="Windows" ;; esac
    for line in "SDK: $(dotnet --version)" "OS: $os_name" "Architecture: $(uname -m)" "Commit: $(git rev-parse HEAD)"; do
        if echo "$out" | grep -qxF "$line"; then pass "report line '$line'"; else fail "report line '$line' missing"; fi
    done
    echo "$out" | grep -E '^(Passed!|Failed!)' || true
fi

if [ "$failures" -ne 0 ]; then
    echo "$failures check(s) failed"
    exit 1
fi
echo "All checks passed"
