# Mem 4.0.14

[![CI](https://github.com/Fs97-bh/mem/actions/workflows/ci.yml/badge.svg)](https://github.com/Fs97-bh/mem/actions/workflows/ci.yml)

Mem is a personal, unofficial Windows app: a dark Fluent-style shell that
embeds [muse.ai](https://muse.ai) with WebView2, plus an optional
**temporary, locally approved control bridge** so an assistant on your own
private network can help operate the PC — only while you have explicitly
turned control on.

> **Unofficial project.** Mem is a personal project. It is not made by,
> endorsed by, or affiliated with Meta. "Muse" is Meta's product; this
> repository is just a window onto its website plus a control bridge.

## What it does

- Embeds muse.ai in a WebView2 window; sign-in persists between runs.
- Dark UI, PerMonitorV2 DPI awareness, compact layout for narrow windows,
  keyboard navigation, and Windows High Contrast support.
- Single instance, tray icon, optional start-with-Windows (off by default,
  starts minimized with control off), settings export/import with a change
  summary, and a searchable audit log.
- A second, point-only assistant cursor overlay (white arrow with a
  blue-to-violet glow and click ripple) that can indicate things on
  screen during an approved session; it cannot click, type, or move
  your mouse.
- Light Tailscale integration: shows status/address, can install from the
  official source and start/stop Tailscale. Tailscale itself stays a
  separate app that updates itself.

## Control bridge — security model, honestly

The bridge is the powerful part, so its limits are stated plainly:

- **Off by default.** No listening port and no stored secret when the app
  starts. You enable control locally for 15, 30, or 60 minutes; it stops
  automatically, and Stop kills running work immediately.
- **Private network only.** The bridge binds only to your Tailscale
  interface address. Without Tailscale it refuses to start; it never falls
  back to LAN or carrier-grade NAT addresses.
- **Pairing needs local approval.** The first connection shows a dialog on
  this PC. Approval creates a random session secret kept only in memory,
  bound to the connecting source address. Enter never approves; the
  dialog times out as a denial, and pairing dialogs are rate-limited.
- **Confirmations.** Commands are shown exactly as they will run.
  Destructive actions (delete, kill, move, overwrite) always confirm
  separately.
- **The honest limit:** if you approve the "reduce confirmations"
  exemption for *execution*, that means broad control for the rest of the
  session — one approved script can do anything your account can. The
  exemption for opening files / launching apps / writing new files is
  separate and never enables execution. Read-only access after pairing
  (screenshot, file read, process list) does not prompt.
- **Audit log.** Actions are recorded locally without secrets or script
  contents. If the audit log cannot be written, dangerous actions are
  refused rather than executed unrecorded.
- Network paths (UNC, any slash direction), device paths, and alternate
  data streams are rejected. Executable files cannot be opened through the
  file-open endpoint.

Do not enable control on a machine or network you do not fully trust, and
do not approve a pairing or command you did not initiate.

## Requirements

- Windows 10/11 x64
- [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)
  (present on most current Windows installs)
- [Tailscale](https://tailscale.com/download/windows), only if you use the
  control bridge
- .NET 10 SDK, only to build from source

## Build and test

```powershell
dotnet build Mem/Mem.csproj -c Release
dotnet run --project Mem.Tests -c Release
dotnet publish Mem/Mem.csproj -c Release -r win-x64
```

Publish produces a single self-contained `Mem.exe` (native libraries
embedded). The test project is a plain console runner with no extra
packages; exit code 0 means all tests passed.

## Releases, signing, updates

- **Binaries are not code-signed.** Windows SmartScreen will warn on first
  run. Build from source if that matters to you, and verify any release
  checksum published alongside a download.
- **No auto-update.** There is no update check and no silent install.
  Updating means downloading or building a new version yourself.

## License

MIT — see [LICENSE](LICENSE). Security reports: see
[SECURITY.md](SECURITY.md).
