# netbench – test the network, the machine, and what an app costs it

[![build](https://github.com/Binchitects/network-bench/actions/workflows/build.yml/badge.svg)](https://github.com/Binchitects/network-bench/actions/workflows/build.yml)

One program, `membench`, answers four questions, each with repeated runs, confidence intervals and an HTML report:

| Question | Command |
|---|---|
| What does this **app** cost the machine? | `membench impact <command>` |
| How fast is this **machine**: CPU, memory, disk, responsiveness? | `membench system` |
| How fast is the **network**, and who is slow: client, server or network? | `membench <server>` (needs `memserve` on the server) |
| Did something get **slower** since the last run? | `membench compare <A> <B>` |

## Download and run

Get the package for your system from the [**releases page**](https://github.com/Binchitects/network-bench/releases/latest) and unpack it. There is nothing to install. Packages exist for Windows, Linux (glibc and Alpine/musl) and macOS, on x64 and ARM64. Each holds `membench`, `memserve` and this document.

```bash
tar xzf netbench-*-linux-x64.tar.gz && cd netbench-*/
./membench system
./membench impact "ffmpeg -i in.mp4 -f null -"
```

On macOS, first run `xattr -dr com.apple.quarantine netbench-*/`: the programs are not notarized. On Windows, SmartScreen may ask (*More info*, *Run anyway*). `SHA256SUMS` and the signed build provenance (`gh attestation verify <file> --repo Binchitects/network-bench`) let you check a download.

## What an app costs the machine: `membench impact`

```bash
membench impact ffmpeg -i in.mp4 -f null -         # a command: started and ended by membench
membench impact "./server & ./load-generator"      # a shell command line, in quotes
membench impact pid:1234                           # a running process: paused for the "off" half
membench impact container:postgres                 # a Docker or Podman container: also paused
```

membench measures the machine with the app **off and on in every round** (8 rounds, about 6 minutes), with the same tests in the same order, and compares the two halves of each round. Other load, heat and clock changes hit both halves, so they mostly cancel out. You get:

- **How much slower the machine gets**, for each test: the change, its 95% confidence interval, and a result:
  - *slower* (5% or more), *slightly slower* or *faster*: a real difference;
  - *no effect*: any difference is within ±5%;
  - *unclear*: these rounds can't tell. Use more rounds or a quieter machine.
- **What the app itself uses:** CPU cores, memory, disk reads and writes, processes and threads, both by itself and while the tests compete with it. Child processes are included.
- **What the whole machine does while only the app works:** CPU, memory, disk and network traffic, context switches, time spent waiting for CPU, memory and disk (Linux pressure), and CPU temperature.

Things to know:

- **The app must be doing its work.** An idle server costs almost nothing. Start its load in the same command line, or test the running app under real traffic.
- **⚠ `pid:` and `container:` really pause the app**, several times for up to 45 seconds. Clients see it hang, and watchdogs or health checks may restart it. Don't do this to something people depend on. membench always resumes the app when it ends, also after Ctrl+C. If membench itself is killed (`kill -9`), resume the app yourself with `kill -CONT <pid>` or `docker unpause <name>`.
- **A paused app keeps its memory**, so for `pid:` and `container:` the result covers what the app does, not the memory it holds.
- **A command that ends early is started again**, to keep the load up. Its output goes to `app.log`.
- Two versions of an app: run `impact` for each, then `membench compare` shows which one costs more.

## How fast the machine is: `membench system`

16 tests in at least 5 rounds, about 2 to 3 minutes. The same tests are used by `impact`.

| Area | Measured |
|---|---|
| CPU | maths on one thread and on all threads, AES-256-GCM, Deflate compression |
| Memory | read bandwidth of one thread, copy bandwidth of all threads, latency |
| Responsiveness | how late a thread wakes up (median and 99th percentile), handing work to another thread |
| Network stack | loopback TCP throughput and round trip (median and 99th percentile) |
| Disk | sequential write and read, random 4K reads with 16 threads, read latency (median and 99th percentile), commit (write + flush) |

The disk tests use a 512 MB file **in the current folder**, bypass the file cache, and delete the file afterwards. Run membench from the disk you want to test. Each pass writes up to about 300 MB, so a full `impact` run writes about 5 GB.

## Before and after: `membench compare`

```bash
membench compare membench-results/20261224-101500-system membench-results/20261225-093000-system
```

It compares two runs of the same kind (network, system or impact) and marks what really changed. It exits with code 1 when something got at least 5% slower, so it can guard a CI job. The two runs happened at different times, so the difference includes everything that changed in between. For one app's effect, `impact` is more reliable.

`MEMBENCH_ROUNDS` (rounds) and `MEMBENCH_SECONDS` (seconds per test) make these commands more precise or quicker. `MEMBENCH_SETTLE` (default 3) is how many seconds an app gets to start before it is measured: raise it for databases and other slow starters.

## The parts

| Component | What | How data moves |
|---|---|---|
| **memserve** (C#/.NET 10, `src/MemServe`) | HTTP/1.1, HTTPS, FTP, explicit FTPS | A random pattern (default 1 GiB) in a `memfd`. Files of **any size** (`1T.bin`, `37G`, …) are virtual and cycle through the pattern, so they cost no RAM. Plain TCP downloads use `sendfile()` and uploads `recv(MSG_TRUNC)`, so there's no copy into user space. TLS goes through OpenSSL with **kernel TLS** (kTLS) when the host has the `tls` module loaded: the kernel encrypts while `sendfile()`-ing the pattern. |
| **samba** (Samba 4.21, `docker/samba`) | SMB 2.0.2 – 3.1.1 server, optional SMB3 encryption | Real files on a `tmpfs` (RAM), created at start-up. `sendfile` for reads, `recvfile` for unsigned writes, async I/O, SMB3 multichannel. |
| **membench** (C#/.NET 10, `src/MemBench`) | test client: HTTP(S), FTP(S), files | Downloads with `recv(MSG_TRUNC)` (the kernel drops the data, nothing is copied), uploads with `sendfile()` from RAM. Over TLS it decrypts, or with `--tls-rx discard` drops the ciphertext unread so only the server is measured. Measures CPU per thread on **both** ends and prints a bottleneck verdict. |

The servers use **host networking**, so Docker's NAT and userland proxy are not in the data path. A Docker bridge costs about 5× in CPU per byte on this host; membench detects that too.

## Test servers with Docker

```bash
curl -O https://raw.githubusercontent.com/Binchitects/network-bench/main/compose.yaml   # or clone this repository
docker compose up -d        # memserve and Samba; Samba keeps 11 GB of test files in RAM (SMB_FILES)
docker compose logs -f      # memserve prints a live Gb/s line every second while traffic flows
```

Settings go into a file named `.env` next to it; [.env.example](.env.example) lists them. To build the images yourself, clone the repository and use `docker compose up -d --build`. Only memserve, without compose:

```bash
docker run -d --name memserve --network host --ulimit memlock=-1 --ulimit nofile=1048576 ghcr.io/binchitects/memserve
```

The published images are for x64 and ARM64. Their tags are the version (`1.1.0`), its series (`1.1`) and `latest`:

| Image | Contents |
|---|---|
| `ghcr.io/binchitects/memserve` | the HTTP, HTTPS, FTP and FTPS server |
| `ghcr.io/binchitects/memserve-samba` | the SMB server |
| `ghcr.io/binchitects/memserve-clients` | membench, plus curl, aria2, lftp, smbclient and iperf3 |

Defaults: HTTP `:80`, HTTPS `:443`, FTP and explicit FTPS `:21` (passive `50000-50100`), SMB `:445`, share `\\<host>\bench`, user `bench` / password `bench`. Without a certificate of your own, memserve makes a self-signed one at start (clients need `-k`).

## Run all tests: `membench SERVER`

One command, no options. membench finds memserve on the server (its HTTP, HTTPS and FTP ports, TLS, and the Samba share), runs the built-in test plan several times, checks every result and writes a statistical report:

```bash
scripts/bench.sh 10.0.0.5            # via the clients image, report in ./membench-results/
membench 10.0.0.5                    # or the program from the release package (Windows: membench.exe 10.0.0.5)
```

The plan: **12 scenarios, 54 test cases**. Each run is its own membench process (1 s warmup, 3 s measured, throughput sampled every 100 ms). The 3 rounds take about 15 minutes; with the extra runs a full run usually takes 20–25 minutes on a busy host, and never more than 35.

| Scenario | Test cases |
|---|---|
| Scaling: HTTP download | 1, 2, 4, 8, 16, 32, 64, 128 connections |
| Scaling: HTTPS download | 1, 2, 4, 8, 16, 32, 64 connections |
| Scaling: HTTP / HTTPS upload | 1, 4, 16, 64 connections each |
| FTP and FTPS | download and upload, 1 and 8 sessions |
| Object size | HTTP keep-alive GETs of 64K, 1M, 16M and 256M objects, plus HTTPS 1M (16 connections; also reports requests/s) |
| Client receive path | zero-copy `MSG_TRUNC` against copying into 64K, 256K and 1M buffers (Linux) |
| Client send path | `sendfile` against copying (Linux) |
| TLS cost | AES-128-GCM (baseline), AES-256-GCM, ChaCha20-Poly1305, server-only TLS (ciphertext dropped unread), client user-space TLS (the ciphers and the last one: Linux) |
| Many connections | HTTP 256 and 512 connections, HTTPS 128 |
| Sustained load | HTTP and HTTPS, 16 connections, 15 s runs: the whole time series |
| SMB share | read with 1 and 8 threads, write with 4 threads, through the OS client |

**How it measures**
- **Rounds:** every case runs in 3 rounds, each in a new random order. A slow moment on the host then spreads over all cases instead of biasing one.
- **Extra runs:** a case whose 95% confidence interval is still wider than ±5% of its mean gets extra rounds, up to 7 runs. If it still hasn't reached ±5%, the report says so.
- **Statistics for each case:**
  - the median of its runs (the headline number);
  - the mean with its 95% confidence interval (Student t);
  - the run-to-run variation (CV), min-max and quartiles;
  - outlier runs (modified z-score);
  - p5/p50/p95 of the 100 ms samples (how much throughput swings inside a run);
  - fairness between connections (Jain's index), CPU cores on both ends, Gb/s per server core, RTT and retransmits.
- **Baseline comparisons:** in scenarios with a baseline, each case is compared with it using Welch's t-test on log throughput (a ratio of geometric means). The difference is reported with its 95% CI and marked *significant* when p < 0.05; otherwise it is within the noise. Connection sweeps show this as the speedup over 1 connection.
- **Round consistency:** the report checks whether a whole round ran slower than the others. It also notes when memserve had started less than 10 minutes before the run: on the test machine a freshly started memserve ran 10–20% slower for its first 3–8 minutes. Start memserve a few minutes before a run.
- **Test data stays in RAM:** memserve locks its pattern in memory (`locked in RAM` in its first lines) so that an idle server isn't swapped out. Without Docker, that needs `ulimit -l unlimited`; otherwise it touches the data twice a minute, which makes swapping unlikely.

**Statuses**
- **PASS**: nothing looked wrong.
- **WARN**: something needs a look:
  - runs that vary by more than 10% (unstable);
  - connections that got under 10% of the average rate;
  - a server encrypting in user space (no kernel TLS);
  - adding connections that clearly *lowers* throughput by more than 20%;
  - a link under 1 Gb/s, or under 0.5 Gb/s on a real link.
- **FAIL**: errors, no data or a timeout in any run. membench exits with code 1, so it works in CI.
- **SKIP**: the protocol isn't available. For SMB on Linux, mount the share first (`sudo mount -t cifs //SERVER/bench /mnt/smb -o username=bench,password=bench`). On Windows, run `net use \\SERVER\bench /user:bench bench` first.

**Output:** everything goes into `membench-results/<time>-<server>/`.

| File | Contents |
|---|---|
| `report.html` | the statistical report: per-scenario charts with the CI of every point, each run as a dot, 100 ms time series, comparison tables |
| `report.md` | the same tables in Markdown |
| `summary.csv` | one row per case, with all the statistics |
| `runs.csv` | one row per run |
| `samples.csv` | every 100 ms sample of every run |
| `results.json` | everything, with each run's raw measurement and the command to re-run the case |
| `runs.jsonl` | each run as it finishes (kept even if the run is interrupted) |
| `log.txt` | the console output |
| `server-stats-start.json`, `server-stats-end.json` | memserve's own counters before and after |

Ctrl+C stops after the current case and still writes the report for what ran.

Two environment variables tune the length without options: `MEMBENCH_ROUNDS` (rounds every case gets, default 3) and `MEMBENCH_SECONDS` (measured seconds per run, default 3). For example, `MEMBENCH_ROUNDS=5` gives tighter intervals, and `MEMBENCH_ROUNDS=1 MEMBENCH_SECONDS=1` gives a quick check.

memserve advertises its ports and the Samba share in `/stats` (compose sets the share name). If memserve doesn't listen on 80, 8080, 8088, 443 or 8443, pass any of its ports: `membench 10.0.0.5:9000`.

## membench: find the bottleneck

```bash
docker run --rm --network host ghcr.io/binchitects/memserve-clients membench http://SERVER/ -c 4
```

Or use the program from the [release package](https://github.com/Binchitects/network-bench/releases/latest); it needs neither .NET nor Docker:

```bat
membench.exe http://SERVER/ -c 8
membench.exe https://SERVER/ -k -c 8
membench.exe Z:\10G.bin -c 8            &:: SMB: read a file on a share mapped with "net use Z: \\SERVER\bench"
```

**On Windows** everything works, with these differences: data is copied (there's no `MSG_TRUNC` or `sendfile`), TLS is SChannel (`SslStream`; `--cipher` only forces TLS 1.3, so the suite skips the cipher tests), file mode uses unbuffered I/O (`FILE_FLAG_NO_BUFFERING`), and per-thread CPU comes from the Windows thread times. A Windows client is therefore CPU-bound earlier than a Linux one, and membench says so in its verdict. `MEMBENCH_PORTABLE=1` makes the Linux build use the same portable code paths.

Memory: about 45 MB at 1 connection and 55–90 MB at 64. Each connection gets a 256 KB receive buffer (copy mode and TLS; `--buffer`), and uploads come from a 16 MB pattern (`--backing`).

```
membench -> http://127.0.0.1:8088/1T  download, 4 connections, 3s + 1s warmup, rx=trunc
  link: same host (kernel loopback, no NIC involved)
  server: memserve stats at http://127.0.0.1:8088/stats (24 cpus)
  [   1.0s]  296.90 Gb/s   client  2.61 cores, top thread  66%   server  296.19 Gb/s,  4.01 cores, top thread 100%   (warmup)
  [   2.0s]  306.77 Gb/s   client  2.71 cores, top thread  69%   server  306.58 Gb/s,  4.00 cores, top thread 100%
  ...
Result: 298.20 Gb/s (34.71 GiB/s) over 3.0s, 104.15 GiB moved
  per connection: min 73.39 Gb/s  avg 74.55 Gb/s  max 76.38 Gb/s
  client: 2.72 cores, busiest thread 68% of a core
  server: 4.00 cores, busiest thread 100% of a core, server counted 298.17 Gb/s
  tcp: rtt 0.021 ms

Verdict: LOOPBACK SENDER-BOUND - the sending thread (server) uses 100% of a core; on loopback it also runs the receiver's TCP processing, so this is this host's per-connection ceiling, not a weakness of either side
  next: measure across a real NIC to compare client and server
```

Across a real network, the same run ends in `LINK-BOUND`, `CLIENT-BOUND`, `SERVER-BOUND`, `TCP-WINDOW-BOUND` or `NETWORK-BOUND` instead.

How it decides: it reads the local NIC's link speed, the busiest client thread (from `/proc`), the busiest server thread (from memserve's `/stats`, which now includes per-thread CPU), and TCP RTT and window limits. The verdicts, checked in this order:

| Verdict | Meaning | What to do |
|---|---|---|
| `LINK-BOUND` | ≥ 90% of the local NIC's speed | That's the wire. If it's below 1 Gb/s, check the cable and switch port |
| `LOOPBACK SENDER-BOUND` | same host, plain TCP: the sending thread is saturated, and on loopback it also runs the receiver's TCP stack | The per-connection ceiling of this host. Test across a real NIC |
| `CLIENT- AND SERVER-BOUND` | a thread is saturated on both ends | add connections (`-c`) |
| `CLIENT-BOUND` | a client thread is at ≥ 85% of a core | add connections; use `--rx trunc` (the default) |
| `SERVER-BOUND` | a server thread is at ≥ 85% of a core | add connections, or the server needs more CPU |
| `HOST-CPU-BOUND` | same host: client and server together use ≥ 85% of all CPUs | The machine is full. Put client and server on separate hosts |
| `CLIENT-BOUND` / `SERVER-BOUND` (whole machine) | one side uses ≥ 85% of all its CPUs, even if no single thread is pegged | That machine is out of CPU (with TLS: crypto) |
| `TCP-WINDOW-BOUND` | bandwidth × RTT is near the TCP buffer maximum | raise `tcp_rmem`/`tcp_wmem` and `rmem_max`/`wmem_max`, or add connections |
| `LATENCY-BOUND` (file mode) | no CPU saturated; each thread waits for one block | raise `-c` or `--block` |
| `NETWORK-BOUND` | neither side saturated, link not full | the path: switches, congestion, loss, or a slower NIC at the far end |
| `NOT THE CLIENT` | the client is idle and the server has no `/stats` | the server or network is slow; check the server's CPU |

Targets and useful options (`membench --help` lists everything):

```bash
membench http://SERVER/ -c 8                 # download (GET /1T, keep-alive, repeated)
membench http://SERVER/ -u -c 8              # upload (endless PUT, discarded by memserve)
membench ftp://SERVER/ -c 4 --stats http://SERVER:80/stats
membench ftp://user:pass@other-ftp/file.iso  # any FTP server (no server CPU then)
membench http://SERVER/ --rx copy            # copy into a buffer like a real application does
membench https://SERVER/ -k -c 8             # HTTPS: the client decrypts, like a real client
membench https://SERVER/ -k --tls-rx discard # HTTPS: drop ciphertext unread, measures the server's TLS alone
membench https://SERVER/ -k --cipher aes128  # force a TLS 1.3 suite: aes128 | aes256 | chacha20
membench ftpes://SERVER/ -k -c 4             # explicit FTPS (AUTH TLS, PROT P); -u for STOR
membench /mnt/smb/10G.bin -c 8               # file read on a cifs mount (O_DIRECT, no page cache)
membench /mnt/smb/test.bin -u -c 4           # file write (deleted afterwards unless --keep)
membench http://SERVER/ --bind 10.1.0.2      # pick the source NIC
membench http://SERVER/ --json               # machine-readable result
```

SMB at full speed: mount with the kernel client, which is much faster than smbclient, then point membench's file mode at it:

```bash
sudo mount -t cifs //SERVER/bench /mnt/smb -o username=bench,password=bench,multichannel,max_channels=4
membench /mnt/smb/10G.bin -c 8
```

## Benchmark script

`scripts/bench.sh <server>` runs the full test plan (`membench SERVER`, above) from the clients image and saves the report in `./membench-results/`. For quick manual checks with other tools (curl, aria2c, lftp, smbclient, iperf3), use the same image: `docker run --rm -it --network host ghcr.io/binchitects/memserve-clients`.

## Measured on the build machine

i7-13700K (24 threads), DDR5, loopback only. These are the **software ceilings**; a real network test needs a second machine.

| Test | curl / smbclient | membench |
|---|---|---|
| HTTP download, 1 connection | 66 Gb/s (client-bound: curl copies the data) | 114 Gb/s |
| HTTP download, 16 connections | ~410 Gb/s | ~1 Tb/s |
| HTTP upload, 1 / 8 connections | 12–34 Gb/s | 101 / 479 Gb/s |
| FTP RETR, 1 / 8 sessions | ~50 Gb/s | 90 / 480 Gb/s |
| SMB get, 1 / 8 connections | ~23 / ~80 Gb/s (smbclient) | — (needs a cifs mount) |
| HTTP / FTP, 32 – 512 connections, either direction | — | ~1 Tb/s total, no starved connections |
| SMB get, 16 – 128 connections | ~80 Gb/s total, 0 failures | — |

Above ~32 connections every number is flat: client and server share the 24 hardware threads, so this is the box's ceiling. SMB tops out lower because Samba costs about 1 core per 6 Gb/s; at 32 connections `smbd` used 13 cores and smbclient 7.

memserve lowers the priority (nice +10) of threads that move bulk data. When hundreds of transfers saturate the CPU, new connections and `/stats` still get served right away. Without this, connections that arrived late waited seconds for their thread to start: at 512 connections, a third of them got no data at all.

So the software ceiling is far above any single NIC: one connection fills a 100 GbE link, and a few connections fill 400 GbE, as long as the client is efficient. Ordinary clients (curl, browsers, `cp`) copy every byte and will be the bottleneck first.

## TLS: HTTPS, FTPS, SMB3 encryption

- **HTTPS** listens on `HTTPS_PORT` and serves the same paths as HTTP (`/<size>`, uploads, `/stats`). It supports TLS 1.2 and 1.3 and ALPN `http/1.1`. With OpenSSL 3.5 the default is TLS 1.3, AES-256-GCM, and the X25519MLKEM768 key exchange.
- **FTPS** is explicit (RFC 4217): `AUTH TLS`, `PBSZ 0`, `PROT P` on the normal FTP port. Data connections are encrypted after `PROT P`, and `PROT C` switches back to clear. Implicit FTPS (port 990) is not offered.
- **Certificate**: self-signed ECDSA P-256 by default (CN `memserve`, SANs localhost, 127.0.0.1 and the hostname). To use your own, mount PEM files and set `TLS_CERT`/`TLS_KEY` (see `compose.yaml`).
- **SMB3 encryption**: `SMB_ENCRYPT=default` lets clients ask for it (`smbclient --client-protection=encrypt`, `mount -o seal`). `required` forces it on every session (guests are refused). Sessions use AES-128-GCM.

```bash
curl -k -o /dev/null https://HOST/10G
curl -k --ssl-reqd -o /dev/null ftp://HOST/10G.bin          # explicit FTPS
lftp -e "set ftp:ssl-force true; set ssl:verify-certificate no; get 10G.bin -o /dev/null; quit" ftp://u:p@HOST
```

Measured on the build machine (loopback, membench, client and server on the same 24-thread CPU):

| Test | 1 connection | 8 connections | 16+ connections |
|---|---|---|---|
| plain HTTP download (for comparison) | 88 Gb/s | 480 Gb/s | ~1 Tb/s |
| HTTPS download, client decrypts | 22 Gb/s | 78 Gb/s | ~95 Gb/s (host CPU full) |
| HTTPS download, `--tls-rx discard` (server only) | 24 Gb/s | 124 Gb/s | ~135 Gb/s |
| HTTPS upload | 22 Gb/s | — | ~92 Gb/s (host CPU full) |
| FTPS RETR / STOR | 23 / 25 Gb/s | 79 / 78 Gb/s | ~87 Gb/s |
| SMB get, unencrypted / encrypted (smbclient) | 24 / 16 Gb/s | 79 / 44 Gb/s | — / 46 Gb/s |

The table above is user-space TLS (.NET `SslStream`). It costs about one core per 15–25 Gb/s on each end. The cipher matters less than you might expect: AES-128 is only about 5% faster than AES-256, because most of the cost is per-record copying and syscalls, not the cipher. ChaCha20 is about 40% slower on this AES-NI CPU.

### Kernel TLS (kTLS)

memserve's default TLS engine (`KTLS=auto`) drives OpenSSL directly. After the handshake, OpenSSL hands the session keys to the kernel, and from then on the kernel encrypts while `sendfile()` sends the in-RAM pattern (and decrypts uploads). There's no user-space copy and no syscall per 16 KB record. It needs the kernel's `tls` module, **which only root can load**:

```bash
sudo modprobe tls                                        # until the next reboot
echo tls | sudo tee /etc/modules-load.d/tls.conf         # load it at every boot
```

Nothing else needs root: the container uses kTLS with its default privileges once the module is loaded. Without the module, memserve logs `kernel tls module not loaded` and OpenSSL encrypts in user space. `KTLS=off` switches back to .NET `SslStream`, and `KTLS=zerocopy` adds OpenSSL's TX-zerocopy sendfile flag (no measurable gain with software kTLS; it matters for NICs with TLS offload). `/stats` counts how TLS connections were served (`"tls":{"ktls_tx":…,"ktls_rx":…,"userspace":…}`), and membench prints `server tls: kernel (kTLS)` or `user space`.

Server-only HTTPS download (`--tls-rx discard`), TLS 1.3 AES-256-GCM, memserve pinned to the P-cores, client on the E-cores:

| Connections | SslStream | kTLS | Gain |
|---|---|---|---|
| 1 | 24.7 Gb/s | 30.5 Gb/s | +23% |
| 4 | 84 Gb/s | 116 Gb/s | +38% |
| 8 | 115 Gb/s | 193 Gb/s | +67% |
| 16 | 111 Gb/s | 274 Gb/s | +146% |

membench uses kernel TLS on its side too (Linux, `--ktls auto`, the default). Downloads are decrypted by the kernel straight into membench's buffer, several records per `recvmsg()` call. Uploads are `sendfile()`d from RAM and encrypted by the kernel. Realistic HTTPS, where the client really decrypts, with the server on CPUs 0–7 and the client on 8–15:

| Test | client SslStream | client kTLS | Gain |
|---|---|---|---|
| download, 1 connection | 23 Gb/s | 30 Gb/s | +31% |
| download, 8 connections | 92 Gb/s | 140 Gb/s | +52% |
| FTPS RETR, 4 sessions | 64 Gb/s | 94 Gb/s | +46% |
| upload, 4 connections | 76 Gb/s | 95 Gb/s | +26% |

With client kTLS, the verdict moves from `CLIENT-BOUND` to `SERVER-BOUND`, so membench is no longer the limit for HTTPS. `--ktls off` uses `SslStream` instead; `--tls-rx discard` always does.

### Hybrid CPUs (Intel P/E cores)

On an i7-13700K, a TLS connection runs **about 3× faster on a P-core than on an E-core** (kTLS, 1 connection: 39 vs 12–17 Gb/s). Unpinned runs vary by 20% or more depending on where the scheduler puts each thread. memserve and membench detect hybrid CPUs and print a note. For repeatable numbers, pin the server to the P-cores (`MEMSERVE_CPUSET=0-15` in `.env`; check `lscpu -e` for your CPU) and run the client with `taskset -c …` or `docker run --cpuset-cpus …`. Plain TCP is far less sensitive, and there the E-cores add throughput, so leave it unpinned for many-connection plain tests.

## Configuration (`.env`)

| Variable | Default | Meaning |
|---|---|---|
| `HTTP_PORT` / `HTTPS_PORT` / `FTP_PORT` | 80 / 443 / 21 | memserve ports (`0` disables one) |
| `FTP_TLS` | true | allow explicit FTPS (`AUTH TLS`) on `FTP_PORT` |
| `TLS_CERT` / `TLS_KEY` | – | PEM certificate and key paths inside the container; empty = self-signed |
| `KTLS` | auto | TLS engine: `auto` (OpenSSL, kernel TLS when the `tls` module is loaded), `zerocopy`, `off` (.NET SslStream) |
| `MEMSERVE_CPUSET` | – | CPUs memserve may use, e.g. `0-15` for the P-cores of a hybrid CPU; empty = all |
| `FTP_PASV_PORTS` | 50000-50100 | passive data ports |
| `FTP_PASV_ADDR` | – | IP announced in `PASV` replies; only needed behind NAT or bridge mode |
| `MEMSERVE_BACKING` | 1G | RAM for the random pattern. Bigger means less repetition inside one file; it doesn't change speed |
| `MEMSERVE_FILES` | 1M … 1T | virtual files shown in listings (any other size still works on request) |
| `SMB_FILES` | 1G,10G | real files created on the tmpfs; **they use this much RAM** |
| `SMB_TMPFS_SIZE` | 16g | tmpfs cap. It must cover `SMB_FILES` plus uploads, which stay in RAM until deleted. RAM is only used as data is written |
| `SMB_USER` / `SMB_PASS` / `SMB_SHARE` | bench / bench / bench | credentials and share name |
| `SMB_GUEST` | yes | allow guest access (unknown users map to guest) |
| `SMB_ENCRYPT` | default | SMB3 encryption: `default` (client decides), `off`, `desired`, `required` (also disables guests) |
| `SMB_INTERFACES` | all | interfaces Samba advertises for multichannel, e.g. `eth0 eth1` |
| `SMB_PORT` | 445 | SMB port |

Without host networking (some Docker Desktop setups), use the bridge override. Expect lower numbers:

```bash
docker compose -f compose.yaml -f compose.bridge.yaml up -d
```

## Using the servers with ordinary tools

**HTTP**: `GET /<size>` (`/10G`, `/512M`, `/1.5T.bin`, with ranges) returns random data. `PUT /name` or `POST /anything` is an upload sink that answers with JSON `{bytes, seconds, gbps}`. `GET /stats` returns counters and server CPU; `GET /health` returns `ok`.

```bash
curl -o /dev/null http://HOST/10G
aria2c -x16 -s16 -d /dev -o null --allow-overwrite=true http://HOST/100G
```

**HTTPS**: the same paths over TLS, e.g. `curl -k -o /dev/null https://HOST/10G`.

**FTP**: any user name and password, one flat directory with the same virtual files. `STOR` is a sink, and `REST` (resume) works. Explicit FTPS works too: `curl -k --ssl-reqd ftp://HOST/10G.bin`.

**SMB**: `smbclient //HOST/bench -U bench%bench -c 'get 10G.bin /dev/null'`, or on Windows `net use Z: \\HOST\bench /user:bench bench`. Windows 11 24H2 and later require signing and refuse guest logons, so log in as `bench`.

## Running without Docker

The release package has `memserve` for every platform:

```bash
./memserve --http-port 8080 --https-port 8443 --ftp-port 2121     # ports above 1024 need no root
./membench SERVER:8080                                            # on the other machine
```

The zero-copy paths and kernel TLS are Linux-only. On Windows and macOS both programs copy the data, so they reach lower speeds.

## Building and releasing

```bash
dotnet test tests/MemBench.Tests      # unit tests (.NET 10 SDK)
scripts/package.sh linux-x64          # artifacts/netbench-<version>-linux-x64.tar.gz; without arguments: every platform
scripts/smoke-test.sh <folder>        # runs unpacked programs like a user would
```

GitHub Actions does this for every push, and runs each package on its own platform. To release:

1. Set `<Version>` in `src/Directory.Build.props` and add a section to `CHANGELOG.md`.
2. Push a tag: `git tag v1.2.0 && git push origin v1.2.0`.

The release is published only when every platform passes and the tag, the version and the change log agree. The change log section becomes the release notes.

## Tuning for 25–400 Gb/s links

Run membench first: it tells you which of these matters.

- **TCP buffers** (`TCP-WINDOW-BOUND`): `sysctl -w net.core.rmem_max=268435456 net.core.wmem_max=268435456 net.ipv4.tcp_rmem="4096 131072 268435456" net.ipv4.tcp_wmem="4096 131072 268435456"` on both ends.
- **Connections** (`*-BOUND` on one thread): one TCP flow costs about one core at 50–100 Gb/s (TLS: 15–25 Gb/s). Use `-c 4` to `-c 16`, and SMB multichannel.
- **MTU 9000** end to end, if your network supports jumbo frames: fewer packets for the same bytes.
- **Separate machines**: on one host, client and server share CPU and memory bandwidth (`LOOPBACK SENDER-BOUND`).
- **TLS**: load the `tls` module on the server (`sudo modprobe tls`) so memserve uses kernel TLS (+50% to +150%), and pin to P-cores on hybrid CPUs.
- **SMB**: use the kernel cifs client with `multichannel,max_channels=4` (Windows does multichannel automatically). Signing costs about 15–25% and encryption about 35–45%. Samba's per-connection limit is also lower than memserve's.

## Limitations

- memserve uploads are discarded. A file uploaded with `PUT` or `STOR` shows up with its size, but reading it back returns pattern data.
- memserve uses one flat directory. FTPS is explicit only (no implicit FTPS on port 990), and data connections don't require TLS session reuse.
- SMB files are real tmpfs files, so their size is real RAM.
- membench speaks HTTP/1.1 and HTTPS (Content-Length or read-until-close), FTP and explicit FTPS in passive mode, and files. It has no native SMB client: use a cifs mount on Linux or a mapped drive on Windows, plus file mode.
- macOS opens TLS connections slowly: on GitHub's Intel Macs, 128 of them took about a minute (not part of the measured time).
- On Windows and macOS the packages are tested on GitHub's virtual machines, not on physical hardware.
- `membench impact`: disk use of an app and the machine's disk, network and pressure numbers need Linux (Windows shows the app's disk use too). For containers, what the app itself uses is shown on Linux with cgroup v2.
- When membench stops mid-download it aborts its connections, and memserve stops sending once it sees the client hang up. memserve treats a client that half-closes during a bulk kTLS download as gone.
