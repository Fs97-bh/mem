# Changelog

All notable changes to Mem, newest first. Format follows
[Keep a Changelog](https://keepachangelog.com/); versions are the
owner's manual releases (source-only publication, no executable
GitHub Release — updates are installed manually from a
hash-verified package).

Entries for 4.0.10–4.0.18 are summarised from the release notes in
`README-EN.md`. Versions before 4.0.10 predate this file and are
not reconstructed here; inventing their history would be worse
than the gap.

## [4.0.21] — 2026-12-24

- Fixed red-X owner-drawn buttons/radios on the Control panel:
  interface-font replacement no longer disposes fonts that ambient
  inheritance may still reference, and DarkControls paint captions
  with a cached safe font and clamped rectangles.

## [4.0.20] — 2026-12-24

- Fixed sidebar top clipping at startup.

## [4.0.19] — 2026-12-24

- Long-list batch (accessibility, lazy panels, diagnostics,
  audit hash chain, CI/docs, skills).

## [4.0.18] — 2026-12-24

- Popup (child) windows show an identity strip with the real host
  and share the main window's download/crash/new-window/app-protocol
  handling. Trust narrowed to the exact `muse.ai` host
  (subdomains are external); executable/script downloads ask for
  local confirmation first.
- WebView2 initialization is single-flight; confirmation dialogs
  queue FIFO one at a time and are denied when the control session
  ends; control/bidi characters in dialog text are escaped.
- Settings rows wrap on narrow windows; balloon identity survives
  replacement; `Ctrl+Shift+M` re-registers after a handle change;
  `--restarted-admin` is honoured only from an elevated copy.

## [4.0.17] — 2026-12-24

- Second cursor hidden by default: pen clicks and semantic UI
  actions show only an expanding ripple, then it disappears. The
  arrow/glow appears only after an explicit `POST /cursor/show`.

## [4.0.16] — 2026-12-24

- Second cursor stage 2 (synthetic pen): coordinate tap, type, and
  allowlisted keys in the foreground window during an authorized
  session; occlusion-clear and monitor checks, yield on owner
  input, hard blocks for Mem's own window and consent/credential/
  payment/2FA windows. Enter never approves.

## [4.0.15] — 2026-12-24

- Second cursor stage 1 (semantic UI): list/invoke/set-value/select
  foreground-window UIA elements, ids bound to one capture, one
  policy gate (password/consent/payment/2FA hard-blocked,
  destructive labels confirm every time).
- Automatic monitor detection (`GET /screen/monitors`); captures
  report their monitor; layout change invalidates captures.

## [4.0.14] — 2026-12-24

- Fixed the second-cursor glow's straight gray border: larger
  bitmap, tip inset beyond every drawn radius, alpha reaches 0
  before all edges. Regression test guards the geometry.

## [4.0.13] — 2026-12-24

- Fixed the second-cursor overlay's solid magenta square:
  `UpdateLayeredWindow` per-pixel alpha instead of a
  `TransparencyKey`.

## [4.0.12] — 2026-12-24

- Second cursor stage 0 (signal only): show/move/hide/ripple
  presentational overlay; it points, it cannot click or type.
- Fixed PowerShell execution: the temporary script file is written
  and closed before PowerShell starts (no `DeleteOnClose` hold).

## [4.0.11] — 2026-12-24

- Security-first release: interpreters and any launch with
  arguments classify as execution; executable/script/shortcut
  writes and sensitive destinations always ask; paths reject
  trailing dots/spaces, reserved device names, wider executable
  extension list; link/junction targets resolved and shown.
- Browser-origin (Origin/Referer) and wrong-Host requests
  rejected; `/health` reveals only `ok`; sessions stop on lock,
  sleep, and 30 minutes idle; privacy reads rate-limited and
  audited before data returns; PowerShell/Tailscale only from
  absolute trusted paths; duplicated/malformed HTTP headers reject
  the request. Enter still never approves.

## [4.0.10] — 2026-12-24

- .NET 10 LTS (the .NET 8 line is out of support) and WebView2 SDK
  1.0.4402.50; single tested URL classifier (fixes `about:blank`
  sign-in popups and lookalike hosts); back/forward buttons and
  Alt+Left/Right; explicit page-permission policy; dark WebView2
  profile; renderer-crash auto-reload once, browser death rebuilds;
  low-memory mode after a minute in the tray; window stays on a
  connected screen; start-with-Windows self-heals its path.

## Unreleased

- Tests/CI/docs batch (no behaviour change, no version bump):
  bridge integration-pipeline tests, deterministic property/fuzz
  tests, pure-logic micro-benchmarks + performance budget, Windows
  UI-matrix script (UIA tree, focus order, screenshot, clean-profile
  smoke), architecture rules in CI, Dependabot/CodeQL/Dependency
  Review workflows, PDB fingerprint + SBOM/provenance CI steps,
  and the documentation set under `docs/`.
