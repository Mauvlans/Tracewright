# Tracewright: Product Specification

Status: **v0.3** · 2026-12-14 (audience decided; TraceEvent; GUI moved to M3)
Supersedes the architecture section of `docs/superpowers/specs/2026-11-27-win-blackbox-design.md`, which remains as the decision record.
Mockups: `sketches/001-fluent-app/`. Open `index.html` locally and switch screens with `#home #run #findings #fix #inv #set`, adding `-dark` for dark mode. Static renders are in `renders/`. All mockup data is sample data.

---

## 1. Product summary
Tracewright is a black-box troubleshooting agent for Windows. You give it a symptom ("network is slow", "UI hitches"). It:
- collects evidence: PerfMon counters, WPR/ETW kernel traces, and an inventory of drivers, filters and hooks
- reduces the evidence to a small digest
- runs deterministic rules over the digest
- uses a small local LLM to steer the investigation and explain it
- proposes reversible fixes and verifies them with before/after measurement

It ships as a GUI (WinUI 3) and a CLI (`tw`). Both run on the same engine.

**Design principle:** code does the forensics and the model does the narration. The LLM never declares a root cause unless a rule or measurement backs it.

**Origin case:** the Nov 2026 network-slowness investigation. A LAN multicast storm overloaded the firewall (WFP) DPC path. The lessons from it are encoded as rules: check non-unicast packet rate before driver theories, wait for a ≥15-minute uptime gate before declaring a fix, and keep every change reversible.

## 2. Users and use cases
| Persona | Use |
|---|---|
| IT pro / engineer at the machine | GUI: pick a symptom, watch the investigation, review findings, apply a fix |
| Admin running remotely | CLI over SSH or PowerShell remoting; JSON output |
| Fleet automation (Intune remediation, RMM) | `tw diagnose --non-interactive --json` as SYSTEM; exit codes drive the workflow |
| Expert reviewer | Opens the run folder or ETL in WPA; reads the evidence digest and rule hits |

**Decided (D1, 2026-12-14):** Tracewright is an **open-source** tool for **one machine at a time**: the PC it runs on. **P0 is a simple GUI for end users.** The CLI (`tw`) is secondary, for power users and scripting. Fleet/MSP features (central policy, client-safe reports) are out of scope until there's demand. Offline-first and confirm-before-change still apply.

## 3. Goals / non-goals / anti-goals
**Goals**
- Runs on Windows 10 22H2+ / 11 / Server 2019+ with 8 GB RAM. The local model is optional.
- Diagnoses kernel-level causes:
  - FS minifilters, NDIS LWFs, WFP callouts
  - DPC/ISR hogs, third-party drivers
  - storage latency, power/C-state stalls
  - LAN storms, NIC offload misconfiguration
- Every finding carries evidence (numbers, source counter or trace, the rule that fired) and a confidence level.
- Every fix is reversible: backup, apply, read back, gate, re-measure, report, revert available.

**Non-goals for v1:** BSOD/dump analysis; a fleet console; changing switch or router configuration; app-level (user-mode code) profiling beyond module attribution.

**Anti-goals:**
- The model asserting causes without evidence
- Declaring a fix before the uptime gate passes
- Silent or irreversible changes
- Raw traces leaving the machine
- Collecting user content (file names in traces are redacted from anything that is escalated)

## 4. Architecture

```
 ┌───────────── Tracewright.App (WinUI 3) ─────────────┐   ┌──── tw.exe (CLI) ────┐
 │ Diagnose · Investigation · Findings · Fix · Drivers │   │ System.CommandLine   │
 └──────────────────────┬──────────────────────────────┘   └──────────┬───────────┘
                        │      in-proc API + event stream (IProgress) │
 ┌──────────────────────▼──────────────────────────────────────────────▼──────────┐
 │                           Tracewright.Core (engine)                            │
 │  Orchestrator ─ Playbooks ─ Inventory ─ Capture ─ Digest ─ Rules ─ Reasoner    │
 │  FixEngine ─ Verifier ─ RunStore ─ Reporter ─ Escalation ─ Settings/Policy     │
 └───────┬───────────┬──────────────┬───────────────┬──────────────┬──────────────┘
         │           │              │               │              │
     wpr.exe     PDH/logman     TraceEvent      llama.cpp      Windows APIs
    (in-box)                   (.NET NuGet)     (native dll)   (fltmc, NetAdapter, WFP, SCM, Firewall)
```

- **Language:** .NET 8, single solution. Core is a class library. The GUI uses Windows App SDK / WinUI 3 and the CLI uses System.CommandLine. The GUI hosts Core in-process. There is no service in v1; elevation is per run (see §10).
- **Packaging:** MSIX for the GUI and a self-contained zip for the CLI. Both are code-signed. Models are a separate download (see §7.9).

## 5. Components (engine)

### 5.1 Orchestrator
- A state machine per run: `Intake → Inventory → GateCheck → Baseline → Capture → Digest → Rules → Reason → (Loop ≤ N) → Findings → [Fix → Gate → Verify] → Report`.
- Emits `RunEvent`s (step started/finished, metric sample, narration, finding). The GUI and CLI both render this one event stream.
- Loop budget: at most 3 reasoner-requested extra captures per run, with a total wall-clock cap.
- Cancellation: always stops WPR (`wpr -cancel`) and logman sessions. Orphan tracing sessions are detected and cleaned up at startup.

### 5.2 Playbooks
- YAML, one per symptom: `network-slow`, `ui-hitch`, `cpu-idle`, `app-launch-slow`, `boot-slow`, plus a `generic` fallback for free text. Free text is classified to a playbook by the LLM. If no LLM is available, it falls back to keywords.
- A playbook defines the inventory sections, the counter set, WPR profiles plus a custom `.wprp`, durations per depth (quick/standard/deep), the rules to run, and the next-step menu offered to the reasoner.
- Playbooks are versioned and content-hashed, and the hash goes in the report for reproducibility.

### 5.3 Inventory (no tracing)
| Section | Source | Output |
|---|---|---|
| FS minifilters | `FilterFindFirst/Next` (fltlib), with `fltmc` as fallback | name, altitude, instances, frame |
| NDIS LWFs | `Get-NetAdapterBinding` / MSFT_NetAdapterBindingSettingData | component, adapter, enabled |
| WFP callouts/filters | `FwpmCalloutEnum0` / `FwpmFilterEnum0` | callout, layer, provider, driver |
| Kernel drivers | SCM + `EnumDeviceDrivers` + file version/signature (WinVerifyTrust) | name, path, version, signer, start type |
| NIC | `Get-NetAdapter`, `Get-NetAdapterAdvancedProperty`, RSS/RSC/LSO | offloads, RSS queues, link speed |
| System | uptime, power plan, OS build, Hyper-V/vSwitch bindings, installed security products | facts |

- **Orphan detection:** a minifilter or driver whose owning product is uninstalled, or whose signature has expired or is unsigned.

### 5.4 Capture
- **Counters:** PDH in-process for the live tiles, plus a `logman` BLG for the report. Counter sets are defined per playbook (e.g. Network Interface, Processor Information(% DPC/Interrupt Time), TCPv4 retransmits, WFP, PhysicalDisk latency).
- **Traces:** in-box `wpr.exe -start <profiles> -filemode`, then `-stop <etl>`. Built-in profiles: CPU, DiskIO, FileIO, Network, plus a custom `tracewright.wprp` that adds DPC/ISR with stacks and NDIS/packet-type providers.
- **Guards:**
  - free-disk check (needs at least 2× the expected ETL size)
  - size cap (default 1 GB)
  - duration cap
  - refuses to start if another kernel logger is active, unless forced
- **Uptime gate:** captures run under 15 minutes of uptime are tagged `pre-gate`. Rules discount them and the GUI shows a warning.

### 5.5 Digest (trace → evidence JSON)
- Built on **`Microsoft.Diagnostics.Tracing.TraceEvent`** (PerfView's library, MIT). Kernel parsers cover DPC/ISR, sampled profile, disk/file I/O and context switches. Manifest providers such as NDIS-PacketCapture are parsed dynamically. *Changed from TraceProcessing on 2026-12-14:* TraceProcessing's license forbids distribution under any license requiring source disclosure, requires end users to agree to Microsoft-protective terms, requires the distributor to **indemnify Microsoft**, and allows the library to send telemetry. None of that fits an open-source, no-telemetry tool.
- Extractors, each producing a typed record:
  - DPC/ISR time by module and by CPU, plus the histogram of the longest DPCs
  - CPU usage (sampled) by process and module, and top stacks when symbols are available
  - disk I/O latency by device/process, with paths redacted to the directory class
  - file I/O time inside minifilters (module attribution)
  - network: packets by type (unicast/multicast/broadcast), by source. Ethernet/IP headers are parsed in memory from NDIS-PacketCapture events, and only aggregate counts by (src, dst, proto, port) are stored. Raw frame bytes are never written to the digest; the ETL itself stays local and is deleted per retention (builder check), and retransmits
  - context-switch/ready time for the "UI hitch" playbook
- **Symbols:** `_NT_SYMBOL_PATH` uses the Microsoft symbol server with a local cache, or a pre-staged cache when offline. Without symbols, attribution stops at module level and the digest says so.
- **Output:** `evidence.json`, typically ≤ 10 KB, schema-versioned. This is the only thing the LLM or the escalation path ever sees.
- `tw analyze` runs Digest → Rules → Reason on an ETL captured elsewhere.

### 5.6 Rules engine
- Rules are C# classes, each implementing `IRule { Id, AppliesTo(playbook), Evaluate(evidence) → Finding? }` and carrying thresholds from `rules.yaml`, so thresholds can be tuned without a code change.
- A finding is: `{ruleId, title, cause|contributing|ruledOut, confidence 1–5, evidence[] (metric, value, threshold, source), fixIds[]}`.
- Seed rules for v1:

| Id | Rule |
|---|---|
| NET-001 | Non-unicast storm: rate > N pkt/s, top source share > X% |
| NET-002 | WFP callout DPC cost > X% |
| NET-003 | NDIS LWF in the hot path with DPC > X% |
| NET-004 | NIC offload/RSS misconfiguration (e.g. RSS off on multi-core, one queue saturated) |
| NET-005 | High TCP retransmits with no local CPU cause → points to path/LAN |
| CPU-001 | Single driver DPC/ISR > X% on any CPU |
| CPU-002 | Power plan or C-state latency (high DPC latency with low load) |
| DSK-001 | Minifilter time > X% of file I/O |
| DSK-002 | Device latency > X ms at the 95th percentile |
| SYS-001 | Orphaned or expired-signature filter or driver present |
| GATE-001 | Run is pre-gate, so lower the confidence of every finding |

- **Ordering rule** (from the origin case): NET-001 is evaluated and reported before any driver or offload rule. If it fires, driver rules are capped at "contributing".

### 5.7 Reasoner (local LLM)
*Changed in M5 (2026-12-22):* the model **narrates only**. Rules decide every verdict, and the playbook decides the next step. The planned action grammar (`request_capture`, `request_inventory`, `compare_runs`, `escalate`) is deferred: no playbook has a branching step yet, so the model would have nothing real to choose. The only action left is `conclude{findingIds, narrative}`.
- **Runtime:** llama.cpp `llama-server` (MIT, CPU build), run as a child process bound to 127.0.0.1 on a free port. It is started for the narration step and killed afterwards, so the model only holds RAM during that step.
  - *Changed from in-process LLamaSharp:* the install stays small (the runtime is about 28 MB and downloaded only with a model); a native crash can't take down a run; and the eval runs the exact same binary.
- **Output:** JSON constrained by the server's grammar to `{findingIds: string[], narrative: string}`. The prompt is versioned in the repo at `content/prompts/narrate-v1.md`.
- **Inputs:** only `NarrationFacts`, built from the decided report:
  - verdict;
  - findings with their evidence;
  - top interrupt drivers;
  - top broadcast senders;
  - uptime and the 15-minute wait.
  
  Names are length-capped.
- **Guardrail (`NarrationGuard`):** the narrative is rejected if:
  - it references a finding the rules didn't produce, or leaves out a Cause;
  - it cites a number not in the facts (tolerance follows the precision written, so `12.35` against a fact of `12.3` is rejected);
  - it names a driver, IP or MAC not in the facts;
  - it blames anything on a run with no findings.
  
  One retry lists the problems back to the model; after that, the template is used.
- **Models:** `content/models.yaml` pins URL + SHA-256 for the runtime and each model. `tw model pull` verifies the hash before anything is installed, and `tw model use` selects. Nothing is bundled. The default is chosen by the eval (§12, `docs/verification/M5.md`).
- **No model:** a template narration (verdict plus each finding's plain headline), so the engine runs fully without an LLM.

### 5.8 Escalation (approach C)
- Triggers: rules are inconclusive (no cause, or contradictory findings), or the user clicks "Ask a larger model…".
- Payload: the redacted `evidence.json` plus findings plus the playbook id. Hostnames, usernames, IPs (salted hash, except RFC1918 class), and file paths are redacted. The payload preview is shown to the user before sending.
- Targets (pluggable): an OpenAI-compatible endpoint (Azure OpenAI, Hermes, etc.) configured by the admin. There's no default endpoint, so escalation is off until one is configured.
- Policy: `never | ask | auto`. Under SYSTEM or non-interactive runs, `ask` becomes `never`.

### 5.9 FixEngine
- A fix is a **proposal** tied to a run's own finding (`FixCatalog`). An applicable fix names a built-in action that can change a setting **and** restore it exactly; everything else is a recommendation with plain instructions.
- *Changed in M4 (2026-12-22):* actions are compiled into the product (`WindowsFixActions`), and each one calls a fixed in-box cmdlet with an escaped argument validated against what Windows reports. There are no loose `apply.ps1`/`revert.ps1` files, so nothing on disk can be tampered with between "propose" and "apply", and there is no script signing to manage before M6.
- Flow: read the current state → write it to the run journal (`fixes.json`) **before** changing anything → apply → **read back** (the tool saying OK is not enough) → on mismatch or error, restore and record the failure.
- Revert restores the journal's "before" state and reads it back; a mismatch is recorded as `RevertFailed` and can be retried.
- Never applied without explicit confirmation (GUI confirmation dialog, or `tw fix apply <id> --run <id> --yes`). Proposals from a different run are refused.
- v1 fix catalog (M4):
  - **RSS enable** (NET-004): `Enable-NetAdapterRss`; the network drops for a few seconds.
  - **NDIS filter unbind** (NET-003): `Disable-NetAdapterBinding` for the filter on the affected physical adapter, the same as unticking it in adapter Properties. Medium risk: the owning product may lose its network feature until it is re-bound.
  - **Recommendations only:** vendor update/removal (CPU-001, NET-002, NET-003), finding the device that floods the LAN (NET-001), and closing AI apps (AI-001).
- *Dropped from v1:* the "firewall block rule for a storm source". The storm's cost is NDIS/WFP receiving and classifying the frames, and a block rule adds another WFP filter on that same path, so it cannot reduce the cost and may add to it. The fix is off-box (the device or the switch).
- Deferred until a rule calls for them: NIC advanced property set/restore, power plan switch, service start type, minifilter detach (proposed only; not a true revert).
- Changes that reset the NIC from a remote session should run from a one-shot SYSTEM scheduled task (not yet; M4 runs locally).

### 5.10 Verifier
- Waits for the gate: ≥ 15 minutes of uptime **and** ≥ 15 minutes since the fix.
- Re-runs the same playbook (counters plus an optional trace) and produces before/after for the metrics that triggered the finding.
- Verdicts: `fixed` / `improved` / `no change` / `worse`, the last of which offers an immediate revert.

### 5.11 RunStore
- `C:\ProgramData\Tracewright\runs\<run-id>\` contains `run.json` (journal), `inventory.json`, `counters.blg`, `trace.etl` (optional), `evidence.json`, `findings.json`, `backup\`, and `report.html`.
- ACL: Administrators and SYSTEM only.
- Retention: ETLs are deleted after the report by default, and runs are kept for 30 days. `tw cleanup` removes runs.
- **Leftovers ledger:** every temporary artifact (firewall rule, scheduled task, ETL) is tracked and listed in the report with a cleanup action.

### 5.12 Reporter
- HTML (self-contained, printable), Markdown, and JSON.
- Sections: symptom, machine facts, timeline, root cause, contributing factors, ruled out, evidence tables/charts, fixes (applied/proposed with revert commands), verification, leftovers, versions (product/playbook/rules/model hashes).
- A **client-safe mode** (for MSP use) hides internal IPs and hostnames and uses plain language.

### 5.13 Settings & policy
- Stored in `%ProgramData%\Tracewright\settings.json`. They can also be set by policy (registry `HKLM\SOFTWARE\Policies\Tracewright`) so Intune/GPO can enforce them; policy beats user settings.
- Keys:
  - model
  - escalation mode and endpoint
  - fix mode (`confirm` | `reportOnly`)
  - symbol source
  - trace retention
  - UniFi read-only connector (optional, v1.1)

## 6. GUI (WPF on .NET 10 with the Windows 11 Fluent theme)
*Changed from WinUI 3 on 2026-12-14:* WPF's Fluent theme (`ThemeMode="System"`) gives the Windows 11 look, builds on Linux CI, and ships as one self-contained exe with no Windows App SDK runtime to install. WinUI 3's XAML compiler only runs on Windows.

Follows Windows 11 design guidance: Mica backdrop, NavigationView (left), SettingsCard rows, InfoBar for status, accent buttons, **Fluent System Icons** (MIT, `@fluentui/svg-icons`, Regular 24), Segoe UI Variable, and light/dark following the system setting.

| Screen | Purpose | Key elements | Mockup |
|---|---|---|---|
| Diagnose | Intake | 6 symptom cards (icon tile, title, hint), free-text box, "When does it happen?" dropdown, depth dropdown (quick/standard/deep with time estimate), local-model InfoBar, **Start investigation** | `renders/home.png` |
| Investigation | Live run | Playbook step list with status, uptime gate state, progress bar on capture, 4 live counter tiles with sparklines, narration bubble, Pause/Cancel | `renders/run.png` |
| Findings | Result | Root-cause card (red accent, confidence meter, rule id), DPC-by-driver bars, packet-by-source table, Ruled-out/Contributing cards, Export report, Ask a larger model…, Review fixes | `renders/findings.png`, `findings-dark.png` |
| Fix & verify | Remediation | Off-box root-cause InfoBar when applicable, fix rows (status tag, Apply/Revert), before/after metric tiles, leftovers InfoBar with Clean up | `renders/fix.png`, `fix-dark.png` |
| Drivers & filters | Inventory | Layer and vendor filters, search, sortable table (driver, layer, altitude/binding, vendor, signed, hot-path cost from last trace), orphan flags | `renders/inv.png` |
| History | Past runs | List of runs (date, symptom, verdict), open report, compare two runs | *(not mocked; v1 list view)* |
| Settings | Policy | Model, escalation, fix mode, symbol source, trace retention toggle, UniFi toggle. Policy-locked rows show a lock and "Managed by your organization" | `renders/set.png` |

- **Rules carried from the mockups:**
  - Dropdowns over free text wherever the set is known.
  - Actions the backend can't perform are hidden, not disabled.
  - Every number on screen is clickable through to its evidence source.
- **Accessibility:** keyboard navigation, contrast checked in both themes, and charts that have table equivalents.

## 7. CLI (`tw`)
Same engine and same events, rendered as text. Mockup: `renders/cli.png`.

```
tw diagnose --symptom <id|"free text"> [--depth quick|standard|deep] [--duration 3m]
            [--escalate never|ask|auto] [--report <path>] [--json] [--non-interactive]
tw inventory [--layer minifilter|ndis|wfp|drivers] [--third-party] [--json]
tw capture   --playbook <id> | --wpr-profile <p>... [--duration] [--out <dir>]
tw analyze   <trace.etl|run-dir> [--symptom ...]
tw fix list|apply|revert <fix-id> --run <run-id> [--yes]
tw verify    <run-id> [--wait-gate]
tw report    <run-id> --format html|md|json [--client-safe]
tw runs list | tw cleanup [<run-id>|--all]
tw playbooks list | tw rules list | tw model list|pull|use <id>
```
- `diagnose` never applies fixes. Fixes require `tw fix apply <id> --yes`.
- `--json`: one JSON document on stdout (schema = report JSON); progress goes to stderr.
- Exit codes:
  - 0: healthy
  - 10: finding
  - 20: inconclusive
  - 30: needs admin
  - 40: gate not met
  - 50: capture failed (disk, logger busy)
  - 1: error
- Intune remediation pattern: the detection script runs `tw diagnose --depth quick --non-interactive --json`, and exit code 10 signals non-compliance. The remediation script is opt-in per fix id.

## 8. Security & privacy
- Requires admin for capture and fixes. The GUI elevates per run (UAC); the CLI checks and returns exit code 30.
- All binaries and fix scripts are signed. Fix scripts are verified (Authenticode) before they run, and scripts from outside the install directory are never executed.
- Traces stay local. Escalation sends only the redacted digest, previewed first.
- No telemetry by default.
- Run folders are ACL'd to admins. Backups may contain configuration, so they are never put into reports.
- The LLM has no tool access beyond the fixed action grammar. Prompt-injection surface is limited to strings in evidence (driver names, etc.), which are passed as data, length-capped and escaped.

## 9. Performance budgets
| Item | Budget |
|---|---|
| Install (no model) | ≤ 150 MB |
| Model (3B Q4) | ~2 GB on disk, ≤ 3 GB RAM resident; loaded only for the reasoning step, unloaded after |
| Capture overhead | WPR deep profile ≤ 5% CPU; quick depth uses counters only |
| Digest | ≤ 60 s for a 1 GB ETL on 4 cores; ≤ 1.5 GB RAM |
| Quick diagnose (no trace) | ≤ 90 s end to end |

## 10. Platform & dependencies
| Dependency | Use | Notes |
|---|---|---|
| wpr.exe (in-box Win10+) | Kernel tracing | No install |
| Microsoft.Diagnostics.Tracing.TraceEvent | ETL → digest | NuGet, MIT. Symbol resolution uses bundled msdia140.dll: verify redistribution before M6 |
| llama.cpp / LLamaSharp | Local inference | MIT |
| Windows App SDK / WinUI 3 | GUI | MSIX |
| System.CommandLine | CLI | |
| Fluent System Icons | Iconography | MIT |
| Microsoft symbol server | Stacks | Optional, cacheable |

## 11. Repository layout (proposed)
```
src/Tracewright.Core/          engine: orchestrator, inventory, capture, digest, rules, reasoner, fixes, store, report
src/Tracewright.Cli/           tw.exe
src/Tracewright.App/           WinUI 3 GUI
content/playbooks/*.yaml       symptom playbooks
content/rules.yaml             thresholds
content/fixes/<id>/            manifest.json, apply.ps1, revert.ps1
content/wprp/tracewright.wprp  custom WPR profile
content/prompts/               versioned reasoner prompts
tests/Core.Tests/              unit tests on recorded evidence fixtures
tests/fixtures/<case>/         evidence.json + expected findings (golden cases)
sketches/                      mockups (reference)
docs/                          this spec, design record, ADRs
```

## 12. Testing & evaluation
- **Golden cases:** recorded `evidence.json` from known-good and known-bad machines, each with expected findings. The Nov 2026 storm is case #1. Rules must produce the expected findings exactly.
- **Fault injection lab** (Proxmox Windows VMs):
  - multicast flood generator
  - a test minifilter/WFP callout with injected latency
  - disk latency via a throttled VHD
  - RSS disabled
  
  Each must be detected with the correct root cause.
- **Model eval:** the same golden cases run through each candidate model. Scored on choosing the right next step, the narrative citing only true numbers, and latency/RAM. Pick the default by score.
- **Fix tests:** apply → read back → revert → read back equals the original, on a fresh VM, run twice to prove idempotency.
- **Gate tests:** a pre-gate run must never output "fixed".

## 13. Milestones
| M | Deliverable | Exit criteria |
|---|---|---|
| M1 | Core: inventory + counters + CLI `tw inventory`, `tw diagnose --depth quick` (no trace, no LLM) | Detects storm (NET-001) on Adam's PC/lab VM from counters alone; JSON + exit codes |
| M2 | WPR capture + Digest (TraceEvent) + full rule set + `tw analyze` | Golden cases pass; storm source IP and top DPC driver named from a trace on the lab VM |
| M2.5 | **AI workloads** (Adam, 2026-12-14; done before M2): count AI apps/agents/model servers by evidence (catalog name, loaded AI runtime, model-server port, cloud AI connection by domain name only), per-app CPU/RAM/GPU/NPU/VRAM, rule AI-001, GUI page, `tw ai` | Synthetic workloads on the lab VM detected with correct evidence; AI-001 fires live |
| M3 | **GUI (WPF, Fluent theme), P0**: Diagnose, Investigation, Findings, Drivers & filters, Settings wired to the live engine; light/dark | End user can run a diagnosis without the CLI on a clean Win11 VM |
| M4 | FixEngine + Verifier + gate (+ Fix & verify screen) | Fix tests pass on VM; before/after report. **In progress 2026-12-22:** engine, catalog (RSS enable, NDIS filter unbind, recommendations), `tw fix list/apply/revert`, `tw verify`, and the GUI Fix & verify page. Verified on the VM (`docs/verification/M4.md`) |
| M5 | Reasoner (local LLM) + model eval | Default model chosen by eval; guardrail rejects unsupported claims |
| M6 | Open-source release: public repo, MIT license, signed release builds, installer (MSIX/winget), CONTRIBUTING, tester program | First external testers running it. *Changed 2026-12-22 (Adam):* previews ship unsigned with build-provenance attestations; signing later via Azure Artifact Signing. Installer is an MSI (WiX v5); MSIX needs signing. winget waits for a signed release |

*Reordered 2026-12-14:* the GUI moved from M5 to M3 because a simple end-user GUI is P0.

### 13a. After M6: more symptoms (Adam, 2026-12-22)
- **`cpu-idle` (built first):** per-process CPU, svchost split by service, an idle catalog, and the kernel-thread driver from the trace. Rules IDLE-001/IDLE-002 plus CPU-001/AI-001. Fixes are recommendations only. Verified in `docs/verification/cpu-idle.md`.
- **`screen-slow` (remote sessions first):** RemoteFX Graphics/Network and User Input Delay counters judged only from seconds when the screen changed; rules RDP-001..005. Runs inside the remote session. The physical PC's own screen (GPU, video memory, throttling) is next. Verified in `docs/verification/screen-slow.md`.
- **Graphics (next):** Adam's symptom is "poor or pixelated screen, which bleeds into slow clicks or slow screen loading". Pixelation is usually a remote-display symptom (RDP / Windows 365 / AVD codec quality dropping for bandwidth, latency or encoder load), not a local-GPU one. The playbook therefore starts from RemoteFX/RDP session counters (frames skipped for network/client/server resources, encode time, RTT, bandwidth, UDP vs TCP transport, user input delay). It then adds the local GPU checks (wrong GPU, VRAM over budget, throttling, driver DPC latency). The lab can reproduce network impairment on an RDP session; the local GPU checks need Adam's physical PCs.

## 14. Open decisions (Adam)
1. **D1 Audience:** own estate only, or MSP client machines too. This changes signing priority, client-safe reports and licensing review. *Default in this spec: MSP-ready.*
2. **D2 Fix mode default:** `confirm` (as mocked) vs `reportOnly`.
3. **D3 Escalation target:** Hermes endpoint, Azure OpenAI, or none for v1.
4. **D4 UniFi connector:** v1.1 (proposed) or v1.

## 14a. Decisions
- **D1 (Adam, 2026-12-14):** open source, single machine, GUI P0, CLI secondary.
- **D2–D4 (defaults):** fixes need confirmation · escalation off · UniFi in v1.1.
- **Pending:** repo license (MIT proposed, matching TraceEvent, llama.cpp and Fluent icons) and when to make the repo public.

## 15. Builder's calls (made in this spec, correct any)
- .NET 8 + WinUI 3 + System.CommandLine; no background service in v1.
- Rules in C# with thresholds in YAML. Playbooks in YAML.
- Model chosen by evaluation, not up front. The engine works without a model.
- History screen is a simple list in v1 (not mocked).
- Escalation is off until an endpoint is configured.
