# Tracewright

**Symptom in, root cause out: a troubleshooting agent for Windows.**

You describe what's wrong ("the network is slow"). Tracewright collects evidence from PerfMon counters and the driver, minifilter and network-filter inventory (kernel traces with WPR are coming in M2). Deterministic rules turn that evidence into a root cause with the numbers behind it. Fixes are proposed and are never applied without your confirmation.

> **Status: early preview (v0.3).** A desktop app (`Tracewright.exe`) and a CLI (`tw`) diagnose the `network-slow` symptom. Kernel traces (M2), fixes (M4) and the local LLM (M5) are still to come. Not ready for production use.

![Findings screen](docs/screenshots/findings.png)
*Desktop app: Findings after a 5,000 pkt/s multicast flood in the lab.*

## What works today (M1)

```powershell
# elevated prompt
tw inventory                                  # adapters, NDIS filters, FS minifilters, kernel drivers (third-party flagged)
tw diagnose --symptom network-slow            # 60 s PerfMon baseline + rules
tw diagnose --symptom network-slow --json     # one JSON document on stdout, for scripts
tw ai                                         # AI apps, agents and model servers running now + their CPU/RAM/GPU/NPU
tw playbooks list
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
- **LAN multicast/broadcast storms** (NET-001)
- **DPC/ISR CPU hogging** (CPU-001)
- **Retransmits without a local cause** (NET-005)
- **AI apps and agents competing for the PC** (AI-001): Copilot, ChatGPT/Claude desktop, Cursor, Ollama/LM Studio, CLI agents talking to cloud AI APIs, and anything that loads an AI runtime (ONNX Runtime, DirectML, CUDA, PyTorch, llama.cpp, OpenVINO, QNN). Tracewright never reads prompts, chats or files.

Real-Windows verification: [`docs/verification/M1.md`](docs/verification/M1.md).

## Design principles
- **Code does the forensics.** Rules and measurements decide the root cause. The (future, optional) local LLM only steers and explains.
- **Uptime gate.** Nothing counts as fixed until 15 minutes after boot or resume, because a reboot temporarily hides many network problems.
- **Reversible by default.** Every fix backs up first, gets read back, and comes with a revert.
- **Local only.** No telemetry. Traces never leave the machine.

## Build
Requires the .NET 8 SDK. Builds on Windows or Linux; it runs on Windows 10 22H2+ / 11 / Server 2019+.
```
dotnet test
dotnet publish src/Tracewright.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Docs
- Product spec: [`docs/PRODUCT-SPEC.md`](docs/PRODUCT-SPEC.md)
- Roadmap: M1 CLI quick diagnose ✅ → M2 kernel traces → **M3 GUI** → M4 fixes + verify → M5 local LLM → M6 release
- Mockups: [`sketches/001-fluent-app/`](sketches/001-fluent-app/)

## Contributing / security
See [CONTRIBUTING.md](CONTRIBUTING.md) and [SECURITY.md](SECURITY.md).

## License and trademarks
MIT. See [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
Microsoft, Windows and related marks are trademarks of the Microsoft group of companies. Tracewright is an independent project, not affiliated with or endorsed by Microsoft.
