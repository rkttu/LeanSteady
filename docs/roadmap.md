# LeanSteady roadmap

## Managed IPv4 networking for Linux guests

**Planned.** Bring the IPv4 direct networking that LeanSteady uses from unkernel's `NetStack` into `LeanSteady.Sdk`. With a prepared kernel bundle, SDK applications, the CLI, and the desktop sample could enable guest internet access on a host without Node.js. The [bundle preparation workflow](usage.md#manual-bundle-builds-through-the-sdk) uses Node.js separately to build the boot files.

### Implementation scope

1. Reuse the [`GuestNetwork` Wasmtime imports, frame queues, and guest wake path](../src/LeanSteady.Sdk/GuestNetwork.cs). Process frames inside the .NET host and use `System.Net.Sockets.Socket` and the host DNS resolver for upstream traffic. Preserve the existing opt-in network setting.
2. Build a proof of concept for ARP, DHCP, DNS, and outbound IPv4 TCP. Verify HTTP and HTTPS from a booted guest.
3. Match the current [unkernel direct backend](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/4.network.md) for UDP, gateway ICMP, and connection lifetime. Cover TCP retransmission, receive windows, backpressure, half-close, resets, bounded queues, and socket cleanup on guest shutdown. Preserve the existing handling of host loopback access.

The initial estimate is about one developer-week for the proof of concept and two to four developer-weeks in total, including Windows and Linux release verification.

### Acceptance criteria

- Adapt the [upstream packet tests](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/test/net.test.ts) to cover DHCP leases, DNS success and failure, TCP flow control and retransmission, UDP round trips, and cleanup after connection or guest shutdown. Exercise malformed frames and concurrent transfers in the managed backend.
- Add an outbound networking check to the [Native AOT workflow](../.github/workflows/native-aot.yml). Start the `win-x64` and `linux-x64` CLI builds with a prepared bundle on hosts where Node.js is unavailable to the CLI. Verify BusyBox `wget`, then boot Ubuntu and verify `apt-get update` and package installation.
