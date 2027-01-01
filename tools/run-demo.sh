#!/usr/bin/env bash
# Runs the whole demo on this computer: database, simulated devices, two servers and the desktop app.
# Use --sample airport for a people mover with vehicles and a site map instead of an office.
# Closing the desktop app stops everything. With --no-desktop, press Ctrl+C to stop.
set -euo pipefail
fail() { echo "$1" >&2; exit 1; }

sample=office
desktop=yes
while [[ $# -gt 0 ]]; do
    case "$1" in
        --sample) sample="${2:-}"; shift $(( $# > 1 ? 2 : 1 )) ;;
        --no-desktop) desktop=no; shift ;;
        *) fail 'Usage: bash tools/run-demo.sh [--sample office|airport] [--no-desktop]' ;;
    esac
done
[[ $sample == office || $sample == airport ]] || fail 'The sample is office or airport.'
[[ $(id -u) != 0 ]] || fail 'Please start the demo as an ordinary user. PostgreSQL refuses to run as root.'
if [[ $desktop == yes && -z ${DISPLAY:-} ]]; then
    fail 'The app needs a desktop (X11, or Wayland with XWayland), and there is none here. --no-desktop starts only the servers.'
fi

libraries="$(PATH="$PATH:/sbin:/usr/sbin" ldconfig -p 2> /dev/null || true)"
if [[ -n $libraries && $libraries != *libicuuc* ]]; then
    fail 'Please install the ICU libraries: package libicu, or libicu-dev on Debian and Ubuntu.'
fi

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(dirname "$here")"
tools="$root/.tools"
logs="$tools/logs"
data="$tools/demo-$sample"
password_file="$tools/demo-password.txt"
pg="$tools/postgres/bin"
if [[ $sample == airport ]]; then config="$root/samples/airport"; else config="$root/config;$root/samples/office"; fi
mkdir -p "$logs"

# Without this check, the servers would use whatever database is already on the port.
# The ports are below those that the system hands out for outgoing connections, which could be taken at any moment.
for port in 5080 5081 25432; do
    if (exec 3<> "/dev/tcp/127.0.0.1/$port") 2> /dev/null; then
        fail "Port $port is in use. If a demo is already running, close its app first."
    fi
done

bash "$here/get-postgres.sh"
if [[ -f "$root/server/NetworkMonitor.Server" ]]; then   # a download, with nothing left to build
    chmod +x "$root/server/NetworkMonitor.Server" "$root/desktop/NetworkMonitor.Desktop" "$root/simulator/NetworkMonitor.Simulator"
    program() { command=("$root/${1,,}/NetworkMonitor.$1"); }
else
    dotnet="$(command -v dotnet || echo "$HOME/.dotnet/dotnet")"
    [[ -x $dotnet ]] || fail 'Please install the .NET 10 SDK, or use the download, which does not need it.'
    "$dotnet" build "$root/NetworkMonitor.slnx" -v quiet --nologo || fail 'The build failed.'
    program() { command=("$dotnet" "$root/src/NetworkMonitor.$1/bin/Debug/net10.0/NetworkMonitor.$1.dll"); }
fi

new_secret() { head -c 24 /dev/urandom | base64 | tr '+/' 'ab'; }
if [[ ! -f "$data/PG_VERSION" ]]; then
    echo 'Creating the demo database. This can take a minute.'
    "$pg/initdb" -D "$data" -U postgres -A trust -E UTF8 --no-locale > /dev/null
fi
[[ -s $password_file ]] || (umask 077; new_secret > "$password_file")
password="$(< "$password_file")"

started=()
database=no
stop() {
    trap '' INT TERM HUP
    for p in "${started[@]}"; do kill "$p" 2> /dev/null || true; done
    for p in "${started[@]}"; do
        for _ in {1..50}; do kill -0 "$p" 2> /dev/null || break; sleep 0.2; done
        kill -9 "$p" 2> /dev/null || true
    done
    if [[ $database == yes ]]; then "$pg/pg_ctl" -D "$data" -m fast -w stop > /dev/null || true; fi
}
trap stop EXIT
trap 'exit 130' INT
trap 'exit 143' TERM HUP

start() {   # log name, project, arguments
    local name="$1"
    program "$2"
    shift 2
    "${command[@]}" "$@" > "$logs/$name.log" 2>&1 &
    started+=($!)
    [[ $name == app ]] || disown   # otherwise bash reports it when a server is stopped to see failover
}
ready() {
    (exec 3<> "/dev/tcp/127.0.0.1/$1"
     printf 'GET /health/ready HTTP/1.0\r\nHost: 127.0.0.1\r\n\r\n' >&3
     read -r -t 5 line <&3 && [[ $line == *' 200 '* ]]) 2> /dev/null
}

database=yes
"$pg/pg_ctl" -D "$data" -l "$logs/database.log" -o "-p 25432 -h 127.0.0.1 -k ''" -w start > /dev/null ||
    { tail -n 5 "$logs/database.log" >&2; fail 'The database did not start.'; }
start simulator Simulator "$root/samples/simulated/$sample.yaml"
export NMS_DATABASE='Host=127.0.0.1;Port=25432;Username=postgres;Database=postgres'
export NMS_ADMIN_PASSWORD="$password" NMS_CONFIG="$config" NMS_CLUSTER_KEY
NMS_CLUSTER_KEY="$(new_secret)"
NMS_NODE_ID=nms-a NMS_URL=http://127.0.0.1:5080 NMS_TRAP_PORT=1162 NMS_LOG_PORT=1514 start nms-a Server
NMS_NODE_ID=nms-b NMS_URL=http://127.0.0.1:5081 NMS_TRAP_PORT=1163 NMS_LOG_PORT=1515 start nms-b Server

names=(simulator nms-a nms-b)
waited=0
until ready 5080 && ready 5081; do
    for i in "${!names[@]}"; do
        kill -0 "${started[$i]}" 2> /dev/null || { tail -n 30 "$logs/${names[$i]}.log" >&2; fail "${names[$i]} stopped. The reason is above."; }
    done
    (( ++waited <= 120 )) || fail "The servers did not start in time. Look in $logs."
    sleep 0.5
done

printf '\nSign in as:  admin\nPassword:    %s\n\nTo see failover, stop one server:  kill -9 %s   (nms-a)\n\n' "$password" "${started[1]}"
if [[ $desktop == no ]]; then
    echo 'Ctrl+C stops everything.'
    while true; do sleep 1; done
fi
unset NMS_ADMIN_PASSWORD NMS_CLUSTER_KEY NMS_DATABASE
start app Desktop
code=0
wait "${started[3]}" || code=$?
if [[ $code != 0 ]]; then tail -n 30 "$logs/app.log" >&2; fail "The app stopped with an error ($code). The reason is above."; fi
