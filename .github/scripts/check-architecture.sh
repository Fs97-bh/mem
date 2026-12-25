#!/usr/bin/env bash
# Item 22: architectural forbidden-dependency rules, enforced in CI.
# Each rule names the boundary it protects. A failure here means a
# change crossed a boundary the security model relies on; fix the
# change, or amend the rule + ARCHITECTURE.md in the same PR with
# the owner's review. Rules are grep-based on purpose: zero extra
# packages, runs anywhere, and the boundaries are file-level.
set -u
fail=0

rule() { # rule <description> <grep-args...>
    local desc="$1"; shift
    if grep -rnE "$@" >/tmp/arch-hits.txt 2>/dev/null; then
        echo "FAIL: $desc"
        cat /tmp/arch-hits.txt
        fail=1
    else
        echo "PASS: $desc"
    fi
}

# 1. Pure logic stays pure: CoreLogic/AppSettings are linked into
#    Mem.Tests and must never gain WinForms/WebView2/UIA/socket
#    dependencies (that would break headless testing and blur the
#    policy/UI boundary). Comments may mention the words; using
#    directives and type references may not appear.
rule "CoreLogic.cs/AppSettings.cs have no UI/WebView2/socket deps" \
    'using (System\.Windows|Microsoft\.Web\.WebView2|System\.Net\.Sockets)|System\.Windows\.Forms\.|TcpListener|WebView2\(' \
    Mem/CoreLogic.cs Mem/AppSettings.cs

# 2. Only ControlBridge opens a listening socket. A second listener
#    anywhere else would bypass pairing/origin/host guards.
rule "TcpListener only in ControlBridge.cs" \
    'TcpListener' \
    Mem/AppSettings.cs Mem/AuditLog.cs Mem/ConfirmDialog.cs \
    Mem/CoreLogic.cs Mem/CrashLog.cs Mem/CursorOverlay.cs \
    Mem/DarkControls.cs Mem/IconFactory.cs Mem/MainForm.cs \
    Mem/NavButton.cs Mem/PenInput.cs Mem/Program.cs \
    Mem/SemanticUi.cs Mem/TailscaleHelper.cs Mem/Theme.cs

# 3. The bridge port is defined once (ControlBridge.Port). A second
#    literal 8765 elsewhere is how UI text and listener drift apart.
rule "port literal 8765 only in ControlBridge.cs/Program.cs comment" \
    '8765' \
    Mem/AppSettings.cs Mem/AuditLog.cs Mem/ConfirmDialog.cs \
    Mem/CoreLogic.cs Mem/CrashLog.cs Mem/CursorOverlay.cs \
    Mem/DarkControls.cs Mem/IconFactory.cs Mem/MainForm.cs \
    Mem/NavButton.cs Mem/PenInput.cs Mem/SemanticUi.cs \
    Mem/TailscaleHelper.cs Mem/Theme.cs

# 4. Mem.Tests stays zero-package: no PackageReference may creep in
#    (Coverlet/Stryker/BenchmarkDotNet are opt-in tools, see
#    docs/mutation-coverage-benchmark.md).
rule "Mem.Tests has no PackageReference" \
    'PackageReference' Mem.Tests/Mem.Tests.csproj

# 5. The app has exactly one package dependency (WebView2). Any new
#    PackageReference in Mem.csproj needs an explicit owner decision
#    + THIRD-PARTY-NOTICES update; this rule makes it visible.
count=$(grep -c 'PackageReference' Mem/Mem.csproj || true)
if [ "$count" -ne 1 ]; then
    echo "FAIL: Mem.csproj must have exactly 1 PackageReference (found $count)"
    grep -n 'PackageReference' Mem/Mem.csproj || true
    fail=1
else
    echo "PASS: Mem.csproj has exactly one PackageReference (WebView2)"
fi

# 6. Enter never approves: no dialog may set AcceptButton (which is
#    what makes Enter activate a button in WinForms).
rule "no AcceptButton anywhere (Enter never approves)" \
    'AcceptButton\s*=' Mem/ --include='*.cs' --exclude-dir=obj --exclude-dir=bin

# 7. No telemetry/phone-home endpoints in source: the only https
#    hosts allowed are muse.ai and the official Tailscale
#    download page. Anything else is a finding to explain.
if grep -rhoE 'https://[A-Za-z0-9.-]+' Mem/ --include='*.cs' --exclude-dir=obj --exclude-dir=bin \
     | sort -u | grep -vE '^https://(muse\.ai|tailscale\.com)$' \
     >/tmp/arch-hosts.txt && [ -s /tmp/arch-hosts.txt ]; then
    echo "FAIL: unexpected https host(s) in Mem source:"
    cat /tmp/arch-hosts.txt
    fail=1
else
    echo "PASS: only muse.ai / tailscale.com https hosts in source"
fi

exit $fail
