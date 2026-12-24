# Change log

Versions follow [semantic versioning](https://semver.org). Each release's packages are on the [releases page](https://github.com/Binchitects/network-bench/releases).

## [Unreleased]

### Added
- **Docker images** for x64 and ARM64 on GitHub's registry: `ghcr.io/binchitects/memserve`, `memserve-clients` (membench and other clients) and `memserve-samba`. `compose.yaml` and `scripts/bench.sh` use them, so nothing has to be built any more. They are also available for 1.1.0.

## [1.1.0] - 2026-12-24

The first release with ready-to-run packages. membench now also tests the machine itself and what an app costs it.

### Added
- **`membench impact <app>`** measures how much an app slows the machine down. It switches the app off and on in every round, runs the same 16 tests both ways and compares them within the round. The app can be a command, a running process (`pid:1234`) or a Docker or Podman container (`container:name`). The report shows each slowdown with its 95% confidence interval, what the app itself uses (CPU, memory, disk), and what the whole machine does while only the app is working.
- **`membench system`** measures the machine: CPU (one thread and all threads, AES, compression), memory (bandwidth and latency), responsiveness (wake-up delay, thread hand-off), the loopback network stack, and the disk (throughput, random reads, latency, commit time).
- **`membench compare A B`** compares two saved runs, for example before and after an update. It exits with code 1 when something got at least 5% slower, so it can guard a CI job.
- **`membench --version`**.
- **Packages** for Windows, Linux (glibc and musl) and macOS, each for x64 and ARM64, with checksums and signed build provenance. Every package is tested on its own platform before it is published.
- Unit tests, and a smoke test that runs all network tests, the system test and an impact test with a known load.

### Changed
- memserve and membench share one version number (`src/Directory.Build.props`).
- `results.json` of a network run now has `"kind": "network"`.

### Fixed
- **memserve kept idle for a long time could be up to 400 times slower at first.** A machine short of memory had moved the server's test data to swap, so downloads waited for the disk until it was read back. memserve now locks the data in RAM, or keeps it in use where locking is not allowed.
- **Hundreds of connections at once failed on Windows and macOS.** The server now accepts connections ahead of moving data there too, membench opens at most 64 at the same moment (16 with TLS), and no connection moves data before the server has accepted all of them. This also shares the bandwidth more fairly there.
- On an overloaded machine a run could be measured for less time than asked. It now always gets the full time.
- The TLS cipher tests are skipped outside Linux, where a program cannot choose the cipher. On Windows they ran with another cipher than their name said; on macOS they failed.
- The advice to load the kernel TLS module appears only when the server runs Linux.

## [1.0.0] - 2026-12-19

In the repository only; there were no packages.

### Added
- **memserve**: an in-memory test server for HTTP, HTTPS, FTP and explicit FTPS. Files of any size, zero-copy sending and receiving on Linux, kernel TLS.
- **membench**: a maximum-throughput client that tells whether the client, the server or the network is the bottleneck.
- **`membench SERVER`**: 12 scenarios with 54 test cases, repeated in random-order rounds, with a statistical report (medians, confidence intervals, significance tests, 100 ms samples).
- Samba on a RAM disk for SMB tests, Docker Compose files and client images.

[1.1.0]: https://github.com/Binchitects/network-bench/releases/tag/v1.1.0
[1.0.0]: https://github.com/Binchitects/network-bench/commits/v1.1.0
