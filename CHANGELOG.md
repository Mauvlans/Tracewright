# Changelog

## Unreleased

## 0.8.0 (M5: local explanation)
- Optional plain-language explanation by a local model. It runs after the rules decide and never changes the verdict.
- Runtime: llama.cpp `llama-server` on 127.0.0.1, started only for the explanation step and stopped afterwards (`--no-repack`, 2k context, 8-bit KV cache).
- Model text is checked before it is shown. It is rejected for:
  - an unknown finding, or a missing one;
  - a number, driver, IP or MAC that isn't in the evidence;
  - blame on a healthy run;
  - "not up long enough" when the PC was;
  - restart advice;
  - internal field names or rule ids.
  
  One retry, then a built-in summary.
- `tw model list | pull | use`, and a model picker on the Diagnose page. Downloads are SHA-256 pinned in `content/models.yaml`.
- The default model, Qwen3 4B Instruct 2507, was chosen by an eval of 5 models × 10 cases × 3 runs. See docs/verification/M5.md.
- YamlDotNet 18.1.2 (GHSA-r5w3-c3gf-w53h).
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
