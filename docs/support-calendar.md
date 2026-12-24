# Support calendar: .NET and WebView2 (item 60)

Purpose: never again discover end-of-support after the fact (the
.NET 8 → 10 migration happened because .NET 8 support had already
ended). Review this file at every release and at least quarterly;
update the "last verified" line each time.

**Last verified: not yet verified against the official lifecycle
pages** — authored offline 2026-12-24. The dates below are the
well-known LTS pattern, marked approximate until checked at
<https://dotnet.microsoft.com/platform/support/policy> and the
WebView2 release notes. Do not plan around the exact day until
the verification box is ticked.

## .NET

| Line | Kind | Status for Mem |
|---|---|---|
| .NET 8 | LTS | Out of support (ended 2026-11-10); Mem migrated off it in 4.0.10 |
| .NET 10 | LTS | Current. SDK pinned 10.0.405 in `global.json`. LTS support runs ~3 years from Nov 2025 release, i.e. approximately **Nov 2028** — verify exact date |
| Next LTS (.NET 12, expected ~Nov 2027) | LTS | Plan the migration in the first half of 2028 at the latest, earlier if WinForms/WebView2 changes require it |

Rules:
- Stay on LTS lines only; no STS (.NET 9/11) for the shipped app.
- SDK feature-band bumps (10.0.4xx → 10.0.5xx) ride Dependabot/
  manual review with a full test + UI check; `global.json` is the
  single pin.
- Start the next LTS migration when the next LTS ships, not when
  the current one expires.

## WebView2

- SDK: `Microsoft.Web.WebView2` 1.0.4402.50, pinned in
  `Mem.csproj` + lock file. The SDK is evergreen-ish (frequent
  releases, no LTS); Dependabot proposes bumps weekly, owner
  reviews, never auto-merged.
- Runtime: separate Microsoft component on the PC (preinstalled on
  Windows 11, self-updating with Edge). Mem shows the detected
  Runtime version in Settings; a missing/old Runtime is a support
  case, not something Mem bundles or installs silently.
- Watch: WebView2 SDK release notes for breaking changes in
  permission, download, and process-failure APIs — the three
  surfaces Mem's policy code depends on (`PermissionPolicy`,
  `DownloadPolicy`, `ProcessFailurePolicy` in `CoreLogic.cs`).

## Verification checklist (tick with date + initials)

- [ ] .NET 10 exact end-of-support date confirmed on the official
      lifecycle page; table above updated.
- [ ] Next-LTS expected release window confirmed.
- [ ] WebView2 SDK latest stable vs pinned 1.0.4402.50 compared;
      bump decision recorded.
