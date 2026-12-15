tag=$1
port=$2
codex_dir=$3
proxy="http://127.0.0.1:$port"

reply() {
    printf '%s\t%s\t%s\t%s\n' "$tag" "$1" "$2" "$3"
}

probe() {
    if ! command -v ss >/dev/null 2>&1; then
        reply CHECK error "The Linux 'ss' command is required to verify the listening address."
        return
    fi
    listeners=$(ss -H -ltn 2>/dev/null | awk -v p="$port" '$4 ~ (":" p "$") {print $4}')
    case "$listeners" in
        127.0.0.1:"$port") ;;
        "") reply CHECK error "The remote forwarding port is not listening."; return ;;
        *) reply CHECK unsafe "The remote port is not bound exclusively to 127.0.0.1. Check sshd GatewayPorts."; return ;;
    esac
    if ! command -v curl >/dev/null 2>&1; then
        reply CHECK warn "Remote listener verified. Install curl to run the HTTPS proxy test."
        return
    fi

    if ! status=$(curl -q --silent --show-error --noproxy '' --proxy "$proxy" \
        --connect-timeout 5 --max-time 12 --output /dev/null --write-out '%{http_code}' \
        'https://api.openai.com/v1/models'); then
        reply CHECK warn "Remote listener verified. The HTTPS proxy connection failed."
        return
    fi
    case "$status" in
        2??|3??|401|403|429) reply CHECK ok "HTTPS via $proxy → HTTP $status" ;;
        *) reply CHECK warn "Remote listener verified. HTTPS test did not pass (HTTP $status)." ;;
    esac
}

change_env() (
    umask 077
    action=$1
    begin='# >>> Codex SSH Proxy (managed) >>>'
    end='# <<< Codex SSH Proxy (managed) <<<'

    if [ -z "$codex_dir" ]; then
        dir=$(printenv CODEX_HOME 2>/dev/null)
        [ -n "$dir" ] || dir="$HOME/.codex"
    else
        dir=$codex_dir
    fi
    case "$dir" in
        /*) ;;
        '~/'*) dir="$HOME/$(printf '%s' "$dir" | cut -c3-)" ;;
        *) reply "$action" error "Codex directory must be an absolute path or start with ~/."; exit ;;
    esac

    file="$dir/.env"
    if [ "$action" = RESTORE ] && [ ! -e "$file" ] && [ ! -L "$file" ]; then
        reply "$action" ok "No managed Codex proxy settings to remove."
        exit
    fi
    if ! mkdir -p -- "$dir" || ! command -v flock >/dev/null 2>&1; then
        reply "$action" error "Cannot prepare the Codex directory or find flock."
        exit
    fi
    if [ -L "$file" ] || { [ -e "$file" ] && [ ! -f "$file" ]; }; then
        reply "$action" error "Codex .env is not a regular file. Configure it manually."
        exit
    fi
    if [ "$action" = RESTORE ] && ! grep -Fxq -- "$begin" "$file"; then
        reply "$action" ok "No managed Codex proxy settings to remove."
        exit
    fi
    if [ -L "$dir/.codex-ssh-proxy.lock" ]; then
        reply "$action" error "The config lock path is a symbolic link."
        exit
    fi
    exec 9>>"$dir/.codex-ssh-proxy.lock" || exit
    if ! flock -w 5 9; then
        reply "$action" error "Another Codex proxy operation is running."
        exit
    fi
    tmp=$(mktemp "$dir/.env.codex-ssh-proxy.tmp.XXXXXX") || {
        reply "$action" error "Cannot create a temporary .env file."
        exit
    }
    trap 'rm -f -- "$tmp"' EXIT
    trap 'exit 1' HUP INT TERM

    if [ -f "$file" ]; then
        if ! awk -v begin="$begin" -v end="$end" '
            $0 == begin {if (inside || found) exit 2; inside=1; found=1; next}
            $0 == end {if (!inside) exit 2; inside=0; next}
            !inside {print}
            END {if (inside) exit 2}
        ' "$file" > "$tmp"; then
            reply "$action" error "Cannot safely read the existing managed block."
            exit
        fi
    fi

    if [ "$action" = APPLY ]; then
        if ! printf '%s\n' "$begin" \
            "HTTP_PROXY=$proxy" "HTTPS_PROXY=$proxy" \
            "http_proxy=$proxy" "https_proxy=$proxy" \
            'NO_PROXY=localhost,127.0.0.1,::1' 'no_proxy=localhost,127.0.0.1,::1' "$end" >> "$tmp"; then
            reply "$action" error "Failed to write the proxy settings."
            exit
        fi
        if [ -f "$file" ] && cmp -s -- "$tmp" "$file"; then
            reply "$action" ok "Codex proxy is already configured at $file"
            exit
        fi
        if [ -f "$file" ] && ! grep -Fxq -- "$begin" "$file"; then
            backup=$(mktemp "$dir/.env.codex-ssh-proxy.bak.XXXXXX") &&
            cp -- "$file" "$backup" || {
                reply "$action" error "Could not back up the existing Codex .env."
                exit
            }
        fi
    fi
    if ! chmod 600 -- "$tmp" || ! mv -f -- "$tmp" "$file"; then
        reply "$action" error "Could not update $file"
        exit
    fi
    reply "$action" changed "$file"
)

reply READY ok "Remote control channel ready."
while IFS= read -r request; do
    case "$request" in
        CHECK) probe ;;
        APPLY|RESTORE) change_env "$request" ;;
        QUIT) exit 0 ;;
    esac
done
