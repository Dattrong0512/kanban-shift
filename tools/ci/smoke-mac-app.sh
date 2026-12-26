#!/bin/bash
# Opens a packaged KanbanShift.app on a CI Mac: valid signature, window, backend, and the tools of the installer.
# Usage: smoke-mac-app.sh <path of KanbanShift.app>
set -euo pipefail
app="$1"
runtime="$HOME/Library/Application Support/KanbanShift Desktop/runtime"

codesign --verify --deep --strict "$app"
"$app/Contents/MacOS/KanbanShift" &
window=$!

for _ in $(seq 1 90)
do
  kill -0 "$window" 2>/dev/null || { echo "The app ended."; exit 1; }
  backend="$(find "$runtime" -path '*/backend/kanban-shift' -type f 2>/dev/null | grep -v '\.tmp/' | head -n 1 || true)"
  if [ -n "$backend" ] && "$backend" status 2>/dev/null | grep "is running"
  then
    folder="$(dirname "$(dirname "$backend")")"
    "$folder"/tools/z3/*/z3 --version
    "$folder/terminal-daemon/node" --version
    ls "$folder"/tools/playwright-cli/*/node_modules/@playwright/cli/playwright-cli.js
    "$backend" stop
    kill "$window" 2>/dev/null || true
    wait "$window" 2>/dev/null || true
    rm -rf "$runtime"
    exit 0
  fi

  sleep 1
done

echo "The backend did not start."
exit 1
