# Verification: `cpu-idle` (High CPU while idle)

Date: 2026-12-22 · lab Windows 11 VM (8 vCPUs) · build from `feat/cpu-idle`

## What it measures
- **Per-process CPU time** over the window. It comes from one `NtQuerySystemInformation(SystemProcessInformation)` snapshot at each end, so it needs no process handles: protected processes (Defender's `MsMpEng.exe`) and the kernel (`System`) are measured too.
- **svchost.exe broken out by service:** each svchost is split into the services it hosts (`Win32_Service.ProcessId`).
- **Company and description** for each process, from the image's version info.
- **Excluded:** Tracewright's own process tree and its tools (wpr, pktmon, netsh, llama-server).
- **Keyboard/mouse use:** `GetLastInputInfo`, sampled every second. Not measured when running in session 0.
- **Standard depth adds the kernel trace:** CPU samples in `System` threads outside DPC/ISR name the driver doing kernel work. There is no packet capture for this symptom.

## Rules
- **IDLE-001, a process keeping the CPU busy.** It fires when either is true:
  - one process uses at least 0.5 cores;
  - the PC is at least 10% busy and the top process is at least 3% of the PC.
  
  Known background work is named in plain words from `content/idle-catalog.yaml` (Windows Update, Search indexing, Defender, OneDrive, memory compression…). Maintenance work is marked "usually temporary". If keyboard/mouse were in use for more than 20% of the window, the finding becomes contributing (the PC wasn't idle).
- **IDLE-002, kernel worker threads at 0.25+ cores.** The driver is named when it is on at least 30% of the System-thread samples. Windows plumbing (ntoskrnl, fltmgr, ntfs…) is never named. It is contributing when IDLE-001 already found a busy process, because a full antivirus scan drives kernel work too.
- **CPU-001** (DPC/ISR) and **AI-001** are reused.
- **Fixes are recommendations only** (Adam, 2026-12-22). Catalogued processes get their own advice.

## Lab runs
| Scenario | Depth | Result |
|---|---|---|
| Quiet VM, 1 min after boot | quick | exit 40 (gate). Whole PC 1.75%, busiest `System` 0.03 cores. `svchost.exe` resolved to `SysMain` with its catalog text, `MsMpEng.exe` to `WinDefend` |
| PowerShell busy loop (`while($true){}`), 15 min uptime | standard | **exit 10.** *"powershell.exe from Microsoft Corporation is keeping the CPU busy while the PC is idle (0.99 of a core, 12.4% of the PC)"*, IDLE-001, confidence 4. Whole PC 12.75%, Tracewright excluded 0.05%. Kernel trace: 599 System-thread samples (~0.005 cores), so IDLE-002 correctly stayed quiet. No pktmon or netsh capture ran |
| Defender full scan (`Start-MpScan -ScanType FullScan`) | quick | **exit 10.** *"Microsoft Defender Antivirus scanning: MsMpEng.exe (service WinDefend) is keeping the CPU busy… (5.96 of a core, 74.5% of the PC)"*. `tw fix list` gives the catalog advice (Protection history; ask IT before any exclusion), with no automatic action |
| GUI: spinner + scan still finishing | quick | Live "Whole PC: CPU busy" tile at 98.5% with sparkline. Findings: Defender as root cause. IDLE-002 (System 0.3 cores, no driver named) fired as a second root cause, so I changed it: when IDLE-001 found a busy process, an unnamed IDLE-002 is now contributing (unit-tested) |
| GUI: spinner only | quick | *"powershell.exe is keeping the CPU busy while the PC is idle"*, root cause, confidence 4 ([screenshot](../screenshots/cpu-idle-findings.png)) |
| GUI: quiet | quick | "No problems found". The "Busiest processes" card lists System 0.012 cores and svchost (Winmgmt) 0.005 cores |

## Not yet proven
- **IDLE-002 naming a real third-party driver:** only unit-tested with a synthetic stack digest. No lab driver busies kernel threads on demand.
- **Keyboard/mouse detection in an interactive session:** proven on the maintainer's desktop (45 s recorded); see the field check below.
- **The local explanation on this VM's CPU model** (`x86-64-v2-AES`): 1–3 minutes per explanation. The same model took 6.7–8.7 s on the maintainer's desktop. Slow explanations on CPUs without AVX2 are a real-world concern, not just a lab one.

## Field check (maintainer's desktop, 0.10.0, run r-20261222-132911)
- **Run:** standard depth, 16 CPUs, exit 0. Whole PC 8.3% (Tracewright excluded 0.15%). The busiest process was `QtWebEngineProcess.exe` at 0.19 cores. Corsair services (`Corsair.Service`, `CorsairCpuIdService`), WMI (`WmiPrvSE` plus `svchost` Winmgmt), Defender and the Defender for Endpoint sensor each used under 0.1 cores. No rule fired.
- **Cross-check of the two measurements:** process CPU time put `System` at 0.089 cores. The kernel trace's System-thread samples (10,815 × 1 ms over 120 s) give 0.09 cores. They agree.
- **Keyboard/mouse in use for 45 of 120 seconds.** The run was still reported healthy, which is wrong for an idle check. Fixed in 0.10.1: more than 20% in use now adds a gap, so the result is inconclusive with a "run it again and leave the PC alone" note (unit-tested).
