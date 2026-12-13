#!/usr/bin/env bash
# The pictures of the README (docs/images) from a throwaway demo installation with real Docker engines, on a Docker host reached over SSH
# (never Docker Desktop on the development PC). Everything lives in containers of its own there, in the network mvshots-net, so the pictures
# show only invented hosts and stacks and one command removes it all again:
#   mvshots-homelab, mvshots-office   two docker:dind hosts (their Docker API on tcp 2375, reachable only inside mvshots-net), the environments
#   mvshots-nas                       a restic REST server, the backup target "NAS (restic)"
#   mvshots-matdock                   MatDock itself (ghcr.io/real-ttx/matdock:nightly = dev, MATDOCK_SHOTS_IMAGE), in Development (admin@example.com / Start12345)
#
#   ./scripts/readme-shots.sh up     [ssh-host]   the hosts, their stacks, MatDock, the tunnel to http://127.0.0.1:4456
#   ./scripts/readme-shots.sh seed   [ssh-host]   the demo (tests/e2e/readme-shots.js seed): the environments through the pages, the stacks of
#                                                  tests/e2e/demo, the target and backups through MatDock's API (/api/v1, the throwaway key of the demo)
#   ./scripts/readme-shots.sh shoot              tests/e2e/readme-shots.js (Playwright's headless shell): every picture into docs/images
#   ./scripts/readme-shots.sh down   [ssh-host]   removes all of it (containers, volumes, the network when nothing else uses it) and the tunnel
#
# The host defaults to ve-docker-2 (MATDOCK_SHOTS_HOST). The tunnel uses 127.0.0.1:4456 here (4455 may be another MatDock).
set -euo pipefail

cmd="${1:-}"
host="${2:-${MATDOCK_SHOTS_HOST:-ve-docker-2}}"
image="${MATDOCK_SHOTS_IMAGE:-ghcr.io/real-ttx/matdock:nightly}"
here="$(cd "$(dirname "$0")/.." && pwd)"
key=readme-shots-key
local_port=4456

# ends the ssh tunnels whose command line holds $1 (pkill where there is one; Git Bash on Windows has none)
stop_tunnel() {
  if command -v pkill >/dev/null 2>&1; then pkill -f "ssh -f -N .*$1" 2>/dev/null || true
  else powershell.exe -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='ssh.exe'\" | Where-Object { \$_.CommandLine -like '*$1*' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force }" >/dev/null 2>&1 || true
  fi
}

ip_of() { ssh "$host" "docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' $1"; }


tunnel() {
  local ip
  ip="$(ip_of mvshots-matdock)"
  stop_tunnel "$local_port:$ip:4455"
  ssh -f -N -o ExitOnForwardFailure=yes -o ServerAliveInterval=30 -L "127.0.0.1:$local_port:$ip:4455" "$host"
  curl -fsS -o /dev/null -w "MatDock on http://127.0.0.1:$local_port answers %{http_code}\n" "http://127.0.0.1:$local_port/"
}

case "$cmd" in
  up)
    ssh "$host" bash -s -- "$image" "$key" <<'REMOTE'
set -euo pipefail
image="$1"; key="$2"
docker network inspect mvshots-net >/dev/null 2>&1 || docker network create mvshots-net >/dev/null
n=0
for node in homelab office; do
  n=$((n + 1))
  if ! docker container inspect mvshots-$node >/dev/null 2>&1; then
    docker run -d --name mvshots-$node --hostname $node --privileged --network mvshots-net --network-alias $node --memory 1g -v mvshots-$node:/var/lib/docker \
      docker:27-dind dockerd --host=unix:///var/run/docker.sock --host=tcp://0.0.0.0:2375 --tls=false \
      --bip 10.23$((1 + n)).255.1/24 --default-address-pool base=10.23$((1 + n)).0.0/17,size=24 >/dev/null
  fi
  for i in $(seq 1 30); do docker exec mvshots-$node docker info >/dev/null 2>&1 && break; sleep 2; done
done
docker container inspect mvshots-nas >/dev/null 2>&1 || docker run -d --name mvshots-nas --network mvshots-net --network-alias nas -e DISABLE_AUTHENTICATION=1 \
  -v mvshots-nas:/data restic/rest-server:latest >/dev/null
docker pull -q "$image" >/dev/null
docker container inspect mvshots-matdock >/dev/null 2>&1 || docker run -d --name mvshots-matdock --network mvshots-net -e ASPNETCORE_ENVIRONMENT=Development \
  -e MatDock__DataPath=/data -e MatDock__Api__Key="$key" -e TZ=Europe/Berlin -v mvshots-matdock:/data "$image" >/dev/null
for i in $(seq 1 30); do docker exec mvshots-matdock curl -fsS -o /dev/null http://127.0.0.1:4455/ 2>/dev/null && break; sleep 2; done
REMOTE
    tunnel
    ;;
  tunnel) tunnel ;;
  seed)
    # the network "proxy" of homelab that gitea and website join (the network map), then the demo through the pages and the API
    ssh "$host" "docker exec mvshots-homelab docker network inspect proxy >/dev/null 2>&1 || docker exec mvshots-homelab docker network create proxy >/dev/null"
    cd "$here/tests/e2e"
    [ -d node_modules ] || npm install --silent
    node readme-shots.js seed "http://127.0.0.1:$local_port"
    ;;
  shoot)
    cd "$here/tests/e2e"
    [ -d node_modules ] || npm install --silent
    rm -f .readme-shots-state.json
    node readme-shots.js shots "http://127.0.0.1:$local_port"
    ;;
  down)
    ip="$(ip_of mvshots-matdock 2>/dev/null || true)"
    [ -n "$ip" ] && stop_tunnel "$local_port:$ip:4455"
    ssh "$host" "docker rm -f mvshots-matdock mvshots-homelab mvshots-office mvshots-nas >/dev/null 2>&1; docker volume rm mvshots-matdock mvshots-homelab mvshots-office mvshots-nas >/dev/null 2>&1; docker network rm mvshots-net >/dev/null 2>&1 || true; echo removed"
    ;;
  *) sed -n '2,17p' "$0"; exit 2 ;;
esac
