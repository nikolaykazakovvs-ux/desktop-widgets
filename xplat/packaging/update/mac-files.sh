# The coordinator passes this captured program, never a mutable script path, to the privileged shell.
set -eu
umask 022
mode=$1 install=$2 bundle=$3 marker=$4 version=$5 stage=$6 coordinator=$7
reserved="$install.update-lock"
backup="$install.bak"
incoming="$reserved/Лимиты.app"
token=${marker##*/}
[[ "$install" == /*.app && ! -L "$install" && ! -L "$reserved" && ! -L "$backup" ]] || exit 1
signature() {
    /usr/bin/codesign --verify --deep --strict "$1" || return 1
    local digest
    digest=$(/usr/bin/codesign -dv --verbose=4 "$1" 2>&1 | sed -n 's/^CDHash=//p')
    [[ "$digest" =~ ^[0-9a-fA-F]{40}$ ]] || return 1
    printf '%s' "$digest"
}
swap() {
    # RENAME_SWAP keeps a complete executable at the normal application path across a power loss.
    /usr/bin/osascript -l JavaScript -e 'function run(args) {
        ObjC.bindFunction("renamex_np", ["int", ["string", "string", "unsigned int"]]);
        if ($.renamex_np(args[0], args[1], 2) !== 0) throw Error("Cannot exchange application bundles");
    }' "$1" "$2"
}
confirmed() {
    [[ -f "$stage/child.pid" && -f "$marker" && $(cat "$marker") == "$(cat "$stage/child.pid") $version" ]]
}
recover() {
    if [[ ! -e "$reserved/transaction" && ! -e "$backup" ]]; then
        # Crash between mkdir and the first journal write, or after the last unlink.
        /bin/rmdir "$reserved"
        return
    fi
    [[ ! -L "$incoming" && $(cat "$reserved/transaction") == "$token" ]] || return 1
    # Before journalling is complete the installation has not been touched.
    if [[ -f "$reserved/inventories" ]]; then
        local old next live saved
        read -r old next < "$reserved/inventories" || return 1
        live=$(signature "$install") || return 1
        saved=$backup
        [[ -d "$saved" ]] || saved=$incoming
        if [[ "$live" == "$next" ]] && ! confirmed; then
            [[ $(signature "$saved") == "$old" ]] || { echo 'Подпись резервной копии не совпадает с описью.' >&2; return 1; }
            swap "$install" "$saved" || return 1
        elif [[ "$live" != "$old" && "$live" != "$next" ]]; then
            echo 'Подпись установленного приложения не совпадает с описью.' >&2
            return 1
        fi
        if [[ -e "$backup" ]]; then
            local hash
            hash=$(signature "$backup") || return 1
            [[ "$hash" == "$old" || "$hash" == "$next" ]] || return 1
            /bin/mv "$backup" "$reserved/discard" || return 1
        fi
    else
        [[ ! -e "$backup" ]] || return 1
    fi
    /bin/rm -rf "$incoming" "$reserved/discard" || return 1
    /bin/rm -f "$reserved/ready" "$reserved/inventories.tmp" "$reserved/inventories" "$reserved/worker.pid" || return 1
    /bin/rm -f "$reserved/transaction" && /bin/rmdir "$reserved"
}
if [[ "$mode" == legacy && ! -f "$reserved/transaction" ]]; then
    # First-generation helpers left only the candidate's package inventory and signed bundles.
    # With no recorded child PID they cannot prove a commit. Restore the signed predecessor.
    [[ -d "$reserved" && ! -L "$incoming" ]] || exit 1
    shopt -s dotglob nullglob
    for entry in "$reserved"/*; do [[ "$entry" == "$incoming" ]] || exit 1; done
    next=$(signature "$bundle")
    if [[ -d "$backup" ]]; then
        id=$(/usr/bin/plutil -extract CFBundleIdentifier raw -o - "$backup/Contents/Info.plist")
        [[ "$id" == com.desktopwidgets.limits ]]
        saved=$(signature "$backup")
        if [[ ! -e "$install" ]]; then
            [[ "$saved" != "$next" ]]
            /bin/mv "$backup" "$install"
        else
            live=$(signature "$install")
            if [[ "$live" == "$next" && "$saved" != "$next" ]]; then swap "$install" "$backup"
            else [[ "$saved" == "$next" && "$live" != "$next" ]] || exit 1; fi
            /bin/mv "$backup" "$reserved/discard"
        fi
    else
        signature "$install" >/dev/null
    fi
    /bin/rm -rf "$reserved"
    exit
fi
if [[ "$mode" != install ]]; then
    recover
    exit
fi
[[ ! -e "$backup" ]]
/bin/mkdir "$reserved"
printf '%s\n' "$token" > "$reserved/transaction"
printf '%s' "$$" > "$reserved/worker.pid"
trap 'recover' EXIT
old=$(signature "$install")
next=$(signature "$bundle")
/usr/bin/ditto "$bundle" "$incoming"
[[ $(signature "$incoming") == "$next" && "$old" != "$next" ]] || exit 1
printf '%s %s\n' "$old" "$next" > "$reserved/inventories.tmp"
/bin/mv "$reserved/inventories.tmp" "$reserved/inventories"
swap "$install" "$incoming"
/bin/mv "$incoming" "$backup"
: > "$reserved/ready"
for ((i=0; i<750; i++)); do
    confirmed && break
    [[ ! -e "$stage/failed" ]] && kill -0 "$coordinator" 2>/dev/null || break
    sleep .2
done
trap - EXIT
recover
confirmed
