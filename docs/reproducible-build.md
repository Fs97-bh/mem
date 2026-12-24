# Reproducible build (item 56) + PDB fingerprint (item 50)

## What is pinned today

- SDK: `global.json` → 10.0.405, `latestFeature` roll-forward.
  (Roll-forward means two machines may use different 10.0.4xx
  feature bands; for a bit-for-bit comparison, install the exact
  SDK and set roll-forward aside locally.)
- Packages: `packages.lock.json` in both projects, restored with
  the lock file; exactly one package dependency (WebView2).
- CI publish adds `-p:ContinuousIntegrationBuild=true`
  (deterministic source paths) and `-p:Deterministic=true`.
- Warnings are errors in both projects, so a "successful" build
  with new warnings cannot slip through as a different artifact.

## Verify two builds match

```text
dotnet publish Mem/Mem.csproj -c Release -r win-x64 ^
  -p:ContinuousIntegrationBuild=true -p:Deterministic=true -o out-a
dotnet publish Mem/Mem.csproj -c Release -r win-x64 ^
  -p:ContinuousIntegrationBuild=true -p:Deterministic=true -o out-b
certutil -hashfile out-a\Mem.exe SHA256
certutil -hashfile out-b\Mem.exe SHA256
certutil -hashfile out-a\Mem.pdb SHA256
certutil -hashfile out-b\Mem.pdb SHA256
```

Honest limit: the single-file bundle embeds native libraries and
may carry bundle-level metadata; if `Mem.exe` hashes differ while
`Mem.pdb` and the managed assembly match, record that finding
here with both hashes instead of claiming reproducibility that
was not observed. This comparison has not been run yet — it needs
two clean Windows publishes (CI artifact vs local is the natural
pair) and the result belongs in this file with dates and hashes.

## PDB archive (item 50)

Every CI build uploads `Mem.exe` + `Mem.pdb` + `SHA256SUMS.txt`
(fingerprints of both) as the `mem-ci-<commit>` artifact, kept
90 days. For a package handed to the owner, keep the matching
`Mem.pdb` + `SHA256SUMS.txt` next to the zip permanently: a crash
dump is only symbolisable with the exact PDB whose fingerprint
matches the shipped exe. Never ship the PDB inside the user zip
unless the owner asks — it is a debugging artifact, not a feature.
