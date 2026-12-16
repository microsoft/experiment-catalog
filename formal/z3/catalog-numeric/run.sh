#!/usr/bin/env bash
# Check the catalog's numeric code with Z3.
# Usage: ./run.sh                  # run every check, print a summary
#        ./run.sh <check>          # run one check
#        ./run.sh --check          # CI gate: results must match expected.txt and
#                                  # the modelled code must match code.fingerprint
set -euo pipefail
cd "$(dirname "$0")"

VENV=".tools/venv"
PY="$VENV/bin/python"

if ! "$PY" -c "import z3" >/dev/null 2>&1; then
  python3 -m venv "$VENV"
  "$PY" -m pip install --quiet --disable-pip-version-check --require-hashes --only-binary=:all: -r requirements.txt
fi

if [[ "${1:-}" == "--check" ]]; then
  python3 -m unittest discover -s . -p 'test_fingerprint.py'
  failures=0
  results="$("$PY" model.py)"
  printf "%-30s %-16s %-16s\n" CHECK EXPECTED ACTUAL
  while read -r name expected _; do
    [[ -z "$name" || "$name" == \#* ]] && continue
    actual="$(awk -v n="$name" '$1 == n { print $2 }' <<<"$results")"
    mark="ok"
    if [[ "$actual" != "$expected" ]]; then mark="MISMATCH"; failures=$((failures + 1)); fi
    printf "%-30s %-16s %-16s %s\n" "$name" "$expected" "${actual:-MISSING}" "$mark"
  done < expected.txt
  while read -r name _; do
    if ! grep -qE "^${name}[[:space:]]" expected.txt; then
      echo "check $name has no entry in expected.txt" >&2; failures=$((failures + 1))
    fi
  done <<<"$results"
  if ! python3 fingerprint.py --check; then failures=$((failures + 1)); fi
  if [[ "$failures" -gt 0 ]]; then
    echo
    echo "Z3 check failed. Follow .agents/skills/catalog-numeric-z3/SKILL.md (\"When the check fails\")."
    exit 1
  fi
  echo "Z3 check passed."
  exit 0
fi

exec "$PY" model.py "$@"
