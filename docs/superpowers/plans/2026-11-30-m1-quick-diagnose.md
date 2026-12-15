# Tracewright M1: Quick Diagnose (Inventory + Counters + CLI) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `tw inventory` and `tw diagnose --symptom network-slow --depth quick` run on Windows. From counters alone (no WPR, no LLM) they detect a LAN non-unicast storm (NET-001) and DPC hogging (CPU-001), and emit JSON plus exit codes.

**Architecture:** The pure engine logic is cross-platform `net8.0` and unit-tested on Linux with fixtures: evidence model, playbook loading, rules, gate, orchestrator, JSON report and exit codes. Windows collectors live in a `net8.0-windows` project behind interfaces and are verified on a Windows 11 VM. The CLI is a thin System.CommandLine shell.

**Tech Stack:** .NET 8 SDK, xUnit, System.CommandLine 2.0 beta, YamlDotNet, System.Diagnostics.PerformanceCounter (Windows), PowerShell 5.1 (for NetAdapter/fltmc fallbacks).

**Spec:** `docs/PRODUCT-SPEC.md` (§5.1–5.4, 5.6, 5.11–5.12 JSON only, §7, §13 M1)

## Global Constraints
- Target: Windows 10 22H2+ / 11 / Server 2019+. Requires admin for collection; non-admin → exit code 30.
- Exit codes:
  - 0: healthy
  - 10: finding
  - 20: inconclusive
  - 30: needs admin
  - 40: gate not met
  - 50: capture failed
  - 1: error
- `--json` prints exactly one JSON document to stdout; all progress goes to stderr.
- `diagnose` never changes system state. M1 contains no fix code.
- Uptime gate: 15 minutes. Runs under the gate are tagged `preGate: true`. Findings are capped at confidence 2 and the exit code is 40 when nothing else fires.
- Rule ordering: NET-001 is evaluated first. If it fires, CPU-001 findings whose top module is a network-path driver are downgraded to `contributing`.
- Run folder: `%ProgramData%\Tracewright\runs\<run-id>\`, where `run-id = r-yyyyMMdd-HHmmss`. The folder contains `inventory.json`, `evidence.json`, `findings.json` and `report.json`.
- No telemetry and no network calls.

## Review Focus
1. **Machine with several NICs, including disconnected and virtual ones.** Rates are per active physical adapter, and the report names the adapter. Pinned in Task 4.
2. **Counter names on non-English Windows.** Use PDH English names (`PdhAddEnglishCounter`) so localized OSes work. Pinned in Task 5.
3. **Run without admin.** Exit 30 with a clear message, no partial run folder left behind. Pinned in Task 7.
4. **Fresh reboot (uptime 3 minutes).** No finding is reported as high confidence. Exit 40 if nothing fires. Pinned in Task 3.
5. **`fltmc` or `Get-NetAdapterBinding` missing or failing** (Server Core, hardened images). The inventory section is marked `unavailable` with the reason and the run continues. Pinned in Task 4.

---

### Task 1: Solution scaffold + evidence model
**Files:**
- Create: `Tracewright.sln`, `src/Tracewright.Core/Tracewright.Core.csproj` (net8.0), `src/Tracewright.Core/Model/Evidence.cs`, `Model/Finding.cs`, `Model/Inventory.cs`, `tests/Tracewright.Core.Tests/` (xUnit), `Directory.Build.props` (nullable, warnings as errors), `.gitignore`, `global.json` (8.0.x)

**Interfaces (produces):**
- `record CounterSeries(string Name, string Instance, double Avg, double P95, double Max, int Samples)`
- `record Evidence(string SchemaVersion, DateTimeOffset CollectedAt, TimeSpan Uptime, bool PreGate, IReadOnlyList<CounterSeries> Counters, InventorySnapshot Inventory)` with `CounterSeries? Get(string name, string? instance = null)`
- `enum FindingKind { Cause, Contributing, RuledOut }`
- `record EvidenceItem(string Metric, double Value, double Threshold, string Source)`
- `record Finding(string RuleId, string Title, FindingKind Kind, int Confidence, IReadOnlyList<EvidenceItem> Evidence)`
- `record InventorySnapshot(IReadOnlyList<DriverInfo> Drivers, IReadOnlyList<MiniFilterInfo> MiniFilters, IReadOnlyList<LwfBinding> Lwfs, IReadOnlyList<AdapterInfo> Adapters, IReadOnlyDictionary<string,string> Unavailable)`
- `record DriverInfo(string Name, string Path, string? Version, string? Signer, bool ThirdParty)`
- `record MiniFilterInfo(string Name, string Altitude, int Instances)`
- `record LwfBinding(string Adapter, string ComponentId, string DisplayName, bool Enabled)`
- `record AdapterInfo(string Name, string Description, bool Up, bool Physical, long LinkSpeedBps)`

- [ ] Step 1: Test `Evidence_RoundTripsJson`: serialize, then deserialize with `System.Text.Json` (camelCase), and the result is equal.
- [ ] Step 2: Run `dotnet test`. Expected: FAIL (types missing).
- [ ] Step 3: Implement the records. Add `TracewrightJson.Options` (camelCase, enums as strings, indented).
- [ ] Step 4: Run `dotnet test`. Expected: PASS.
- [ ] Step 5: Commit `feat: solution scaffold and evidence model`.

### Task 2: Playbooks (YAML)
**Files:**
- Create: `content/playbooks/network-slow.yaml`, `src/Tracewright.Core/Playbooks/Playbook.cs`, `PlaybookLoader.cs`
- Test: `tests/.../PlaybookLoaderTests.cs`

**Interfaces:**
- `record Playbook(string Id, string Title, IReadOnlyDictionary<string,TimeSpan> Durations, IReadOnlyList<CounterSpec> Counters, IReadOnlyList<string> Rules, string ContentHash)`
- `record CounterSpec(string Path, string PerInstance /* "adapter" | "cpu" | "none" */)`
- `static Playbook PlaybookLoader.Load(string yamlPath)`
- `static IReadOnlyList<Playbook> PlaybookLoader.LoadAll(string dir)`

`network-slow.yaml`:
- durations: quick 60s, standard 120s
- counters:
  - `\Network Interface(*)\Packets Received Non-Unicast/sec`
  - `\Network Interface(*)\Packets Received Unicast/sec`
  - `\Network Interface(*)\Packets Received Discarded`
  - `\Processor Information(*)\% DPC Time`
  - `\Processor Information(*)\% Interrupt Time`
  - `\TCPv4\Segments Retransmitted/sec`
- rules: `[NET-001, CPU-001, NET-005]`

- [ ] Step 1: Test `Load_NetworkSlow_HasRulesAndHash`. Asserts `Id=="network-slow"`, `Rules[0]=="NET-001"`, `Durations["quick"]==60s`, and a 64-hex `ContentHash` (SHA-256 of the file bytes).
- [ ] Step 2: Test `Load_UnknownKey_Throws`. Strict deserialization rejects unknown keys.
- [ ] Steps 3–5: Implement with YamlDotNet, run the tests until they pass, then commit `feat: yaml playbooks`.

### Task 3: Rules engine + NET-001, CPU-001, NET-005, gate
**Files:**
- Create: `src/Tracewright.Core/Rules/IRule.cs`, `RuleThresholds.cs`, `RuleEngine.cs`, `Rules/Net001NonUnicastStorm.cs`, `Cpu001DpcHog.cs`, `Net005Retransmits.cs`, `content/rules.yaml`
- Test: `RuleEngineTests.cs`, plus fixtures `tests/fixtures/nov-storm/evidence.json`, `tests/fixtures/healthy-desktop/evidence.json`, `tests/fixtures/pre-gate-storm/evidence.json`

**Interfaces:**
- `interface IRule { string Id {get;} Finding? Evaluate(Evidence e, RuleThresholds t); }`
- `RuleEngine(IEnumerable<IRule>)`
- `IReadOnlyList<Finding> RuleEngine.Run(Evidence e, Playbook p, RuleThresholds t)`
- `static RuleThresholds RuleThresholds.Load(string yamlPath)`

`rules.yaml` defaults:
- `net001.nonUnicastPps: 1000`
- `net001.ratioToUnicast: 0.5`
- `cpu001.dpcPercent: 10`
- `net005.retransPerSec: 20`
- `gate.minutes: 15`

Semantics:
- **NET-001 fires** when any up, physical adapter has non-unicast avg > 1000 pkt/s **or** a non-unicast/unicast ratio > 0.5 with non-unicast > 300. Kind `Cause`, confidence 3 (counters alone can't identify the source; the trace in M2 raises it). Evidence names the adapter.
- **CPU-001 fires** when any CPU's `% DPC Time` avg > 10. Kind `Cause` unless NET-001 fired, in which case it's `Contributing` (DPC is the symptom of the storm).
- **NET-005 fires** when retransmits > 20/s and CPU-001 did not fire. Kind `Contributing`, title "Path/LAN loss likely".
- **Gate:** if `PreGate`, every confidence is capped at 2.
- The engine runs rules in playbook order.

Tests:
- [ ] `NovStorm_Net001Cause_Cpu001Contributing`: fixture has 4812 pkt/s non-unicast and 18.4% DPC on CPU 0. Asserts NET-001 is `Cause` with confidence 3 and CPU-001 is `Contributing`.
- [ ] `Healthy_NoFindings`: fixture has 60 pkt/s and 1.2% DPC.
- [ ] `PreGate_CapsConfidenceAt2`.
- [ ] `TwoAdapters_DisconnectedVirtualIgnored`: the storm is on the physical adapter, and a Hyper-V vEthernet adapter carries the same counters. Only one NET-001 is reported, naming the physical adapter.
- [ ] `Thresholds_FromYaml_Override`: set `nonUnicastPps: 5000`, and NET-001 no longer fires on nov-storm.
- [ ] Run until FAIL, implement, run until PASS, then commit `feat: rule engine with NET-001/CPU-001/NET-005 and gate`.

### Task 4: Windows inventory collector
**Files:**
- Create: `src/Tracewright.Windows/Tracewright.Windows.csproj` (net8.0-windows, refs Core), `Inventory/IInventoryCollector.cs` (interface lives in Core: `Core/Collectors/IInventoryCollector.cs`), `Inventory/WindowsInventoryCollector.cs`, `Inventory/Parsers.cs`
- Test: `tests/Tracewright.Core.Tests/ParsersTests.cs` (the parsers are pure, so they run on Linux) with captured text fixtures `tests/fixtures/raw/fltmc-filters.txt`, `netadapterbinding.json`, `netadapter.json`

**Interfaces:**
- Core: `interface IInventoryCollector { Task<InventorySnapshot> CollectAsync(CancellationToken ct); }`
- Pure parsers (in Core, `Collectors/InventoryParsers.cs`):
  - `IReadOnlyList<MiniFilterInfo> ParseFltmc(string text)`
  - `IReadOnlyList<LwfBinding> ParseBindingsJson(string json)`
  - `IReadOnlyList<AdapterInfo> ParseAdaptersJson(string json)`

Sources:
- `fltmc filters`
- `powershell -NoProfile -Command "Get-NetAdapterBinding | Where ComponentID -notlike 'ms_*' -or ... | ConvertTo-Json"` (all bindings; LWFs flagged by `ComponentID` from the known LWF list plus non-`ms_` IDs)
- `Get-NetAdapter | Select Name,InterfaceDescription,Status,HardwareInterface,LinkSpeed | ConvertTo-Json`
- Drivers: `driverquery /v /fo csv`, plus `FileVersionInfo` and `X509Certificate.CreateFromSignedFile` for the signer. ThirdParty = signer not containing "Microsoft".

Each section runs in its own try/catch. A failure goes into `Unavailable[section] = reason`.

- [ ] Tests: `ParseFltmc_Sample_ReturnsWdFilterAltitude328010`, `ParseBindings_SingleObjectJson_NotArray_Works` (PowerShell emits an object, not an array, for 1 item), `ParseAdapters_FlagsVirtualAsNonPhysical`.
- [ ] Implement, then commit `feat: windows inventory collector`.

### Task 5: Counter sampler
**Files:**
- Core: `Collectors/ICounterSampler.cs`, `Collectors/SeriesAggregator.cs`
- Windows: `Counters/PdhCounterSampler.cs` (P/Invoke `PdhOpenQuery`, `PdhAddEnglishCounterW`, `PdhCollectQueryData`, `PdhGetFormattedCounterArrayW`)
- Test: `SeriesAggregatorTests.cs`

**Interfaces:**
- `interface ICounterSampler { Task<IReadOnlyList<CounterSeries>> SampleAsync(IReadOnlyList<CounterSpec> specs, TimeSpan duration, TimeSpan interval, IProgress<SampleTick>? progress, CancellationToken ct); }`
- `record SampleTick(string Name, string Instance, double Value, DateTimeOffset At)`
- `static CounterSeries SeriesAggregator.Aggregate(string name, string instance, IReadOnlyList<double> values)`
- P95 uses the nearest-rank method. The first sample of a rate counter is discarded.
- Interval is 1 s.

- [ ] Tests: `Aggregate_P95_NearestRank` (values 1..100 give P95 95), `Aggregate_Empty_Throws`.
- [ ] Implement, then commit `feat: pdh counter sampler (english names)`.

### Task 6: Orchestrator + RunStore + JSON report + exit codes
**Files:**
- Core: `Engine/DiagnoseOrchestrator.cs`, `Engine/RunEvent.cs`, `Store/RunStore.cs`, `Report/ReportJson.cs`, `Engine/ExitCodes.cs`
- Test: `OrchestratorTests.cs`, with fake collectors and a temp RunStore root

**Interfaces:**
- `record DiagnoseRequest(string Symptom, string Depth)`
- `record RunEvent(string Kind /* step-start|step-end|tick|finding */, string Message, object? Data)`
- `DiagnoseOrchestrator(IInventoryCollector inv, ICounterSampler sampler, IUptimeProvider uptime, RuleEngine rules, RunStore store, string contentDir)`
- `Task<DiagnoseResult> RunAsync(DiagnoseRequest r, IProgress<RunEvent> progress, CancellationToken ct)`
- `record DiagnoseResult(string RunId, Evidence Evidence, IReadOnlyList<Finding> Findings, int ExitCode, string RunDir)`
- `interface IUptimeProvider { TimeSpan Uptime { get; } }` (Windows: `Environment.TickCount64`)
- `static int ExitCodes.From(IReadOnlyList<Finding> f, bool preGate)`:
  - 10 if any `Cause`
  - 20 if only `Contributing`
  - 40 if preGate and none
  - otherwise 0
- `RunStore(string root)`
- `string RunStore.Create(DateTimeOffset now)`, which returns the dir
- `void RunStore.Write(string runDir, string file, object obj)`

Report JSON:
```json
{ "schemaVersion":"1", "runId":"...", "symptom":"...", "depth":"...", "playbookHash":"...",
  "machine": { "uptimeMinutes":..., "preGate":... }, "findings":[...], "inventorySummary": {...},
  "exitCode":10 }
```

- [ ] Tests: `Run_NovStormFakes_WritesFourFilesAndExit10`, `Run_Healthy_Exit0`, `Run_PreGateHealthy_Exit40`, `Run_Cancelled_LeavesNoRunDir` (deleted on cancel), and `Run_UnknownSymptom_ThrowsArgument`, which lists the valid ids.
- [ ] Implement, then commit `feat: diagnose orchestrator, run store, json report`.

### Task 7: CLI `tw`
**Files:**
- Create: `src/Tracewright.Cli/Tracewright.Cli.csproj` (net8.0-windows, AssemblyName `tw`, refs Core+Windows, copies `content/**` to output), `Program.cs`, `Commands/InventoryCommand.cs`, `Commands/DiagnoseCommand.cs`, `Console/TextRenderer.cs`, `Security/AdminCheck.cs`
- Test: `tests/Tracewright.Core.Tests/TextRendererTests.cs` (the renderer is pure, so it lives in Core under `Rendering/`)

**Commands:**
- `tw inventory [--layer minifilter|ndis|drivers|adapters] [--third-party] [--json]`
- `tw diagnose --symptom <id> [--depth quick|standard] [--json] [--non-interactive]`
- `tw playbooks list`

**Behavior:**
- Not elevated: stderr says "Tracewright needs an elevated (Administrator) prompt", exit 30, and nothing is created.
- Text output matches `sketches/001-fluent-app/cli.html` layout: step lines with ✓/!/… and durations, then a ROOT CAUSE block, then Run id and exit code.
- `--json`: report JSON on stdout only.

- [ ] Tests: `Render_NovStorm_ContainsRootCauseBlockAndExit10`, `Render_NoAnsiWhenRedirected`.
- [ ] Implement, then commit `feat: tw cli inventory/diagnose/playbooks`.

### Task 8: Windows verification on lab VM (acceptance)
Not code. This is the M1 exit gate.
- Clone a Windows 11 golden template as lab VM `TW-M1-Test`, enable OpenSSH, then `dotnet publish src/Tracewright.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true` and copy the output over.
- Run as admin after 15+ minutes of uptime: `tw inventory --json` (all sections populated, or `unavailable` with a reason), and `tw diagnose --symptom network-slow --json` on a quiet LAN (expect exit 0).
- **Storm test:** from a Linux box on the same VLAN, flood multicast at about 5000 pkt/s for 90 s (`mausezahn` or a Python `socket` loop to 239.255.255.250:1900) while running diagnose. Expect NET-001 Cause, exit 10.
- **Non-admin run:** expect exit 30.
- **Pre-gate run** right after a reboot: expect confidence ≤ 2.
- Record the outputs in `docs/verification/M1.md`, delete the VM after recording, then commit.

## Self-review notes
- Spec §13 M1 coverage: inventory ✓, counters ✓, CLI inventory/diagnose quick ✓, NET-001 from counters ✓, JSON and exit codes ✓. WPR, digest, LLM, fixes and GUI are deferred to M2–M5 by design.
- The builder-check flags (NDIS payload privacy, minifilter detach not reversible) affect M2/M3. They are recorded in the spec, not this plan.
