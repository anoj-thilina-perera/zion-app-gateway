#!/usr/bin/env bash
# Checks a version tag against the project and CHANGELOG.md, and prints the notes of a version.
set -euo pipefail
if [ -n "${ROOT:-}" ]; then root="$ROOT"; else
  root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
fi
cl="$root/CHANGELOG.md"
csproj="$root/src/Zion.AppGateway/Zion.AppGateway.csproj"
die() { echo "release.sh: $*" >&2; exit 1; }
extract() {
  awk -v v="$1" '
    !on {
      if (index($0, "## [" v "]") == 1) {
        t = substr($0, length("## [" v "]") + 1)
        if (t == "" || t ~ /^ /) on = 1
      }
      next
    }
    /^## / { exit }
    {
      if ($0 ~ /[^ \t]/) { n++; line[n] = $0; last = n }
      else if (n > 0) { n++; line[n] = $0 }
    }
    END { for (i = 1; i <= last; i++) print line[i] }
  ' "$cl"
}
notes() {
  [ $# -eq 1 ] || die "usage: release.sh notes <version>"
  local version="${1#v}" heading body
  [ -f "$cl" ] || die "CHANGELOG.md not found at $cl"
  heading="$(grep -E "^## \[$version\]( |$)" "$cl" | head -n1 || true)"
  [ -n "$heading" ] || die "CHANGELOG.md has no entry for version $version"
  body="$(extract "$version")"
  [ -n "$body" ] || die "CHANGELOG.md entry for version $version is empty"
  printf '%s\n' "$body"
}
check() {
  [ $# -eq 1 ] || die "usage: release.sh check <tag>"
  local tag="$1" version csproj_version heading body
  [[ "$tag" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] \
    || die "tag '$tag' must look like v1.2.3 or v1.2.3-beta.1"
  version="${tag#v}"
  [ -f "$csproj" ] || die "csproj not found at $csproj"
  csproj_version="$(grep -o '<Version>[^<]*</Version>' "$csproj" | head -n1 | sed 's/<[^>]*>//g' || true)"
  [ -n "$csproj_version" ] || die "no <Version> in $csproj"
  [ "$csproj_version" = "$version" ] \
    || die "tag version $version does not match csproj <Version> $csproj_version"
  [ -f "$cl" ] || die "CHANGELOG.md not found at $cl"
  heading="$(grep -E "^## \[$version\] - [0-9]{4}-[0-9]{2}-[0-9]{2}$" "$cl" | head -n1 || true)"
  [ -n "$heading" ] || die "CHANGELOG.md has no dated entry for version $version"
  body="$(extract "$version")"
  [ -n "$body" ] || die "CHANGELOG.md entry for version $version is empty"
  echo "ok: $tag matches csproj and CHANGELOG.md"
}
case "${1:-}" in
  notes) shift; notes "$@" ;;
  check) shift; check "$@" ;;
  *) die "usage: release.sh notes <version> | check <tag>" ;;
esac
