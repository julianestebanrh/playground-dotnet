#!/usr/bin/env bash
# Everything that must pass before a change is done. The pre-push hook and CI run this same script.
# Needs: the .NET 10 SDK, Node, curl, Python 3.
set -euo pipefail
cd "$(dirname "$0")/.."

# Builds the app too; --no-incremental so that a warning cannot hide behind an up-to-date assembly.
dotnet build tests/Playground.Tests -nologo -v q --no-incremental -warnaserror
dotnet test tests/Playground.Tests --no-build
node --test tests/ui/*.test.mjs
scripts/smoke.sh hello
