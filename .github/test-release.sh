#!/usr/bin/env bash
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"; release="$here/release.sh"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
csproj="$tmp/src/Zion.AppGateway/Zion.AppGateway.csproj"
mkdir -p "$(dirname "$csproj")"
fails=0
set_version() {
  printf '<Project>\n  <PropertyGroup>\n    <Version>%s</Version>\n  </PropertyGroup>\n</Project>\n' "$1" > "$csproj"
}
write_changelog() {
  {
    cat <<'EOF'
# Changelog

## [Unreleased]

## [0.2.0] - 2026-12-27

### Added

- Second feature.

## [0.1.0] - 2026-12-26

### Added

- First feature.
EOF
    [ -z "${1:-}" ] || printf '\n%s\n' "$1"
  } > "$tmp/CHANGELOG.md"
}
run() { ROOT="$tmp" bash "$release" "$@"; }
ok() { echo "ok: $1"; }; fail() { echo "FAIL: $1"; fails=$((fails + 1)); }
expect_pass() { local name="$1"; shift; if run "$@" >/dev/null 2>&1; then ok "$name"; else fail "$name"; fi; }
expect_fail() { local name="$1"; shift; if run "$@" >/dev/null 2>&1; then fail "$name"; else ok "$name"; fi; }
set_version 0.1.0; write_changelog
expect_pass "right tag" check v0.1.0
expect_fail "wrong version" check v0.2.0
expect_fail "tag without v" check 0.1.0
expect_fail "tag v1.2" check v1.2
set_version 0.5.0
expect_fail "missing changelog entry" check v0.5.0
set_version 0.3.0
write_changelog "## [0.3.0] - 2026-12-28"
expect_fail "empty changelog entry" check v0.3.0
set_version 0.4.0
write_changelog $'## [0.4.0]\n\n- No date.'
expect_fail "entry without a date" check v0.4.0
echo '<Project />' > "$csproj"; write_changelog
if [[ "$(run check v0.1.0 2>&1)" == *"no <Version>"* ]]; then ok "project without a version"; else fail "project without a version"; fi
set_version 1.0.0-beta.1; write_changelog $'## [1.0.0-beta.1] - 2026-12-29\n\n- Try it.'
expect_pass "version for testing" check v1.0.0-beta.1
set_version 0.1.0; write_changelog
out="$(run notes 0.1.0)"
notes_ok=1
printf '%s\n' "$out" | grep -q 'First feature' || notes_ok=0
if printf '%s\n' "$out" | grep -qE 'Second feature|## \[0\.2\.0\]'; then notes_ok=0; fi
if [ "$notes_ok" -eq 1 ]; then ok "notes prints only this version"; else fail "notes prints only this version"; fi
[ "$fails" -eq 0 ] || exit 1
