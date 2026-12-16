#!/usr/bin/env bash
# Model-check the Reduce and Filter contract models with TLC.
# Usage: ./run.sh                        # run every MC_*.cfg, print a summary
#        ./run.sh reduce_1_mixed_shapes  # run one model and print the full trace
#        ./run.sh --check                # CI gate: results must match expected.txt
#                                        # and the modelled C# must match code.fingerprint
set -euo pipefail
cd "$(dirname "$0")"

TLA_VERSION="1.7.4"
TLA_SHA256="936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88"
JAR=".tools/tla2tools-${TLA_VERSION}.jar"

if [[ ! -f "$JAR" ]]; then
  mkdir -p .tools
  curl -fsSL -o "$JAR.tmp" "https://github.com/tlaplus/tlaplus/releases/download/v${TLA_VERSION}/tla2tools.jar"
  actual="$( (sha256sum "$JAR.tmp" 2>/dev/null || shasum -a 256 "$JAR.tmp") | cut -d' ' -f1)"
  if [[ "$actual" != "$TLA_SHA256" ]]; then
    echo "tla2tools.jar checksum mismatch: expected $TLA_SHA256, got $actual" >&2
    rm -f "$JAR.tmp"
    exit 1
  fi
  mv "$JAR.tmp" "$JAR"
fi

# Each cfg names its module on its first line: \* MODULE <Name>.
module_of() {
  sed -n '1s/^\\\* MODULE \([A-Za-z0-9]*\)$/\1/p' "MC_$1.cfg"
}

# TLC drops <Module>_TTrace_* files next to the spec on violation; remove them.
tlc() {
  local rc=0
  mkdir -p .tools/states
  local metadir
  metadir="$(mktemp -d .tools/states/run.XXXXXXXX)"
  java -XX:+UseParallelGC -cp "$JAR" tlc2.TLC -workers auto -deadlock \
    -metadir "$metadir" -config "MC_$1.cfg" "$(module_of "$1").tla" || rc=$?
  rm -f ./*_TTrace_*
  return "$rc"
}

# Prints PASS, the name of the violated invariant, or ERROR.
result_of() {
  local out
  out="$(tlc "$1" 2>&1 || true)"
  if grep -q "Model checking completed. No error has been found" <<<"$out"; then
    echo PASS
  elif grep -qE 'Invariant [A-Za-z0-9]+ is violated' <<<"$out"; then
    grep -oE 'Invariant [A-Za-z0-9]+ is violated' <<<"$out" | head -1 | awk '{print $2}'
  else
    echo ERROR
    echo "$out" >&2
  fi
}

if [[ "${1:-}" == "--check" ]]; then
  python3 -m unittest discover -s . -p 'test_fingerprint.py'
  failures=0
  printf "%-34s %-34s %-34s\n" MODEL EXPECTED ACTUAL
  while read -r name expected _; do
    [[ -z "$name" || "$name" == \#* ]] && continue
    [[ -f "MC_$name.cfg" ]] || { echo "missing MC_$name.cfg" >&2; failures=$((failures + 1)); continue; }
    actual="$(result_of "$name")"
    mark="ok"
    if [[ "$actual" != "$expected" ]]; then mark="MISMATCH"; failures=$((failures + 1)); fi
    printf "%-34s %-34s %-34s %s\n" "$name" "$expected" "$actual" "$mark"
  done < expected.txt
  for cfg in MC_*.cfg; do
    name="${cfg#MC_}"; name="${name%.cfg}"
    if ! grep -qE "^${name}[[:space:]]" expected.txt; then
      echo "$cfg has no entry in expected.txt" >&2; failures=$((failures + 1))
    fi
  done
  if ! python3 fingerprint.py --check; then failures=$((failures + 1)); fi
  if [[ "$failures" -gt 0 ]]; then
    echo
    echo "TLA+ check failed. See formal/tla/reduce-filter/README.md (\"When CI fails\")."
    exit 1
  fi
  echo "TLA+ check passed."
  exit 0
fi

if [[ $# -gt 0 ]]; then
  tlc "$1"
  exit 0
fi

printf "%-34s %s\n" MODEL RESULT
for cfg in MC_*.cfg; do
  name="${cfg#MC_}"; name="${name%.cfg}"
  printf "%-34s %s\n" "$name" "$(result_of "$name")"
done
