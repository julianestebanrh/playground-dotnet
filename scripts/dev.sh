#!/usr/bin/env bash
# Run the app from source. Pass --browser to use your normal browser instead of the native window.
# PG_WWWROOT makes the UI load straight from src/, so JS/CSS edits only need a page reload.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
export PG_WWWROOT="$root/src/Playground.App/wwwroot"
exec dotnet run --project "$root/src/Playground.App" -- "$@"
