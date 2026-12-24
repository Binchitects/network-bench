#!/usr/bin/env bash
# Runs the full membench test plan against a server from the clients image (only Docker needed here)
# and saves the report in ./membench-results/.
#   scripts/bench.sh <server>            e.g. scripts/bench.sh 10.0.0.5   or   scripts/bench.sh 10.0.0.5:8088
# REBUILD=1 builds the image from this repository instead of using the published one.
# Without Docker, run the program from the release package instead: membench <server>
set -euo pipefail
SERVER=${1:?usage: $0 <server-ip or host:port>}
here=$(cd "$(dirname "$0")/.." && pwd)
image=ghcr.io/binchitects/memserve-clients:${NETBENCH_VERSION:-latest}
if [ "${REBUILD:-0}" = 1 ]; then
    image=memserve-clients:local
    docker build -q -t "$image" -f "$here/docker/clients/Dockerfile" "$here" >/dev/null
fi
mkdir -p membench-results
exec docker run --rm --network host -v "$PWD/membench-results:/work/membench-results" -w /work \
    -v /etc/localtime:/etc/localtime:ro -e MEMBENCH_ROUNDS -e MEMBENCH_SECONDS \
    --user "$(id -u):$(id -g)" "$image" membench "$SERVER"
