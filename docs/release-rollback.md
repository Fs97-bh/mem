# Release and rollback guide (item 59)

Publication model (owner's decision, unchanged): **source only**
on GitHub, no executable Release, no auto-updater. Updates are
manual, from a hash-verified package, side-by-side with the
previous version until the new one proves itself.

## Cutting a release package

1. Bump `<Version>` in `Mem/Mem.csproj` and the version strings in
   `README-EN.md`; add the `CHANGELOG.md` entry. (A build without
   the owner's explicit go-ahead does not happen.)
2. Clean publish, Release, win-x64, single file:
   `dotnet publish Mem/Mem.csproj -c Release -r win-x64`
3. Full test run green, exit code read:
   `dotnet run --project Mem.Tests -c Release`
   plus `bash .github/scripts/check-architecture.sh`.
4. UI-matrix default cell + dialog cells at the owner's scale
   (`docs/ui-matrix.md`); his screenshot is the visual verdict.
5. Package `Mem-win-x64.zip` containing `Mem.exe` +
   `SHA256SUMS.txt` (SHA-256 of the exe). Keep the matching
   `Mem.pdb` + checksums archived beside the zip, not inside it
   (item 50, `docs/reproducible-build.md`).
6. Verify the zip on a clean profile (CI smoke or fresh Windows
   user): starts, sign-in page loads, control off (no 8765
   listener), settings save/restore, tray exit works.

## Side-by-side install (the normal path)

- Unzip the new version into its own folder
  (e.g. `Mem-4.0.19\` next to `Mem-4.0.18\`); never overwrite the
  running exe in place.
- Exit the old copy from the tray first (single-instance: a second
  launch just shows the running window). Start-with-Windows, if
  enabled, self-heals its path to the copy that runs.
- Settings/profile live in `%LocalAppData%\Mem` and are shared by
  both versions; `settings.bak.json` is the automatic fallback if
  the main file corrupts. Export settings (Settings panel) before
  a version jump if anything about the change is risky.

## Rollback

1. Stop any control session; exit Mem from the tray.
2. Run the previous version's `Mem.exe` from its folder. That is
   the whole rollback — no installer, no registry state to undo
   (start-with-Windows path self-heals on next run; verify it in
   Settings).
3. If settings misbehave after a downgrade: close Mem, restore
   `settings.bak.json` over `settings.json`, or import the
   pre-upgrade export. The WebView2 profile (sign-in) is untouched
   by rollback; never delete it as a troubleshooting step without
   the owner accepting a fresh sign-in.
4. Record what failed (version, hash, symptom, log excerpt with
   secrets redacted) in the issue/notes before trying a fixed
   build — a rollback without a recorded cause repeats itself.

## Never

- No silent/auto update, no downloading a new exe from inside Mem.
- No disabling SmartScreen/antivirus to make a package run;
  verify `SHA256SUMS.txt` instead.
- No shipping a build whose tests or UI check were skipped
  "because it's small" — the checklist is `docs/delivery-checklist.md`.
