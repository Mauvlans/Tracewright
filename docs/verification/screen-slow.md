# screen-slow: verification

Symptom **"Screen is blurry or slow"** (`tw diagnose --symptom screen-slow`). Version 0.11.0 covers **remote sessions**:
Windows 365, Azure Virtual Desktop and Remote Desktop. Tracewright runs **inside** the remote session, because that is where
Windows keeps the counters. The checks for a physical PC's own screen (wrong GPU, video memory, throttling) are not built yet.

## What is measured
- **RemoteFX Graphics:** Frame Quality, Input/Output Frames/Second, Average Encoding Time, and Frames Skipped/Second split by
  cause (insufficient network, server or client resources).
- **RemoteFX Network:** current TCP/UDP round trip and bandwidth.
- **User Input Delay per Session:** Max Input Delay.
- **Process CPU time and PerfMon CPU/DPC/ISR**, as in the other symptoms.

Picture quality, dropped frames and encoding time are judged only from seconds when the remote screen drew **at least 10
frames**. Idle seconds report quality 100 and round trip 0, which would hide a problem. Tracewright's own window draws about 5
frames/s; that does not count as use.

| Rule | Fires when | Kind |
|---|---|---|
| RDP-001 | ≥ 2 frames/s skipped for the connection (and that is the largest skip reason), or quality < 70% with any connection skips | cause |
| RDP-002 | TCP only (no UDP) while RDP-001 conditions or round trip ≥ 150 ms | contributing |
| RDP-003 | ≥ 2 frames/s skipped for the remote PC, encoding ≥ 33 ms, input delay p95 ≥ 200 ms, or whole remote PC CPU ≥ 90% while in use. Names the busiest non-RDP process (same-name processes summed) | cause |
| RDP-004 | ≥ 2 frames/s skipped for the connecting device, more than for the connection | cause |
| RDP-005 | Round trip ≥ 150 ms | contributing |

Inconclusive (exit 20) when no remote session exists on the PC, or the screen drew ≥ 10 frames/s for fewer than 10 seconds.

## Lab (VM with a real RDP client, 23 Dec 2026)
Client: FreeRDP 3 (`/gfx`, TCP only) on a Linux host. Content: Edge drawing full-screen random noise (worst case for the
encoder, ~32 frames/s). Network impairment applied only to the VM's outbound traffic (tc netem on an ifb mirror of its tap).

| Scenario | Quality | Frames drawn / sent | Skipped (network / server / client) | Result |
|---|---|---|---|---|
| A. Clean LAN | 81% | 31.6 / 31.6 | 0 / 0 / 0 | exit 0, healthy |
| B. 4 Mbit/s, 80 ms, 1% loss | 60% | 33 / 1.5 | 32 / 0 / 0 | RDP-001 cause + RDP-002 contributing, exit 10 |
| C. VM at 98% CPU (8 busy processes) | 83% | 24 / 22.9 | 0 / 0 / 0 | RDP-003 cause, names the busy PowerShell processes, exit 10 |
| D. Client starved (FreeRDP at 5% of a core, clean LAN) | 61% | 38 / 1.2 | 36 / 0 / 0 | RDP-001 (connection), exit 10 |
| GUI, idle session | n/a | ~5 / 2 (Tracewright's own window) | 0 | Inconclusive: "screen changed in only 0 of 60 seconds" |
| GUI, B again with noise behind the app | 97% | 32 / 1.6 | 30 / 0 / 0 | RDP-001, explanation and evidence shown |

What the lab changed in the design:
- **C:** at 98% CPU the encoder still kept up, so frame counters alone said "fine". A saturated remote PC now fires RDP-003 on
  its own. The busiest process at first was `svchost` hosting **TermService**, the RDP service doing the encoding, which is a victim, not
  a cause. The RDP pipeline (TermService, dwm, csrss, rdpclip and others) is never blamed, and same-name processes are summed.
- **D:** a slow connecting device looked exactly like a slow network from inside the session: 36 frames/s skipped for
  "network", 0 for "client". Over TCP, a client that stops reading looks like a full pipe. RDP-001 therefore says
  "connection", and its advice is to compare another network and another device. RDP-004 is untested in the lab, because
  FreeRDP never produced "client" skips.
- **GUI idle:** with a threshold of 1 frame/s, Tracewright's own progress redraws made every second "active", and a throttled link
  would have looked healthy. The threshold is now 10 frames/s.
- Under load, CPU-001 fired for CPU 0 at 10.8% DPC+ISR (the session's own traffic). Without a named driver, it is now
  contributing when an RDP rule is the cause.

## Not verified
- **Real Windows 365 / AVD session with the Windows App** (UDP / RDP Shortpath, real multi-monitor clients): Adam's field run.
- **RDP-004** (client skips) and **input delay**: FreeRDP produced neither. Clicks sent by xdotool during scenario C recorded 0
  ms input delay.
- **Explanation by the local model** for screen-slow: lab runs used the template.
- **Non-admin users** in a Cloud PC: Tracewright still requires admin, and many Cloud PC users are standard users.
