# Delivery checklist (item 64)

No Mem build is "done" until every applicable box is ticked with
evidence. A failure names the step, the expected condition, and
the observed state — never a bare "something went wrong".

## Before building

- [ ] Owner explicitly approved this build (each build, at its time).
- [ ] Version bump + `CHANGELOG.md` entry + README version strings
      agree; no version change smuggled into a docs/test batch.
- [ ] Isolated test profile planned (separate settings/audit/
      WebView2 data/download folder from the owner's real ones).

## Build + automated checks

- [ ] Clean Release build, zero errors, zero warnings
      (warnings are errors; read the exit code).
- [ ] `dotnet run --project Mem.Tests -c Release` green, count
      recorded (unit + integration + property/fuzz).
- [ ] `bash .github/scripts/check-architecture.sh` green.
- [ ] Single-file shape: one win-x64 exe, native libraries
      embedded, package contains only intended files.
- [ ] `SHA256SUMS.txt` generated; matching `Mem.pdb` archived with
      its fingerprint (not inside the user zip).

## Behaviour proof (Windows, owner's machine/scale)

- [ ] Control off by default: no 8765 listener before enabling;
      enabling binds only the Tailscale address; stop/expiry
      actually close it.
- [ ] Pairing with local approval; extend within cap; expiry
      warning; emergency stop mid-action; audit log written,
      secrets redacted.
- [ ] Confirmation dialogs at the owner's DPI/font: Allow/Deny
      fully inside, long commands wrap, countdown readable, focus
      on Deny, Enter denies.
- [ ] Failure paths: page-load error + retry, renderer crash
      recovery, corrupted settings restored from backup, second
      launch shows the first.
- [ ] UI-matrix cells for the change (`docs/ui-matrix.md`);
      owner's screenshot/judgement recorded — arithmetic does not
      replace them.
- [ ] Accessibility pass (contrast, clipping, target size, focus
      order, accessible names) for any UI change.

## Handover

- [ ] Report in Arabic, per area: passed / failed / not run (with
      reason). Name the build version + hash tested.
- [ ] Honest remainder stated: what could not be run here and
      needs the owner's visual confirmation.
- [ ] Rollback path named (previous version folder still present,
      side-by-side; see `docs/release-rollback.md`).
- [ ] No secrets in tests, fixtures, screenshots, or the report.
