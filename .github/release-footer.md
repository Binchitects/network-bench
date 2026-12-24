## Which file do I need?

| Computer | Download |
|---|---|
| Windows (Intel/AMD) | `netbench-@VERSION@-win-x64.zip` |
| Windows on ARM | `netbench-@VERSION@-win-arm64.zip` |
| Linux (Intel/AMD) | `netbench-@VERSION@-linux-x64.tar.gz` |
| Linux on ARM (64-bit) | `netbench-@VERSION@-linux-arm64.tar.gz` |
| Alpine and other musl Linux | `netbench-@VERSION@-linux-musl-x64.tar.gz` or `-arm64` |
| Mac with Apple silicon | `netbench-@VERSION@-osx-arm64.tar.gz` |
| Mac with Intel | `netbench-@VERSION@-osx-x64.tar.gz` |

Unpack it and run the program; nothing needs to be installed.

```
./membench system               # how fast is this machine
./membench impact <command>     # what does this app cost the machine
./memserve                      # the test server; on another machine: ./membench <server>
```

With Docker (x64 and ARM64):

```
docker run -d --name memserve --network host --ulimit memlock=-1 ghcr.io/binchitects/memserve:@VERSION@
docker run --rm --network host ghcr.io/binchitects/memserve-clients:@VERSION@ membench <server>
```

- **Windows:** the programs are not signed, so SmartScreen may ask: *More info*, then *Run anyway*.
- **macOS:** the programs are not notarized. After unpacking: `xattr -dr com.apple.quarantine netbench-@VERSION@-osx-*`
- **Alpine:** `apk add libstdc++ libgcc`, and `openssl` for HTTPS tests.
- **Check a download:** `sha256sum -c SHA256SUMS --ignore-missing`, or `gh attestation verify <file> --repo Binchitects/network-bench`
