# Branch rules, CODEOWNERS, repo security settings (items 52–54)

Files in the repo: `.github/CODEOWNERS` (everything owned by
@Fs97-bh), read-only default `permissions:` in every workflow,
Dependabot without auto-merge, CodeQL + Dependency Review
workflows.

What **cannot** be set from a file and must be clicked once in
GitHub repository settings (owner only). Until this checklist is
done, items 52/54 are partial — this file is the exact list:

## Settings → Branches → branch protection rule for `main`

- [ ] Require a pull request before merging (no direct pushes).
- [ ] Require approvals: 1; require review from Code Owners.
- [ ] Dismiss stale approvals when new commits are pushed.
- [ ] Require status checks to pass: `Architecture rules`,
      `Pure-logic tests`, `Windows build…`, `CodeQL (C#)`,
      `Dependency Review`.
- [ ] Require branches to be up to date before merging.
- [ ] Require conversation resolution before merging.
- [ ] Block force pushes; block deletions.
- [ ] Do not allow bypassing the above (including administrators),
      unless the owner consciously keeps an emergency path.

## Settings → Code security and analysis

- [ ] Dependabot alerts: on. Dependabot security updates: on
      (version updates already configured in
      `.github/dependabot.yml`; never auto-merge).
- [ ] Secret scanning: on, with push protection. (Item 52 — this
      is a setting, there is no workflow file for it.)
- [ ] Code scanning: CodeQL workflow already in repo; confirm
      results appear under Security → Code scanning.
- [ ] Private vulnerability reporting: on (see `docs/SECURITY.md`).

## Item 53 follow-up: pin actions to SHAs

Workflows currently reference actions by major-version tag
(`actions/checkout@v4`, …) because they were authored offline and
an unverified SHA pasted from memory would be a supply-chain bug,
not a fix. To finish item 53 with verified values:

1. Let Dependabot's `github-actions` ecosystem open its first PRs,
   or open each action's release page on GitHub.
2. Replace each `uses: owner/action@vN` with
   `uses: owner/action@<full-commit-sha> # vN`.
3. Dependabot keeps SHA pins updated after that.

## Settings → Actions → General

- [ ] Workflow permissions: "Read repository contents" default
      (workflows already declare least privilege; the provenance
      job adds only `id-token`/`attestations` write).
- [ ] Allow GitHub Actions to create/approve PRs: off (Dependabot
      does not need it; no auto-merge by design).
