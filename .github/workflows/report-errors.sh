#!/usr/bin/env bash
# Turns the interesting lines of a build log into GitHub error annotations, so a failure can be read through the public
# checks API without signing in to view the raw log. Usage: report-errors.sh <log file> <extended regex>
set -uo pipefail
log="$1"
pattern="$2"
[ -f "$log" ] || { echo "::error title=CI::no log file $log"; exit 0; }
out="$(mktemp -d)"
grep -nE -A3 "$pattern" "$log" | grep -v '^--$' | head -n 240 > "$out/errs.txt" || true
[ -s "$out/errs.txt" ] || tail -n 80 "$log" > "$out/errs.txt"
split -l 40 "$out/errs.txt" "$out/chunk_"
n=0
for c in "$out"/chunk_*; do
  n=$((n + 1))
  msg="$(sed -e 's/%/%25/g' -e 's/\r//g' "$c" | awk '{ printf "%s%%0A", $0 }')"
  echo "::error title=Build log part $n::$msg"
done
