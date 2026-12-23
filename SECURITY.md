# Security policy

Mem includes a control bridge that can execute commands on the owner's PC
during a locally approved session, so security reports are taken seriously.

## Reporting a vulnerability

Please report privately — do not open a public issue for a vulnerability.

- Use GitHub's **private vulnerability reporting** for this repository
  (Security tab → "Report a vulnerability") if it is enabled.
- Include: affected version, what an attacker needs (network position,
  pairing state, user interaction), steps to reproduce, and impact.
- Please do not include real session secrets, tokens, or personal data in
  a report; redact them.

You can expect an acknowledgement when the report is read. This is a
personal project maintained in spare time, so fix timelines are best
effort; critical bridge issues (unauthenticated access, confirmation
bypass, binding outside Tailscale) are the highest priority.

## Scope

In scope: the control bridge (pairing, authentication, confirmations,
path validation, audit log), settings import, and anything that lets a
remote party act without the local user's explicit approval.

Out of scope: muse.ai itself (report to Meta), Tailscale itself
(report to Tailscale), and the documented fact that approving the
execution exemption grants broad control for the rest of that session.
