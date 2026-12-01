#!/usr/bin/env bash
# Starts the runner in a detached tmux session of its own (or says it is already running).
# A backgrounded process is killed with the shell that started it; tmux keeps it.
#
#   runner/start.sh            start (or report that it runs)
#   runner/start.sh --restart  stop and start again, e.g. after a pull
#   tmux attach -t hephaisto-runner   watch it
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
name=hephaisto-runner

if [ "${1:-}" = "--restart" ]; then
  tmux kill-session -t "$name" 2>/dev/null || true
fi

if tmux has-session -t "$name" 2>/dev/null; then
  echo "the runner is already running: tmux attach -t $name"
  exit 0
fi

command -v node >/dev/null || { echo "node 22.6+ is required" >&2; exit 1; }
command -v gh >/dev/null || { echo "gh is required, signed in" >&2; exit 1; }
command -v agent-deck >/dev/null || { echo "agent-deck is required" >&2; exit 1; }
[ -f "$HOME/.config/hephaisto-runner/config.json" ] || { echo "no ~/.config/hephaisto-runner/config.json: copy $here/config.example.json there and fill it in" >&2; exit 1; }

tmux new-session -d -s "$name" -c "$here" "node '$here/hephaisto-runner.ts' 2>&1 | tee -a '$HOME/.config/hephaisto-runner/runner.log'"
echo "started: tmux attach -t $name, log in ~/.config/hephaisto-runner/runner.log"
