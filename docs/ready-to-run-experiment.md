# ReadyToRun vs compression experiment (item 24)

Status: **designed, not run.** The current publish is
`PublishSingleFile` + `IncludeNativeLibrariesForSelfExtract` +
`EnableCompressionInSingleFile=true`, no ReadyToRun. Changing
either knob changes startup time, file size, and first-run
extraction behaviour on the owner's PC, so the experiment runs
there (or on a clean Windows VM), one variable at a time, and the
owner's screenshot/judgement closes it. No result is claimed here.

## Variants (same commit, same SDK, Release, win-x64)

| Variant | Flags beyond current csproj |
|---|---|
| A (current) | — (compression on, no R2R) |
| B | `-p:PublishReadyToRun=true` (compression on) |
| C | `-p:EnableCompressionInSingleFile=false` (no R2R) |
| D | `-p:PublishReadyToRun=true -p:EnableCompressionInSingleFile=false` |

```text
dotnet publish Mem/Mem.csproj -c Release -r win-x64 -o variant-a
dotnet publish Mem/Mem.csproj -c Release -r win-x64 -p:PublishReadyToRun=true -o variant-b
dotnet publish Mem/Mem.csproj -c Release -r win-x64 -p:EnableCompressionInSingleFile=false -o variant-c
dotnet publish Mem/Mem.csproj -c Release -r win-x64 -p:PublishReadyToRun=true -p:EnableCompressionInSingleFile=false -o variant-d
```

Note: R2R with single-file self-contained requires the publish to
crossgen for win-x64; run it on Windows (or with the win-x64
crossgen2 pack available). If publish fails offline for missing
packs, that is the finding — record it, do not work around it by
changing the project.

## Measure per variant (3 runs each, median, same machine)

- `Mem.exe` size.
- Cold start to first paint (first run after reboot / cleared
  extraction cache) and warm start.
- Tray-idle working set + private bytes after 1 minute.
- First bridge enable → listening (sanity: no variant may change
  security behaviour; control stays off by default in all).

## Decision rule

Adopt a variant only if it wins on cold start or size by a margin
the owner can feel (>~15% cold start) without a memory
regression, and record the numbers + decision here and in
`CHANGELOG.md`. Otherwise keep A: the current shape is tested on
the owner's machine, and novelty is not a benefit.
