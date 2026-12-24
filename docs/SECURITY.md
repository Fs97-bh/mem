# Security Policy

Mem is a personal app whose control bridge can execute commands
on the owner's PC during a session he enables locally. Security
reports are taken seriously and handled privately.

## Reporting

Use GitHub **private vulnerability reporting** on this repository
(Security tab → Report a vulnerability). Do not open a public
issue for a bridge/auth/confirmation bypass, and do not include
real session secrets, tokens, cookies, or personal data in a
report — synthetic examples only.

## Supported versions

Only the latest version the owner runs is supported. There is no
auto-updater and no executable Release; fixes ship as a new
manually-installed, hash-verified package (see
`docs/release-rollback.md`).

## Security model in one paragraph

Control is off by default (no port, no stored secret). Enabling
is local-only, time-boxed (15/30/60 min, extend capped at 60
remaining), bound to the PC's Tailscale address only, paired with
local approval, with a memory-only session secret bound to the
paired source. Confirmation exemptions are split (open/launch/
write approval never unlocks execution), destructive actions
always ask, Enter/Escape always deny, and every action is
audited locally before it runs — if the audit log cannot be
written, dangerous actions are refused. The full threat model is
`docs/threat-model.md`.

## Supply chain

One package dependency (Microsoft.Web.WebView2), lock files
committed, Dependabot without auto-merge, CodeQL + Dependency
Review in CI, least-privilege workflow permissions, SBOM +
provenance attestation for CI artifacts. See
`THIRD-PARTY-NOTICES.md` and `docs/branch-protection.md` for the
repository settings that complete this (secret scanning with push
protection, branch protection).
