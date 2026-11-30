#!/bin/bash
set -eu
stage=$1 parent=$2 install=$3 bundle=$4 log=$5 marker=$6 version=$7 mode=$8
shift 8
exec </dev/null >/dev/null 2>&1
exe="$install/Contents/MacOS/LimitsXplat"
reserved="$install.update-lock"
child=
log_line() { printf '%s %s\n' "$(date -u '+%Y-%m-%dT%H:%M:%SZ')" "$*" >> "$log"; }
launch() { "$exe" "$@" </dev/null >/dev/null 2>&1 & child=$!; }

printf '%s' "$$" > "$stage/waiting"
parent_running() {
    kill -0 "$parent" 2>/dev/null || return 1
    # A launcher can leave the exited widget unreaped. Its PID exists but it no longer owns any files.
    local state
    state=$(/bin/ps -o stat= -p "$parent" 2>/dev/null) || return 0
    [[ ! $state =~ ^[[:space:]]*Z ]]
}
for ((i=0; i<150; i++)); do parent_running || break; sleep .2; done
if (( i == 150 )) && parent_running; then log_line 'Истекло время ожидания завершения приложения.'; exit 1; fi

if [[ "$mode" != install ]]; then
    # Only successful recovery may continue a pending archive installation.
    profile_count=$1; shift
    resume_on_error() {
        local rc=$? detail
        (( rc )) || return 0
        detail=$(tail -n 1 "$stage/recovery.stderr" 2>/dev/null) || detail=
        detail="Сбой восстановления $version (код $rc)${detail:+: $detail}"
        printf '%s\n' "$detail" > "$stage/recovery-attempt" || true
        log_line "$detail" || true
        /bin/rm -f "$stage/waiting" || true
        [[ -x "$exe" ]] || exe="$install.bak/Contents/MacOS/LimitsXplat"
        launch "$@"
    }
    trap 'resume_on_error "${@:1:profile_count}"' EXIT
    exec 2>"$stage/recovery.stderr"
fi

code=$(cat "$stage/mac-files.sh")
args=(/bin/bash -c "$code" limits-files "$mode" "$install" "$bundle" "$marker" "$version" "$stage" "$$")
if [[ -w ${install%/*} ]]; then
    log_line 'Каталог установки доступен на запись текущему пользователю.'
    "${args[@]}" &
else
    /usr/bin/osascript -e 'on run argv
        set commandText to ""
        repeat with argument in argv
            set commandText to commandText & " " & quoted form of (contents of argument)
        end repeat
        do shell script commandText with administrator privileges
    end run' "${args[@]}" &
fi
worker=$!
healthy=0
if [[ "$mode" == install ]]; then
    while kill -0 "$worker" 2>/dev/null && [[ ! -f "$reserved/ready" ]]; do sleep .1; done
    if [[ -f "$reserved/ready" && $(cat "$reserved/transaction") == "${marker##*/}" ]] && kill -0 "$worker" 2>/dev/null; then
        launch "$@" --update-health "$marker"
        printf '%s' "$child" > "$stage/child.pid"
        for ((i=0; i<600; i++)); do
            kill -0 "$child" 2>/dev/null || break
            if [[ -f "$marker" && $(cat "$marker") == "$child $version" ]]; then healthy=1; break; fi
            sleep .2
        done
        if (( ! healthy )); then
            kill -KILL "$child" 2>/dev/null || true
            wait "$child" || true
            : > "$stage/failed"
            log_line 'Новая версия не прошла проверку запуска.'
        fi
    fi
fi
result=0
wait "$worker" || result=$?
if [[ "$mode" != install ]]; then
    (( ! result )) || exit "$result"
    if [[ -e "$reserved" || -e "$install.bak" ]]; then
        echo 'Помощник оставил незавершённую транзакцию.' >&2
        exit 1
    fi
fi
if (( result )); then log_line "Ошибка обновления $version (код $result)."; fi
if [[ ! -e "$reserved" && ! -e "$install.bak" ]]; then
    [[ ${stage%/*} == */staging ]] && /bin/rm -rf "$stage"
    if [[ "$mode" != install ]]; then
        log_line 'Восстановление прерванного обновления завершено.'
        launch "$@"
    elif (( healthy )); then log_line "Установлена версия $version. PID=$child"
    else launch "$@"; log_line "Запущена прежняя версия. Обновление $version не завершено (код $result). PID=$child"
    fi
fi
exit "$result"
