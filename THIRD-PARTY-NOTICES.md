# Third-party notices

| Component | Use | License |
|---|---|---|
| [YamlDotNet](https://github.com/aaubry/YamlDotNet) | playbook/rule YAML | MIT |
| [System.CommandLine](https://github.com/dotnet/command-line-api) | CLI parsing | MIT |
| [System.Diagnostics.EventLog](https://github.com/dotnet/runtime) | uptime gate (boot/resume events) | MIT |
| [Fluent UI System Icons](https://github.com/microsoft/fluentui-system-icons) | mockup icons | MIT |
| [Microsoft.Diagnostics.Tracing.TraceEvent](https://github.com/microsoft/perfview) | ETL parsing (M2) | MIT |

| [llama.cpp](https://github.com/ggml-org/llama.cpp) | optional local explanation (`llama-server`); downloaded by `tw model pull`, not bundled | MIT |

Optional models are downloaded on demand from the pinned URLs in `content/models.yaml`, under their own licenses (listed there and shown before download). None are redistributed.

Tracewright uses Windows' in-box `wpr.exe`, `fltmc.exe` and PowerShell at runtime. It does not redistribute them.
