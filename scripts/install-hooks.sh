#!/usr/bin/env bash
# Installs the repository's git hooks for this clone and all its worktrees.
# The hook is copied, not linked through core.hooksPath, so it also runs on branches that do not have .githooks/.
# Run it again after .githooks/ changes.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
hooks="$(cd "$root" && cd "$(git rev-parse --git-common-dir)" && pwd)/hooks"
mkdir -p "$hooks"
status=0
for name in pre-commit pre-push; do # a hook this script did not write is left alone, the other is still installed
  target="$hooks/$name"
  if [ -e "$target" ] && ! grep -q "scripts/install-hooks.sh" "$target"; then
    echo "✘ $target already exists and was not installed by this script; merge them by hand." >&2
    status=1
    continue
  fi
  cp "$root/.githooks/$name" "$target"
  chmod +x "$target"
  echo "✔ $target"
done
command -v gitleaks >/dev/null 2>&1 || echo "Note: install gitleaks (brew install gitleaks), or commits will be refused."
exit "$status"
