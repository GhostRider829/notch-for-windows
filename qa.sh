#!/usr/bin/env bash
# Runs the headless tests at the same time. Usage: ./qa.sh <Notch.exe>
set -u
exe="$1"; root="$(pwd -W 2>/dev/null || pwd)"; out="$root/qa-out"; mkdir -p "$out"
export NOTCH_DIR="$out/data"; mkdir -p "$NOTCH_DIR"; cp tests/sample/*.json "$NOTCH_DIR/"
names=(); pids=()
run() { local n="$1"; shift; "$exe" "--test-$n" "$@" "$out/$n.txt" & names+=("$n"); pids+=($!); }
run ics "$root/tests/fixture.ics"
run usage "$root/tests/fixture-usage.json"
run lid
run tabs "$out"
run render "$out" "$root/README.md"
fail=0
for i in "${!pids[@]}"; do
  if wait "${pids[$i]}"; then echo "ok   ${names[$i]}"; else echo "FAIL ${names[$i]}"; grep -E 'FAIL' "$out/${names[$i]}.txt"; fail=1; fi
done
exit $fail
