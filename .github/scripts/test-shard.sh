#!/usr/bin/env bash
# Runs shard $1 of $2 of HomePort.Tests (built in Release): the test classes whose name hashes to it. First it checks
# that the shards together list every test exactly once, so no class is skipped or run twice.
set -euo pipefail
shard=$1
shards=$2
exe=tests/HomePort.Tests/bin/Release/net11.0/HomePort.Tests
work="${RUNNER_TEMP:-.}/test-shards"
rm -rf "$work"
mkdir -p "$work"

# The runner's JSON listings: every class and test, whatever its namespace or display name.
count_tests() {
  "$exe" -list tests/json "$@" | jq length
}

# The same stable hash on every runner, so each class belongs to exactly one shard.
for ((s = 0; s < shards; s++)); do : > "$work/shard-$s"; done
"$exe" -list classes/json | jq -r '.[]' | sort | while read -r class; do
  echo "$class" >> "$work/shard-$(( $(printf '%s' "$class" | cksum | cut -d' ' -f1) % shards ))"
done

filters() {
  while read -r class; do printf -- '-class\n%s\n' "$class"; done < "$work/shard-$1"
}

total=$(count_tests)
if [ "$total" -eq 0 ]; then
  echo "::error::No tests were found."
  exit 1
fi
sum=0
for ((s = 0; s < shards; s++)); do
  if [ -s "$work/shard-$s" ]; then
    mapfile -t args < <(filters "$s")
    sum=$(( sum + $(count_tests "${args[@]}") ))
  fi
done
echo "Tests listed: $total, in the $shards shards together: $sum"
if [ "$sum" -ne "$total" ]; then
  echo "::error::The test shards don't cover every test exactly once ($sum of $total)."
  exit 1
fi

if [ ! -s "$work/shard-$shard" ]; then
  echo "No test classes in shard $shard."
  exit 0
fi
mapfile -t args < <(filters "$shard")
echo "Shard $shard: $(( ${#args[@]} / 2 )) test classes"
"$exe" -noColor "${args[@]}"