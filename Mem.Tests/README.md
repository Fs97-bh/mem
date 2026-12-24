# Mem.Tests

Zero-package console test runner. Exit code 0 = all passed.
The exact production sources under test (`Mem/CoreLogic.cs`,
`Mem/AppSettings.cs`) are linked, not copied, so tests always run
against the shipping logic on any OS.

```text
dotnet run --project Mem.Tests -c Release            # all tests
dotnet run --project Mem.Tests -c Release -- --bench # micro-benchmarks
```

| File | Covers |
|---|---|
| `Program.cs` | Unit/regression tests per release (exemptions, paths, HTTP head, rate limits, settings, contrast, URL/permission/process policy, cursor/pen/UI policy, monitors, dialog/download policy) |
| `IntegrationTests.cs` | Item 6: bridge decision pipeline composed end-to-end (parse → origin/Host guard → session → risk → exemption → path), session lifecycle, pairing/audit floods, settings round-trip + hostile import |
| `FuzzPropertyTests.cs` | Item 7: deterministic property/fuzz (fixed seed, 20,000 cases per property) for the HTTP parser, path validation, settings normalization, URL/permission policy, UI/pen hard blocks, dialog escaping, session timing, rate limiters |
| `MicroBenchmarks.cs` | Items 8/20: `--bench` pure-logic medians + allocations; budget in `docs/performance-budget.md` |
| `ui-matrix.ps1` | Items 14/15/21: Windows-only UIA tree + focus-order dump, window screenshot with DPI recorded, clean-profile smoke (CI runner or owner PC) |
| `coverlet.runsettings` | Item 19: coverage config + ≥90% line threshold policy for the critical files (opt-in tool, not a dependency) |
| `stryker-config.json` | Item 18: mutation-testing config for the pure-logic files (opt-in tool, not a dependency) |

Honest limits:

- The live `ControlBridge` socket/dialog path and all WinForms UI
  cannot run headless on Linux; they are covered by `ui-matrix.ps1`
  on Windows plus the owner's visual check (see `docs/ui-matrix.md`).
- No test types secrets, approves a dialog, or presses Enter to
  approve — Enter never approves, including in tests.
- Test data is synthetic (e.g. `100.64.0.10`); no real addresses,
  tokens, or page content appear in fixtures or output.
