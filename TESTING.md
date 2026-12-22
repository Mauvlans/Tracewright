# Testing Tracewright

Tracewright is a preview. The most useful thing a tester can do is run it on a real PC and tell us whether it got the cause right.

## Run it
1. Download the latest zip from [Releases](https://github.com/Mauvlans/Tracewright/releases) and unzip it anywhere.
2. **Check the download (optional).** Every release zip is built by GitHub Actions from a tagged commit and carries a signed build-provenance attestation:
   ```
   gh attestation verify Tracewright-<version>-win-x64.zip -R Mauvlans/Tracewright
   ```
3. Run `Tracewright.exe` as administrator (right-click → *Run as administrator*). Pick the symptom and click **Start investigation**.
   - Or, from an elevated prompt: `tw diagnose --symptom network-slow`.
4. Windows SmartScreen may warn that the app is unrecognized, because preview builds aren't code-signed yet. Choose *More info → Run anyway* only if the attestation check passed.

What it changes: nothing, unless you click **Apply** on the Fix & verify page (or run `tw fix apply … --yes`). Every fix records the original setting first and can be undone with **Undo** or `tw fix revert`.

What it collects, all of it kept on the PC under `C:\ProgramData\Tracewright\runs`:
- performance counters;
- the driver and filter inventory;
- a short kernel trace;
- packet headers (the first 128 bytes, no payloads).

AI detection uses process names, loaded libraries and domain names only. It never reads prompts or files.

## Report a run
Open a **Run report** issue and attach the export from **Export for sharing…** on the Findings page, or `tw export --run <id>`.

The export:
- replaces IP addresses (`private-ip-1`, `public-ip-2`, …);
- keeps only the vendor part of MAC addresses;
- never includes traces.

Look inside the zip before you post it.

Most useful of all:
- **runs where you already know the cause** (a known bad driver, a flooding device, VPN software);
- **runs on PCs with a real problem.** Healthy runs help too: they show where Tracewright stays quiet when it should.

## Exit codes
0 healthy · 10 finding · 20 inconclusive · 30 needs admin · 40 PC up less than 15 min (run again later) · 50 capture failed · 1 error
