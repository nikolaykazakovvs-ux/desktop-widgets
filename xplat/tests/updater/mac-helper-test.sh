#!/usr/bin/env bash
# Exercise the real coordinator/transaction as an ordinary user. Count authorization calls in a shim.
set -euo pipefail
mkdir -p "$1"
root=$(cd "$1" && pwd)
scripts=$(cd "$(dirname "$0")/../../packaging/update" && pwd)
tools="$root/tools"
mkdir -p "$tools"
export MAC_TEST_TOOLS="$tools"
cat > "$tools/codesign" <<'MOCK'
#!/bin/bash
set -eu
for bundle; do :; done
[[ -x "$bundle/Contents/MacOS/LimitsXplat" ]]
if [[ "$1" == -dv ]]; then
    hash=$(git hash-object "$bundle/Contents/MacOS/LimitsXplat")
    echo "CDHash=$hash" >&2
fi
MOCK
cat > "$tools/ditto" <<'MOCK'
#!/bin/bash
set -eu
/bin/cp -R "$1" "$2"
if [[ $outcome == bad-copy ]]; then
    printf '\n# simulated copy corruption\n' >> "$2/Contents/MacOS/LimitsXplat"
fi
MOCK
cat > "$tools/osascript" <<'MOCK'
#!/bin/bash
set -eu
if [[ "$1" == -l ]]; then
    if [[ $(uname -s) == Darwin ]]; then exec /usr/bin/osascript "$@"; fi
    # Only Darwin has renamex_np. Simulate a completed exchange, never interrupt this stand-in.
    a=$5 b=$6
    mv "$a" "$a.tmp" && mv "$b" "$a" && mv "$a.tmp" "$b"
else
    [[ "$1" == -e && "$2" == *"with administrator privileges"* ]] || exit 1
    echo prompt >> "$MAC_TEST_PROMPTS"
    shift 2
    exec "$@"
fi
MOCK
cat > "$tools/ps" <<'MOCK'
#!/bin/bash
# Model a parent's transition from live to exited-but-unreaped with the same observable PID.
[[ $1 == -o && $2 == stat= && $3 == -p && $4 == "$fixture_parent" ]] || exit 1
if [[ ! -e "$ps_samples" ]]; then echo S > "$ps_samples"; echo ' S+'; else echo Z >> "$ps_samples"; echo ' Z+'; fi
MOCK
chmod +x "$tools/"*
make_stage() {
    mkdir -p "$stage" "$next/Contents/MacOS"
    sed -e 's@/usr/bin/osascript@"$MAC_TEST_TOOLS/osascript"@g' \
        -e 's@/bin/ps @"$MAC_TEST_TOOLS/ps" @g' \
        -e 's@\[\[ -w \(${install%/\*}\) \]\]@[[ "$protected" == 0 ]]@' \
        "$scripts/apply-update.sh" > "$stage/apply.sh"
    sed -e 's@/usr/bin/ditto@"$MAC_TEST_TOOLS/ditto"@g' -e 's@/usr/bin/codesign@"$MAC_TEST_TOOLS/codesign"@g' \
        -e 's@/usr/bin/osascript@"$MAC_TEST_TOOLS/osascript"@g' "$scripts/mac-files.sh" > "$stage/mac-files.sh"
    cat > "$next/Contents/MacOS/LimitsXplat" <<'NEW'
#!/bin/bash
if [[ $# == 0 ]]; then echo "$$" > "$restarted"; exec sleep 60; fi
[[ $1 == --update-health && "$outcome" != rollback ]] || exit 42
printf '%s 1.1.0' "$$" > "$2"
exec sleep 60
NEW
    chmod +x "$next/Contents/MacOS/LimitsXplat"
}
run_helper() {
    result=0
    local mode=$1; shift
    /bin/bash "$stage/apply.sh" "$stage" "$parent" "$install" "$next" "$target/log" "$stage/health" 1.1.0 "$mode" "$@" || result=$?
}
stop_child() {
    local pid
    pid=$(sed -n 's/.*PID=\([0-9][0-9]*\).*/\1/p' "$target/log" | tail -1)
    [[ -n "$pid" ]] && kill "$pid"
}
for protected in 0 1; do
  for outcome in success rollback bad-copy interrupt confirmed recover-failed; do
    export protected outcome
    target="$root/$protected-$outcome"
    stage="$target/staging/1.1.0"
    install="$target/Лимиты.app"
    next="$stage/Лимиты.app"
    export MAC_TEST_PROMPTS="$target/prompts"
    mkdir -p "$install/Contents/MacOS"
    : > "$MAC_TEST_PROMPTS"
    cat > "$install/Contents/MacOS/LimitsXplat" <<'OLD'
#!/bin/bash
echo "$$" > "$restarted"
exec sleep 60
OLD
    export restarted="$target/restarted"
    chmod +x "$install/Contents/MacOS/LimitsXplat"
    original=$(git hash-object "$install/Contents/MacOS/LimitsXplat")
    make_stage
    candidate=$(git hash-object "$next/Contents/MacOS/LimitsXplat")
    sleep .01 & parent=$!
    wait "$parent"
    transactions=1
    if [[ "$outcome" == interrupt || "$outcome" == recover-failed ]]; then
        awk '$0 == ": > \"$reserved/ready\"" { print "kill -KILL $$"; matches++ }
             { print }
             END { if (matches != 1) exit 1 }' "$stage/mac-files.sh" > "$stage/fault.sh"
        cp "$stage/mac-files.sh" "$target/clean.sh"
        cp "$stage/fault.sh" "$stage/mac-files.sh"
        run_helper install
        [[ $result != 0 && -d "$install.bak" && -d "$stage" ]] || exit 1
        cp "$target/clean.sh" "$stage/mac-files.sh"
        if [[ "$outcome" == recover-failed ]]; then
            echo '# locally changed' >> "$install/Contents/MacOS/LimitsXplat"
            run_helper recover 0 --apply-update-zip "$target/archive.zip"
            [[ $result != 0 && -d "$install.update-lock" && -f "$stage/mac-files.sh" ]] || exit 1
            [[ $(git hash-object "$install.bak/Contents/MacOS/LimitsXplat") == "$original" ]]
            for ((i=0; i<50; i++)); do [[ -s "$restarted" ]] && break; sleep .1; done
            kill "$(cat "$restarted")"
            grep -q 'Подпись установленного приложения' "$stage/recovery-attempt"
            [[ $(wc -l < "$MAC_TEST_PROMPTS") -eq $((protected * 2)) ]]
            echo "PASS simulated macOS failed recovery retained backup and resumed widget, protected=$protected"
            continue
        fi
        run_helper recover 0
        [[ $result == 0 && $(git hash-object "$install/Contents/MacOS/LimitsXplat") == "$original" ]] || exit 1
        for ((i=0; i<50; i++)); do [[ -s "$restarted" ]] && break; sleep .1; done
        kill "$(cat "$restarted")"
        make_stage
        transactions=3
    fi
    if [[ "$outcome" == confirmed ]]; then
        # Interrupt the file worker after receiving the child's receipt but before cleanup.
        cp "$stage/mac-files.sh" "$target/clean.sh"
        awk '{ print }
             $0 == "trap - EXIT" { print "kill -KILL $$"; matches++ }
             END { if (matches != 1) exit 1 }' "$target/clean.sh" > "$stage/mac-files.sh"
        run_helper install
        [[ $result != 0 && -e "$stage/health" && -d "$install.bak" ]] || exit 1
        kill "$(cat "$stage/child.pid")"
        cp "$target/clean.sh" "$stage/mac-files.sh"
        run_helper recover 0
        [[ $result == 0 && ! -e "$stage" && ! -e "$install.bak" && ! -e "$install.update-lock" ]] || exit 1
        [[ $(git hash-object "$install/Contents/MacOS/LimitsXplat") == "$candidate" ]]
        for ((i=0; i<50; i++)); do [[ -s "$restarted" ]] && break; sleep .1; done
        kill "$(cat "$restarted")"
        [[ $(wc -l < "$MAC_TEST_PROMPTS") -eq $((protected * 2)) ]]
        echo "PASS simulated macOS confirmed cleanup, protected=$protected"
        continue
    fi
    if [[ $outcome == success && $protected == 0 ]]; then
        parent=$$
        export fixture_parent=$parent ps_samples="$target/ps-samples"
    fi
    run_helper install
    stop_child
    if [[ $outcome == success && $protected == 0 ]]; then
        [[ $(cat "$ps_samples") == $'S\nZ' ]]
    fi
    if [[ "$outcome" == rollback || "$outcome" == bad-copy ]]; then
        [[ $result != 0 && $(git hash-object "$install/Contents/MacOS/LimitsXplat") == "$original" ]] || exit 1
    else
        [[ $result == 0 && $(git hash-object "$install/Contents/MacOS/LimitsXplat") == "$candidate" ]] || exit 1
    fi
    [[ ! -e "$install.bak" && ! -e "$stage" && ! -e "$install.update-lock" ]] || exit 1
    [[ $(wc -l < "$MAC_TEST_PROMPTS") -eq $((protected * transactions)) ]]
    echo "PASS simulated macOS bundle $outcome, protected=$protected"
  done
done
