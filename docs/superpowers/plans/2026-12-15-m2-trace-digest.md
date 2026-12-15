# M2 plan: kernel trace capture + digest

Goal (spec §13 M2): a **standard**/**deep** diagnose captures a trace during the baseline. The digest names
1. **who is sending the storm** (source IP/MAC, protocol), and
2. **which driver is eating DPC/ISR time**.

The existing rules then cite those names. Acceptance: on the lab VM, an isolated-bridge storm is reported with its source IP and the top DPC driver, from a trace.

Split: **M2a** (this plan) = capture + DPC/ISR digest + packet-source digest + NET-001/CPU-001 enrichment + `tw analyze` + GUI. **M2b** = NET-002/003/004, CPU-002, DSK-001/002 and their extractors.

## Design decisions
- **Packets come from `pktmon`, not NDIS-PacketCapture.** pktmon is in-box since Windows 10 1809. It needs no capture-filter binding, can truncate to headers (`--pkt-size 64`), and converts to pcapng in-box (`pktmon etl2pcap`).
  - pcapng is a simple, documented format, so the packet digest is pure C#. That means it is unit-testable on Linux with synthetic captures.
  - Only aggregate counts by (source, protocol, destination port) leave the parser. Frame bytes are never stored. The ETL and pcapng files are deleted after digest unless `--keep-trace` is given.
- **DPC/ISR comes from WPR plus TraceEvent.** A custom `content/wprp/tracewright.wprp` profile enables kernel DPC, Interrupt, Loader and ProcessThread, with no stacks in M2a.
  - TraceEvent reads `PerfInfoDPC/ThreadedDPC/TimerDPC/ISR`. Duration = event time − `InitialTime`.
  - The routine address is mapped to a module through kernel `ImageLoad`/`ImageDCStart` (base, size, file name). No symbols are needed for module attribution.
  - The aggregation itself is pure code in Core (Linux-testable). The ETL reading adapter is Windows-only and is verified on the VM.
- **TraceEvent native support files:** reference the package with `ExcludeAssets` for the `msdia140.dll` copy, because symbol resolution is not used in M2a. This keeps the redistribution question (spec §10) out of the release zip. Check the publish output.
- **Guards:**
  - free disk ≥ 2× the cap;
  - ETL size cap of 512 MB via WPR buffers plus duration;
  - `wpr -status` at start: if another WPR session runs, refuse unless `--force`;
  - always `wpr -cancel` and `pktmon stop` in `finally`;
  - startup cleanup of orphaned Tracewright sessions.
- **Evidence schema 2:** add `trace: { windowSeconds, drivers[], packetSources[], notes[] }`. It stays absent for quick runs, and rules treat absence as "no trace" (no claims).

## Tasks
1. **pcapng reader + packet-source digest** (Core, TDD).
   - The reader handles SHB/IDB/EPB/SPB blocks, both endiannesses, and link type Ethernet.
   - The digest:
     - classifies non-unicast frames (broadcast, IPv4/IPv6 multicast) by protocol (ARP, mDNS 5353, SSDP 1900, LLMNR 5355, NetBIOS 137/138, DHCP 67/68, WS-Discovery 3702, IGMP, other);
     - groups them by source IP (falling back to MAC) and computes pps and share;
     - counts unicast in total.
   - Tests use synthetic pcapng files built in the test.
2. **DPC/ISR aggregator** (Core, TDD).
   - Inputs: the module map and the DPC/ISR records (cpu, routine, start, end, kind).
   - Outputs per driver: DPC ms, ISR ms, % of the window overall, worst-CPU %, longest DPC µs, and count.
   - Records whose routine is outside every module are counted as `unknown` and reported in notes.
3. **Evidence/Trace model + schema 2**: round-trip JSON tests, with old fixtures still loading.
4. **Rules**:
   - NET-001 adds the top-source evidence (name, protocol, share, pps). The title names the source when the share is ≥ `topSourceShare` (rules.yaml).
   - CPU-001 names the driver when a trace exists: the driver with the highest worst-CPU %, and a finding if it is above `dpcPercent`.
   - Without a trace, behavior is unchanged (regression tests on the existing fixtures).
5. **Windows capture**: `WprSession` (start/stop/cancel/status), `PktmonSession` (start/stop/etl2pcap), and the `tracewright.wprp` profile. A `TraceCapture` facade runs both for the baseline window and returns file paths. Guard logic goes behind an interface so the guard decisions are unit-tested.
6. **Windows digest adapter**: TraceEvent `ETWTraceEventSource` → task-2 records, plus pcapng → task-1 digest. This is Windows-only and is exercised on the VM.
7. **Orchestrator**: for standard/deep depth, run the trace capture in parallel with counters, then digest, delete the raw files, and attach `trace`. New events: "Kernel trace · 60s", "Digest". A capture failure becomes a gap, never a crash.
8. **CLI**: `tw analyze <run-dir>` re-runs the rules on the saved evidence; `tw analyze --etl <file> [--pcapng <file>]` digests external captures. `tw diagnose --keep-trace`.
9. **GUI**:
   - Findings shows "Top DPC/ISR drivers" (bar list) and "Non-unicast sources" (table) when a trace exists, as in the mockup.
   - Investigation shows the trace steps.
   - Depth picker: standard/deep explain "adds a kernel trace (about 60 s / 3 min)".
10. **VM verification**:
    - isolated temporary bridge storm (never the production VLAN): exit 10, the source IP named, and the top DPC driver named;
    - a quiet run gives exit 0;
    - cancel mid-capture leaves no WPR/pktmon session.

    Record the results in `docs/verification/M2.md`. Then clean up the bridge, NIC and VM.
