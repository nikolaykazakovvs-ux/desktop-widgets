#!/bin/sh
# Cross-platform POSIX wrapper over telemetry/packaging/installer.mjs (macOS and Linux).
# Supports: --install-root <abs>, --register-clients, --clients-home-dir <abs>, --dry-run,
# --source-root <abs>, --rollback, and subcommands install | update | rollback | uninstall | register | health.
set -e

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
REPO_ROOT=$(CDPATH= cd -- "$SCRIPT_DIR/../.." && pwd)

NODE_BIN=""
if command -v node >/dev/null 2>&1; then
  NODE_BIN=$(command -v node)
else
  for candidate in "/opt/homebrew/bin/node" "/usr/local/bin/node"; do
    if [ -x "$candidate" ]; then
      NODE_BIN="$candidate"
      break
    fi
  done
fi

if [ -z "$NODE_BIN" ] || [ ! -x "$NODE_BIN" ]; then
  echo "node >= 20 is required but was not found" >&2
  exit 1
fi

HAS_SOURCE_ROOT=0
IS_NON_INSTALL=0
for arg in "$@"; do
  case "$arg" in
    --source-root) HAS_SOURCE_ROOT=1 ;;
    --rollback|--uninstall|--health|rollback|uninstall|register|health) IS_NON_INSTALL=1 ;;
  esac
done

if [ "$HAS_SOURCE_ROOT" -eq 0 ] && [ "$IS_NON_INSTALL" -eq 0 ]; then
  exec "$NODE_BIN" "$SCRIPT_DIR/installer.mjs" "$@" --source-root "$REPO_ROOT"
else
  exec "$NODE_BIN" "$SCRIPT_DIR/installer.mjs" "$@"
fi
