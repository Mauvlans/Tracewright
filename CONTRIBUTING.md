# Contributing

Thanks for helping. This project is early, so please open an issue to discuss before large changes.

- **Tests first.** Rules and parsers live in `Tracewright.Core` (cross-platform) and are tested with recorded fixtures in `tests/fixtures/`. A new rule needs a fixture that makes it fire and one that doesn't.
- **Evidence over opinion.** Every finding must cite the measurements that triggered it.
- **No system changes from `diagnose`.** Only explicit fix commands may change the machine, and each one needs a revert.
- **Traces from real problem machines** are the most valuable contribution. Share an `evidence.json` (no raw ETL) in an issue. Check it for hostnames or IPs first.

Build: `dotnet test` (.NET 8 SDK).
