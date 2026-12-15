#!/usr/bin/env bash
# Runs Claude Code unattended, over and over, until PROGRESS.md says all phases are complete.
# Each run starts fresh, reads PROGRESS.md, continues the next task, and commits its progress.
#
# Usage:
#   ./run-autonomous.sh                    # auto mode (recommended): a safety classifier checks each action
#   MODE=bypassPermissions ./run-autonomous.sh   # ONLY on a dedicated, disposable VM (see README-AUTONOMOUS.md)
#
# Optional settings:
#   BUDGET_PER_RUN_USD=20   spending cap per run (Claude Code usage)
#   MAX_RUNS=300            safety stop
#   PAUSE_SECONDS=10        pause between runs
set -uo pipefail

MODE="${MODE:-auto}"
BUDGET_PER_RUN_USD="${BUDGET_PER_RUN_USD:-20}"
MAX_RUNS="${MAX_RUNS:-300}"
PAUSE_SECONDS="${PAUSE_SECONDS:-10}"
PROMPT_FILE="prompts/autonomous-prompt.txt"

cd "$(dirname "$0")"
mkdir -p logs

if [[ "$MODE" == "bypassPermissions" && ! -f .disposable-vm ]]; then
  echo "Refusing bypassPermissions: create an empty file named .disposable-vm to confirm this is a disposable VM."
  exit 1
fi

if ! command -v claude >/dev/null; then
  echo "Claude Code CLI not found. Install it first (see README-AUTONOMOUS.md)."
  exit 1
fi

git rev-parse --git-dir >/dev/null 2>&1 || { git init -q && git add -A && git commit -qm "chore: initial kit"; }

for ((i = 1; i <= MAX_RUNS; i++)); do
  if head -n 1 PROGRESS.md 2>/dev/null | grep -q "STATUS: ALL_PHASES_COMPLETE"; then
    echo "All phases complete. See FINAL-REPORT.md and HUMAN-TODO.md."
    exit 0
  fi

  ts="$(date +%Y%m%d-%H%M%S)"
  echo "=== Run $i of $MAX_RUNS ($ts), mode=$MODE, budget=\$$BUDGET_PER_RUN_USD ==="

  claude -p "$(cat "$PROMPT_FILE")" \
    --permission-mode "$MODE" \
    --permission-prompts none \
    --max-budget-usd "$BUDGET_PER_RUN_USD" \
    --output-format json \
    > "logs/run-$ts.json" 2> "logs/run-$ts.err"
  status=$?

  cost="$(jq -r '.total_cost_usd // "n/a"' "logs/run-$ts.json" 2>/dev/null || echo n/a)"
  echo "Run $i finished: exit=$status cost=\$$cost"
  grep -m1 "^Current task:" PROGRESS.md 2>/dev/null || true

  sleep "$PAUSE_SECONDS"
done

echo "Stopped after $MAX_RUNS runs without completion. Check PROGRESS.md and BLOCKERS.md."
exit 2
