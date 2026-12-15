# Tracewright: Windows Black-Box Troubleshooter: Design (draft)

## Intent
Take a symptom ("network slow", "UI hitching", "high CPU at idle") on a Windows machine, collect evidence (PerfMon, WPR/ETW kernel traces, driver/filter inventory), reason to a root cause, and propose a reversible fix. The goal is to reproduce what worked in the Nov 2026 network-slowness investigation without needing a human expert in the loop.

## Goals
- Lightweight install on Windows 10/11 that runs on 8 GB RAM machines.
- Diagnose kernel-level causes: file-system minifilters, network filter drivers (NDIS LWF), WFP callouts, DPC/ISR storms, third-party drivers, disk/storage latency, power/C-state stalls, LAN storms.
- Every conclusion is backed by evidence: numbers, the trace excerpt, and the rule that fired.
- Fixes are reversible only: back up, change one thing, re-measure, show before/after, offer the revert.

## Non-goals (v1)
- Crash dump (BSOD) analysis.
- Fleet management or a central console.
- Diagnosing switch/router configuration. The agent only reports "LAN-side suspected" unless optional read-only UniFi access is configured.

## Anti-goals
- The LLM declares a root cause without a rule or measurement behind it.
- Calling something fixed before the uptime gate passes (15 minutes or more post-reboot).
- Silent or irreversible changes to the machine.
- Sending raw traces off the box.

## Approaches considered
- A. Fully on-box: collectors, rules, local 3–4B LLM. Private and offline, weakest reasoning.
- B. Split: on-box collector, remote large model reasons. Best reasoning, needs connectivity, data-handling concerns.
- **C. Hybrid (chosen):** A by default. When the rules come back inconclusive, a redacted evidence digest (a few KB of JSON) is escalated to a bigger model (Hermes or a cloud model), with consent. Adam picked C.

## Architecture
1. **Symptom intake:** symptom → playbook (YAML) that defines the inventory, PerfMon counter set, WPR profiles, duration, and rules to run.
2. **Inventory (no trace):** `fltmc filters/instances`, `Get-NetAdapterBinding` (LWFs), `netsh wfp show state`, `driverquery /v` plus signer, services/startup, power plan, NIC advanced properties, uptime.
3. **Capture:** `logman`/PDH counter sets; `wpr -start <profiles> -filemode` / `-stop`. Profiles include CPU, DiskIO, FileIO, Networking, plus a custom DPC/ISR `.wprp`. Size and time caps are enforced.
4. **Trace digest:** a .NET worker using `Microsoft.Windows.EventTracing.Processing` (TraceProcessing) converts the ETL into a JSON facts file covering DPC/ISR time by module, CPU by process/module/stack, disk latency by file/device, network packet rates by type (unicast vs non-unicast), and filter time in the I/O path. Symbols come from the MS symbol server or a pre-staged cache; without them, results are reported at module level.
5. **Rules engine:** deterministic checks with thresholds that emit findings `{rule, evidence, confidence}`. Seed rules come from the Nov investigation: non-unicast packet rate first, uptime gate, filter-driver hot path, DPC hogs, offload misconfiguration.
6. **Reasoner:** local LLM (llama.cpp, roughly a 3–4B Q4 model, about 3 GB RAM) with tool-calling restricted to a fixed menu (next playbook step, re-capture, compare runs, propose fix). It writes the narrative. It escalates under approach C.
7. **Fix and verify:** each fix ships as a script pair (apply/revert) with backup. Re-measure with the same playbook after the gate, then produce a before/after report.
8. **Output:** HTML/Markdown report with symptom, evidence, root cause, fix applied or proposed, revert instructions, and temporary leftovers.

## Command line (first-class, same engine as the GUI)
One engine (`Tracewright.Core`). The GUI and the CLI (`tracewright.exe`, alias `tw`) are thin shells over it. Anything the GUI can do, the CLI can do, so it works over SSH, PowerShell remoting, Intune remediations, RMM tools and Server Core.

```
tw diagnose --symptom <id|"free text"> [--depth quick|standard|deep] [--duration 3m]
            [--escalate never|ask|auto] [--report <path.html|.md>] [--json] [--non-interactive]
tw inventory [--layer minifilter|ndis|wfp|drivers] [--third-party] [--json]
tw capture   --playbook <id> | --wpr-profile <p>... [--duration] [--out <dir>]
tw analyze   <trace.etl|run-dir> [--symptom ...]   # analyze a trace captured elsewhere
tw fix list|apply|revert <fix-id> --run <run-id> [--yes]
tw verify    <run-id> [--wait-gate]                 # re-measure after the 15-min uptime gate
tw report    <run-id> --format html|md|json
tw runs list | tw cleanup [<run-id>|--all]
tw playbooks list | tw rules list
```

Rules:
- **Fixes are never applied without an explicit `tw fix apply <id> --yes`.** `diagnose` alone only proposes fixes, even with `--non-interactive`.
- **Machine-readable output:** `--json` prints a single JSON document (findings, evidence, fixes, run-id) to stdout, with progress on stderr.
- **Exit codes for automation:**
  - 0: healthy, no finding
  - 10: finding with a root cause
  - 20: inconclusive
  - 30: needs admin
  - 40: gate not met
  - 1: error
- **Split capture and analysis:** `tw capture` on a low-RAM machine plus `tw analyze` on a stronger box. The local LLM isn't needed on the target at all.
- **Runs as SYSTEM** (Intune or RMM) with no interactive prompts. `--escalate ask` falls back to `never` when there's no console.

## Constraints
- Admin is required for kernel tracing and fixes.
- WPR is built into Windows 10/11. The agent ships its own TraceProcessing runtime and llama.cpp.
- Traces stay local and are deleted on cleanup by default.

## Open (Adam's call)
- Audience: own estate vs MSP client machines. This decides signing, offline-first defaults, and report style.
- Fixes in v1: auto-apply with confirmation, or report-only.

## Left to the builder
- Language for the shell/app (proposed: .NET 8 single binary, which is needed anyway for TraceProcessing).
- Model choice after benchmarking Qwen2.5-3B, Phi-4-mini, and Llama 3.2 3B on recorded cases.
- Rule thresholds, calibrated on traces from known-good and known-bad machines (start with the Nov case).
