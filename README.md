# Tracewright

**Symptom in, root cause out: a troubleshooting agent for Windows.**

You describe what's wrong ("the network is slow"). Tracewright collects evidence from:
- PerfMon counters;
- the driver, minifilter and network-filter inventory;
- a short kernel trace (WPR: which driver is using DPC/ISR time);
- a header-only packet capture (who is flooding the network).

Deterministic rules turn that evidence into a root cause, with the numbers behind it. Fixes are proposed, never applied without your confirmation, and can be undone. An optional local model can add a short plain-language explanation. It never decides anything.

> **Status: preview (v0.11).** A desktop app (`Tracewright.exe`) and a CLI (`tw`) diagnose `network-slow`, `cpu-idle` (high CPU while idle) and `screen-slow` (blurry or slow Windows 365 / AVD / Remote Desktop sessions). Not ready for production use.

![Findings screen](docs/screenshots/findings-explanation.png)
*Desktop app: Findings after a 5,000 pkt/s multicast flood in the lab, with the optional local-model explanation.*

## Install
Download `Tracewright-<version>-x64.msi` (or the portable zip) from [Releases](https://github.com/Mauvlans/Tracewright/releases).
- The MSI adds a Start menu entry and puts `tw` on the PATH.
- Preview builds aren't code-signed yet, so SmartScreen will warn. Check a download with `gh attestation verify <file> -R Mauvlans/Tracewright`.

Testers: see [TESTING.md](TESTING.md).

## Usage

```powershell
# elevated prompt
tw inventory                                       # adapters, NDIS filters, minifilters, WFP callouts, kernel drivers
tw diagnose --symptom network-slow                 # standard: 2 min PerfMon + kernel trace + packet headers + rules
tw diagnose --symptom network-slow --depth quick   # 1 min, counters only
tw diagnose --symptom network-slow --json          # one JSON document on stdout, for scripts
tw diagnose --symptom cpu-idle                     # who keeps the CPU busy while the PC should be idle
tw diagnose --symptom screen-slow                  # inside a Cloud PC / remote session: connection, remote PC or your device?
tw fix list --run <id>                             # what can be fixed, in plain words
tw fix apply <fix> --run <id> --yes                # backs up, applies, reads back; tw fix revert undoes it
tw verify --run <id>                               # re-measures after 15 min uptime: Fixed / Not fixed
tw ai                                              # AI apps, agents and model servers + their CPU/RAM/GPU/NPU
tw model list | pull <id> | use <id|none>          # optional local model for the explanation
tw export --run <id>                               # zip a run for a bug report (IP/MAC addresses redacted)
```

| Exit code | Meaning |
|---|---|
| 0 | healthy |
| 10 | finding (root cause) |
| 20 | inconclusive (contributing factors only, or evidence missing) |
| 30 | needs an elevated prompt |
| 40 | uptime gate not met (re-run after 15 min of uptime) |
| 50 | capture failed |
| 1 | error |

Detects today:
- **LAN broadcast/multicast storms**, naming the sending device (NET-001)
- **A network add-on (WFP callout) or NDIS filter costing CPU on every packet** (NET-002, NET-003)
- **RSS off, so all network work lands on one CPU** (NET-004)
- **A driver hogging a CPU with DPCs/interrupts** (CPU-001)
- **Retransmits without a local cause** (NET-005)
- **A program or service keeping the CPU busy while idle** (IDLE-001), named in plain words for Windows Update, Search, Defender, OneDrive…
- **A driver keeping the CPU busy in kernel threads** (IDLE-002)
- **AI apps and agents competing for the PC** (AI-001). Tracewright never reads prompts, chats or files.

## Optional local model
The verdict always comes from the rules. A local model can turn the findings into two to four plain sentences:
- **Runtime:** llama.cpp `llama-server`, bound to 127.0.0.1. It starts only for the explanation step and is stopped afterwards.
- **Recommended model:** Qwen3 4B Instruct 2507 (Apache-2.0, 2.5 GB). In the lab it took about 11 s per run and peaked at 2.9 GB working set. See [`docs/verification/M5.md`](docs/verification/M5.md).
- **Checking:** every number, driver, IP and finding in the text is checked against the evidence. Text that fails is retried once, then replaced by a built-in summary.
- **Nothing is bundled.** `tw model pull` (or the Diagnose page) downloads from pinned URLs and checks a SHA-256 before use.

## Design principles
- **Code does the forensics.** Rules and measurements decide the root cause. The optional local model only explains.
- **Uptime gate.** Nothing counts as fixed until 15 minutes after boot or resume, because a reboot temporarily hides many network problems.
- **Reversible by default.** Every fix backs up first, gets read back, and comes with a revert.
- **Local only.** No telemetry. Traces never leave the machine.

Real-Windows verification: [M1](docs/verification/M1.md) · [M2](docs/verification/M2.md) · [M4](docs/verification/M4.md) · [M5](docs/verification/M5.md) · [M6](docs/verification/M6.md).

## Build
Requires the .NET 10 SDK. Builds on Windows or Linux; it runs on Windows 10 22H2+ / 11 / Server 2019+.
```
dotnet test
dotnet publish src/Tracewright.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Docs
- Product spec: [`docs/PRODUCT-SPEC.md`](docs/PRODUCT-SPEC.md)
- Roadmap: M1 CLI ✅ → M2 kernel traces ✅ → M3 GUI ✅ → M4 fixes + verify ✅ → M5 local explanation ✅ → **M6 release**
- Mockups: [`sketches/001-fluent-app/`](sketches/001-fluent-app/)

## Contributing / security
See [CONTRIBUTING.md](CONTRIBUTING.md) and [SECURITY.md](SECURITY.md).

## License and trademarks
MIT. See [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
Microsoft, Windows and related marks are trademarks of the Microsoft group of companies. Tracewright is an independent project, not affiliated with or endorsed by Microsoft.
