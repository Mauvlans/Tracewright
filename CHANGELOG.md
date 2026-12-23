# Changelog

## Unreleased

## 0.11.1
- screen-slow: recognises Windows 365 / Azure Virtual Desktop sessions (`RDP-SxS…#N`), not only `RDP-Tcp#N`, so click/typing delay and "your own session" are read there. Found in the first Windows 365 field run.
- Explanations: on an inconclusive result the explanation now says why (for example "the screen changed in only 0 of 60 seconds") instead of "found no problem". Prompt narrate-v5; the guard rejects all-clear wording on inconclusive runs.

## 0.11.0
- New symptom **Screen is blurry or slow** (`screen-slow`) for Windows 365, Azure Virtual Desktop and Remote Desktop. Run it inside the remote session while using it. It reads Windows' remote-display counters (picture quality, frames dropped by cause, encoding time, round trip, TCP vs UDP, input delay) and the busiest processes.
- Rules RDP-001 (the connection can't keep up), RDP-002 (TCP only, no UDP), RDP-003 (the remote PC is too busy; names the process), RDP-004 (the connecting device can't keep up), RDP-005 (long round trip).
- Findings page: a "Remote session during this run" card, shown even on a healthy result.
- Inconclusive when there is no remote session on the PC or the screen hardly changed during the check. Checks for a physical PC's own screen come later.

## 0.10.1
- cpu-idle: if the keyboard or mouse was used for more than 20% of the check, a quiet result is reported as inconclusive (exit 20) with "the PC was in use for N of M seconds", instead of healthy. Found on the maintainer's desktop: 45 of 120 seconds in use.

## 0.10.0 (High CPU while idle)
- New symptom `cpu-idle`. It names the process (and the services inside svchost) keeping the CPU busy, with plain-words names for Windows Update, Search indexing, Defender, OneDrive, memory compression and others. At standard depth, the kernel trace names the driver behind a busy "System" process.
- Rules IDLE-001 (busy process) and IDLE-002 (kernel threads). Recommendations only, no automatic changes.
- Keyboard/mouse use during the check is recorded. If the PC was in use, a busy process is reported as contributing, not as the cause.
- Investigation page tiles follow the symptom (whole-PC CPU for cpu-idle). Findings show the busiest processes.
- The kernel trace no longer captures packets for symptoms that don't use them.

## 0.9.0 (M6: release pipeline)
- MSI installer: Program Files, a Start menu shortcut, and `tw` on the system PATH. Uninstall keeps runs and fix journals in ProgramData.
- Releases are built by GitHub Actions from the tag, as a zip and an MSI, each with a build-provenance attestation (`gh attestation verify`). Not code-signed yet.
- CI on every PR: tests on Linux and Windows, an MSI build, and gitleaks.
- `tw export` and **Export for sharing…**: zip a run with IP and MAC addresses replaced, for bug reports. Traces are never included.
- Tester program: TESTING.md and a "Run report" issue form.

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
