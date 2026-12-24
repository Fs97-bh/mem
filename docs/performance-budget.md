# Performance budget (item 8)

Rule: **measure before optimizing**, on the Release build, with
the workload named. A number without its workload, machine, and
build is not evidence. "Feels faster" is the owner's call on his
dual-144Hz PC; this file is the regression tripwire, not a claim.

## Pure-logic micro-budget

Harness: `dotnet run --project Mem.Tests -c Release -- --bench`
(median of 5 rounds, allocations per op; see
`Mem.Tests/MicroBenchmarks.cs`). Only pure logic is benchmarked —
never UI or WebView2.

Baseline recorded 2026-12-24 on the Linux build VM (x86_64,
.NET SDK 10.0.405, Release). Absolute numbers will differ on
Windows; compare medians **on the same machine across releases**.

| Operation | Baseline median | Baseline alloc | Budget |
|---|---:|---:|---|
| `HttpRequestParser.ParseHead` | ~1,231 ns/op | 1,408 B/op | investigate >2× median or any alloc growth |
| `PathValidation.TryValidate` | ~1,083 ns/op | 1,168 B/op | same |
| `UrlClassifier.Classify` | ~1,711 ns/op | 184 B/op | same |
| `RiskClassifier.ClassifyLaunch` | ~135 ns/op | 136 B/op | same |
| `AppSettings.Normalize` | ~281 ns/op | 184 B/op | same |
| `DialogText.Escape` (200 chars) | ~1,191 ns/op | 1,320 B/op | same |

These run per bridge request or per settings save — microseconds
against a network/dialog-bound path — so the budget exists to
catch accidental quadratic/allocation blow-ups, not to chase
nanoseconds. No assertion in the test run: shared-runner timing
is noise and a flaky gate teaches people to ignore gates.

## App-level budget (measure on the owner's PC per release)

Record with the build hash, at the same states each time:

| Workload | How to measure | Budget / tripwire |
|---|---|---|
| Cold start to first paint | stopwatch, fresh profile vs signed-in profile, 3 runs median | investigate >20% regression vs previous release |
| Tray-idle memory after 1 min | working set + private bytes (Task Manager details / Process Explorer), window hidden | low-memory tray mode must show its effect; investigate growth beyond noise |
| Screenshot endpoint latency | bridge request round-trip on the tailnet, same monitor | investigate >20% regression |
| Audit-log tail read (Log panel open) | time to render with a rotated-size log | must stay interactive (<1 s perceived) |
| Confirmation dialog appearance | request to dialog visible, at owner's DPI/font | no perceptible delay; buttons/countdown fully inside |

## Anti-pattern sweep before any profiler

Synchronous I/O on the UI thread; allocations in layout/paint;
string building in loops; undisposed WebView2/GDI objects; event
handlers keeping forms alive; timers polling where an event
exists. Most Mem regressions will be one of these, visible in
review. Memory dumps are a last resort, analysed locally, never
uploaded (they can contain page/session material), deleted after
the finding is recorded.
