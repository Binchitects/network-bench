#!/usr/bin/env bash
# Runs the packaged programs the way a user does, on any platform: every network test, the system test, and an impact
# test of a load whose effect is known.   scripts/smoke-test.sh <folder with membench and memserve> [network|machine]
# Needs curl and python. Takes about 9 minutes; the two halves can run on two machines. Ports: 18088, 18443, 12121
# and 52000-52600.
set -euo pipefail
bin=$(cd "${1:?usage: $0 <folder with membench and memserve> [network|machine]}" && pwd)
part=${2:-all}
case $part in all|network|machine) ;; *) echo "unknown part: $part" >&2; exit 2 ;; esac
here=$(cd "$(dirname "$0")" && pwd)
exe=""; [ -e "$bin/membench.exe" ] && exe=.exe
membench=$bin/membench$exe memserve=$bin/memserve$exe
py=$(command -v python3 || command -v python)
case ${OS:-} in Windows_NT) py=$(command -v python); burn=$(cygpath -w "$here/burn-cpu.py") ;; *) burn=$here/burn-cpu.py ;; esac
work=$(mktemp -d); cd "$work"
pids=()
cleanup() { for p in ${pids[@]+"${pids[@]}"}; do kill "$p" 2>/dev/null || true; done; }
trap cleanup EXIT
step() { echo; echo "=== $*"; }
fail() { echo "FAILED: $*" >&2; exit 1; }
newest() { ls -d membench-results/*-"$1"* | tail -1; }

step versions
"$membench" --version
want=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' "$here/../src/Directory.Build.props")
[ "$("$membench" --version | tr -d '\r')" = "membench $want" ] || fail "wrong version, want $want"

if [ "$part" != machine ]; then
step "network: every test case once"
"$memserve" --http-port 18088 --https-port 18443 --ftp-port 12121 --ftp-pasv-ports 52000-52600 --backing 64M --stats-interval 0 > memserve.log 2>&1 &
pids+=($!)
for _ in $(seq 60); do curl -fs http://127.0.0.1:18088/health >/dev/null 2>&1 && break; sleep 0.5; done
cat memserve.log
[ "$(curl -fs http://127.0.0.1:18088/1M | wc -c | tr -d ' ')" = 1048576 ] || fail "1M is not 1 MiB"
MEMBENCH_ROUNDS=1 MEMBENCH_SECONDS=1 "$membench" 127.0.0.1:18088 > network.log || { cat network.log; fail "network tests"; }
sed -n '/^Summary/,$p' network.log
kill "${pids[0]}"; pids=()
fi

if [ "$part" != network ]; then
step "system"
MEMBENCH_ROUNDS=2 "$membench" system
"$py" - "$(newest system)" <<'PY'
import json, sys
r = json.load(open(sys.argv[1] + "/results.json", encoding="utf-8"))
ids = {m["id"] for m in r["metrics"]}
want = {"cpu_1", "cpu_all", "mem_read", "mem_copy", "mem_latency", "wake_p99", "handoff", "net_stream", "net_rtt_p50", "disk_write", "disk_read", "disk_iops", "disk_lat_p99", "disk_commit"}
assert want <= ids, f"missing: {want - ids}"
assert all(v > 0 for m in r["metrics"] for v in m["values"] if not m["id"].startswith("wake")), "a test measured nothing"
PY
"$membench" compare "$(newest system)" "$(newest system)" || fail "a run compared with itself must not be slower"

step "impact: a load on every CPU must slow the CPU test down"
MEMBENCH_ROUNDS=6 MEMBENCH_SETTLE=1 "$membench" impact "$py" "$burn" || { cat "$(newest impact)/app.log"; fail "impact"; }
"$py" - "$(newest impact)" <<'PY'
import json, os, sys
r = json.load(open(sys.argv[1] + "/results.json", encoding="utf-8"))
m = {x["id"]: x for x in r["metrics"]}["cpu_all"]
# not the verdict: on a noisy shared CI machine "unclear" can be the honest one after 6 rounds (unit tests cover the verdicts)
assert m["change_pct"] < -20, f"CPU test: {m['change_pct']}% ({m['result']})"
cores = sorted(u["cpu_cores"] for u in r["app_use_when_quiet"])[len(r["app_use_when_quiet"]) // 2]
assert cores > 0.6 * os.cpu_count(), f"the load uses all {os.cpu_count()} CPUs, measured {cores}"
cpu = [x for x in r["machine_when_quiet"] if x["name"] == "CPU in use"][0]
# a copy of the load that was still running would fill every CPU; the CI machines' own background work does not
assert cpu["median_on"] > cpu["median_off"] and cpu["median_off"] < 0.9 * os.cpu_count(), f"CPU in use {cpu['median_off']} off, {cpu['median_on']} on: did all of the load end?"
print(f"OK: CPU test {m['change_pct']:.0f}%, load measured at {cores:.1f} of {os.cpu_count()} CPUs")
PY

step "impact: pausing a running process, which must run on afterwards"
"$py" "$burn" > burn.log &
pids+=($!)
for _ in $(seq 40); do [ -s burn.log ] && break; sleep 0.25; done
target=$(tr -d '\r' < burn.log)
MEMBENCH_ROUNDS=2 MEMBENCH_SETTLE=1 "$membench" impact "pid:$target"
"$py" - "$(newest impact-pid)" <<'PY'
import json, sys
r = json.load(open(sys.argv[1] + "/results.json", encoding="utf-8"))
cpu = [x for x in r["machine_when_quiet"] if x["name"] == "CPU in use"][0]
assert cpu["median_on"] > cpu["median_off"] + 0.5, f"CPU in use {cpu['median_off']} paused, {cpu['median_on']} running: was it paused at all?"
print(f"OK: machine at {cpu['median_off']:.2f} cores while paused, {cpu['median_on']:.2f} while running")
PY
kill -0 "${pids[0]}" || fail "the paused process did not survive"
fi

step "all good"
