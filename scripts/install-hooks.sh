#!/usr/bin/env bash
# Installs the repository's git hooks for this clone and all its worktrees.
# The hook is copied, not linked through core.hooksPath, so it also runs on branches that do not have .githooks/.
# Run it again after .githooks/ changes.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
hooks="$(cd "$root" && cd "$(git rev-parse --git-common-dir)" && pwd)/hooks"
names="pre-commit pre-push"

for name in $names; do # all are checked before any is written
  target="$hooks/$name"
  if [ -e "$target" ] && ! grep -q "scripts/install-hooks.sh" "$target"; then
    echo "✘ $target already exists and was not installed by this script; merge them by hand." >&2
    exit 1
  fi
done
mkdir -p "$hooks"
for name in $names; do
  cp "$root/.githooks/$name" "$hooks/$name"
  chmod +x "$hooks/$name"
  echo "✔ $hooks/$name"
done
command -v gitleaks >/dev/null 2>&1 || echo "Note: install gitleaks (brew install gitleaks), or commits will be refused."
