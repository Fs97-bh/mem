# Third-Party Notices

Mem itself is MIT-licensed (see `LICENSE`). It is built from
scratch; the third-party components below are the complete list —
enforced by the architecture rules in CI (exactly one
`PackageReference` in `Mem.csproj`, zero in `Mem.Tests`).

## Microsoft.Web.WebView2 1.0.4402.50

- What: WebView2 SDK (Core + WinForms assemblies and the native
  `WebView2Loader.dll`, embedded in the single-file publish).
- Source: NuGet package `Microsoft.Web.WebView2`, version pinned
  in `Mem/Mem.csproj` and `Mem/packages.lock.json`.
- License: Microsoft Software License Terms for the Microsoft
  Edge WebView2 SDK, as included in the NuGet package. The
  WebView2 **Runtime** is a separate Microsoft component installed
  on the PC (preinstalled on Windows 11); Mem does not redistribute
  it.
- Update path: Dependabot PR (never auto-merged) or a manual bump
  with `packages.lock.json` regenerated and this file updated.

## .NET 10 runtime (self-contained publish)

- What: the single-file exe embeds the .NET 10 runtime and the
  Windows Desktop (WinForms) framework via
  `PublishSingleFile` + `IncludeNativeLibrariesForSelfExtract`.
  `Microsoft.WindowsDesktop.App.WPF` is referenced for the UI
  Automation client assemblies only; no WPF UI is used.
- License: .NET is MIT-licensed by the .NET Foundation; the
  runtime's own third-party notices ship inside the SDK/runtime
  (`ThirdPartyNotices.txt` in the .NET installation).
- SDK pin: `global.json` (10.0.405, `latestFeature` roll-forward).

## Build-time only (not redistributed)

- `Microsoft.NET.ILLink.Tasks` 10.0.16 (transitive build tooling,
  recorded in `Mem/packages.lock.json`), MIT-licensed.
- CI-only tools installed inside GitHub Actions jobs (CycloneDX
  for the SBOM step) are not part of the shipped artifact.
- Opt-in local tools (Coverlet, Stryker.NET, BenchmarkDotNet) are
  not dependencies; see `docs/mutation-coverage-benchmark.md`.
  If one is ever adopted, it gets an entry here first.

## Not used

No analytics, crash-reporting, or telemetry SDKs. No embedded
Tailscale (it stays a separate, self-updating program). No copied
third-party source code in `Mem/` or `Mem.Tests/`.
