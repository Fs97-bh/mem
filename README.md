# Mem 4.0.21

Mem is a personal Windows app built from scratch: an English, dark,
Fluent-style shell that embeds https://muse.ai with WebView2, so your
sign-in stays saved between runs. It includes files and apps over the
control bridge, full settings, light Tailscale integration, restart as
administrator, and a compact layout for narrow windows.

## Window

- Dark title bar and dark tray/context menus throughout, including the
  minimize/maximize/close buttons and the tray menu.
- There is no top bar: everything lives in the left sidebar. Top to
  bottom: the **M** logo and **Mem** name, the control status line
  (always visible, with the session countdown), **Control** and
  **Settings** side by side above **Chat** (with **Log** below Chat),
  then the former top-bar actions as pure icons — **Extend +15** and
  **Stop now** (red) while a session runs, and **Reload**, **Hide
  sidebar (F11)**, **Home** (back to the muse.ai home page), and
  **Restart as admin**. Pure icons carry no
  caption; hovering shows the name. The Control icon also carries a
  status dot (gray = off, yellow = waiting, green = on) and the session
  countdown under it while control runs. The active section is
  highlighted.
- All text stays readable on the dark background in every state,
  including disabled controls (such as the session-length options
  while a session runs), which are fully owner-drawn instead of
  using the system disabled colour.
- The Control and Settings panels use flow layout: text wraps to
  the panel width and blocks take the height they need, so nothing
  overlaps at any window size, DPI, or interface font size; the
  panel scrolls when the window is short. Buttons sharing a row
  have one uniform height and top alignment, so every row sits
  level.
- The app is PerMonitorV2 DPI-aware, so the window and the embedded
  page render sharply at each monitor's real scale (no bitmap
  stretching), and interface labels use a semibold, higher-contrast
  font for readability.
- Narrow windows switch to a compact layout automatically: the sidebar
  shrinks to a slim icon rail with the same order stacked, giving the
  chat the space. Default page zoom is 110% and adjustable (saved).
- Only one copy of Mem runs at a time: launching it again shows the
  running window instead of opening a second copy (a start-with-Windows
  launch stays quiet). Restart as administrator hands over cleanly.
- A slim **Loading…** strip shows while the page loads; if navigation
  fails or the browser process stops, a friendly error panel with
  **Retry** and **Go home** replaces the silent dark void. After a
  browser-process crash, Retry rebuilds the browser view itself. Mem reopens
  on your last muse.ai page; **Home** (sidebar icon or `Ctrl+Home`)
  returns to the home page.
- Keyboard: logical Tab order in the sidebar and every panel, arrow
  keys move within the session-length options, a thick accent focus
  frame on every control, and icon buttons announce their name and
  shortcut to screen readers.
- If Windows **High Contrast** is on, Mem follows it: every surface,
  menu, and confirmation dialog uses your system colours instead of
  the fixed dark palette.
- Settings: reduce confirmations, always on top, start with Windows
  (off by default; starts minimized to the tray with control off),
  **Interface font size** (Mem's own UI: sidebar, panels, menus, and
  confirmation dialogs; 8.5–14 pt, applied immediately and saved),
  **Chat zoom** (the muse.ai page only), clear browser cache (disk
  cache only — cookies and your muse.ai sign-in are kept), and restart
  as administrator. Settings also shows the version (**Mem 4.0.21**;
  updates are installed manually from a new package — there is no
  automatic updater), a **download folder** choice (choose / open /
  back to Downloads), and **Export / Import settings** (JSON, no
  secrets; optionally including the audit log). A backup copy
  (`settings.bak.json`) is kept automatically and restored if the main
  settings file is ever corrupt.

## Control bridge (off by default)

- Control is **off by default**: no port is open and no secret is stored
  when Mem starts.
- Enable it only locally, from the **Control** panel or the tray menu,
  for 15, 30, or 60 minutes. A countdown is always visible, with
  **Extend +15** (up to 60 minutes remaining) and **Stop now**. Stopping
  also kills any command still running. A warning appears about two
  minutes before the session ends; clicking it extends the session.
- The bridge listens **only on this PC's Tailscale adapter address**
  (100.x), port 8765 — never on the LAN, all interfaces, or some
  other 100.64/10 (CGNAT/VPN) interface. If no Tailscale adapter
  address is found, enabling is refused with an explanation.
- The first connection needs your local approval in a dialog showing the
  source address. After that, a random session secret lives in memory
  only and is bound to that source.
- Approval/confirmation dialogs follow a calm Fluent design: shield
  icon, clear heading, the exact request in a rounded code box, an
  auto-deny countdown with progress bar, and two large equal buttons —
  **Deny** (red, left) and **Allow** (green, right). The docked,
  responsive layout keeps both buttons and the countdown fully inside
  the window at any display scaling (100–200%) and interface font size
  (8.5–14 pt); long commands/paths scroll in the detail box instead.
  Enter/Escape always deny.
- Confirmation rules (exemptions are split and honest about scope):
  - Reading (device info, log, screenshot, file list/read, process
    list) is covered by the session permission.
  - **Execution** (PowerShell / running a program) asks once per
    session when **Reduce confirmations** is on (Settings, on by
    default). Approving it grants the execution exemption: further
    commands that session run without asking — broad control until
    the session ends or you stop it. The dialog says so.
  - **Opening, launching, and writing a new file** have their own
    separate once-per-session exemption. Approving one of those
    **never** unlocks execution. Launching an interpreter
    (PowerShell, cmd, Python, Node...) or any program **with
    arguments** counts as execution, not launching; writing an
    executable/script/shortcut file or writing into Startup, Mem's
    own data, the WebView2 profile, or Windows system folders
    always asks; opening active web content (HTML/SVG...) always
    asks. Opening executable, script, or shortcut files is refused
    outright, including through a link/junction to one — links are
    resolved and the real target is shown in the dialog.
  - **Deleting, trashing, moving, overwriting an existing file, and
    closing/killing a process always ask separately, every time**,
    showing the exact path or process name and PID.
  - If Mem runs as administrator, every confirmation dialog warns
    that the action would run with administrator rights.
  - Pairing dialogs are rate-limited (cooldown after a denial, cap
    per 10 minutes) so nothing on the tailnet can flood you with
    approval prompts.
- Every action is written to a local audit log
  (`%LocalAppData%\Mem\audit-log.jsonl`, viewable in the **Log** panel
  with a text filter and an **Export log** button that includes the
  rotated log, oldest first) without secrets or file/script contents.
  Repetitive failure entries are aggregated with a suppressed count
  so a flood cannot rotate evidence away. If the audit log cannot
  be written, Mem warns visibly and **refuses dangerous actions**
  rather than running them unaudited; a dead connection listener
  stops the session instead of leaving a false "On". Unexpected
  errors are logged to `%LocalAppData%\Mem\crash-log.txt` with a
  plain-language message.
- The tray icon dot shows the state: gray = off, yellow = waiting for
  pairing, green = on.

## Tailscale (light integration)

The Control panel shows whether Tailscale is installed, its state, and
this PC's Tailscale address. If it is missing, one button installs it
from the official source (winget, or the official download page).
Start/Stop use the official `tailscale up` / `tailscale down` commands.
Tailscale stays a separate program that updates itself; nothing is
embedded in Mem.

## Restart as administrator

Available as a sidebar icon, in Settings, and in the tray menu only while Mem runs
with normal permissions. It stops any control session first, relaunches
the same exe elevated (UAC), and closes the old copy only after the new
one starts. Declining UAC leaves Mem running normally with control off.
Mem never runs as administrator by default.

## Run

1. Unzip `Mem-win-x64.zip`.
2. Run `Mem.exe`. It is a single self-contained file; the only requirement
   is the Microsoft Edge WebView2 Runtime (preinstalled on Windows 11).
3. Sign in to muse.ai once; the session is kept in
   `%LocalAppData%\Mem\WebView2`.

The app is unsigned, so Windows SmartScreen may warn on first run. Do not
disable your protection; verify the SHA-256 in `SHA256SUMS.txt` instead.

## Shortcuts

- `Ctrl+1` Chat, `Ctrl+2` Control, `Ctrl+3` Log, `Ctrl+,` Settings
  (work inside the page too).
- `F11` or `Ctrl+Shift+B` — hide / show the sidebar (works inside
  the page too). The sidebar can always be restored from the tray menu,
  and control can always be stopped from the tray menu while it is hidden.
- `Ctrl+Shift+M` — show / hide the window from anywhere. If another app
  owns this shortcut, Settings says so and the tray icon still works.
- `Ctrl +` / `Ctrl -` / `Ctrl 0` — page zoom (saved; reset returns to 110%).
- `Ctrl+Home` — back to the muse.ai home page (works inside the page too).
- `Alt+Left` / `Alt+Right` — back / forward (sidebar icons too; they
  disable honestly when there is no history that way).

Closing the window hides Mem to the system tray; use **Exit** in the tray
menu to quit. External links open in your default browser — including
links that would otherwise swallow the chat — while muse.ai popups and
sign-in shells (`about:blank`) open as real child windows sharing the
sign-in. App-protocol links (`steam:` and friends) ask first; `mailto:`
and `tel:` hand off directly; `javascript:`/`file:` links are blocked.
Page permissions are explicit: muse.ai may ask once for microphone,
camera, notifications, or clipboard-read; everything else is denied.
Settings shows the WebView2 Runtime version. Downloads
go to your chosen download folder (Downloads by default, original file
names kept) with a tray notification on success — click it to open the
folder — and on failure.

## What's new in 4.0.21

- Fixed red-X boxes on Control-panel buttons/radios: replaced
  interface fonts are no longer disposed while Mem runs (ambient
  references could still paint with them), and owner-drawn captions
  paint with a cached, never-disposed font plus clamped text
  rectangles, so DrawString cannot throw on a stale font.

## What's new in 4.0.20

- Fixed sidebar top clipping: layout always starts from the top,
  scroll offset is reset when content fits, brand row has more
  room, and layout is forced once the window is shown.

## What's new in 4.0.19

Long-list batch: deferred WebView2 start when minimized, accessibility
objects and live announcements, WCAG target-size audit, access keys,
source-generated JSON, lazy Settings/Log panels, power-efficiency suspend,
explicit password/autofill policy, certificate/basic-auth refusal, web
notifications to tray, HTML fullscreen, safe context menu, WebView2 process
monitoring, graded site-data clearing, one-button local diagnostics bundle,
hash-chained audit log with selective flush, crash correlation IDs, optional
minidump (off by default), local-only counters, settings schema migration
with downgrade guard, local-data inventory/retention, and string-resource
readiness. Tests/CI/docs: bridge integration and fuzz/property tests,
performance budget, Dependabot/CodeQL/SBOM workflows, architecture rules,
CHANGELOG/ARCHITECTURE/THIRD-PARTY-NOTICES and an Arabic README.

## What's new in 4.0.18

- Popup (child) windows show an identity strip with the real host,
  and share the main window's download, crash, new-window and
  app-protocol handling. Trust is narrowed to the exact muse.ai
  host (subdomains are external), and executable/script downloads
  ask for local confirmation first.
- WebView2 initialization is single-flight; confirmation dialogs
  queue FIFO one at a time and are denied when the control session
  ends; control/bidi characters in dialog text are escaped.
- Settings rows wrap on narrow windows, balloon identity survives
  replacement, Ctrl+Shift+M re-registers after a handle change, and
  --restarted-admin is honored only from an elevated copy.

## What's new in 4.0.17

- The second cursor is now hidden by default: pen clicks and
  semantic UI actions show only an expanding ripple at the click
  point, then it disappears. The arrow/glow appears only after an
  explicit `POST /cursor/show`; `/cursor/move` alone no longer
  reveals it.

## What's new in 4.0.16

- Second cursor, stage 2 (synthetic pen): during an authorized
  control session the assistant can tap at coordinates with a
  synthetic pen (`POST /cursor/click`) — your mouse never moves —
  and type or press allowlisted keys in the foreground window
  (`POST /cursor/type|key`: enter, escape, tab, backspace, delete,
  arrows, home/end, page up/down, ctrl+a/c/v/x/z/y/s/f). Clicks
  must land on a detected monitor and be occlusion-clear (the
  window at the point must be the foreground window), the overlay
  cursor shows intent with a ripple first, recent input from you
  makes the pen yield, and identity is re-verified before
  injection. Mem's own window and consent, credential, payment
  and 2FA windows are hard-blocked, so the pen can never approve
  its own confirmation dialog (which also defaults to Deny;
  Enter never approves). Actions are authenticated, rate-limited,
  and audited before they run (typed text is never logged, only
  its length). Honest limit: some apps ignore pen taps or treat
  them differently from mouse clicks, and elevated windows refuse
  injected input; failures are reported, not retried blindly.

## What's new in 4.0.15

- Second cursor, stage 1 (semantic execution): during an authorized
  control session the assistant can list the foreground window's
  actionable UI Automation elements (`POST /ui/elements`, ids bound
  to one capture) and invoke, set a value, or select them
  (`POST /ui/invoke|set-value|select`) through UIA patterns — no raw
  click, no typing into the focused window, no focus stealing, and
  your mouse never moves. The overlay cursor moves to the element
  with a ripple before each action. One policy gate hard-blocks
  password fields, consent/payment/2FA controls, and Mem's own
  window; destructive or committing labels (delete, remove,
  uninstall, format, send...) need a local confirmation every time,
  Enter never approves. Actions are authenticated, rate-limited,
  audited before they run (typed text is never logged), re-verified
  at execution time, and element references die with their capture
  and with the session.
- Automatic monitor detection: `GET /screen/monitors` lists the
  detected displays (screen 1 = primary, screen 2 = next; bounds,
  work area, DPI/scale), detected fresh on every request.
  Screenshots and element captures report which monitor each thing
  is on, cursor moves must land on a detected monitor (dead zones
  between displays are refused), and a monitor added or removed
  mid-session invalidates element captures and parks the cursor.

## What's new in 4.0.14

- Fixed the second-cursor glow showing a straight gray border
  (seen on fadhel's PC, 24 Dec 2026): the glow circle was clipped
  by the overlay bitmap edges. The bitmap is larger with the arrow
  tip inset further, so glow and ripple fade to fully transparent
  before every edge. A regression test guards the geometry.

## What's new in 4.0.13

- Fixed the second-cursor overlay showing a solid magenta square
  (seen on fadhel's PC, 24 Dec 2026): it now renders with
  UpdateLayeredWindow per-pixel alpha instead of a TransparencyKey,
  so the glow and ripple blend correctly with no background square.

## What's new in 4.0.12

- Second cursor, stage 0 (signal only): during an authorized control
  session the assistant can show, move, hide, and ripple a
  presentational overlay cursor (white with a blue-to-violet glow).
  It only points — it cannot click, type, or move your mouse — and it
  disappears the moment the session stops, locks, or expires.
  Endpoints: `POST /cursor/show|hide|move|ripple` (authenticated,
  rate-limited, audited; coordinates must be inside the desktop).
- Fixed PowerShell execution: the temporary script file is now
  written and closed before PowerShell starts. Holding it open with
  DeleteOnClose made every `/exec/powershell` call fail with
  "being used by another process" (found live on 24 Dec 2026).

## What's new in 4.0.11

Security-first release. Launching an interpreter or any program with
arguments is now classified as execution (it could previously ride
the narrower launch exemption); writing executable/script/shortcut
files or into Startup/Mem-data/WebView2/system folders always asks,
with file type and a short SHA-256 in the dialog; paths reject
trailing dots/spaces, reserved device names, and a wider executable
extension list, and link/junction targets are resolved, shown, and
refused when they leave the machine; browser-origin requests
(Origin/Referer) and wrong Host headers are rejected, `/health`
reveals only "ok", and sessions stop on Windows lock, sleep, and
30 minutes without authorized activity; screenshot/file/process/
info/log reads are rate-limited per action and audited before any
data is returned; PowerShell and Tailscale run only from absolute
trusted paths (no PATH lookup), the PowerShell script file lives in
Mem's data folder held open delete-on-close, and duplicated or
malformed HTTP headers reject the request. Enter still never
approves; the UI is unchanged.

## What's new in 4.0.10

.NET 10 LTS (the .NET 8 line is out of support) and WebView2 SDK
1.0.4402.50; a single tested URL classifier fixes `about:blank` sign-in
popups and `fakemuse.ai`-style lookalikes; back/forward buttons and
Alt+Left/Right; explicit page-permission policy; dark WebView2 profile;
session-end and extend feedback notifications with correct balloon
identity; renderer-crash auto-reload once, unresponsive waits, browser
death rebuilds; low-memory mode after a minute in the tray; the window
stays on a connected screen; the global hotkey no longer repeats and
brings Mem forward before hiding it; start-with-Windows self-heals its
path; confirmation dialogs wrap long text and offer Copy detail, queue
position, and Stop control. Security model and bridge protocol are
unchanged; Enter still never approves.

## Build from source

Requires the .NET 10 SDK (LTS):

```
dotnet publish Mem/Mem.csproj -c Release -r win-x64
```

The project publishes a single self-contained exe with native libraries
embedded (`PublishSingleFile` + `IncludeNativeLibrariesForSelfExtract`),
which is required for WebView2Loader.dll to be found at runtime.
Warnings are errors (`TreatWarningsAsErrors`) and package versions are
pinned by `packages.lock.json`.

Pure-logic unit tests (path validation, split exemptions, session
timing, request parsing, rate limits, settings normalization, Allow
contrast, URL classification, permission policy, process-failure
recovery, window placement) live in `Mem.Tests` and run anywhere, no extra packages:

```
dotnet run --project Mem.Tests -c Release
```

Source is published on GitHub with CI; there is no code signing and
no executable Release — updates stay manual from a hash-verified package.
