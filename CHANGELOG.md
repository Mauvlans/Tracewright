# Changelog

## Unreleased
- AI workloads: detect AI apps, agents and local model servers by evidence. Shows per-app CPU, RAM, GPU/NPU and VRAM, plus which cloud AI services each app connects to (domain names only). New rule AI-001. New GUI page and `tw ai` command.
- Desktop app (WPF, Windows 11 Fluent theme): Diagnose, Investigation, Findings, Drivers & filters, AI workloads, History.
- .NET 10 LTS.
- M1: `tw inventory`, `tw diagnose --symptom network-slow`, `tw playbooks list`. Rules NET-001 / CPU-001 / NET-005, uptime gate, JSON output and exit codes.
- M1.1: fixes from an independent review:
  - localized-Windows driver inventory
  - missing evidence now reports inconclusive instead of healthy
  - absolute tool paths
  - locked run-folder ACL
  - resume-aware uptime gate
  - exit-code and JSON error contract
