#!/usr/bin/env bash
# Runs shard $1 of $2 of HomePort.Tests (built in Release). Classes with a measured time in test-timings.txt are dealt
# out slowest first, each to the shard with the least time so far; the rest go by a hash of their name. First it checks
# that the shards together list every test exactly once, so no class is skipped or run twice. Afterwards it writes this
# shard's class times to $RUNNER_TEMP/test-shards/timings-$1.txt, which CI uploads to refresh test-timings.txt.
set -euo pipefail
shard=$1
shards=$2
exe=tests/HomePort.Tests/bin/Release/net11.0/HomePort.Tests
timings=.github/scripts/test-timings.txt
work="${RUNNER_TEMP:-.}/test-shards"
rm -rf "$work"
mkdir -p "$work"

# The runner's JSON listings: every class and test, whatever its namespace or display name.
count_tests() {
  "$exe" -list tests/json "$@" | jq length
}

for ((s = 0; s < shards; s++)); do : > "$work/shard-$s"; done
"$exe" -list classes/json | jq -r '.[]' | LC_ALL=C sort > "$work/classes"
[ -f "$timings" ] || timings=/dev/null

# Measured classes, slowest first ("seconds<TAB>class"), and the classes without a time. Every runner sees the same
# files and sorts the same way, so every runner deals the classes out the same way.
awk -F '\t' 'FILENAME == ARGV[1] { if ($0 !~ /^#/ && NF == 2) t[$1] = $2; next } $0 in t { print t[$0] "\t" $0 }' \
  "$timings" "$work/classes" | LC_ALL=C sort -t "$(printf '\t')" -k1,1gr -k2,2 > "$work/timed"
awk -F '\t' 'FILENAME == ARGV[1] { timed[$2]; next } !($0 in timed)' "$work/timed" "$work/classes" > "$work/untimed"

awk -F '\t' -v shards="$shards" -v work="$work" '
  BEGIN { for (s = 0; s < shards; s++) load[s] = 0 }
  {
    best = 0
    for (s = 1; s < shards; s++) if (load[s] < load[best]) best = s
    load[best] += $1
    print $2 >> (work "/shard-" best)
  }
  END { for (s = 0; s < shards; s++) printf "Shard %d: %.0f s of measured classes\n", s, load[s] }' "$work/timed"
while read -r class; do
  echo "$class" >> "$work/shard-$(( $(printf '%s' "$class" | cksum | cut -d' ' -f1) % shards ))"
done < "$work/untimed"
echo "Classes without a measured time (placed by hash): $(wc -l < "$work/untimed")"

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
status=0
"$exe" -noColor "${args[@]}" -xml "$work/results.xml" || status=$?

# Seconds per class: the sum of its tests' times, as "class<TAB>seconds".
if [ -s "$work/results.xml" ]; then
  python3 - "$work/results.xml" > "$work/timings-$shard.txt" <<'PY'
import collections, sys, xml.etree.ElementTree as ET
seconds = collections.defaultdict(float)
for test in ET.parse(sys.argv[1]).iter("test"):
    seconds[test.get("type")] += float(test.get("time") or 0)
for name, s in sorted(seconds.items(), key=lambda kv: (-kv[1], kv[0])):
    print(f"{name}\t{s:.2f}")
PY
fi
exit "$status"