# Threat model (item 62)

Scope: Mem on the owner's Windows PC, the muse.ai page inside
WebView2, and the control bridge during an owner-enabled session.
Out of scope: a compromised Windows account/admin, physical
access, and the security of muse.ai/Tailscale themselves.

## Assets

- Command execution on the PC (PowerShell, program launch).
- Files (read/write/delete), screenshots, UI actions, typed text.
- The muse.ai sign-in (WebView2 profile cookies).
- The audit log's integrity as evidence.
- The owner's attention (dialog flooding) and trust (a dialog
  that misrepresents what will run).

## Attackers and paths

| # | Attacker / path | Defence in place |
|---|---|---|
| T1 | Random device on the tailnet | Listener only on the Tailscale address; pairing needs local approval; pairing prompts rate-limited (cooldown + cap/10 min); session secret memory-only, source-bound |
| T2 | Malicious web page in the owner's browser (CSRF / DNS rebinding) | Origin/Referer requests rejected; Host must name exactly the bound address:port; strict HTTP head (duplicate/malformed headers reject) |
| T3 | Malicious/compromised page inside Mem (non-muse.ai, subdomain, popup) | Exact-host trust (`muse.ai` only); WebView2 message source checked; permission policy (mic/camera/notifications/clipboard-read may ask, all else denied); external links to default browser; `javascript:`/`file:` blocked |
| T4 | Social engineering via dialog text (bidi/control chars, lookalike paths, link/junction targets) | Dialog text escaped; real target resolved and shown; file type + short SHA-256 for script writes; Deny-focused, Enter/Escape deny, auto-deny countdown |
| T5 | Exemption creep (innocent approval unlocking execution) | Split exemptions; interpreters/args = execution; executable/script/Startup/Mem-data/system writes always ask; delete/overwrite/kill always ask |
| T6 | Path tricks (UNC/SMB leak, device paths, ADS, trailing dots, reserved names, executable extensions) | `PathValidation` rejects all separator mixtures; property/fuzz tested |
| T7 | Session outliving intent (forgotten session, lock, sleep, idle) | 15/30/60 min cap, extend ≤60 remaining, stop on lock/sleep/30 min idle, Stop-now kills running commands, expiry warning |
| T8 | Evidence destruction (audit flooding/rotation, unwritable log) | Failure aggregation with suppressed counts; dangerous actions refuse when audit is unwritable; rotated log included in export |
| T9 | Cursor/pen/UI abuse (approving own dialog, password/payment fields) | Hard blocks: own process, consent/credential/payment/2FA; element ids bound to one capture; occlusion + yield + re-verify before injection; typed text never logged |
| T10 | Supply chain (package/action compromise) | One pinned package + lock files; Dependabot no auto-merge; CodeQL/Dependency Review; least-privilege CI; SBOM/provenance; SHA-pinning follow-up documented |
| T11 | Settings/import tampering | `Normalize()` clamps/validates everything; import shows a change summary first; backup settings file; no secrets in settings |

## Residual risks (accepted, named)

- During an approved execution exemption, the paired client has
  broad control until the session ends — the dialog says so, and
  Stop-now is always available. This is the product's purpose,
  bounded by time and pairing, not a bug.
- The exe is unsigned (SmartScreen warning); mitigation is
  SHA-256 verification, not disabling protection.
- Some apps ignore synthetic pen taps; elevated windows refuse
  injected input. Failures are reported, not retried blindly.
- CI artifacts are attested but publication stays source-only;
  a hash-verified manual package is the trust anchor.

## Review cadence

Revisit on any bridge endpoint addition, confirmation-rule
change, or WebView2 permission-surface change; the architecture
rules in CI (one listener, pure policy, Enter-never-approves)
guard the boundaries between reviews.
