# Mutation, coverage, BenchmarkDotNet (items 18, 19, 20)

Status: **configured and documented, deliberately not installed.**
Mem.Tests is zero-package by design (architecture rule 4), and
adding Coverlet/Stryker/BenchmarkDotNet packages is the owner's
decision, not a default. Nothing below is a project dependency;
each tool is opt-in on a networked machine. No result is claimed
until a run actually happens.

## Item 19 — Coverlet coverage

Config: `Mem.Tests/coverlet.runsettings`.
Policy: line coverage of the critical files (`CoreLogic.cs`,
`AppSettings.cs` — the sources linked into Mem.Tests) stays
**≥ 90%**; a drop is investigated, the threshold is not lowered
to make it pass. UI/bridge files are excluded from the number
(they cannot run headless) and are covered by `docs/ui-matrix.md`
instead — a blended percentage would hide exactly the gap that
matters.

Opt-in run:

```text
dotnet tool install --global coverlet.console
dotnet build Mem.Tests -c Release
coverlet Mem.Tests/bin/Release/net10.0/Mem.Tests.dll \
  --target dotnet \
  --targetargs "Mem.Tests/bin/Release/net10.0/Mem.Tests.dll" \
  --format cobertura --output coverage/ \
  --threshold 90 --threshold-type line --threshold-stat total
```

## Item 18 — Stryker.NET mutation testing

Config: `Mem.Tests/stryker-config.json` (command test runner,
since Mem.Tests is a console runner whose exit code is the
verdict; scope = `CoreLogic.cs` + `AppSettings.cs`; break
threshold 70, high 90).

Opt-in run:

```text
dotnet tool install --global dotnet-stryker
cd Mem.Tests && dotnet stryker
```

A surviving mutant in the policy code is a finding: add the test
that kills it (the property/fuzz suite in
`Mem.Tests/FuzzPropertyTests.cs` already kills whole mutant
classes), or record why the mutant is equivalent. Mutation score
is a diagnostic, not a release gate, until a baseline exists.

## Item 20 — BenchmarkDotNet

Not adopted yet. The zero-package harness
(`dotnet run --project Mem.Tests -c Release -- --bench`, budget in
`docs/performance-budget.md`) covers the pure-logic medians that
matter. Adopt BenchmarkDotNet only when a change claims a speed
win that needs its statistical rigour, and then as a separate
opt-in project — never as a Mem.Tests dependency, never for UI or
WebView2. If adopted, it gets a `THIRD-PARTY-NOTICES.md` entry
first.
