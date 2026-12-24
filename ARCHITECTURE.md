# Mem Architecture

Mem is a personal, single-file Windows app: a dark Fluent-style
WinForms shell embedding https://muse.ai via WebView2, plus an
off-by-default control bridge the owner enables locally for a
bounded session. English LTR UI; no telemetry; no auto-updater;
source-only publication.

## Boundaries (enforced, not aspirational)

`.github/scripts/check-architecture.sh` runs in CI and fails the
build when a boundary below is crossed:

1. **Pure logic is pure.** `Mem/CoreLogic.cs` and
   `Mem/AppSettings.cs` have no WinForms/WebView2/UIA/socket
   dependencies. They are linked into `Mem.Tests` and tested
   headless on any OS.
2. **One listener.** Only `Mem/ControlBridge.cs` opens a
   `TcpListener`, bound to the PC's Tailscale address, port 8765,
   only while the owner has enabled a session.
3. **One package.** `Mem.csproj` has exactly one
   `PackageReference` (Microsoft.Web.WebView2); `Mem.Tests` has
   zero. New dependencies need an owner decision and a
   `THIRD-PARTY-NOTICES.md` update.
4. **Enter never approves.** No `AcceptButton` anywhere; initial
   focus stays on Deny.
5. **No phone-home.** The only https hosts in source are
   `muse.ai` and `tailscale.com` (official download page).

## Modules

| File | Responsibility |
|---|---|
| `Mem/Program.cs` | Entry point: PerMonitorV2 DPI, single-instance mutex + show event, global exception logging, `--minimized`, elevated `--restarted-admin` handover |
| `Mem/MainForm.cs` | Window, sidebar, panels (Chat/Control/Log/Settings), tray, WebView2 lifecycle (single-flight init, crash recovery, downloads, popups, permissions), hotkeys |
| `Mem/ControlBridge.cs` | The bridge: Tailscale-only listener, pairing + session secret (memory only, source-bound), request routing, confirmation queue, audit-before-action, exec/files/screen/UI/cursor endpoints |
| `Mem/CoreLogic.cs` | Pure policy: split confirmation exemptions, session timing, Windows path validation, strict HTTP head parsing, origin/Host guard, rate limiters, risk classification, URL/permission/process policy, window placement, dialog-text escaping, download policy, cursor/pen/UI policy, monitor logic |
| `Mem/AppSettings.cs` | JSON settings under `%LocalAppData%\Mem`, atomic save + backup, `Normalize()` clamps/validates every field, import change summary |
| `Mem/ConfirmDialog.cs` | Fluent confirmation dialog: Deny-focused, auto-deny countdown, wraps at any DPI/font, high-contrast aware |
| `Mem/SemanticUi.cs` | UIA element capture/action for the semantic cursor stage |
| `Mem/CursorOverlay.cs` | Second-cursor overlay (per-pixel alpha, ripple/glow geometry guarded by tests) |
| `Mem/PenInput.cs` | Synthetic pen injection with occlusion/yield checks |
| `Mem/TailscaleHelper.cs` | Tailscale detection/state, official install path, `tailscale up/down` |
| `Mem/AuditLog.cs` / `Mem/CrashLog.cs` | Local audit JSONL (secrets redacted, failure aggregation) / crash log |
| `Mem/Theme.cs`, `Mem/DarkControls.cs`, `Mem/NavButton.cs`, `Mem/IconFactory.cs` | Dark Fluent palette + owner-drawn controls |

## Request path (bridge)

```text
TCP accept (Tailscale address only)
  -> strict HTTP head parse        (CoreLogic.HttpRequestParser)
  -> Origin/Referer + Host guard   (CoreLogic.OriginHostGuard)
  -> session secret + source bind  (ControlBridge)
  -> risk classification           (CoreLogic.RiskClassifier)
  -> split exemption or dialog     (CoreLogic.SessionExemptions,
                                    ConfirmDialog; Enter = Deny)
  -> audit entry written           (AuditLog; dangerous actions
                                    refuse if audit is unwritable)
  -> action executes
```

This composition is what `Mem.Tests/IntegrationTests.cs` exercises;
the live socket/dialog part needs Windows and an owner-enabled
session (see `docs/ui-matrix.md`).

## Data on disk (all local, no secrets at rest)

`%LocalAppData%\Mem\`: `settings.json` (+ `settings.bak.json`),
`audit-log.jsonl` (rotated), `crash-log.txt`, `WebView2\` profile
(sign-in cookies live here — treat as credential material, never
copy it into tests, screenshots, or reports).

## Decisions

Architecture decision records live in `docs/adr/`. The threat
model is `docs/threat-model.md`; release/rollback is
`docs/release-rollback.md`.

## Known structural debt (item 23, gradual — not done here)

`MainForm.cs` (~3.1k lines) and `ControlBridge.cs` (~2.7k lines)
are the two large files. The agreed direction is gradual,
behaviour-preserving extraction behind the existing boundaries —
never a big-bang rewrite, and never in the same change as a
behaviour change. Candidate seams, in order:

1. `MainForm`: WebView2 lifecycle (init/crash/downloads/popups)
   into a `BrowserHost` partial or collaborator; settings panel
   construction; tray/menu construction.
2. `ControlBridge`: endpoint groups (exec/files, screen/cursor/UI,
   session/pairing) into partial classes first (same type, smaller
   files), then collaborators only where a seam is already clean.
3. Each extraction ships with the existing test suite green and a
   screenshot check on the owner's machine at his scale; file size
   alone is not a reason to churn working security code.
