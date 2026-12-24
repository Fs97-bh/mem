using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Mem;

/// <summary>
/// Stage-1 semantic cursor execution: Windows UI Automation patterns
/// (Invoke / Value / SelectionItem) on elements of the foreground
/// window, bound to one capture. No raw click, no typing into the
/// focused window, no SetFocus (the UIA equivalent of
/// AutoSetFocus=false: patterns act without stealing focus), and the
/// owner's mouse is never moved. Every action passes UiPolicy in
/// CoreLogic before it reaches this class, and is re-verified here
/// (same foreground window, element still enabled, identity and
/// bounds unchanged) immediately before the pattern runs.
/// </summary>
internal sealed class SemanticUi
{
    public const int MaxElements = 300;
    public static readonly TimeSpan CaptureTtl = TimeSpan.FromMinutes(2);

    internal sealed record ElementInfo(
        string Id, string Name, string AutomationId, string ControlType,
        RectI Bounds, bool Enabled, bool IsPassword,
        IReadOnlyList<string> Patterns, UiDecision InvokeDecision);

    internal sealed record CaptureInfo(
        int CaptureId, string WindowTitle, string ProcessName,
        IReadOnlyList<ElementInfo> Elements);

    private sealed class BoundElement
    {
        public required AutomationElement Element;
        public required ElementInfo Info;
    }

    private readonly object _gate = new();
    private int _captureSeq;
    private int _currentCapture;
    private DateTimeOffset _capturedAt = DateTimeOffset.MinValue;
    private IntPtr _windowHandle;
    private string _windowTitle = "";
    private List<BoundElement> _elements = new();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(
        IntPtr hWnd, out uint processId);

    /// <summary>Element references die with their capture and with
    /// the session: called on session start/stop.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _elements = new List<BoundElement>();
            _currentCapture = 0;
            _windowHandle = IntPtr.Zero;
            _windowTitle = "";
            _capturedAt = DateTimeOffset.MinValue;
        }
    }

    /// <summary>Capture the foreground window's actionable elements.
    /// Returns null with an error when there is no foreground window
    /// or it is Mem itself (hard block: the assistant must never
    /// drive Mem's own confirmation dialogs).</summary>
    public CaptureInfo? Capture(out string error)
    {
        error = "";
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            error = "No foreground window.";
            return null;
        }
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId)
        {
            error = "Mem's own window is blocked for semantic control.";
            return null;
        }
        string processName = "";
        try
        {
            using var process = Process.GetProcessById((int)pid);
            processName = process.ProcessName;
        }
        catch { /* name is informational only */ }
        if (processName.Equals("consent", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("CredentialUIBroker",
                StringComparison.OrdinalIgnoreCase))
        {
            error = "Consent/credential windows are blocked.";
            return null;
        }

        AutomationElement root;
        try { root = AutomationElement.FromHandle(hwnd); }
        catch
        {
            error = "Foreground window does not expose UI Automation.";
            return null;
        }
        string title = Safe(() => root.Current.Name) ?? "";

        // Control view, visible only. Cache the properties we read so
        // a 300-element walk does not become 3000 cross-process calls.
        var cache = new CacheRequest
        {
            TreeScope = TreeScope.Element | TreeScope.Descendants,
            TreeFilter = Automation.ControlViewCondition
        };
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.IsPasswordProperty);
        cache.Add(InvokePattern.Pattern);
        cache.Add(ValuePattern.Pattern);
        cache.Add(SelectionItemPattern.Pattern);
        cache.Add(TogglePattern.Pattern);

        AutomationElementCollection found;
        using (cache.Activate())
        {
            found = root.FindAll(TreeScope.Descendants,
                Automation.ControlViewCondition);
        }

        int captureId;
        lock (_gate) captureId = ++_captureSeq;
        var bound = new List<BoundElement>();
        var infos = new List<ElementInfo>();
        foreach (AutomationElement element in found)
        {
            if (bound.Count >= MaxElements) break;
            try
            {
                var current = element.Cached;
                if (current.IsOffscreen) continue;
                var rect = current.BoundingRectangle;
                if (rect.Width <= 0 || rect.Height <= 0 ||
                    double.IsInfinity(rect.X) || double.IsInfinity(rect.Y))
                    continue;
                var patterns = new List<string>();
                if (element.TryGetCachedPattern(InvokePattern.Pattern, out _))
                    patterns.Add("invoke");
                if (element.TryGetCachedPattern(ValuePattern.Pattern, out _))
                    patterns.Add("value");
                if (element.TryGetCachedPattern(
                        SelectionItemPattern.Pattern, out _))
                    patterns.Add("select");
                if (element.TryGetCachedPattern(TogglePattern.Pattern, out _))
                    patterns.Add("toggle");
                string name = current.Name ?? "";
                string automationId = current.AutomationId ?? "";
                if (patterns.Count == 0 &&
                    name.Length == 0 && automationId.Length == 0)
                    continue;
                bool isPassword = current.IsPassword;
                var info = new ElementInfo(
                    Id: $"c{captureId}-e{bound.Count}",
                    Name: Truncate(name, 200),
                    AutomationId: Truncate(automationId, 200),
                    ControlType: current.ControlType?.ProgrammaticName
                        .Replace("ControlType.", "") ?? "",
                    Bounds: new RectI((int)rect.X, (int)rect.Y,
                        (int)rect.Width, (int)rect.Height),
                    Enabled: current.IsEnabled,
                    IsPassword: isPassword,
                    Patterns: patterns,
                    InvokeDecision: UiPolicy.Classify(
                        name, automationId, title, isPassword,
                        isOwnProcess: false, UiAction.Invoke));
                bound.Add(new BoundElement { Element = element, Info = info });
                infos.Add(info);
            }
            catch
            {
                // Element died mid-walk; skip it, never guess.
            }
        }

        lock (_gate)
        {
            _currentCapture = captureId;
            _capturedAt = DateTimeOffset.Now;
            _windowHandle = hwnd;
            _windowTitle = title;
            _elements = bound;
        }
        return new CaptureInfo(captureId, Truncate(title, 200),
            processName, infos);
    }

    /// <summary>Resolve an element id against the current capture.
    /// Stale capture, expired capture, or a foreground-window change
    /// since capture all refuse: re-capture, never replay.</summary>
    public ElementInfo? Resolve(string? elementId, out string error)
    {
        error = "";
        lock (_gate)
        {
            if (_currentCapture == 0 ||
                DateTimeOffset.Now - _capturedAt > CaptureTtl)
            {
                error = "Capture expired. Capture elements again.";
                return null;
            }
            if (!UiPolicy.TryParseElementId(elementId, _currentCapture,
                    out int index) || index >= _elements.Count)
            {
                error = "Unknown or stale element id. Capture again.";
                return null;
            }
            if (GetForegroundWindow() != _windowHandle)
            {
                error = "Foreground window changed since capture. " +
                        "Capture again.";
                return null;
            }
            return _elements[index].Info;
        }
    }

    /// <summary>Run one pattern after re-verifying identity, bounds
    /// and enabled state at execution time. The caller has already
    /// passed UiPolicy and any local confirmation, moved the overlay
    /// cursor to the element, and written the audit entry.</summary>
    public bool Execute(string elementId, UiAction action, string? text,
        out string error)
    {
        error = "";
        BoundElement bound;
        lock (_gate)
        {
            if (!UiPolicy.TryParseElementId(elementId, _currentCapture,
                    out int index) || index >= _elements.Count)
            {
                error = "Unknown or stale element id. Capture again.";
                return false;
            }
            bound = _elements[index];
        }
        if (GetForegroundWindow() != _windowHandle)
        {
            error = "Foreground window changed since capture.";
            return false;
        }
        try
        {
            var current = bound.Element.Current;
            if (!current.IsEnabled)
            {
                error = "Element is disabled.";
                return false;
            }
            if (current.IsOffscreen)
            {
                error = "Element is off-screen.";
                return false;
            }
            if (current.IsPassword)
            {
                error = "Password fields are blocked.";
                return false;
            }
            if (!string.Equals(current.Name ?? "", bound.Info.Name,
                    StringComparison.Ordinal) &&
                bound.Info.Name.Length < 200)
            {
                error = "Element changed since capture. Capture again.";
                return false;
            }
            var rect = current.BoundingRectangle;
            if (Math.Abs(rect.X - bound.Info.Bounds.X) > 4 ||
                Math.Abs(rect.Y - bound.Info.Bounds.Y) > 4 ||
                Math.Abs(rect.Width - bound.Info.Bounds.Width) > 4 ||
                Math.Abs(rect.Height - bound.Info.Bounds.Height) > 4)
            {
                error = "Element moved since capture. Capture again.";
                return false;
            }

            // Patterns act without SetFocus: focus stays wherever
            // fadhel left it (AutoSetFocus=false equivalent).
            switch (action)
            {
                case UiAction.Invoke:
                    if (bound.Element.TryGetCurrentPattern(
                            InvokePattern.Pattern, out object invokeObj))
                    {
                        ((InvokePattern)invokeObj).Invoke();
                        return true;
                    }
                    if (bound.Element.TryGetCurrentPattern(
                            TogglePattern.Pattern, out object toggleObj))
                    {
                        ((TogglePattern)toggleObj).Toggle();
                        return true;
                    }
                    error = "Element does not support invoke.";
                    return false;
                case UiAction.SetValue:
                    if (bound.Element.TryGetCurrentPattern(
                            ValuePattern.Pattern, out object valueObj))
                    {
                        var value = (ValuePattern)valueObj;
                        if (value.Current.IsReadOnly)
                        {
                            error = "Element value is read-only.";
                            return false;
                        }
                        value.SetValue(text ?? "");
                        return true;
                    }
                    error = "Element does not support setting a value.";
                    return false;
                case UiAction.Select:
                    if (bound.Element.TryGetCurrentPattern(
                            SelectionItemPattern.Pattern, out object selObj))
                    {
                        ((SelectionItemPattern)selObj).Select();
                        return true;
                    }
                    error = "Element does not support selection.";
                    return false;
                default:
                    error = "Unknown action.";
                    return false;
            }
        }
        catch (ElementNotAvailableException)
        {
            error = "Element is no longer available. Capture again.";
            return false;
        }
        catch (Exception ex)
        {
            error = $"UI Automation failed ({ex.GetType().Name}).";
            return false;
        }
    }

    private static T? Safe<T>(Func<T> read)
    {
        try { return read(); } catch { return default; }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
