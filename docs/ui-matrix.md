# UI matrix, UIA/focus tests, clean-profile smoke (items 14, 15, 21)

What exists: `Mem.Tests/ui-matrix.ps1` captures **one matrix cell**
per run on Windows — window screenshot (smallest region: the Mem
window only), the window's DPI/scale recorded in the report, the
full UIA control-view tree, the keyboard-focusable order, expected
accessible-name checks, and the control-off-by-default port check
(nothing listening on 8765). CI runs the default cell on a clean
`windows-latest` profile every push (`-ExpectCleanProfile`), which
is the item-21 smoke test: fresh profile, app starts, window
appears, control off, no crash.

What a script cannot honestly do, and therefore does not claim:

- Changing display scaling / high contrast programmatically is
  disruptive and, on the owner's PC, would fight his real setup.
  Each cell is set by the human (or a dedicated CI image) and named
  via `-Label`.
- It never sends Enter, never approves a dialog, and never touches
  a Mem process it did not start. If Mem is already running it
  refuses (single-instance would hijack the test).
- Clean-profile on the owner's PC would mean moving his real
  `%LocalAppData%\Mem` aside; the script refuses rather than
  deleting/moving owner data. Clean profile = CI runner or a fresh
  Windows user.

## The matrix to run before a release

Owner's setup: two 1920×1080 144 Hz monitors, PerMonitorV2.
Run `ui-matrix.ps1` once per cell, label encodes the cell:

| Dimension | Values |
|---|---|
| Display scale | 100%, 125%, 150%, 200% (incl. mixed across monitors, move window mid-session) |
| Interface font | 8.5, 10, 12, 14 pt |
| Contrast | normal dark, Windows High Contrast on |
| Window | normal, narrow/compact, maximized, second monitor |
| Dialogs | confirmation (short + very long command), pairing, settings import summary |

Per cell, check the screenshot + report: Allow/Deny fully inside
the window, long commands wrap/scroll, countdown readable, focus
on Deny, no clipped/overlapping text, `scalePercent` in the report
matches the cell, focus-order file is logical (sidebar → panel →
actions), accessible names present.

Example:

```powershell
.\Mem.Tests\ui-matrix.ps1 -ExePath .\publish\Mem.exe `
    -Label dpi150-font14 -OutDir .\ui-evidence
```

## Evidence rules

Screenshots are evidence, not content: window region only, redact
anything unrelated (second monitor, chat text, notifications)
before keeping/sharing, never upload to an external service
without the owner's approval of that service and that data. A
pixel claim without its DPI is not evidence — the report JSON
carries DPI, scale, window size, exe SHA-256, and timestamp.

## Remaining gap (honest)

Confirmation-dialog cells need a live session the owner enables
locally (pairing + a request that asks). That stays a manual,
owner-present step; automating approval would violate the
Enter-never-approves rule the tests exist to protect.
