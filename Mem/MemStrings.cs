namespace Mem;

/// <summary>
/// Item 65 — translation readiness without changing the UI language:
/// user-facing strings for new surfaces live here under stable keys, so
/// a future localization pass replaces values in one place instead of
/// hunting literals. The interface stays English LTR (owner's closed
/// decision); nothing here switches language at runtime. Older literals
/// migrate opportunistically when their surface is touched — a flag-day
/// rewrite of every string would risk the consent dialogs for no gain.
/// </summary>
internal static class MemStrings
{
    public const string SettingsDeferWebView =
        "Delay browser start until the window is first shown " +
        "(when Mem starts minimized)";
    public const string SettingsPasswordAutosave =
        "Let the browser save passwords for sign-in";
    public const string SettingsGeneralAutofill =
        "Let the browser autofill forms (names, addresses)";
    public const string SettingsNotifications =
        "Show website notifications in the tray";
    public const string SettingsEnhancedSecurity =
        "Enhanced security mode for the browser " +
        "(strict tracking prevention; applies on next browser start)";
    public const string SettingsMinidump =
        "Save a crash minidump on unexpected errors " +
        "(may contain memory contents — off by default)";
    public const string SettingsDiagnostics = "Create diagnostics bundle";
    public const string SettingsClearSiteData = "Clear site data…";
    public const string SettingsSignOut = "Sign out of muse.ai…";
    public const string SettingsResetBrowser = "Reset browser profile…";
    public const string DiagnosticsCreated =
        "Diagnostics bundle created (no secrets, no page content).";
    public const string ControlOff = "Control is off";
    public const string ControlWaiting = "Waiting for pairing";
    public const string ControlOn = "Control is on";
}
