#!/usr/bin/env bash
# Fails when a tracked file, or a file's path, matches a private name. The names are in the PRIVATE_NAMES Actions
# secret, one extended regular expression per line (case doesn't matter; blank lines and # lines are ignored), so
# they're never in the repository. Logs are public: only the file and line are printed, never the name or the text.
set -euo pipefail

patterns=$(printf '%s\n' "${PRIVATE_NAMES:-}" | tr -d '\r' | sed -E 's/^[[:space:]]+//; s/[[:space:]]+$//' | grep -Ev '^(#|$)' || true)
if [ -z "$patterns" ]; then
  echo "::warning::PRIVATE_NAMES isn't set, so private names weren't checked (expected for forks and Dependabot)."
  exit 0
fi

# Everything is searched with git grep, so files and paths follow the same rules on every system.
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
list="$work/patterns"
printf '%s\n' "$patterns" > "$list"

# Runs a search and fails the check unless it worked. Status 0 is found and 1 is nothing found; anything else means the
# search itself broke (a line that isn't a valid expression, a crash), which must never pass as "nothing found". The
# tool's own message is dropped because it can quote the pattern.
search() {
  local status=0
  "$@" 2>/dev/null || status=$?
  if [ "$status" -gt 1 ]; then
    echo "::error::The search failed. Check that every line in PRIVATE_NAMES is a valid extended regular expression." >&2
    return 1
  fi
}

git ls-files > "$work/paths"
files=$(cd "$work" && search git grep --no-index -h -i -E -f patterns -- paths)
hits=$(search git grep -I -i -n -E -f "$list" -- . | cut -d: -f1,2)
# A path that matches is only counted, because printing it would show the name.
printf '%s\n' "$hits" > "$work/hits"
shown=$(cd "$work" && search git grep --no-index -h -v -i -E -f patterns -- hits)

if [ -n "$shown" ]; then
  while IFS=: read -r file line; do
    [ -z "$file" ] || echo "::error file=$file,line=$line::A private name is used here. Use an example name, such as example.com."
  done <<< "$shown"
fi
if [ -n "$files" ]; then
  echo "::error::$(printf '%s\n' "$files" | wc -l | tr -d ' ') file path(s) contain a private name (not shown here)."
fi
if [ -n "$hits" ] || [ -n "$files" ]; then
  exit 1
fi
echo "No private names found."
