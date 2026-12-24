using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace Mem;

/// <summary>
/// Mem final: English Fluent-style shell around muse.ai plus the
/// temporary-permission control bridge (see ControlBridge for the
/// security model), full settings, light Tailscale integration, a slim
/// icon rail, and a compact layout for narrow windows. Control is off
/// by default and only ever started locally from this window or the
/// tray menu.
/// </summary>
internal sealed class MainForm : Form
{
    private static Color Bg => Theme.Bg;
    private static Color BarBg => Theme.BarBg;
    private static Color Hover => Theme.Hover;
    private static Color Accent => Theme.Accent;
    private static Color TextMain => Theme.TextMain;
    private static Color TextDim => Theme.TextDim;
    private static Color DotGray => Theme.DotGray;
    private static Color DotYellow => Theme.DotYellow;
    private static Color DotGreen => Theme.DotGreen;
    public const string AppVersion = "4.0.24";

    private const int HotkeyId = 1;
    private const int WmHotkey = 0x0312;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly AuditLog _audit = new();
    private readonly ControlBridge _bridge;
    private CursorOverlay? _cursorOverlay;

    private readonly Panel _sideBar = new();
    private readonly Panel _content = new();
    private WebView2 _web = new();
    private bool _webProcessFailed;
    private readonly Panel _controlPanel = new();
    private readonly Panel _logPanel = new();
    private readonly Panel _settingsPanel = new();
    private readonly Label _statusLabel = new();
    private readonly Label _logoLabel = new();
    private readonly Label _titleLabel = new();
    // Former top-bar actions, now pure icons in the left sidebar
    // (name in the tooltip), like the rest of the rail.
    private readonly NavButton _reloadButton = new("Reload") { ShowCaption = false };
    private readonly NavButton _hideBarsButton = new("Hide") { ShowCaption = false };
    private readonly NavButton _adminButton = new("Admin") { ShowCaption = false };
    private readonly NavButton _homeButton = new("Home") { ShowCaption = false };
    private readonly NavButton _backButton = new("Back") { ShowCaption = false };
    private readonly NavButton _forwardButton = new("Forward") { ShowCaption = false };
    private readonly Panel _chatHost = new();
    private readonly Panel _loadingStrip = new();
    private readonly Label _loadingLabel = new();
    private readonly Panel _errorPanel = new();
    private readonly Label _errorLabel = new();
    private readonly TextBox _logFilter = new();
    private readonly Label _downloadFolderLabel = new();
    private readonly CheckBox _exportIncludeLog = new();
    private string? _downloadBalloonFolder;
    private enum BalloonKind { None, Warning, Download, Audit, Session, Info, Notification }
    private BalloonKind _balloonKind = BalloonKind.None;
    private CoreWebView2Environment? _webEnv;
    private string? _runtimeVersion;
    private bool _rendererReloadAttempted;
    private DateTime? _hiddenSince;
    private bool _lowMemoryMode;
    private bool _isActive;
    private int _confirmPending;
    // FIFO confirm queue: one dialog at a time, in request order;
    // drained (denied) when the control session ends.
    private readonly Queue<(string Title, string Message, string Detail,
        int Timeout, TaskCompletionSource<bool> Completion)> _confirmQueue = new();
    private ConfirmDialog? _activeConfirm;
    private bool _confirmShowing;
    private Task? _webInitTask;
    private DateTime _balloonShownAt = DateTime.MinValue;
    private IntPtr _hotkeyHandle;
    private string? _lastLayoutKey;
    private string? _lastControlUiKey;
    private ControlState? _prevControlState;
    private readonly System.Windows.Forms.Timer _urlSaveTimer = new() { Interval = 2000 };
    private string? _pendingLastUrl;
    private readonly NavButton _extendButton = new("Extend") { ShowCaption = false };
    private readonly NavButton _stopButton = new("Stop") { ShowCaption = false };
    private readonly Label _controlStatus = new();
    private readonly Label _controlDetail = new();
    private readonly DarkRadioButton[] _durationRadios = new DarkRadioButton[3];
    private readonly DarkButton _enableButton = new();
    private readonly DarkButton _controlExtendButton = new();
    private readonly DarkButton _controlStopButton = new();
    private readonly TextBox _logBox = new();
    private readonly CheckBox _reduceConfirmations = new();
    private readonly CheckBox _deferWebView = new();
    private readonly CheckBox _passwordAutosave = new();
    private readonly CheckBox _generalAutofill = new();
    private readonly CheckBox _notificationsToTray = new();
    private readonly CheckBox _enhancedSecurity = new();
    private readonly CheckBox _crashMinidump = new();
    // Item 12: polite live region for screen-reader announcements.
    private readonly LiveAnnouncer _announcer = new();
    // Item 28: Settings/Log panels build on first visit, not startup.
    private bool _settingsBuilt;
    private bool _logBuilt;
    // Item 10: browser creation deferred while minimized to tray.
    private bool _webDeferred;
    private bool _shownOnce;
    private bool _layoutPending;
    private bool _webSuspended;
    private int _activeDownloads;
    private CoreWebView2Notification? _pendingNotification;
    private bool _fullscreenActive;
    private FormWindowState _preFullscreenState;
    private bool _preFullscreenBarsHidden;
    private readonly CheckBox _alwaysOnTop = new();
    private readonly CheckBox _startWithWindows = new();
    private readonly Label _settingsInfo = new();
    private readonly Label _fontSizeLabel = new();
    private readonly Label _chatZoomLabel = new();
    private readonly Dictionary<Control, float> _baseFontSizes = new();
    private readonly Label _settingsStatus = new();
    private readonly Label _tailscaleLabel = new();
    private readonly DarkButton _tailscaleInstallButton = new();
    private readonly DarkButton _tailscaleToggleButton = new();
    private readonly DarkButton _tailscaleRefreshButton = new();
    private readonly NotifyIcon _tray = new();
    private readonly ToolStripMenuItem _trayBarsItem = new("Hide &sidebar");
    private readonly ToolStripMenuItem _trayEnableItem = new("&Enable control");
    private readonly ToolStripMenuItem _trayExtendItem = new("E&xtend +15 minutes");
    private readonly ToolStripMenuItem _trayStopItem = new("&Stop control now");
    private readonly ToolStripMenuItem _trayAdminItem = new("Restart as &administrator");
    private readonly ToolStripMenuItem _trayTopItem = new("Always on &top");
    private readonly Dictionary<string, NavButton> _navButtons = new();
    private readonly ToolTip _navToolTip = new() { InitialDelay = 400 };
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 500 };
    private readonly Icon _iconOff = IconFactory.CreateIcon(DotGray);
    private readonly Icon _iconWaiting = IconFactory.CreateIcon(DotYellow);
    private readonly Icon _iconOn = IconFactory.CreateIcon(DotGreen);
    private string _section = "Chat";
    private bool _reallyExit;
    private bool _webReady;
    private bool _warningBalloonActive;
    private ControlState? _lastTrayState;
    private int _logRefreshTick;
    private bool _hotkeyRegistered;
    private bool _tailscaleRunning;
    private int _layoutTier = -1;
    private int _tailscaleGeneration;
    private List<Font> _ownedFonts = new();
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 600 };
    private readonly bool _startMinimized;

    private static bool IsAdministrator
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity)
                    .IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    public MainForm(bool startMinimized = false)
    {
        _startMinimized = startMinimized;
        _bridge = new ControlBridge(_audit)
        {
            ReduceConfirmations = () => _settings.ReduceConfirmations,
            IsAdministrator = () => IsAdministrator,
            PairApprovalRequested = RequestPairApprovalAsync,
            ConfirmRequested = RequestConfirmationAsync,
            CursorRequested = HandleCursorRequest
        };
        _bridge.StateChanged += () =>
        {
            if (!IsDisposed && IsHandleCreated)
                BeginInvoke(RefreshControlUi);
        };
        _audit.HealthChanged += () =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() =>
            {
                RefreshControlUi();
                if (!_audit.Healthy)
                    ShowBalloon(BalloonKind.Audit, 8000,
                        "The audit log could not be written. Dangerous " +
                        "control actions are refused until it recovers.",
                        ToolTipIcon.Warning);
            });
        };

        Text = "Mem";
        BackColor = Bg;
        ForeColor = TextMain;
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        MinimumSize = new Size(600, 440);
        Icon = _iconOff;
        KeyPreview = true;
        TopMost = _settings.AlwaysOnTop;

        BuildSideBar();
        BuildContent();
        BuildTray();

        Controls.Add(_content);
        Controls.Add(_sideBar);
        _announcer.Location = new Point(0, 0);
        Controls.Add(_announcer);
        _settingsStatus.TextChanged += (_, _) =>
            _announcer.Announce(_settingsStatus.Text);
        CrashLog.MinidumpEnabled = _settings.CrashMinidump;

        RestoreWindowState();
        AssignTabOrder();
        ApplyTheme();
        ApplyInterfaceFont();
        ApplyBarsVisibility();
        ShowSection("Chat");
        RefreshControlUi();
        ApplyResponsiveLayout();

        _uiTimer.Tick += (_, _) => OnUiTick();
        _uiTimer.Start();
        _urlSaveTimer.Tick += (_, _) =>
        {
            _urlSaveTimer.Stop();
            if (_pendingLastUrl is { } url && _settings.LastUrl != url)
            {
                _settings.LastUrl = url;
                _settings.Save();
            }
            _pendingLastUrl = null;
        };
        // Self-heal start-with-Windows: rewrite the Run value with the
        // current exe path every start, so moving Mem's folder during a
        // manual update cannot silently break autostart.
        if (_settings.StartWithWindows) ApplyStartWithWindows();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        // A control session never survives lock or sleep: the secret
        // is invalidated the moment the owner walks away.
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        Load += async (_, _) =>
        {
            // Item 10: starting minimized (autostart) need not spin up
            // the whole browser until the owner actually opens Mem.
            if (_startMinimized && _settings.DeferWebViewWhenMinimized)
            {
                _webDeferred = true;
                _loadingLabel.Text =
                    "Browser will start when this window is shown.";
                _loadingStrip.Visible = true;
                _loadingStrip.BringToFront();
                return;
            }
            await InitWebViewAsync();
        };
        Shown += (_, _) =>
        {
            _shownOnce = true;
            _lastLayoutKey = null;
            ApplyResponsiveLayout();
            // Startup clipping (owner screenshot): the first layout
            // can run before the handle/DPI/font settle, and WebView2
            // init resizes content afterwards. One deferred pass
            // after first paint guarantees the brand row is whole.
            BeginInvoke(() =>
            {
                _lastLayoutKey = null;
                _sideBar.AutoScrollPosition = Point.Empty;
                ApplyResponsiveLayout();
            });
            DarkTitleBar.Apply(Handle);
            EnsureOnScreen();
            if (_startMinimized) Hide();
        };
        Activated += (_, _) => { _isActive = true; DarkTitleBar.Apply(Handle); };
        Deactivate += (_, _) => { _isActive = false; DarkTitleBar.Apply(Handle); };
        Resize += (_, _) => ApplyResponsiveLayout();
        DpiChanged += (_, _) => ApplyResponsiveLayout();
        FormClosing += OnFormClosing;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        ResizeEnd += (_, _) => SaveWindowState();
        // Debounced: Move fires per pixel while dragging.
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveWindowState(); };
        Move += (_, _) =>
        {
            if (WindowState == FormWindowState.Normal)
            {
                _saveTimer.Stop();
                _saveTimer.Start();
            }
        };
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible) return;
        // Deferred browser (item 10), deferred layout (item 26) and
        // energy-suspended page (item 30) all wake on first show.
        if (_webDeferred)
        {
            _webDeferred = false;
            _ = InitWebViewAsync();
        }
        if (_layoutPending)
        {
            _layoutPending = false;
            _lastLayoutKey = null;
            ApplyResponsiveLayout();
        }
        if (_webSuspended && _webReady && _web.CoreWebView2 is { } core)
        {
            _webSuspended = false;
            try { core.Resume(); } catch { /* already resumed */ }
        }
    }

    /// <summary>Second launch asks the running copy to show itself.</summary>
    public void ShowFromSecondInstance()
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        EnsureOnScreen();
        Activate();
        BringToFront();
    }

    /// <summary>Stage-0 signal cursor, marshalled to the UI thread.
    /// The overlay only points; hiding is immediate on session stop.</summary>
    private bool HandleCursorRequest(CursorAction action, int? x, int? y)
    {
        if (IsDisposed) return false;
        if (!IsHandleCreated) return action == CursorAction.Hide;
        bool ok = true;
        void Apply()
        {
            _cursorOverlay ??= new CursorOverlay();
            Point? tip = x is not null && y is not null
                ? new Point(x.Value, y.Value) : null;
            switch (action)
            {
                case CursorAction.Show: _cursorOverlay.ShowAt(tip); break;
                case CursorAction.Hide: _cursorOverlay.HideCursor(); break;
                case CursorAction.Move:
                    if (tip is { } moveTip) _cursorOverlay.MoveTo(moveTip);
                    break;
                case CursorAction.Ripple: _cursorOverlay.Ripple(tip); break;
            }
        }
        try
        {
            if (InvokeRequired) Invoke(Apply); else Apply();
        }
        catch { ok = false; }
        return ok;
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or
            SessionSwitchReason.ConsoleDisconnect or
            SessionSwitchReason.RemoteDisconnect)
            _bridge.Stop("session_locked");
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
            _bridge.Stop("system_sleep");
    }

    private void OnUserPreferenceChanged(object? sender,
        UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Accessibility
            or UserPreferenceCategory.Color
            or UserPreferenceCategory.VisualStyle)
        {
            if (!IsDisposed && IsHandleCreated)
                BeginInvoke(ApplyTheme);
        }
    }

    /// <summary>Re-applies the palette (dark, or Windows High Contrast
    /// system colours) to every surface after a system theme change.</summary>
    private void ApplyTheme()
    {
        BackColor = Bg;
        ForeColor = TextMain;
        _sideBar.BackColor = BarBg;
        _content.BackColor = Bg;
        _chatHost.BackColor = Bg;
        _controlPanel.BackColor = Bg;
        _logPanel.BackColor = Bg;
        _settingsPanel.BackColor = Bg;
        _loadingStrip.BackColor = BarBg;
        _errorPanel.BackColor = Bg;
        _web.DefaultBackgroundColor = Bg;
        _logoLabel.BackColor = Theme.HighContrast
            ? SystemColors.ButtonFace : Color.FromArgb(45, 45, 50);
        _logoLabel.ForeColor = Theme.HighContrast
            ? SystemColors.ControlText : Color.White;
        _titleLabel.ForeColor = TextMain;
        _statusLabel.BackColor = BarBg;
        _navToolTip.BackColor = Theme.HighContrast
            ? SystemColors.Info : Color.FromArgb(40, 40, 40);
        _navToolTip.ForeColor = Theme.HighContrast
            ? SystemColors.InfoText : TextMain;
        _extendButton.IconColorOverride = DotGreen;
        _extendButton.CaptionColorOverride = DotGreen;
        _stopButton.IconColorOverride = Theme.Danger;
        _stopButton.CaptionColorOverride = Theme.Danger;
        _logBox.BackColor = BarBg;
        _logBox.ForeColor = TextMain;
        _logFilter.BackColor = BarBg;
        _logFilter.ForeColor = TextMain;
        ApplyThemeRecursive(this);
        if (_tray.ContextMenuStrip is { } menu)
        {
            menu.BackColor = Bg;
            menu.ForeColor = TextMain;
            foreach (ToolStripItem item in menu.Items)
            {
                item.BackColor = Bg;
                item.ForeColor = TextMain;
            }
            _trayEnableItem.DropDown.BackColor = Bg;
            _trayEnableItem.DropDown.ForeColor = TextMain;
            foreach (ToolStripItem item in _trayEnableItem.DropDownItems)
            {
                item.BackColor = Bg;
                item.ForeColor = TextMain;
            }
        }
        RefreshControlUi();
        Invalidate(true);
    }

    private void ApplyThemeRecursive(Control parent)
    {
        foreach (Control control in parent.Controls)
        {
            switch (control)
            {
                case NavButton nav:
                    nav.BackColor = BarBg;
                    nav.ForeColor = TextMain;
                    nav.Invalidate();
                    break;
                case DarkButton button:
                    button.BackColor = Hover;
                    button.ForeColor = TextMain;
                    button.Invalidate();
                    break;
                case DarkRadioButton radio:
                    radio.BackColor = Bg;
                    radio.ForeColor = TextMain;
                    radio.Invalidate();
                    break;
                case CheckBox check:
                    check.BackColor = Bg;
                    check.ForeColor = TextMain;
                    break;
                case FlowLayoutPanel flow:
                    flow.BackColor = Bg;
                    break;
                case Label label:
                    if (label != _statusLabel && label != _controlStatus &&
                        label != _logoLabel)
                    {
                        label.ForeColor = (label.Tag as string) switch
                        {
                            "dim" => TextDim,
                            "accent" => Accent,
                            _ => TextMain
                        };
                    }
                    if (label != _statusLabel && label != _controlStatus &&
                        label != _logoLabel)
                        label.BackColor = label.Parent == _sideBar ||
                                          label.Parent == _loadingStrip
                            ? BarBg : Bg;
                    break;
            }
            ApplyThemeRecursive(control);
        }
    }

    /// <summary>Logical Tab order: sidebar top-to-bottom, then each
    /// panel in its visual (flow) order.</summary>
    private void AssignTabOrder()
    {
        int next = 0;
        void Walk(Control parent)
        {
            foreach (Control control in parent.Controls)
            {
                if (control.TabStop)
                    control.TabIndex = next++;
                Walk(control);
            }
        }
        Walk(_sideBar);
        next = 0; Walk(_controlPanel);
        next = 0; Walk(_logPanel);
        next = 0; Walk(_settingsPanel);
        next = 0; Walk(_chatHost);
    }

    // ---------- layout ----------

    /// <summary>
    /// Compact layout for narrow windows so the chat keeps the space:
    /// tier 0 = full sidebar, tiers 1-2 = slim icon rail with the same
    /// order stacked. There is no top bar; brand, status, navigation and
    /// the former top-bar actions all live in the left sidebar. The tray
    /// menu always keeps every control.
    /// </summary>
    /// <summary>Device pixels for a 96-DPI design value.</summary>
    private int S(double value) => (int)Math.Round(value * DeviceDpi / 96.0);

    private void ApplyResponsiveLayout()
    {
        // Item 26 — visibility gate: relayout while hidden in the tray
        // is pure waste; remember and do it once on show. The first
        // layout (before first show) still runs so bounds exist.
        if (_shownOnce && !Visible)
        {
            _layoutPending = true;
            LocalCounters.LayoutSkipped();
            return;
        }
        string layoutKey = $"{ClientSize.Width}x{ClientSize.Height}|{DeviceDpi}|" +
            $"{_settings.InterfaceFontSize}|{_settings.BarsHidden}|" +
            $"{_extendButton.Visible}|{_adminButton.Visible}|" +
            $"{_navButtons.GetValueOrDefault("Control")?.Countdown is not null}";
        if (layoutKey == _lastLayoutKey)
        {
            LocalCounters.LayoutSkipped();
            return;
        }
        _lastLayoutKey = layoutKey;
        LocalCounters.LayoutPass();
        double width = ClientSize.Width * 96.0 / DeviceDpi;
        int tier = width >= 980 ? 0 : width >= 760 ? 1 : 2;
        double fontScale = _settings.InterfaceFontSize / 10.0;
        bool tierChanged = tier != _layoutTier;
        _layoutTier = tier;

        if (!_settings.BarsHidden)
        {
            // 4.0.20: an AutoScroll panel keeps its scroll offset when
            // children are repositioned; a stale offset (focus scroll
            // from a previous size) clipped the brand row at the top.
            // Always lay out from the top, then restore scroll only
            // when content genuinely overflows.
            _sideBar.SuspendLayout();
            _sideBar.AutoScrollPosition = Point.Empty;
            var chat = _navButtons["Chat"];
            var control = _navButtons["Control"];
            var settings = _navButtons["Settings"];
            var log = _navButtons["Log"];
            int margin = S(8), gap = S(6), top = S(14);
            int rowHeight = S(Math.Clamp(66 * fontScale, 66, 88));
            int actionHeight = S(Math.Clamp(48 * fontScale, 48, 64));
            int brandHeight = S(Math.Clamp(36 * fontScale, 36, 48));
            int statusHeight = S(Math.Clamp(20 * fontScale, 20, 28));
            bool sessionRow = _extendButton.Visible;
            int controlHeight = rowHeight + (control.Countdown is not null
                ? S(Math.Clamp(16 * fontScale, 16, 22))
                : 0);

            if (tier == 0)
            {
                // Full sidebar, top to bottom: brand (M + Mem), control
                // status line, Control|Settings above Chat, Log, then the
                // former top-bar actions as pure icons: Extend|Stop while
                // a session runs, Reload|Hide|Admin (Reload|Hide halves
                // when already admin). No separate top bar remains.
                _sideBar.Visible = true;
                _sideBar.Width = S(Math.Clamp(184 * fontScale, 184, 240));
                int total = top + brandHeight + gap + statusHeight + gap +
                    controlHeight + gap + rowHeight + gap + rowHeight +
                    (sessionRow ? gap + actionHeight : 0) +
                    gap + actionHeight + gap + actionHeight + margin;
                int inner = _sideBar.Width - margin * 2 -
                    (total > _sideBar.ClientSize.Height
                        ? SystemInformation.VerticalScrollBarWidth : 0);
                int half = (inner - gap) / 2;
                int y = top;
                _logoLabel.Visible = true;
                _logoLabel.SetBounds(margin, y, brandHeight, brandHeight);
                _titleLabel.Visible = true;
                _titleLabel.SetBounds(margin + brandHeight + S(8), y,
                    Math.Max(S(40), inner - brandHeight - S(8)), brandHeight);
                _titleLabel.TextAlign = ContentAlignment.MiddleLeft;
                y += brandHeight + gap;
                _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
                _statusLabel.SetBounds(margin, y, inner, statusHeight);
                y += statusHeight + gap;
                control.SetBounds(margin, y, half, controlHeight);
                settings.SetBounds(margin + half + gap, y,
                    inner - gap - half, controlHeight);
                y += controlHeight + gap;
                chat.SetBounds(margin, y, inner, rowHeight);
                y += rowHeight + gap;
                log.SetBounds(margin, y, inner, rowHeight);
                y += rowHeight;
                if (sessionRow)
                {
                    y += gap;
                    _extendButton.SetBounds(margin, y, half, actionHeight);
                    _stopButton.SetBounds(margin + half + gap, y,
                        inner - gap - half, actionHeight);
                    y += actionHeight;
                }
                y += gap;
                // Back | Forward (history), then the action row below.
                _backButton.SetBounds(margin, y, half, actionHeight);
                _forwardButton.SetBounds(margin + half + gap, y,
                    inner - gap - half, actionHeight);
                y += actionHeight + gap;
                // Reload | Hide | Home (| Admin when not admin).
                var rowActions = new List<NavButton>
                    { _reloadButton, _hideBarsButton, _homeButton };
                if (_adminButton.Visible) rowActions.Add(_adminButton);
                int cell = (inner - gap * (rowActions.Count - 1)) /
                           rowActions.Count;
                for (int i = 0; i < rowActions.Count; i++)
                {
                    int x = margin + (cell + gap) * i;
                    int w = i == rowActions.Count - 1
                        ? margin + inner - x : cell;
                    rowActions[i].SetBounds(x, y, w, actionHeight);
                }
                y += actionHeight + margin;
                _sideBar.AutoScrollMinSize = new Size(0, y);
            }
            else
            {
                // Narrow windows: slim icon rail, everything stacked in
                // the same order (brand, status, nav, session actions,
                // Reload/Hide/Admin) so nothing is lost and the chat
                // keeps the space. Scrolls if the window is very short.
                _sideBar.Visible = true;
                _sideBar.Width = S(Math.Clamp(78 * fontScale, 78, 104));
                int railHeight = S(Math.Clamp(60 * fontScale, 60, 80));
                int railControlHeight = S(Math.Clamp(
                    (control.Countdown is not null ? 74 : 60) * fontScale,
                    control.Countdown is not null ? 74 : 60,
                    control.Countdown is not null ? 96 : 80));
                int total = top + brandHeight + gap + statusHeight + gap +
                    railControlHeight + gap + railHeight * 3 + gap * 3 +
                    (sessionRow ? (actionHeight + gap) * 2 : 0) +
                    actionHeight * (_adminButton.Visible ? 6 : 5) +
                    gap * (_adminButton.Visible ? 5 : 4) + margin;
                int inner = _sideBar.Width - margin * 2 -
                    (total > _sideBar.ClientSize.Height
                        ? SystemInformation.VerticalScrollBarWidth : 0);
                int y = top;
                _logoLabel.Visible = true;
                _logoLabel.SetBounds(margin + (inner - brandHeight) / 2, y,
                    brandHeight, brandHeight);
                _titleLabel.Visible = false;
                y += brandHeight + gap;
                _statusLabel.TextAlign = ContentAlignment.MiddleCenter;
                _statusLabel.SetBounds(margin, y, inner, statusHeight);
                y += statusHeight + gap;
                foreach (var btn in new[] { control, settings, chat, log })
                {
                    int h = btn.Section == "Control"
                        ? railControlHeight : railHeight;
                    btn.SetBounds(margin, y, inner, h);
                    y += h + gap;
                }
                var actions = new List<NavButton>();
                if (sessionRow) { actions.Add(_extendButton); actions.Add(_stopButton); }
                actions.Add(_backButton);
                actions.Add(_forwardButton);
                actions.Add(_reloadButton);
                actions.Add(_hideBarsButton);
                actions.Add(_homeButton);
                if (_adminButton.Visible) actions.Add(_adminButton);
                foreach (var btn in actions)
                {
                    btn.SetBounds(margin, y, inner, actionHeight);
                    y += actionHeight + gap;
                }
                _sideBar.AutoScrollMinSize = new Size(0, y - gap + margin);
            }
        }

        if (!_settings.BarsHidden)
        {
            _sideBar.ResumeLayout(false);
            _sideBar.PerformLayout();
            if (_sideBar.AutoScrollMinSize.Height <= _sideBar.ClientSize.Height)
                _sideBar.AutoScrollPosition = Point.Empty;
            _sideBar.Invalidate(true);
        }
        if (tierChanged)
        {
            DarkTitleBar.Apply(Handle);
            RefreshControlUi();
        }
    }

    private static DarkButton MakeBarButton(string text, int width, Action onClick)
    {
        var b = new DarkButton();
        StyleBarButton(b, text, width);
        b.Click += (_, _) => onClick();
        return b;
    }

    private static void StyleBarButton(Button b, string text, int width)
    {
        b.Text = text;
        b.AutoSize = true;
        b.MinimumSize = new Size(width, 36);
        // Zero top/bottom margin for every row button: the last
        // button in a row used to keep the stock (3,3,3,3) margin
        // while its neighbours were set to (0,0,12,0), so it sat
        // visibly lower than the rest of its row.
        b.Margin = new Padding(0, 0, 12, 0);
        b.FlatStyle = FlatStyle.Flat;
        b.Font = new Font("Segoe UI Semibold", 10f);
        b.BackColor = Hover;
        b.ForeColor = TextMain;
        b.Cursor = Cursors.Hand;
        b.FlatAppearance.BorderSize = 0;
    }

    private void BuildSideBar()
    {
        _sideBar.Dock = DockStyle.Left;
        _sideBar.Width = 184;
        _sideBar.BackColor = BarBg;
        _sideBar.AutoScroll = true;

        _navToolTip.BackColor = Color.FromArgb(40, 40, 40);
        _navToolTip.ForeColor = TextMain;

        // Brand + control status (formerly the top bar's left side).
        _logoLabel.Text = "M";
        _logoLabel.Font = new Font("Segoe UI", 14f, FontStyle.Bold);
        _logoLabel.ForeColor = Color.White;
        _logoLabel.BackColor = Color.FromArgb(45, 45, 50);
        _logoLabel.TextAlign = ContentAlignment.MiddleCenter;
        _titleLabel.Text = IsAdministrator ? "Mem (admin)" : "Mem";
        _titleLabel.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        _titleLabel.ForeColor = TextMain;
        _titleLabel.AutoSize = true;
        _statusLabel.Text = "● Control: Off";
        _statusLabel.Font = new Font("Segoe UI Semibold", 9.5f);
        _statusLabel.ForeColor = TextDim;
        _statusLabel.BackColor = BarBg;
        _statusLabel.AutoSize = false;
        _sideBar.Controls.AddRange(new Control[]
            { _logoLabel, _titleLabel, _statusLabel });

        (string Name, string Tip)[] sections =
        {
            ("Control", "Control (Ctrl+2)"),
            ("Settings", "Settings (Ctrl+,)"),
            ("Chat", "Chat (Ctrl+1)"),
            ("Log", "Log (Ctrl+3)")
        };
        foreach (var (name, tip) in sections)
        {
            var b = new NavButton(name) { Size = new Size(56, 60) };
            string captured = name;
            b.Click += (_, _) => ShowSection(captured);
            b.AccessibleName = tip;
            _navToolTip.SetToolTip(b, tip);
            _navButtons[name] = b;
            _sideBar.Controls.Add(b);
        }

        // Former top-bar actions as pure icons; the tooltip carries the
        // name and shortcut. Extend/Stop appear only during a session,
        // Stop stays red and unmissable, Admin hides when already admin.
        _extendButton.IconColorOverride = DotGreen;
        _extendButton.CaptionColorOverride = DotGreen;
        _stopButton.IconColorOverride = Theme.Danger;
        _stopButton.CaptionColorOverride = Theme.Danger;
        _reloadButton.Click += (_, _) => { if (_webReady) _web.Reload(); };
        _backButton.Click += (_, _) => GoBack();
        _forwardButton.Click += (_, _) => GoForward();
        _backButton.Enabled = false;
        _forwardButton.Enabled = false;
        _homeButton.Click += (_, _) => GoHome();
        _hideBarsButton.Click += (_, _) => ToggleBars();
        _adminButton.Click += (_, _) => RestartAsAdministrator();
        _adminButton.Visible = !IsAdministrator;
        _stopButton.Click += (_, _) => _bridge.Stop("stopped_locally");
        _extendButton.Click += (_, _) => ExtendWithFeedback();
        _extendButton.Visible = false;
        _stopButton.Visible = false;
        _navToolTip.SetToolTip(_extendButton, "Extend +15 minutes");
        _navToolTip.SetToolTip(_stopButton, "Stop control now");
        _navToolTip.SetToolTip(_reloadButton, "Reload page");
        _navToolTip.SetToolTip(_backButton, "Back (Alt+Left)");
        _navToolTip.SetToolTip(_forwardButton, "Forward (Alt+Right)");
        _navToolTip.SetToolTip(_hideBarsButton, "Hide sidebar (F11)");
        _navToolTip.SetToolTip(_homeButton, "Home (Ctrl+Home)");
        _navToolTip.SetToolTip(_adminButton, "Restart as admin");
        _extendButton.AccessibleName = "Extend +15 minutes";
        _stopButton.AccessibleName = "Stop control now";
        _reloadButton.AccessibleName = "Reload page";
        _backButton.AccessibleName = "Back (Alt+Left)";
        _forwardButton.AccessibleName = "Forward (Alt+Right)";
        _hideBarsButton.AccessibleName = "Hide sidebar (F11)";
        _homeButton.AccessibleName = "Home (Ctrl+Home)";
        _adminButton.AccessibleName = "Restart as admin";
        _sideBar.Controls.AddRange(new Control[]
        {
            _extendButton, _stopButton, _backButton, _forwardButton,
            _reloadButton, _hideBarsButton, _homeButton, _adminButton
        });
    }

    private void BuildContent()
    {
        _content.Dock = DockStyle.Fill;
        _content.BackColor = Bg;

        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Bg;

        // Chat host: page + a slim loading strip on top + a friendly
        // error panel (with Retry) instead of a silent dark void when
        // navigation fails or the browser process dies.
        _chatHost.Dock = DockStyle.Fill;
        _chatHost.BackColor = Bg;
        _loadingStrip.Dock = DockStyle.Top;
        _loadingStrip.Height = 30;
        _loadingStrip.BackColor = BarBg;
        _loadingStrip.Visible = false;
        _loadingLabel.Text = "Loading…";
        _loadingLabel.Font = new Font("Segoe UI Semibold", 9.5f);
        _loadingLabel.ForeColor = TextDim;
        _loadingLabel.Tag = "dim";
        _loadingLabel.AutoSize = true;
        _loadingLabel.Location = new Point(14, 6);
        _loadingStrip.Controls.Add(_loadingLabel);

        _errorPanel.Dock = DockStyle.Fill;
        _errorPanel.BackColor = Bg;
        _errorPanel.Visible = false;
        var errorFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(36, 48, 20, 20),
            BackColor = Bg
        };
        var errorTitle = new Label
        {
            Text = "The page could not load",
            Font = new Font("Segoe UI", 16f, FontStyle.Bold),
            ForeColor = TextMain,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 10)
        };
        _errorLabel.ForeColor = TextDim;
        _errorLabel.Tag = "dim";
        _errorLabel.AutoSize = true;
        _errorLabel.Margin = new Padding(0, 0, 0, 18);
        var retry = MakeBarButton("Retry", 140, RetryPage);
        var errorHome = MakeBarButton("Go home", 140, GoHome);
        var errorRow = ButtonRow();
        errorRow.Controls.AddRange(new Control[] { retry, errorHome });
        errorFlow.Controls.AddRange(new Control[]
            { errorTitle, _errorLabel, errorRow });
        WireWrapWidth(errorFlow, _errorLabel);
        _errorPanel.Controls.Add(errorFlow);

        _chatHost.Controls.Add(_web);
        _chatHost.Controls.Add(_loadingStrip);
        _chatHost.Controls.Add(_errorPanel);
        _errorPanel.BringToFront();
        _loadingStrip.BringToFront();

        BuildControlPanel();
        // Item 28: Log/Settings panels are built lazily on first
        // visit (EnsurePanelBuilt); their empty hosts dock here now.
        _logPanel.Dock = DockStyle.Fill;
        _logPanel.BackColor = Bg;
        _logPanel.Visible = false;
        _settingsPanel.Dock = DockStyle.Fill;
        _settingsPanel.BackColor = Bg;
        _settingsPanel.Visible = false;

        _content.Controls.Add(_settingsPanel);
        _content.Controls.Add(_logPanel);
        _content.Controls.Add(_controlPanel);
        _content.Controls.Add(_chatHost);
    }

    private static Label PanelTitle(string text) => new()
    {
        Text = text,
        Font = new Font("Segoe UI", 18f, FontStyle.Bold),
        ForeColor = TextMain,
        AutoSize = true,
        Location = new Point(36, 32)
    };

    /// <summary>
    /// Keeps wrapping labels inside the flow panel's current width, so
    /// text reflows instead of overlapping whatever sits below it at
    /// any window size, DPI, or interface font size.
    /// </summary>
    private static void WireWrapWidth(FlowLayoutPanel flow,
        params Control[] wrapping)
    {
        void Apply()
        {
            int width = Math.Max(220,
                flow.ClientSize.Width - flow.Padding.Horizontal - 24);
            foreach (var control in wrapping)
            {
                if (control.MaximumSize.Width != width)
                    control.MaximumSize = new Size(width, 0);
            }
        }
        flow.SizeChanged += (_, _) => Apply();
        Apply();
    }

    private static FlowLayoutPanel ButtonRow() => new()
    {
        FlowDirection = FlowDirection.LeftToRight,
        WrapContents = true,
        AutoSize = true,
        Margin = new Padding(0, 6, 0, 6)
    };

    private void BuildControlPanel()
    {
        _controlPanel.Dock = DockStyle.Fill;
        _controlPanel.BackColor = Bg;
        _controlPanel.Visible = false;

        // Flow layout, not fixed positions: every block takes the
        // height its text actually needs (which grows with the
        // interface font and DPI), so nothing can overlap; the panel
        // scrolls when the window is short.
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(36, 28, 20, 20),
            BackColor = Bg
        };

        var title = new Label
        {
            Text = "Control",
            Font = new Font("Segoe UI", 18f, FontStyle.Bold),
            ForeColor = TextMain,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 14)
        };

        _controlStatus.Font = new Font("Segoe UI", 13f, FontStyle.Bold);
        _controlStatus.ForeColor = TextMain;
        _controlStatus.BackColor = Bg;
        _controlStatus.AutoSize = true;
        _controlStatus.Margin = new Padding(0, 0, 0, 4);

        _controlDetail.ForeColor = TextDim;
        _controlDetail.Tag = "dim";
        _controlDetail.AutoSize = true;
        _controlDetail.Margin = new Padding(0, 0, 0, 16);

        var durationLabel = new Label
        {
            Text = "Session length:",
            ForeColor = TextMain,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        };
        var durationRow = ButtonRow();
        durationRow.Margin = new Padding(0, 0, 0, 8);
        int[] minutes = { 15, 30, 60 };
        for (int i = 0; i < minutes.Length; i++)
        {
            var radio = new DarkRadioButton
            {
                Text = $"&{minutes[i]} minutes",
                Tag = minutes[i],
                Checked = minutes[i] == 30,
                ForeColor = TextMain,
                AutoSize = true,
                Margin = new Padding(0, 2, 22, 2)
            };
            // Plain-Control radio: exclusivity is wired here.
            radio.CheckedChanged += (sender, _) =>
            {
                if (sender is DarkRadioButton { Checked: true } chosen)
                {
                    foreach (var other in _durationRadios)
                    {
                        if (other is not null && other != chosen)
                            other.Checked = false;
                    }
                }
            };
            int index = i;
            radio.ArrowKeyPressed += (_, direction) =>
            {
                int next = (index + direction + _durationRadios.Length)
                           % _durationRadios.Length;
                var target = _durationRadios[next];
                if (target.Enabled)
                {
                    target.Checked = true;
                    target.Focus();
                }
            };
            _durationRadios[i] = radio;
            durationRow.Controls.Add(radio);
        }

        StyleBarButton(_enableButton, "&Enable control", 170);
        _enableButton.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        _enableButton.Margin = new Padding(0, 0, 12, 0);
        _enableButton.Click += (_, _) => EnableControl(SelectedMinutes());

        StyleBarButton(_controlExtendButton, "E&xtend +15", 140);
        _controlExtendButton.Margin = new Padding(0, 0, 12, 0);
        _controlExtendButton.Click += (_, _) => ExtendWithFeedback();

        StyleBarButton(_controlStopButton, "&Stop now", 140);
        _controlStopButton.Click += (_, _) => _bridge.Stop("stopped_locally");

        var sessionRow = ButtonRow();
        sessionRow.Controls.AddRange(new Control[]
            { _enableButton, _controlExtendButton, _controlStopButton });

        var note = new Label
        {
            Text = "Control is off by default and only ever starts here " +
                   "or from the tray menu. It listens only on this PC's " +
                   "Tailscale adapter address, the first connection needs " +
                   "your approval, and commands are confirmed locally. " +
                   "With reduced confirmations on (Settings), approving " +
                   "one command grants broad execution control for the " +
                   "rest of the session; approving an open/launch/write " +
                   "never does. Deleting, moving, overwriting, and " +
                   "killing always ask separately. Foreground mouse/keyboard " +
                   "(stage 3) needs its own separate approval each " +
                   "session and is never stored.",
            ForeColor = TextDim,
            Tag = "dim",
            AutoSize = true,
            Margin = new Padding(0, 14, 0, 22)
        };

        var tailscaleTitle = new Label
        {
            Text = "Tailscale",
            Font = new Font("Segoe UI", 13f, FontStyle.Bold),
            ForeColor = TextMain,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        };
        _tailscaleLabel.ForeColor = TextDim;
        _tailscaleLabel.Tag = "dim";
        _tailscaleLabel.AutoSize = true;
        _tailscaleLabel.Margin = new Padding(0, 0, 0, 8);
        _tailscaleLabel.Text = "Checking Tailscale…";

        StyleBarButton(_tailscaleInstallButton, "Install &Tailscale", 160);
        _tailscaleInstallButton.Margin = new Padding(0, 0, 12, 0);
        _tailscaleInstallButton.Visible = false;
        _tailscaleInstallButton.Click += (_, _) =>
        {
            TailscaleHelper.StartInstall();
            _tailscaleLabel.Text =
                "Installing Tailscale from the official source… " +
                "When it finishes, sign in, then press Refresh.";
        };

        StyleBarButton(_tailscaleToggleButton, "Start &Tailscale", 160);
        _tailscaleToggleButton.Margin = new Padding(0, 0, 12, 0);
        _tailscaleToggleButton.Visible = false;
        _tailscaleToggleButton.Click += async (_, _) => await ToggleTailscaleAsync();

        StyleBarButton(_tailscaleRefreshButton, "&Refresh", 110);
        _tailscaleRefreshButton.Click += async (_, _) => await RefreshTailscaleAsync();

        var tailscaleRow = ButtonRow();
        tailscaleRow.Controls.AddRange(new Control[]
        {
            _tailscaleInstallButton, _tailscaleToggleButton,
            _tailscaleRefreshButton
        });

        flow.Controls.AddRange(new Control[]
        {
            title, _controlStatus, _controlDetail, durationLabel,
            durationRow, sessionRow, note,
            tailscaleTitle, _tailscaleLabel, tailscaleRow
        });
        WireWrapWidth(flow, _controlDetail, note, _tailscaleLabel);
        _controlPanel.Controls.Add(flow);
    }

    private void BuildLogPanel()
    {
        _logPanel.Dock = DockStyle.Fill;
        _logPanel.BackColor = Bg;
        _logPanel.Visible = false;

        _logBox.ReadOnly = true;
        _logBox.Multiline = true;
        _logBox.ScrollBars = ScrollBars.Both;
        _logBox.WordWrap = false;
        _logBox.Font = new Font("Consolas", 9.5f);
        _logBox.BackColor = Color.FromArgb(24, 24, 24);
        _logBox.ForeColor = TextMain;
        _logBox.BorderStyle = BorderStyle.FixedSingle;
        _logBox.Location = new Point(36, 88);
        _logBox.Size = new Size(720, 420);
        _logBox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom |
                         AnchorStyles.Left | AnchorStyles.Right;

        var refresh = MakeBarButton("&Refresh", 110, () => RefreshLog(force: true));
        refresh.Location = new Point(36, 536);
        refresh.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;

        var export = MakeBarButton("Export &log", 130, ExportLog);
        export.Location = new Point(158, 536);
        export.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;

        var filterLabel = new Label
        {
            Text = "&Filter:",
            ForeColor = TextMain,
            AutoSize = true,
            Location = new Point(36, 52),
            Anchor = AnchorStyles.Top | AnchorStyles.Left
        };
        _logFilter.Location = new Point(84, 46);
        _logFilter.Size = new Size(280, 28);
        _logFilter.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _logFilter.BackColor = BarBg;
        _logFilter.ForeColor = TextMain;
        _logFilter.BorderStyle = BorderStyle.FixedSingle;
        _logFilter.AccessibleName = "Filter log entries";
        _logFilter.TextChanged += (_, _) => RefreshLog(force: true);

        _logPanel.Controls.AddRange(new Control[]
            { PanelTitle("Log"), _logBox, refresh, export, filterLabel, _logFilter });
    }

    private void BuildSettingsPanel()
    {
        _settingsPanel.Dock = DockStyle.Fill;
        _settingsPanel.BackColor = Bg;
        _settingsPanel.Visible = false;
        _settingsPanel.AutoScroll = true;

        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(36, 28, 20, 20),
            BackColor = Bg
        };

        var title = new Label
        {
            Text = "Settings",
            Font = new Font("Segoe UI", 18f, FontStyle.Bold),
            ForeColor = TextMain,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 18)
        };

        _reduceConfirmations.Text =
            "&Reduce confirmations (ask once per control session)";
        _reduceConfirmations.Checked = _settings.ReduceConfirmations;
        StyleCheckBox(_reduceConfirmations);
        _reduceConfirmations.CheckedChanged += (_, _) =>
        {
            _settings.ReduceConfirmations = _reduceConfirmations.Checked;
            _settings.Save();
        };

        _alwaysOnTop.Text = "Always on &top";
        _alwaysOnTop.Checked = _settings.AlwaysOnTop;
        StyleCheckBox(_alwaysOnTop);
        _alwaysOnTop.CheckedChanged += (_, _) =>
        {
            _settings.AlwaysOnTop = _alwaysOnTop.Checked;
            _settings.Save();
            TopMost = _settings.AlwaysOnTop;
            _trayTopItem.Checked = _settings.AlwaysOnTop;
        };

        _startWithWindows.Text =
            "Start with &Windows (minimized to tray, control off)";
        _startWithWindows.Checked = _settings.StartWithWindows;
        StyleCheckBox(_startWithWindows);
        _startWithWindows.CheckedChanged += (_, _) =>
        {
            _settings.StartWithWindows = _startWithWindows.Checked;
            _settings.Save();
            ApplyStartWithWindows();
        };

        // Items 10/31/32/35/46 — explicit policy toggles. Each saves
        // immediately; browser ones apply to the live profile where
        // WebView2 allows it, otherwise on next browser start.
        void WireToggle(CheckBox box, string text, bool value,
            Action<bool> apply)
        {
            box.Text = text;
            box.Checked = value;
            StyleCheckBox(box);
            box.CheckedChanged += (_, _) =>
            {
                apply(box.Checked);
                _settings.Save();
            };
        }
        WireToggle(_deferWebView, MemStrings.SettingsDeferWebView,
            _settings.DeferWebViewWhenMinimized,
            v => _settings.DeferWebViewWhenMinimized = v);
        WireToggle(_passwordAutosave, MemStrings.SettingsPasswordAutosave,
            _settings.PasswordAutosave, v =>
            {
                _settings.PasswordAutosave = v;
                ApplyBrowserPolicyToLiveProfile();
                if (!v) _ = ClearBrowsingDataKindsAsync(
                    CoreWebView2BrowsingDataKinds.PasswordAutosave,
                    "Saved passwords cleared.");
            });
        WireToggle(_generalAutofill, MemStrings.SettingsGeneralAutofill,
            _settings.GeneralAutofill, v =>
            {
                _settings.GeneralAutofill = v;
                ApplyBrowserPolicyToLiveProfile();
                if (!v) _ = ClearBrowsingDataKindsAsync(
                    CoreWebView2BrowsingDataKinds.GeneralAutofill,
                    "Saved autofill data cleared.");
            });
        WireToggle(_notificationsToTray, MemStrings.SettingsNotifications,
            _settings.NotificationsToTray,
            v => _settings.NotificationsToTray = v);
        WireToggle(_enhancedSecurity, MemStrings.SettingsEnhancedSecurity,
            _settings.EnhancedSecurityMode, v =>
            {
                _settings.EnhancedSecurityMode = v;
                ApplyBrowserPolicyToLiveProfile();
                _settingsStatus.Text = v
                    ? "Enhanced security on (strict tracking prevention). " +
                      "Fully applies when the browser restarts."
                    : "Enhanced security off.";
            });
        _crashMinidump.Text = MemStrings.SettingsMinidump;
        _crashMinidump.Checked = _settings.CrashMinidump;
        StyleCheckBox(_crashMinidump);
        _crashMinidump.CheckedChanged += (_, _) =>
        {
            // Item 46 privacy gate: enabling asks first, default No,
            // Enter never enables it.
            if (_crashMinidump.Checked && !_settings.CrashMinidump &&
                MessageBox.Show(
                    "A crash minidump can contain parts of Mem's memory, " +
                    "which may include page content. It stays on this PC " +
                    "and is deleted after 30 days.\r\n\r\nEnable it?",
                    "Mem — Crash minidump", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                _crashMinidump.Checked = false;
                return;
            }
            _settings.CrashMinidump = _crashMinidump.Checked;
            CrashLog.MinidumpEnabled = _settings.CrashMinidump;
            _settings.Save();
        };

        var fontRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            Margin = new Padding(0, 14, 0, 4)
        };
        _fontSizeLabel.Font = new Font("Segoe UI Semibold", 10f);
        _fontSizeLabel.ForeColor = TextMain;
        _fontSizeLabel.AutoSize = true;
        _fontSizeLabel.Margin = new Padding(0, 8, 14, 0);
        var fontDown = MakeBarButton("A −", 64,
            () => SetInterfaceFontSize(_settings.InterfaceFontSize - 0.5));
        var fontUp = MakeBarButton("A +", 64,
            () => SetInterfaceFontSize(_settings.InterfaceFontSize + 0.5));
        var fontReset = MakeBarButton("Reset", 90,
            () => SetInterfaceFontSize(10.0));
        fontRow.Controls.Add(_fontSizeLabel);
        foreach (var b in new[] { fontDown, fontUp, fontReset })
        {
            b.Margin = new Padding(0, 0, 10, 0);
            fontRow.Controls.Add(b);
        }

        var zoomRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            Margin = new Padding(0, 10, 0, 4)
        };
        _chatZoomLabel.Font = new Font("Segoe UI Semibold", 10f);
        _chatZoomLabel.ForeColor = TextMain;
        _chatZoomLabel.AutoSize = true;
        _chatZoomLabel.Margin = new Padding(0, 8, 14, 0);
        var zoomOut = MakeBarButton("Zoom −", 90, () => SetZoom(_settings.Zoom / 1.1));
        var zoomIn = MakeBarButton("Zoom +", 90, () => SetZoom(_settings.Zoom * 1.1));
        var zoomReset = MakeBarButton("Reset", 90,
            () => SetZoom(AppSettings.DefaultZoom));
        zoomRow.Controls.Add(_chatZoomLabel);
        foreach (var b in new[] { zoomOut, zoomIn, zoomReset })
        {
            b.Margin = new Padding(0, 0, 10, 0);
            zoomRow.Controls.Add(b);
        }

        var actionRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            Margin = new Padding(0, 10, 0, 4)
        };
        var clearCache = MakeBarButton("Clear browser &cache", 190,
            async () => await ClearCacheAsync());
        clearCache.Margin = new Padding(0, 0, 10, 0);
        actionRow.Controls.Add(clearCache);
        // Item 39 — graded clearing, each step confirmed locally:
        // site data keeps sign-in, sign-out drops cookies, profile
        // reset removes everything the browser stored.
        var clearSite = MakeBarButton("Clear &site data…", 170,
            async () => await ClearSiteDataAsync());
        var signOut = MakeBarButton("Si&gn out of muse.ai…", 210,
            async () => await SignOutAsync());
        var resetProfile = MakeBarButton("Reset browser p&rofile…", 220,
            async () => await ResetBrowserProfileAsync());
        var diagnostics = MakeBarButton("Create diagnostics &bundle", 240,
            CreateDiagnosticsBundle);
        foreach (var b in new[] { clearSite, signOut, resetProfile, diagnostics })
        {
            b.Margin = new Padding(0, 0, 10, 0);
            actionRow.Controls.Add(b);
        }
        if (!IsAdministrator)
        {
            var admin = MakeBarButton("Restart as &administrator", 220,
                RestartAsAdministrator);
            actionRow.Controls.Add(admin);
        }

        var versionLabel = new Label
        {
            Text = $"Mem {AppVersion}",
            Font = new Font("Segoe UI Semibold", 10f),
            ForeColor = TextDim,
            Tag = "dim",
            AutoSize = true,
            Margin = new Padding(0, 14, 0, 4)
        };

        _downloadFolderLabel.Font = new Font("Segoe UI Semibold", 10f);
        _downloadFolderLabel.ForeColor = TextMain;
        _downloadFolderLabel.AutoSize = true;
        _downloadFolderLabel.Margin = new Padding(0, 12, 0, 4);
        var downloadRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            Margin = new Padding(0, 4, 0, 4)
        };
        var chooseFolder = MakeBarButton("Choose download &folder", 210,
            ChooseDownloadFolder);
        var openFolder = MakeBarButton("&Open folder", 130,
            () => OpenFolder(_settings.EffectiveDownloadFolder));
        var resetFolder = MakeBarButton("Use &Downloads", 150, () =>
        {
            _settings.DownloadFolder = null;
            _settings.Save();
            RefreshSettingsInfo();
        });
        foreach (var b in new[] { chooseFolder, openFolder, resetFolder })
        {
            b.Margin = new Padding(0, 0, 10, 0);
            downloadRow.Controls.Add(b);
        }

        _exportIncludeLog.Text = "Include audit &log in settings export";
        StyleCheckBox(_exportIncludeLog);
        var backupRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            Margin = new Padding(0, 4, 0, 4)
        };
        var exportSettings = MakeBarButton("&Export settings", 170,
            ExportSettings);
        var importSettings = MakeBarButton("&Import settings", 170,
            ImportSettings);
        foreach (var b in new[] { exportSettings, importSettings })
        {
            b.Margin = new Padding(0, 0, 10, 0);
            backupRow.Controls.Add(b);
        }

        _settingsStatus.ForeColor = Accent;
        _settingsStatus.Tag = "accent";
        _settingsStatus.AutoSize = true;
        _settingsStatus.Margin = new Padding(0, 8, 0, 4);

        _settingsInfo.ForeColor = TextDim;
        _settingsInfo.Tag = "dim";
        _settingsInfo.AutoSize = true;
        _settingsInfo.Margin = new Padding(0, 12, 0, 0);

        flow.Controls.AddRange(new Control[]
        {
            title, _reduceConfirmations, _alwaysOnTop, _startWithWindows,
            _deferWebView, _passwordAutosave, _generalAutofill,
            _notificationsToTray, _enhancedSecurity, _crashMinidump,
            fontRow, zoomRow, actionRow, versionLabel,
            _downloadFolderLabel, downloadRow,
            _exportIncludeLog, backupRow,
            _settingsStatus, _settingsInfo
        });
        WireWrapWidth(flow, _reduceConfirmations, _alwaysOnTop,
            _startWithWindows, _deferWebView, _passwordAutosave,
            _generalAutofill, _notificationsToTray, _enhancedSecurity,
            _crashMinidump, _downloadFolderLabel, _exportIncludeLog,
            _settingsStatus, _settingsInfo);
        _settingsPanel.Controls.Add(flow);
    }

    private static void StyleCheckBox(CheckBox check)
    {
        check.Font = new Font("Segoe UI Semibold", 10f);
        check.ForeColor = TextMain;
        check.AutoSize = true;
        // Item 13: full-row target at least 24px tall (WCAG 2.2).
        check.MinimumSize = new Size(0, 24);
        check.Margin = new Padding(0, 4, 0, 4);
        check.Cursor = Cursors.Hand;
    }

    private void BuildTray()
    {
        var menu = new ContextMenuStrip();
        var showHide = new ToolStripMenuItem("&Show / Hide");
        showHide.Click += (_, _) => ToggleWindow();

        foreach (int minutes in new[] { 15, 30, 60 })
        {
            var item = new ToolStripMenuItem($"&{minutes} minutes");
            int captured = minutes;
            item.Click += (_, _) => EnableControl(captured);
            _trayEnableItem.DropDownItems.Add(item);
        }
        _trayExtendItem.Click += (_, _) => ExtendWithFeedback();
        _trayStopItem.Click += (_, _) => _bridge.Stop("stopped_locally");

        _trayBarsItem.CheckOnClick = true;
        _trayBarsItem.Checked = _settings.BarsHidden;
        _trayBarsItem.Click += (_, _) => ToggleBars();
        _trayTopItem.CheckOnClick = true;
        _trayTopItem.Checked = _settings.AlwaysOnTop;
        _trayTopItem.Click += (_, _) =>
        {
            // Settings panel may not be built yet (item 28): write the
            // setting directly, then sync the checkbox if it exists.
            _settings.AlwaysOnTop = _trayTopItem.Checked;
            _settings.Save();
            TopMost = _settings.AlwaysOnTop;
            if (_settingsBuilt)
                _alwaysOnTop.Checked = _settings.AlwaysOnTop;
        };
        _trayAdminItem.Visible = !IsAdministrator;
        _trayAdminItem.Click += (_, _) => RestartAsAdministrator();
        var exit = new ToolStripMenuItem("E&xit");
        exit.Click += (_, _) => { _reallyExit = true; Close(); };

        var menuRenderer = new DarkMenuRenderer();
        menu.Renderer = menuRenderer;
        menu.BackColor = Color.FromArgb(32, 32, 32);
        menu.ForeColor = TextMain;
        // The Enable-control submenu is its own drop-down; theme it too.
        _trayEnableItem.DropDown.Renderer = menuRenderer;
        _trayEnableItem.DropDown.BackColor = Color.FromArgb(32, 32, 32);
        _trayEnableItem.DropDown.ForeColor = TextMain;
        menu.Items.AddRange(new ToolStripItem[]
        {
            showHide, new ToolStripSeparator(),
            _trayEnableItem, _trayExtendItem, _trayStopItem,
            new ToolStripSeparator(), _trayBarsItem, _trayTopItem,
            _trayAdminItem, exit
        });
        foreach (ToolStripItem item in menu.Items)
        {
            item.BackColor = Color.FromArgb(32, 32, 32);
            item.ForeColor = TextMain;
        }
        foreach (ToolStripItem item in _trayEnableItem.DropDownItems)
        {
            item.BackColor = Color.FromArgb(32, 32, 32);
            item.ForeColor = TextMain;
        }
        menu.Opening += (_, _) => RefreshTrayMenu();

        _tray.Icon = _iconOff;
        _tray.Text = "Mem";
        _tray.ContextMenuStrip = menu;
        _tray.Visible = true;
        _tray.DoubleClick += (_, _) => ToggleWindow();
        _tray.BalloonTipClosed += (_, _) =>
        {
            // A close arriving right after a new balloon was shown
            // belongs to the replaced balloon, not the current one.
            if (DateTime.UtcNow - _balloonShownAt < TimeSpan.FromMilliseconds(600))
                return;
            // Identity matters: closing one balloon must not clear
            // another balloon's pending click action.
            if (_balloonKind == BalloonKind.Warning)
                _warningBalloonActive = false;
            if (_balloonKind == BalloonKind.Download)
                _downloadBalloonFolder = null;
            _balloonKind = BalloonKind.None;
        };
        _tray.BalloonTipClicked += (_, _) =>
        {
            var kind = _balloonKind;
            _balloonKind = BalloonKind.None;
            switch (kind)
            {
                case BalloonKind.Download when _downloadBalloonFolder is { } folder:
                    _downloadBalloonFolder = null;
                    OpenFolder(folder);
                    break;
                // Clicking the "ending soon" warning extends the session.
                case BalloonKind.Warning when _warningBalloonActive:
                    _warningBalloonActive = false;
                    ExtendWithFeedback();
                    break;
                case BalloonKind.Audit:
                case BalloonKind.Session:
                    ShowFromSecondInstance();
                    break;
                case BalloonKind.Notification:
                    ShowFromSecondInstance();
                    try { _pendingNotification?.ReportClicked(); }
                    catch { /* notification already gone */ }
                    _pendingNotification = null;
                    break;
            }
        };
    }

    private void RefreshTrayMenu()
    {
        bool active = _bridge.State != ControlState.Off;
        _trayEnableItem.Enabled = !active;
        _trayExtendItem.Enabled = active;
        _trayStopItem.Enabled = active;
    }

    private void EnsurePanelBuilt(string name)
    {
        bool built = false;
        if (name == "Log" && !_logBuilt)
        {
            _logBuilt = true;
            // Base font 10pt: ApplyInterfaceFont scales from the
            // designed size, so a lazily built panel must not inherit
            // the already-scaled form font or it would scale twice.
            _logPanel.Font = new Font("Segoe UI", 10f);
            BuildLogPanel();
            built = true;
        }
        if (name == "Settings" && !_settingsBuilt)
        {
            _settingsBuilt = true;
            _settingsPanel.Font = new Font("Segoe UI", 10f);
            BuildSettingsPanel();
            built = true;
        }
        if (built)
        {
            AssignTabOrder();
            ApplyTheme();
            ApplyInterfaceFont();
        }
    }

    private void ShowSection(string name, bool focusFirst = false)
    {
        EnsurePanelBuilt(name);
        _section = name;
        foreach (var (key, btn) in _navButtons)
        {
            btn.IsActive = key == name;
            btn.Invalidate();
        }

        _chatHost.Visible = name == "Chat";
        _controlPanel.Visible = name == "Control";
        _logPanel.Visible = name == "Log";
        _settingsPanel.Visible = name == "Settings";
        if (name == "Chat") _chatHost.BringToFront();
        if (name == "Log") RefreshLog(force: true);
        if (name == "Settings") RefreshSettingsInfo();
        if (name == "Control")
        {
            RefreshControlUi();
            _ = RefreshTailscaleAsync();
        }
        // Item 16 — keyboard navigation lands focus inside the panel
        // it opened; mouse navigation leaves focus where the click was.
        if (focusFirst)
        {
            Control? target = name switch
            {
                "Chat" => _web,
                "Control" => _enableButton.Visible
                    ? _enableButton : _controlStopButton,
                "Log" => _logFilter,
                "Settings" => _reduceConfirmations,
                _ => null
            };
            target?.Focus();
        }
    }


    private void ShowBalloon(BalloonKind kind, int timeoutMs, string text,
        ToolTipIcon icon)
    {
        _balloonKind = kind;
        _balloonShownAt = DateTime.UtcNow;
        _tray.ShowBalloonTip(timeoutMs, "Mem", text, icon);
    }

    /// <summary>Extend with honest feedback: new end time, or that the
    /// 60-minute cap is already reached — never silent.</summary>
    private void ExtendWithFeedback()
    {
        if (_bridge.Extend())
        {
            ShowBalloon(BalloonKind.Session, 4000,
                $"Control extended until {_bridge.ExpiresAt:HH:mm}.",
                ToolTipIcon.Info);
        }
        else if (_bridge.State != ControlState.Off)
        {
            ShowBalloon(BalloonKind.Session, 4000,
                "Control is already at the 60-minute cap; it cannot " +
                "be extended further right now.", ToolTipIcon.Info);
        }
        RefreshControlUi();
    }

    private void GoBack()
    {
        ShowSection("Chat");
        if (_webReady && _web.CoreWebView2 is { CanGoBack: true } core)
            core.GoBack();
    }

    private void GoForward()
    {
        ShowSection("Chat");
        if (_webReady && _web.CoreWebView2 is { CanGoForward: true } core)
            core.GoForward();
    }

    private void RefreshHistoryButtons()
    {
        var core = _webReady ? _web.CoreWebView2 : null;
        _backButton.Enabled = core is { CanGoBack: true };
        _forwardButton.Enabled = core is { CanGoForward: true };
        _backButton.Invalidate();
        _forwardButton.Invalidate();
    }

    /// <summary>Keeps a usable part of the window on a connected
    /// screen (monitor unplugged, resolution changed).</summary>
    private void EnsureOnScreen()
    {
        if (WindowState != FormWindowState.Normal) return;
        var areas = Screen.AllScreens
            .Select(s => new RectI(s.WorkingArea.X, s.WorkingArea.Y,
                s.WorkingArea.Width, s.WorkingArea.Height))
            .ToList();
        var (x, y) = WindowPlacement.EnsureOnScreen(
            Location.X, Location.Y, Width, Height, areas);
        if (x != Location.X || y != Location.Y)
            Location = new Point(x, y);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // Monitor added/removed/rescaled: the assistant cursor's
        // position belongs to the old layout, so park it instantly.
        // The bridge re-detects monitors on its next request and
        // refuses stale element captures.
        if (!IsDisposed && IsHandleCreated)
            BeginInvoke(() =>
            {
                _cursorOverlay?.HideCursor();
                _lastLayoutKey = null;
                EnsureOnScreen();
                ApplyResponsiveLayout();
            });
    }

    /// <summary>Opens an external URI, reporting failure instead of
    /// swallowing it.</summary>
    private void OpenExternalWithFeedback(string uri)
    {
        try
        {
            using var proc = Process.Start(
                new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowBalloon(BalloonKind.Info, 6000,
                $"Could not open that link ({ex.Message}).", ToolTipIcon.Warning);
        }
    }

    /// <summary>App-protocol links (steam:, etc.) ask first; the page
    /// cannot launch local apps silently.</summary>
    private void ConfirmExternalScheme(string uri)
    {
        _ = Task.Run(async () =>
        {
            bool allowed = await ShowConfirmAsync(
                "Open in another app?",
                "The page wants to open this link in another app on this PC.",
                uri, timeoutSeconds: 60);
            if (allowed && !IsDisposed)
                BeginInvoke(() => OpenExternalWithFeedback(uri));
        });
    }

    private void GoHome()
    {
        ShowSection("Chat");
        _errorPanel.Visible = false;
        if (_webProcessFailed)
            _ = RecreateWebViewAsync();
        else if (_webReady && _web.CoreWebView2 is not null)
            _web.CoreWebView2.Navigate("https://muse.ai");
        else
            _ = InitWebViewAsync();
    }

    private void RetryPage()
    {
        _errorPanel.Visible = false;
        ShowSection("Chat");
        if (_webProcessFailed)
            _ = RecreateWebViewAsync();
        else if (_webReady && _web.CoreWebView2 is not null)
            _web.Reload();
        else
            _ = InitWebViewAsync();
    }

    /// <summary>
    /// After the browser process dies, the old WebView2 control is a
    /// dead shell: re-initializing it rarely revives the page and can
    /// double-subscribe events. Replace the control wholesale (its
    /// event handlers die with it) and initialize the fresh one.
    /// </summary>
    private async Task RecreateWebViewAsync()
    {
        var old = _web;
        _webInitTask = null;
        _webReady = false;
        _webProcessFailed = false;
        _chatHost.Controls.Remove(old);
        try { old.Dispose(); } catch { /* already dead */ }
        _web = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Bg
        };
        _chatHost.Controls.Add(_web);
        _loadingStrip.BringToFront();
        _errorPanel.BringToFront();
        AssignTabOrder();
        await InitWebViewAsync();
    }

    private void ShowPageError(string message)
    {
        _loadingStrip.Visible = false;
        _errorLabel.Text = message +
            "\r\nCheck your internet connection, then press Retry.";
        _errorPanel.Visible = true;
        _errorPanel.BringToFront();
    }

    // ---------- interface font size ----------

    private void SetInterfaceFontSize(double size)
    {
        _settings.InterfaceFontSize = Math.Clamp(size,
            AppSettings.MinInterfaceFontSize, AppSettings.MaxInterfaceFontSize);
        _settings.Save();
        ApplyInterfaceFont();
        ApplyResponsiveLayout();
        RefreshSettingsInfo();
    }

    /// <summary>
    /// Scales every UI font from its designed base size (captured once per
    /// control), so repeated changes never drift. Covers the top/side bars,
    /// all panels, and the tray menu; confirmation dialogs receive the size
    /// when shown. The chat page itself is scaled separately by Chat zoom.
    /// </summary>
    private void ApplyInterfaceFont()
    {
        float scale = (float)(_settings.InterfaceFontSize / 10.0);
        // 4.0.21: replaced UI fonts are NOT disposed here. Ambient
        // inheritance means a control built earlier (or a dialog
        // created later) can still reference a replaced instance;
        // disposing it made owner-drawn captions throw in
        // DrawString and paint as red X boxes. Fonts accumulate in
        // _ownedFonts and are disposed once, at real exit.
        Font = TrackFont(new Font("Segoe UI", (float)_settings.InterfaceFontSize));
        ApplyFontRecursive(this, scale);
        if (_tray.ContextMenuStrip is not null)
        {
            var menuFont = TrackFont(new Font("Segoe UI Semibold",
                (float)_settings.InterfaceFontSize));
            _tray.ContextMenuStrip.Font = menuFont;
            _trayEnableItem.DropDown.Font = menuFont;
        }
        // Keep the Settings row labels vertically centred on the
        // uniform 36-design-px button height at any interface font.
        int buttonHeight = (int)Math.Ceiling(36f * DeviceDpi / 96f);
        foreach (var label in new[] { _fontSizeLabel, _chatZoomLabel })
        {
            int textHeight = TextRenderer.MeasureText(
                label.Text.Length > 0 ? label.Text : "Ag", label.Font).Height;
            int top = Math.Max(0, (buttonHeight - textHeight) / 2);
            label.Margin = new Padding(0, top, 14, 0);
        }
        _fontSizeLabel.Text =
            $"Interface font size: {_settings.InterfaceFontSize:0.#} pt";
        _chatZoomLabel.Text =
            $"Chat zoom: {Math.Round(_settings.Zoom * 100)}%";
    }

    private void ApplyFontRecursive(Control parent, float scale)
    {
        foreach (Control control in parent.Controls)
        {
            if (control is WebView2)
                continue; // the chat page scales via Chat zoom, not UI font
            if (!_baseFontSizes.TryGetValue(control, out float baseSize))
            {
                baseSize = control.Font.Size;
                _baseFontSizes[control] = baseSize;
            }
            control.Font = TrackFont(new Font(control.Font.FontFamily,
                baseSize * scale, control.Font.Style));
            ApplyFontRecursive(control, scale);
        }
    }

    private Font TrackFont(Font font)
    {
        _ownedFonts.Add(font);
        return font;
    }

    private void RefreshSettingsInfo()
    {
        _fontSizeLabel.Text =
            $"Interface font size: {_settings.InterfaceFontSize:0.#} pt";
        _chatZoomLabel.Text =
            $"Chat zoom: {Math.Round(_settings.Zoom * 100)}%";
        _downloadFolderLabel.Text =
            $"Download folder: {_settings.EffectiveDownloadFolder}";
        _settingsInfo.Text =
            $"Mem {AppVersion} — updates are installed manually from a " +
            "new package; there is no automatic updater.\r\n" +
            $"Interface font size: {_settings.InterfaceFontSize:0.#} pt\r\n" +
            $"Chat zoom: {Math.Round(_settings.Zoom * 100)}%  (Ctrl + / Ctrl - / Ctrl 0)\r\n\r\n" +
            "Shortcuts:\r\n" +
            "Ctrl+1 Chat   Ctrl+2 Control   Ctrl+3 Log   Ctrl+, Settings\r\n" +
            "Alt+Left / Alt+Right — back / forward\r\n" +
            "F11 or Ctrl+Shift+B — hide / show sidebar\r\n" +
            "Ctrl+Shift+M — show / hide window (global)" +
            (_hotkeyRegistered
                ? "\r\n"
                : "  —  unavailable: another app is using Ctrl+Shift+M; " +
                  "use the tray icon instead.\r\n") +
            "\r\n" +
            (IsAdministrator
                ? "Running as administrator.\r\n"
                : "Running with normal permissions (not administrator).\r\n") +
            "Clearing the cache removes only cached files; cookies and your " +
            "muse.ai sign-in are kept.\r\n\r\n" +
            $"WebView2 Runtime: {_runtimeVersion ?? "not detected yet"}\r\n" +
            $"Browser processes: {WebProcessCount()}\r\n" +
            $"Data folder: {AppSettings.DataDir}\r\n" +
            $"Audit log: {_audit.FilePath}\r\n" +
            $"Run id: {CrashLog.CorrelationId}" +
            (AppSettings.FutureSchemaDetected
                ? "\r\nWarning: settings on disk came from a newer Mem; " +
                  "this copy runs on defaults and will not overwrite them."
                : "");
    }

    // ---------- settings backup / downloads folder ----------

    private void ChooseDownloadFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose where Mem saves downloads",
            SelectedPath = _settings.EffectiveDownloadFolder,
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _settings.DownloadFolder = dialog.SelectedPath;
        _settings.Save();
        RefreshSettingsInfo();
        _settingsStatus.Text = "Download folder updated.";
    }

    private static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            using var explorer = Process.Start(new ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true
            });
        }
        catch
        {
            // Explorer unavailable; the path is shown in Settings.
        }
    }

    private void ExportSettings()
    {
        using var dialog = new System.Windows.Forms.SaveFileDialog
        {
            Title = "Export Mem settings",
            Filter = "JSON (*.json)|*.json",
            FileName = $"mem-settings-{DateTime.Now:yyyyMMdd-HHmm}.json"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            List<string>? auditLines = null;
            if (_exportIncludeLog.Checked)
            {
                auditLines = new List<string>();
                foreach (string name in new[]
                         { "audit-log.old.jsonl", "audit-log.jsonl" })
                {
                    string path = Path.Combine(AppSettings.DataDir, name);
                    if (File.Exists(path))
                        auditLines.AddRange(File.ReadAllLines(path));
                }
            }
            var payload = new SettingsExport("Mem", AppVersion,
                DateTimeOffset.Now.ToString("o"), _settings, auditLines);
            File.WriteAllText(dialog.FileName,
                System.Text.Json.JsonSerializer.Serialize(payload,
                    MemJsonContext.Default.SettingsExport));
            _settingsStatus.Text = "Settings exported (no secrets included).";
        }
        catch (Exception ex)
        {
            _settingsStatus.Text = $"Could not export settings: {ex.Message}";
        }
    }

    private void ImportSettings()
    {
        using var dialog = new System.Windows.Forms.OpenFileDialog
        {
            Title = "Import Mem settings",
            Filter = "JSON (*.json)|*.json"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            // Size cap first: a settings file is a few KB; anything
            // huge (e.g. an export with a full audit log) is refused
            // before it is read into memory.
            const long maxImportBytes = 1024 * 1024;
            var info = new FileInfo(dialog.FileName);
            if (info.Length > maxImportBytes)
                throw new InvalidDataException(
                    $"That file is {info.Length / 1024} KB; settings " +
                    "imports are limited to 1024 KB. Export without " +
                    "the audit log, or import a raw settings.json.");
            string json = File.ReadAllText(dialog.FileName);
            AppSettings? imported;
            using (var doc = System.Text.Json.JsonDocument.Parse(json))
            {
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                    throw new InvalidDataException(
                        "That file is not a Mem settings file.");
                string settingsJson;
                if (root.TryGetProperty("settings", out var nested))
                {
                    // Export wrapper: verify it really is ours before
                    // trusting anything inside it.
                    bool isMemExport =
                        root.TryGetProperty("app", out var app) &&
                        app.ValueKind == System.Text.Json.JsonValueKind.String &&
                        app.GetString() == "Mem" &&
                        nested.ValueKind ==
                            System.Text.Json.JsonValueKind.Object;
                    if (!isMemExport)
                        throw new InvalidDataException(
                            "That file's wrapper is not a Mem settings export.");
                    settingsJson = nested.GetRawText();
                }
                else
                {
                    // Raw settings.json: must at least look like one.
                    bool looksLikeSettings =
                        root.TryGetProperty("Zoom", out _) ||
                        root.TryGetProperty("InterfaceFontSize", out _) ||
                        root.TryGetProperty("ReduceConfirmations", out _);
                    if (!looksLikeSettings)
                        throw new InvalidDataException(
                            "That file does not look like Mem settings.");
                    settingsJson = json;
                }
                imported = System.Text.Json.JsonSerializer.Deserialize(
                    settingsJson, MemJsonContext.Default.AppSettings);
            }
            if (imported is null)
                throw new InvalidDataException("No settings found in that file.");
            if (imported.SchemaVersion > AppSettings.CurrentSchemaVersion)
                throw new InvalidDataException(
                    "Those settings came from a newer Mem version and " +
                    "cannot be imported into this one.");
            imported.Migrate();
            imported.Normalize();

            // Show exactly what would change and ask first — importing
            // must never silently enable start-with-Windows or change
            // confirmation behaviour.
            var changes = _settings.DescribeChanges(imported);
            string summary = changes.Count == 0
                ? "The imported settings match your current settings. " +
                  "Apply them anyway?"
                : "Importing would change:\r\n\r\n" +
                  string.Join("\r\n", changes) +
                  "\r\n\r\nApply these settings?";
            if (MessageBox.Show(summary, "Mem — Import settings",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                _settingsStatus.Text = "Settings import cancelled; nothing changed.";
                return;
            }

            foreach (var prop in typeof(AppSettings).GetProperties())
            {
                if (prop.CanWrite)
                    prop.SetValue(_settings, prop.GetValue(imported));
            }
            _settings.Save();
            if (_settingsBuilt)
            {
                _reduceConfirmations.Checked = _settings.ReduceConfirmations;
                _alwaysOnTop.Checked = _settings.AlwaysOnTop;
                _startWithWindows.Checked = _settings.StartWithWindows;
                _deferWebView.Checked = _settings.DeferWebViewWhenMinimized;
                _passwordAutosave.Checked = _settings.PasswordAutosave;
                _generalAutofill.Checked = _settings.GeneralAutofill;
                _notificationsToTray.Checked = _settings.NotificationsToTray;
                _enhancedSecurity.Checked = _settings.EnhancedSecurityMode;
                _crashMinidump.Checked = _settings.CrashMinidump;
            }
            TopMost = _settings.AlwaysOnTop;
            _trayTopItem.Checked = _settings.AlwaysOnTop;
            CrashLog.MinidumpEnabled = _settings.CrashMinidump;
            ApplyBrowserPolicyToLiveProfile();
            ApplyStartWithWindows();
            ApplyBarsVisibility();
            ApplyInterfaceFont();
            ApplyResponsiveLayout();
            if (_webReady) _web.ZoomFactor = _settings.Zoom;
            RefreshSettingsInfo();
            _settingsStatus.Text =
                "Settings imported and applied. Window position applies " +
                "on next start.";
        }
        catch (Exception ex)
        {
            _settingsStatus.Text = $"Could not import settings: {ex.Message}";
        }
    }

    // ---------- Tailscale (light integration) ----------

    private async Task RefreshTailscaleAsync()
    {
        int generation = ++_tailscaleGeneration;
        var status = await TailscaleHelper.GetStatusAsync();
        if (IsDisposed || generation != _tailscaleGeneration) return;
        _tailscaleRunning = status.BackendState == "Running";
        _tailscaleInstallButton.Visible = !status.Installed;
        _tailscaleToggleButton.Visible = status.Installed;
        _tailscaleToggleButton.Text = _tailscaleRunning
            ? "Stop &Tailscale"
            : "Start &Tailscale";
        _tailscaleLabel.Text = !status.Installed
            ? "Tailscale is not installed. Control needs it to reach this PC.\r\n" +
              "Install it from the official source, sign in, then press Refresh."
            : status.Error is not null
                ? status.Error
                : $"State: {status.BackendState ?? "unknown"}" +
                  (status.HostName is not null ? $"   Device: {status.HostName}" : "") +
                  (status.Address is not null
                      ? $"\r\nTailscale address: {status.Address}"
                      : "\r\nNo Tailscale address yet — start Tailscale and sign in.");
    }

    private async Task ToggleTailscaleAsync()
    {
        _tailscaleToggleButton.Enabled = false;
        _tailscaleLabel.Text = _tailscaleRunning
            ? "Stopping Tailscale…"
            : "Starting Tailscale…";
        string? error = await TailscaleHelper.SetRunningAsync(up: !_tailscaleRunning);
        if (IsDisposed) return;
        _tailscaleToggleButton.Enabled = true;
        if (error is not null)
            _tailscaleLabel.Text = error;
        await RefreshTailscaleAsync();
    }

    // ---------- admin / startup / cache ----------

    private void RestartAsAdministrator()
    {
        if (IsAdministrator) return;
        // Stop control first: the elevated copy starts with control off,
        // like every Mem start.
        _bridge.Stop("restart_as_admin");
        RefreshControlUi();
        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        try
        {
            using var elevated = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                // Tells the elevated copy to take over the
                // single-instance lock from this closing copy.
                Arguments = "--restarted-admin",
                Verb = "runas",
                UseShellExecute = true
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // UAC declined: stay running normally, control stays off.
            MessageBox.Show(
                "Administrator restart was cancelled. Mem keeps running " +
                "with normal permissions and control is off.",
                "Mem", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not restart as administrator: {ex.Message}\r\n" +
                "Mem keeps running with normal permissions and control is off.",
                "Mem", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        // Only close this copy after the elevated one launched.
        _reallyExit = true;
        Close();
    }

    private void ApplyStartWithWindows()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null) return;
            if (_settings.StartWithWindows)
            {
                string exe = Environment.ProcessPath ?? Application.ExecutablePath;
                key.SetValue("Mem", $"\"{exe}\" --minimized");
            }
            else
            {
                key.DeleteValue("Mem", throwOnMissingValue: false);
            }
        }
        catch
        {
            // Registry is best-effort; the setting stays saved either way.
        }
    }

    private async Task ClearCacheAsync()
    {
        if (!_webReady || _web.CoreWebView2 is null)
        {
            _settingsStatus.Text = "Browser is still starting; try again in a moment.";
            return;
        }
        try
        {
            // Disk cache only: cookies and sign-in are untouched.
            await _web.CoreWebView2.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.DiskCache);
            _settingsStatus.Text = "Browser cache cleared. Sign-in kept.";
            _audit.Write("cache_cleared");
        }
        catch (Exception ex)
        {
            _settingsStatus.Text = $"Could not clear cache: {ex.Message}";
        }
    }

    // ---------- graded browser-data clearing (item 39) ----------

    private async Task ClearBrowsingDataKindsAsync(
        CoreWebView2BrowsingDataKinds kinds, string doneMessage)
    {
        if (!_webReady || _web.CoreWebView2 is null) return;
        try
        {
            await _web.CoreWebView2.Profile.ClearBrowsingDataAsync(kinds);
            _settingsStatus.Text = doneMessage;
        }
        catch (Exception ex)
        {
            _settingsStatus.Text = $"Could not clear data: {ex.Message}";
        }
    }

    private async Task<bool> ConfirmClearAsync(string title, string body)
    {
        if (!_webReady || _web.CoreWebView2 is null)
        {
            _settingsStatus.Text =
                "Browser is still starting; try again in a moment.";
            return false;
        }
        // Local confirmation, Deny-focused, Enter never approves.
        return await ShowConfirmAsync(title, body,
            "This cannot be undone.", timeoutSeconds: 60);
    }

    private async Task ClearSiteDataAsync()
    {
        if (!await ConfirmClearAsync("Clear site data?",
                "Removes cached files and site storage (local storage, " +
                "IndexedDB, service workers). Cookies and your muse.ai " +
                "sign-in are kept."))
            return;
        await ClearBrowsingDataKindsAsync(
            CoreWebView2BrowsingDataKinds.DiskCache |
            CoreWebView2BrowsingDataKinds.CacheStorage |
            CoreWebView2BrowsingDataKinds.AllDomStorage |
            CoreWebView2BrowsingDataKinds.ServiceWorkers |
            CoreWebView2BrowsingDataKinds.FileSystems,
            "Site data cleared. Sign-in kept.");
        _audit.Write("site_data_cleared");
    }

    private async Task SignOutAsync()
    {
        if (!await ConfirmClearAsync("Sign out of muse.ai?",
                "Removes cookies and site data, so muse.ai will ask " +
                "you to sign in again."))
            return;
        await ClearBrowsingDataKindsAsync(
            CoreWebView2BrowsingDataKinds.Cookies |
            CoreWebView2BrowsingDataKinds.AllSite,
            "Signed out. Reloading muse.ai…");
        _audit.Write("browser_signed_out");
        if (_webReady && _web.CoreWebView2 is not null)
            _web.CoreWebView2.Navigate("https://muse.ai");
    }

    private async Task ResetBrowserProfileAsync()
    {
        if (!await ConfirmClearAsync("Reset browser profile?",
                "Removes everything the embedded browser stored: " +
                "cookies, site data, cache, saved passwords and " +
                "autofill, and site permissions. Mem settings and the " +
                "audit log are not touched."))
            return;
        await ClearBrowsingDataKindsAsync(
            CoreWebView2BrowsingDataKinds.AllProfile,
            "Browser profile reset. Reloading muse.ai…");
        _audit.Write("browser_profile_reset");
        if (_webReady && _web.CoreWebView2 is not null)
            _web.CoreWebView2.Navigate("https://muse.ai");
    }

    // ---------- diagnostics + WebView2 processes (items 38/42) ----------

    private int WebProcessCount()
    {
        try
        {
            return _webEnv?.GetProcessInfos().Count ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Item 38 — live WebView2 process inventory for the
    /// diagnostics bundle: kind + pid only, no page content.</summary>
    private string WebProcessSummary()
    {
        try
        {
            if (_webEnv is null) return "(browser not started)";
            var lines = _webEnv.GetProcessInfos()
                .Select(info => $"  {info.Kind}: pid {info.ProcessId}")
                .ToList();
            return lines.Count > 0
                ? string.Join("\r\n", lines)
                : "(no browser processes)";
        }
        catch (Exception ex)
        {
            return $"(unavailable: {ex.GetType().Name})";
        }
    }

    private void CreateDiagnosticsBundle()
    {
        try
        {
            string path = DiagnosticsBundle.Create(_settings, _audit,
                _runtimeVersion, WebProcessSummary(),
                TargetSizeAudit.Audit(this));
            _settingsStatus.Text =
                $"{MemStrings.DiagnosticsCreated}\r\n{path}";
            _audit.Write("diagnostics_bundle_created");
        }
        catch (Exception ex)
        {
            _settingsStatus.Text =
                $"Could not create diagnostics bundle: {ex.Message}";
        }
    }

    private async Task SuspendWebAsync()
    {
        try
        {
            if (_webReady && _web.CoreWebView2 is { } core &&
                await core.TrySuspendAsync())
                _webSuspended = true;
        }
        catch
        {
            // Suspend is an optimisation; failure keeps the page live.
        }
    }

    /// <summary>Applies the password/autofill/tracking policy (items
    /// 31/32) to the already-running profile when toggles change.</summary>
    private void ApplyBrowserPolicyToLiveProfile()
    {
        if (!_webReady || _web.CoreWebView2 is null) return;
        try
        {
            var core = _web.CoreWebView2;
            core.Settings.IsPasswordAutosaveEnabled = _settings.PasswordAutosave;
            core.Settings.IsGeneralAutofillEnabled = _settings.GeneralAutofill;
            core.Profile.IsPasswordAutosaveEnabled = _settings.PasswordAutosave;
            core.Profile.IsGeneralAutofillEnabled = _settings.GeneralAutofill;
            core.Profile.PreferredTrackingPreventionLevel =
                _settings.EnhancedSecurityMode
                    ? CoreWebView2TrackingPreventionLevel.Strict
                    : CoreWebView2TrackingPreventionLevel.Balanced;
            core.Settings.IsReputationCheckingRequired =
                _settings.EnhancedSecurityMode;
        }
        catch
        {
            // Older runtime: policy applies at next browser start.
        }
    }

    private const int EmGetFirstVisibleLine = 0x00CE;
    private const int EmLineScroll = 0x00B6;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg,
        IntPtr wParam, IntPtr lParam);

    /// <summary>Refreshes the log without stealing the user's place:
    /// auto-refresh is skipped while they have a selection, and the
    /// scroll position/selection survive a refresh. Manual refresh
    /// (button/filter) always applies and jumps to the newest entry.</summary>
    private void RefreshLog(bool force = false)
    {
        if (!force && _logBox.SelectionLength > 0) return;
        var lines = _audit.ReadRecentText(200);
        string filter = _logFilter.Text.Trim();
        if (filter.Length > 0)
            lines = lines.Where(line => line.Contains(filter,
                StringComparison.OrdinalIgnoreCase)).ToList();
        string text = lines.Count > 0
            ? string.Join("\r\n", lines)
            : filter.Length > 0
                ? "No log entries match the filter."
                : "No audit events yet. Events appear here when control is used.";
        if (text == _logBox.Text) return;
        int selStart = _logBox.SelectionStart;
        int selLength = _logBox.SelectionLength;
        int firstLine = _logBox.IsHandleCreated
            ? SendMessage(_logBox.Handle, EmGetFirstVisibleLine,
                IntPtr.Zero, IntPtr.Zero).ToInt32()
            : 0;
        bool atEnd = selStart >= _logBox.TextLength - 1;
        _logBox.Text = text;
        if (force || atEnd)
        {
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }
        else
        {
            _logBox.SelectionStart = Math.Min(selStart, _logBox.TextLength);
            _logBox.SelectionLength = Math.Min(selLength,
                _logBox.TextLength - _logBox.SelectionStart);
            if (_logBox.IsHandleCreated && firstLine > 0)
                SendMessage(_logBox.Handle, EmLineScroll,
                    IntPtr.Zero, (IntPtr)firstLine);
        }
    }

    private void ExportLog()
    {
        using var dialog = new System.Windows.Forms.SaveFileDialog
        {
            Title = "Export audit log",
            Filter = "JSON lines (*.jsonl)|*.jsonl|Text (*.txt)|*.txt",
            FileName = $"mem-audit-log-{DateTime.Now:yyyyMMdd-HHmm}.jsonl"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        bool ok = _audit.ExportTo(dialog.FileName);
        MessageBox.Show(ok
                ? "Audit log exported (rotated log included, oldest first)."
                : "Could not export the audit log.",
            "Mem — Log", MessageBoxButtons.OK,
            ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    // ---------- control UI ----------

    private int SelectedMinutes()
    {
        foreach (var radio in _durationRadios)
            if (radio.Checked && radio.Tag is int minutes)
                return minutes;
        return 30;
    }

    private void EnableControl(int minutes)
    {
        string? error = _bridge.Start(minutes);
        if (error is not null)
        {
            MessageBox.Show(error, "Mem — Control",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        RefreshControlUi();
    }

    private void OnUiTick()
    {
        RefreshControlUi();
        if (_bridge.TryMarkTwoMinuteWarning())
        {
            _warningBalloonActive = true;
            ShowBalloon(BalloonKind.Warning, 8000,
                "Control session ends in about 2 minutes. Click to extend by 15 minutes.",
                ToolTipIcon.Warning);
        }
        // Low-memory mode after a minute hidden in the tray (gaming):
        // scripts/network keep running, unlike a full suspend.
        if (!Visible && _webReady && _web.CoreWebView2 is not null)
        {
            _hiddenSince ??= DateTime.UtcNow;
            if (!_lowMemoryMode &&
                DateTime.UtcNow - _hiddenSince > TimeSpan.FromSeconds(60))
            {
                _lowMemoryMode = true;
                try
                {
                    _web.CoreWebView2.MemoryUsageTargetLevel =
                        CoreWebView2MemoryUsageTargetLevel.Low;
                }
                catch { /* older runtime: keep normal level */ }
            }
            // Item 30 — energy mode: hidden 5+ minutes with no audio
            // and no download suspends the page entirely; showing the
            // window resumes it (OnVisibleChanged). The control bridge
            // does not depend on the page and is unaffected.
            if (!_webSuspended && _activeDownloads == 0 &&
                DateTime.UtcNow - _hiddenSince > TimeSpan.FromMinutes(5) &&
                !_web.CoreWebView2.IsDocumentPlayingAudio &&
                !_web.CoreWebView2.IsSuspended)
            {
                _ = SuspendWebAsync();
            }
        }
        else
        {
            _hiddenSince = null;
            if (_lowMemoryMode && _webReady && _web.CoreWebView2 is not null)
            {
                _lowMemoryMode = false;
                try
                {
                    _web.CoreWebView2.MemoryUsageTargetLevel =
                        CoreWebView2MemoryUsageTargetLevel.Normal;
                }
                catch { /* ignore */ }
            }
        }
        if (Visible && _section == "Log" && ++_logRefreshTick >= 4)
        {
            _logRefreshTick = 0;
            RefreshLog();
        }
    }

    private void RefreshControlUi()
    {
        if (IsDisposed) return;
        var state = _bridge.State;
        var remaining = _bridge.Remaining;
        string countdown = remaining > TimeSpan.Zero
            ? $"  {remaining.Minutes + remaining.Hours * 60:00}:{remaining.Seconds:00}"
            : "";

        // Session-ended notification (expiry or stop while hidden).
        if (_prevControlState is { } prev && prev != ControlState.Off &&
            state == ControlState.Off)
        {
            DrainConfirmQueue();
            ShowBalloon(BalloonKind.Session, 5000,
                "Control session ended. No port is open.", ToolTipIcon.Info);
        }
        if (_prevControlState is { } previous && previous != state)
        {
            _announcer.Announce(state switch
            {
                ControlState.Off => MemStrings.ControlOff,
                ControlState.Waiting => MemStrings.ControlWaiting,
                _ => MemStrings.ControlOn
            });
        }
        _prevControlState = state;
        string uiKey = $"{state}|{countdown}|{_layoutTier}|{_audit.Healthy}|" +
            $"{_bridge.LastFailure}|{_bridge.ListenAddress}";
        if (uiKey == _lastControlUiKey) return;
        _lastControlUiKey = uiKey;
        bool compact = _layoutTier > 0;
        (_statusLabel.Text, _statusLabel.ForeColor) = state switch
        {
            ControlState.Off => (compact ? "● Off" : "● Control: Off", TextDim),
            ControlState.Waiting => (compact
                ? $"● Wait{countdown}"
                : $"● Control: Waiting{countdown}", DotYellow),
            _ => (compact ? $"● On{countdown}" : $"● Control: On{countdown}", DotGreen)
        };
        if (_lastTrayState != state)
        {
            _lastTrayState = state;
            var icon = state switch
            {
                ControlState.Off => _iconOff,
                ControlState.Waiting => _iconWaiting,
                _ => _iconOn
            };
            _tray.Icon = icon;
            Icon = icon;
        }
        _tray.Text = state == ControlState.Off
            ? "Mem"
            : $"Mem — Control {(state == ControlState.Waiting ? "waiting" : "on")}{countdown}";

        bool active = state != ControlState.Off;
        if (_navButtons.TryGetValue("Control", out var controlNav))
        {
            controlNav.StatusDot = state switch
            {
                ControlState.Off => DotGray,
                ControlState.Waiting => DotYellow,
                _ => DotGreen
            };
            controlNav.Countdown = active && remaining > TimeSpan.Zero
                ? $"{remaining.Minutes + remaining.Hours * 60:00}:{remaining.Seconds:00}"
                : null;
            controlNav.Invalidate();
        }
        _extendButton.Visible = active;
        _stopButton.Visible = active;
        _enableButton.Visible = !active;
        _controlExtendButton.Visible = active;
        _controlStopButton.Visible = active;
        foreach (var radio in _durationRadios)
            radio.Enabled = !active;
        if (!active) _warningBalloonActive = false;

        _controlStatus.Text = state switch
        {
            ControlState.Off => "● Control is off",
            ControlState.Waiting => $"● Waiting for pairing{countdown}",
            _ => $"● Control is on{countdown}"
        };
        _controlStatus.ForeColor = state switch
        {
            ControlState.Off => TextDim,
            ControlState.Waiting => DotYellow,
            _ => DotGreen
        };
        _controlDetail.Text = state == ControlState.Off
            ? "No port is open. Enable control only when you want the assistant to help on this PC."
            : $"Listening on {_bridge.ListenAddress}:{ControlBridge.Port} (Tailscale only).\r\n" +
              (state == ControlState.Waiting
                  ? "Waiting for the assistant to connect; you will approve the first connection here."
                  : "Paired. Commands still need your local confirmation.") +
              $"\r\nSession ends at {_bridge.ExpiresAt:HH:mm:ss}.";
        if (_bridge.LastFailure is { } failure)
            _controlDetail.Text += $"\r\n{failure}";
        if (!_audit.Healthy)
            _controlDetail.Text +=
                "\r\nWarning: the audit log could not be written" +
                (_audit.LastError is { } auditError ? $" ({auditError})" : "") +
                ". Dangerous control actions are refused until it recovers.";
        ApplyResponsiveLayout();
    }

    // ---------- local approval prompts (called from bridge threads) ----------

    private Task<bool> RequestPairApprovalAsync(IPAddress source)
    {
        return ShowConfirmAsync(
            "Pairing request",
            "The assistant wants to pair with this PC for the current control session.\n" +
            "Only allow this if you just enabled control and asked for help.",
            $"Source address: {source}",
            timeoutSeconds: 60);
    }

    private Task<bool> RequestConfirmationAsync(string title, string message, string detail)
    {
        return ShowConfirmAsync(title, message, detail, timeoutSeconds: 120);
    }

    private Task<bool> ShowConfirmAsync(
        string title, string message, string detail, int timeoutSeconds)
    {
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void Enqueue()
        {
            if (IsDisposed || !IsHandleCreated)
            {
                completion.TrySetResult(false);
                return;
            }
            _confirmQueue.Enqueue((title, message, detail,
                timeoutSeconds, completion));
            Interlocked.Increment(ref _confirmPending);
            PumpConfirmQueue();
        }
        try
        {
            if (InvokeRequired) BeginInvoke(Enqueue);
            else Enqueue();
        }
        catch { completion.TrySetResult(false); }
        return completion.Task;
    }

    private void PumpConfirmQueue()
    {
        if (_confirmShowing || _confirmQueue.Count == 0) return;
        _confirmShowing = true;
        var (title, message, detail, timeout, completion) =
            _confirmQueue.Dequeue();
        int queuePosition = _confirmPending;
        try
        {
            using var dialog = new ConfirmDialog(title, message, detail,
                timeout, _settings.InterfaceFontSize, queuePosition,
                () => _bridge.Stop("stopped_from_confirm_dialog"));
            _activeConfirm = dialog;
            dialog.ShowDialog(Visible ? this : null);
            completion.TrySetResult(dialog.Allowed);
        }
        catch { completion.TrySetResult(false); }
        finally
        {
            _activeConfirm = null;
            _confirmShowing = false;
            Interlocked.Decrement(ref _confirmPending);
        }
        PumpConfirmQueue();
    }

    /// <summary>Session end: queued requests are denied without
    /// showing, and the open dialog (if any) closes as denied.</summary>
    private void DrainConfirmQueue()
    {
        while (_confirmQueue.Count > 0)
        {
            var item = _confirmQueue.Dequeue();
            Interlocked.Decrement(ref _confirmPending);
            item.Completion.TrySetResult(false);
        }
        _activeConfirm?.CloseAsDenied();
    }

    // ---------- window state ----------

    private void RestoreWindowState()
    {
        Size = new Size(_settings.Width, _settings.Height);
        var saved = new Rectangle(_settings.X, _settings.Y,
            _settings.Width, _settings.Height);
        // Only restore the position if a good part of the window would
        // land on a currently connected screen (monitors get unplugged).
        bool onScreen = Screen.AllScreens.Any(screen =>
        {
            var visible = Rectangle.Intersect(screen.WorkingArea, saved);
            return visible.Width >= 200 && visible.Height >= 100;
        });
        if (onScreen)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(_settings.X, _settings.Y);
        }
        else
        {
            StartPosition = FormStartPosition.CenterScreen;
        }
        if (_settings.Maximized)
            WindowState = FormWindowState.Maximized;
    }

    private void SaveWindowState()
    {
        if (WindowState == FormWindowState.Normal)
        {
            _settings.X = Location.X;
            _settings.Y = Location.Y;
            _settings.Width = Width;
            _settings.Height = Height;
        }
        _settings.Maximized = WindowState == FormWindowState.Maximized;
        _settings.Save();
    }

    private void ToggleBars()
    {
        _settings.BarsHidden = !_settings.BarsHidden;
        _settings.Save();
        ApplyBarsVisibility();
    }

    private void ApplyBarsVisibility()
    {
        // F11 hides the whole sidebar (there is no top bar anymore);
        // the tray menu and F11 bring it back.
        _sideBar.Visible = !_settings.BarsHidden;
        _trayBarsItem.Checked = _settings.BarsHidden;
        if (!_settings.BarsHidden)
            ApplyResponsiveLayout();
    }

    private void ToggleWindow()
    {
        if (Visible && WindowState != FormWindowState.Minimized && _isActive)
        {
            Hide();
        }
        else
        {
            // Visible but behind another app: bring to front instead
            // of hiding (the hotkey means "show me Mem" first).
            Show();
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            EnsureOnScreen();
            Activate();
            BringToFront();
        }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        SaveWindowState();
        if (!_reallyExit && e.CloseReason == CloseReason.UserClosing)
        {
            // Close button hides to tray; Exit lives in the tray menu.
            // A running control session keeps its countdown and stop
            // controls in the tray menu while hidden.
            e.Cancel = true;
            Hide();
            return;
        }
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _urlSaveTimer.Dispose();
        _saveTimer.Stop();
        _saveTimer.Dispose();
        _bridge.Dispose();
        _cursorOverlay?.Dispose();
        _uiTimer.Dispose();
        if (_hotkeyRegistered) UnregisterHotKey(_hotkeyHandle, HotkeyId);
        _tray.Visible = false;
        _tray.Dispose();
        _navToolTip.Dispose();
        foreach (var font in _ownedFonts) font.Dispose();
        _ownedFonts.Clear();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTitleBar.Apply(Handle);
        // Global Ctrl+Shift+M. If another app owns it, registration fails;
        // Settings reports that and the tray menu still works.
        if (_hotkeyRegistered && _hotkeyHandle != Handle)
        {
            UnregisterHotKey(_hotkeyHandle, HotkeyId);
            _hotkeyRegistered = false;
        }
        if (!_hotkeyRegistered)
        {
            _hotkeyRegistered = RegisterHotKey(Handle, HotkeyId,
                ModControl | ModShift | ModNoRepeat, (uint)Keys.M);
            _hotkeyHandle = Handle;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && m.WParam.ToInt32() == HotkeyId)
        {
            ToggleWindow();
            return;
        }
        base.WndProc(ref m);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.F11:
            case Keys.Control | Keys.Shift | Keys.B:
                ToggleBars();
                return true;
            case Keys.Control | Keys.Oemplus:
            case Keys.Control | Keys.Add:
                SetZoom(_settings.Zoom * 1.1);
                return true;
            case Keys.Control | Keys.OemMinus:
            case Keys.Control | Keys.Subtract:
                SetZoom(_settings.Zoom / 1.1);
                return true;
            case Keys.Control | Keys.D0:
            case Keys.Control | Keys.NumPad0:
                SetZoom(AppSettings.DefaultZoom);
                return true;
            case Keys.Control | Keys.D1:
            case Keys.Control | Keys.NumPad1:
                ShowSection("Chat", focusFirst: true);
                return true;
            case Keys.Control | Keys.D2:
            case Keys.Control | Keys.NumPad2:
                ShowSection("Control", focusFirst: true);
                return true;
            case Keys.Control | Keys.D3:
            case Keys.Control | Keys.NumPad3:
                ShowSection("Log", focusFirst: true);
                return true;
            case Keys.Control | Keys.Oemcomma:
                ShowSection("Settings", focusFirst: true);
                return true;
            case Keys.Control | Keys.Home:
                GoHome();
                return true;
            case Keys.Alt | Keys.Left:
                GoBack();
                return true;
            case Keys.Alt | Keys.Right:
                GoForward();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void SetZoom(double zoom)
    {
        _settings.Zoom = Math.Clamp(zoom, 0.25, 5.0);
        _settings.ZoomCustomized = true;
        _settings.Save();
        if (_webReady)
            _web.ZoomFactor = _settings.Zoom;
        if (_section == "Settings")
            RefreshSettingsInfo();
    }

    // ---------- WebView2 ----------

    /// <summary>
    /// Item 33 — every WebView2 setting Mem touches, with its decision:
    /// script on (muse.ai needs it); web messages on (key forwarding,
    /// source-verified); host objects OFF (page gets no .NET bridge);
    /// DevTools OFF; default context menus on but filtered (item 37);
    /// script dialogs intercepted locally, never native; status bar
    /// off (shell shows state); zoom/pinch on (owner's chat zoom);
    /// swipe navigation off (no accidental history jumps); browser
    /// accelerator keys on (F11 etc. are also forwarded by script);
    /// built-in error page off (Mem shows its own retry panel);
    /// reputation checking only in enhanced-security mode (item 32);
    /// password autosave / general autofill follow Settings (item 31);
    /// dark preferred colour scheme; tracking prevention Strict in
    /// enhanced mode, Balanced otherwise; user agent left at the
    /// runtime default so muse.ai sees a normal WebView2.
    /// </summary>
    private void ApplyWebViewPolicy(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.IsScriptEnabled = true;
        settings.IsWebMessageEnabled = true;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = true;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = true;
        settings.IsPinchZoomEnabled = true;
        settings.IsSwipeNavigationEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = true;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsReputationCheckingRequired = _settings.EnhancedSecurityMode;
        settings.IsPasswordAutosaveEnabled = _settings.PasswordAutosave;
        settings.IsGeneralAutofillEnabled = _settings.GeneralAutofill;
        try
        {
            core.Profile.PreferredColorScheme =
                CoreWebView2PreferredColorScheme.Dark;
            core.Profile.IsPasswordAutosaveEnabled = _settings.PasswordAutosave;
            core.Profile.IsGeneralAutofillEnabled = _settings.GeneralAutofill;
            core.Profile.PreferredTrackingPreventionLevel =
                _settings.EnhancedSecurityMode
                    ? CoreWebView2TrackingPreventionLevel.Strict
                    : CoreWebView2TrackingPreventionLevel.Balanced;
        }
        catch
        {
            // Older runtime without profile policy APIs.
        }

        // Item 34 — certificate errors are never click-through-able in
        // Mem: the navigation is cancelled and the owner is told. No
        // AlwaysAllow path exists, whatever the page claims.
        core.ServerCertificateErrorDetected += (_, args) =>
        {
            args.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
            _audit.Write("certificate_error_blocked",
                ("status", args.ErrorStatus.ToString()));
            ShowBalloon(BalloonKind.Info, 8000,
                "Mem blocked a page with a certificate problem " +
                $"({args.ErrorStatus}). The connection was cancelled.",
                ToolTipIcon.Warning);
            _announcer.Announce("Blocked a page with a certificate problem.");
        };
        // Item 34 — HTTP basic-auth and client-certificate prompts are
        // refused outright: Mem never asks for or supplies credentials;
        // muse.ai sign-in happens in the page itself.
        core.BasicAuthenticationRequested += (_, args) =>
        {
            args.Cancel = true;
            _audit.Write("basic_auth_refused");
            ShowBalloon(BalloonKind.Info, 6000,
                "A page asked for a username/password prompt; Mem " +
                "refused it. Sign in through muse.ai itself.",
                ToolTipIcon.Warning);
        };
        core.ClientCertificateRequested += (_, args) =>
        {
            args.Cancel = true;
            _audit.Write("client_certificate_refused");
        };

        // Script dialogs (alert/confirm/prompt) render as Mem's local
        // confirmation instead of a native dialog the page controls.
        // Deny-focused; Enter never accepts.
        core.ScriptDialogOpening += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                bool isAlert = args.Kind ==
                    CoreWebView2ScriptDialogKind.Alert;
                bool allowed = await ShowConfirmAsync(
                    isAlert ? "Message from muse.ai" : "muse.ai asks",
                    args.Message,
                    args.Uri, timeoutSeconds: 60);
                if (allowed) args.Accept();
            }
            catch
            {
                // Dismissed: the page sees a cancelled dialog.
            }
            finally
            {
                deferral.Complete();
            }
        };

        // Item 37 — safe context menu: stock menu minus Inspect
        // (DevTools are off anyway), plus one Mem action. Everything
        // else (copy/paste/select all/back/forward/reload) stays.
        core.ContextMenuRequested += (_, args) =>
        {
            for (int i = args.MenuItems.Count - 1; i >= 0; i--)
            {
                if (args.MenuItems[i].Name == "inspectElement")
                    args.MenuItems.RemoveAt(i);
            }
            try
            {
                if (_webEnv is not null)
                {
                    var copyAddress = _webEnv.CreateContextMenuItem(
                        "Copy page address", null,
                        CoreWebView2ContextMenuItemKind.Command);
                    string address = core.Source;
                    copyAddress.CustomItemSelected += (_, _) =>
                    {
                        try { Clipboard.SetText(address); }
                        catch { /* clipboard busy */ }
                    };
                    args.MenuItems.Add(copyAddress);
                }
            }
            catch
            {
                // Menu still shows without the extra item.
            }
        };
    }

    private Task InitWebViewAsync()
    {
        // Single-flight: concurrent callers share one initialization
        // (no double event subscription / environment race).
        _webInitTask ??= InitWebViewCoreAsync();
        return _webInitTask;
    }

    private async Task InitWebViewCoreAsync()
    {
        var web = _web;
        try
        {
            string userData = Path.Combine(AppSettings.DataDir, "WebView2");
            Directory.CreateDirectory(userData);
            try
            {
                _runtimeVersion = CoreWebView2Environment
                    .GetAvailableBrowserVersionString(userData);
            }
            catch { _runtimeVersion = null; }
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            _webEnv = env;
            if (IsDisposed) return;
            await web.EnsureCoreWebView2Async(env);
            if (IsDisposed || !ReferenceEquals(_web, web)) return;
            var core = web.CoreWebView2;

            ApplyWebViewPolicy(core);
            // Sharpness: with PerMonitorV2 (Program.Main) the WinForms
            // WebView2 control sets its controller RasterizationScale to
            // this monitor's scale factor and tracks monitor changes, so
            // page text renders at native resolution instead of being
            // bitmap-stretched. ZoomFactor stays the user's chat zoom.
            web.ZoomFactor = _settings.Zoom;

            // Tiny key script: forwards exactly the known messages below.
            await core.AddScriptToExecuteOnDocumentCreatedAsync(@"
                window.addEventListener('keydown', function (e) {
                    if (e.key === 'F11' || (e.ctrlKey && e.shiftKey && (e.key === 'B' || e.key === 'b'))) {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:toggle-bars');
                    } else if (e.ctrlKey && (e.key === '+' || e.key === '=')) {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:zoom-in');
                    } else if (e.ctrlKey && e.key === '-') {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:zoom-out');
                    } else if (e.ctrlKey && e.key === '0') {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:zoom-reset');
                    } else if (e.ctrlKey && e.key === '1') {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:nav-chat');
                    } else if (e.ctrlKey && e.key === '2') {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:nav-control');
                    } else if (e.ctrlKey && e.key === '3') {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:nav-log');
                    } else if (e.ctrlKey && e.key === ',') {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:nav-settings');
                    } else if (e.ctrlKey && e.key === 'Home') {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:nav-home');
                    } else if (e.altKey && e.key === 'ArrowLeft') {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:nav-back');
                    } else if (e.altKey && e.key === 'ArrowRight') {
                        e.preventDefault();
                        window.chrome.webview.postMessage('mem:nav-forward');
                    }
                }, true);");

            core.WebMessageReceived += (_, args) =>
            {
                // Source-verified: only a muse.ai page may drive the
                // shell, and only with exact known strings.
                if (!UrlClassifier.IsTrustedMessageSource(args.Source))
                    return;
                switch (args.TryGetWebMessageAsString())
                {
                    case "mem:toggle-bars": ToggleBars(); break;
                    case "mem:zoom-in": SetZoom(_settings.Zoom * 1.1); break;
                    case "mem:zoom-out": SetZoom(_settings.Zoom / 1.1); break;
                    case "mem:zoom-reset": SetZoom(AppSettings.DefaultZoom); break;
                    case "mem:nav-chat": ShowSection("Chat"); break;
                    case "mem:nav-control": ShowSection("Control"); break;
                    case "mem:nav-log": ShowSection("Log"); break;
                    case "mem:nav-settings": ShowSection("Settings"); break;
                    case "mem:nav-home": GoHome(); break;
                    case "mem:nav-back": GoBack(); break;
                    case "mem:nav-forward": GoForward(); break;
                }
            };

            // Explicit permission policy: muse.ai may ask for mic/
            // camera/notifications/clipboard (local dialog, once);
            // everything else is denied without a prompt.
            core.PermissionRequested += async (_, args) =>
            {
                var decision = PermissionPolicy.Decide(
                    args.PermissionKind.ToString(), args.Uri);
                if (decision == PermissionDecision.Deny)
                {
                    args.State = CoreWebView2PermissionState.Deny;
                    return;
                }
                var deferral = args.GetDeferral();
                try
                {
                    bool allowed = await ShowConfirmAsync(
                        "Page permission request",
                        $"muse.ai asks for {args.PermissionKind} access. " +
                        "This applies once, for this request only.",
                        args.Uri, timeoutSeconds: 60);
                    args.State = allowed
                        ? CoreWebView2PermissionState.Allow
                        : CoreWebView2PermissionState.Deny;
                }
                catch
                {
                    args.State = CoreWebView2PermissionState.Deny;
                }
                finally
                {
                    deferral.Complete();
                }
            };

            core.NewWindowRequested += async (_, args) =>
            {
                switch (UrlClassifier.Classify(args.Uri))
                {
                    case UrlKind.Internal:
                    case UrlKind.ChildWindow:
                        // Real child window sharing the profile, so
                        // about:blank sign-in popups keep window.opener.
                        await OpenChildWindowAsync(args);
                        break;
                    case UrlKind.ExternalWeb:
                    case UrlKind.ExternalSchemeAllowed:
                        args.Handled = true;
                        OpenExternalWithFeedback(args.Uri);
                        break;
                    case UrlKind.ExternalSchemeConfirm:
                        args.Handled = true;
                        ConfirmExternalScheme(args.Uri);
                        break;
                    default:
                        args.Handled = true;
                        ShowBalloon(BalloonKind.Info, 5000,
                            "Mem blocked that link type for safety.",
                            ToolTipIcon.Warning);
                        break;
                }
            };

            core.NavigationStarting += (_, args) =>
            {
                switch (UrlClassifier.Classify(args.Uri))
                {
                    case UrlKind.Internal:
                    case UrlKind.ChildWindow:
                        _loadingStrip.Visible = true;
                        _loadingStrip.BringToFront();
                        break;
                    case UrlKind.ExternalWeb:
                    case UrlKind.ExternalSchemeAllowed:
                        // External navigation never swallows the chat:
                        // it opens in the default browser instead.
                        args.Cancel = true;
                        OpenExternalWithFeedback(args.Uri);
                        break;
                    case UrlKind.ExternalSchemeConfirm:
                        args.Cancel = true;
                        ConfirmExternalScheme(args.Uri);
                        break;
                    default:
                        args.Cancel = true;
                        ShowBalloon(BalloonKind.Info, 5000,
                            "Mem blocked that link type for safety.",
                            ToolTipIcon.Warning);
                        break;
                }
            };

            try
            {
                core.LaunchingExternalUriScheme += (_, args) =>
                {
                    switch (UrlClassifier.Classify(args.Uri))
                    {
                        case UrlKind.ExternalSchemeAllowed:
                            break; // mailto:/tel: hand off silently
                        case UrlKind.ExternalSchemeConfirm:
                            args.Cancel = true;
                            ConfirmExternalScheme(args.Uri);
                            break;
                        default:
                            args.Cancel = true;
                            break;
                    }
                };
            }
            catch { /* older runtime without the event */ }

            core.NavigationCompleted += (_, args) =>
            {
                LocalCounters.Navigation();
                _loadingStrip.Visible = false;
                RefreshHistoryButtons();
                if (args.IsSuccess)
                {
                    _errorPanel.Visible = false;
                    _rendererReloadAttempted = false;
                    SaveLastUrl(core.Source);
                }
                else if (args.WebErrorStatus !=
                         CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    ShowPageError(
                        $"Navigation failed ({args.WebErrorStatus}).");
                }
            };

            core.SourceChanged += (_, _) =>
            {
                SaveLastUrl(core.Source);
                RefreshHistoryButtons();
            };
            core.HistoryChanged += (_, _) => RefreshHistoryButtons();

            core.ProcessFailed += (_, args) =>
            {
                LocalCounters.WebProcessFailure();
                if (!ReferenceEquals(_web, web)) return; // stale control
                switch (ProcessFailurePolicy.Decide(
                    args.ProcessFailedKind.ToString(),
                    _rendererReloadAttempted))
                {
                    case ProcessRecovery.ReloadOnce:
                        // Renderer death (often GPU pressure while
                        // gaming): one automatic reload first.
                        _rendererReloadAttempted = true;
                        _loadingStrip.Visible = true;
                        _loadingStrip.BringToFront();
                        try { web.Reload(); }
                        catch { /* error panel via next failure */ }
                        break;
                    case ProcessRecovery.Wait:
                        // Unresponsive is not dead: wait, keep state.
                        _loadingLabel.Text = "Page is busy…";
                        _loadingStrip.Visible = true;
                        _loadingStrip.BringToFront();
                        break;
                    case ProcessRecovery.Ignore:
                        break; // utility/gpu process: page unaffected
                    default:
                        _webReady = false;
                        _webProcessFailed = true;
                        ShowPageError(
                            $"The browser process stopped ({args.ProcessFailedKind}). " +
                            "Retry rebuilds the browser view.");
                        break;
                }
            };

            core.DownloadStarting += (_, args) => HandleDownloadStarting(args);

            // Item 35 — web notifications become tray balloons, only
            // from muse.ai and only when the owner left them on. The
            // page is told the notification was shown; clicking the
            // balloon focuses Mem and reports the click back.
            core.NotificationReceived += (_, args) =>
            {
                args.Handled = true;
                LocalCounters.Notification();
                if (!_settings.NotificationsToTray) return;
                if (!UrlClassifier.IsTrustedMessageSource(args.SenderOrigin))
                    return;
                var notification = args.Notification;
                _pendingNotification = notification;
                string title = notification.Title;
                string body = notification.Body;
                if (title.Length > 80) title = title[..80];
                if (body.Length > 160) body = body[..160];
                try { notification.ReportShown(); } catch { /* gone */ }
                ShowBalloon(BalloonKind.Notification, 8000,
                    string.IsNullOrWhiteSpace(body)
                        ? title : $"{title}\r\n{body}",
                    ToolTipIcon.Info);
                _announcer.Announce($"Notification: {title}");
            };

            // Item 36 — HTML fullscreen: the shell gets out of the way
            // (sidebar hidden, window maximized) and restores exactly
            // the previous state when the page exits fullscreen.
            core.ContainsFullScreenElementChanged += (_, _) =>
            {
                if (core.ContainsFullScreenElement && !_fullscreenActive)
                {
                    _fullscreenActive = true;
                    _preFullscreenState = WindowState;
                    _preFullscreenBarsHidden = _settings.BarsHidden;
                    _sideBar.Visible = false;
                    WindowState = FormWindowState.Maximized;
                }
                else if (!core.ContainsFullScreenElement && _fullscreenActive)
                {
                    _fullscreenActive = false;
                    WindowState = _preFullscreenState;
                    _sideBar.Visible = !_preFullscreenBarsHidden;
                    ApplyResponsiveLayout();
                }
            };

            // Item 38 — browser process monitoring: unexpected browser
            // exit is surfaced + audited instead of a silent dead page;
            // process-set changes refresh the Settings count.
            env.BrowserProcessExited += (_, args) =>
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    LocalCounters.WebProcessFailure();
                    _audit.Write("browser_process_exited",
                        ("kind", args.BrowserProcessExitKind.ToString()));
                    if (!_webProcessFailed)
                        ShowBalloon(BalloonKind.Info, 6000,
                            "The browser process exited " +
                            $"({args.BrowserProcessExitKind}). " +
                            "Use Retry in the chat if the page is stuck.",
                            ToolTipIcon.Warning);
                });
            };
            env.ProcessInfosChanged += (_, _) =>
            {
                if (_section == "Settings" && _settingsBuilt &&
                    !IsDisposed && IsHandleCreated)
                    BeginInvoke(RefreshSettingsInfo);
            };

            _webReady = true;
            _errorPanel.Visible = false;
            RefreshHistoryButtons();
            // Restore the last muse.ai page (validated); home otherwise.
            web.Source = new Uri(AppSettings.IsMuseUrl(_settings.LastUrl)
                ? _settings.LastUrl!
                : "https://muse.ai");
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            _webReady = false;
            _webInitTask = null;
            ShowPageError(
                "Mem could not start the embedded browser. Please make " +
                "sure the Microsoft Edge WebView2 Runtime is installed.\r\n" +
                ex.Message);
        }
    }



    /// <summary>Unified download handling (main + child windows):
    /// executable/script downloads need local confirmation first.</summary>
    private async void HandleDownloadStarting(
        CoreWebView2DownloadStartingEventArgs args)
    {
        string name = Path.GetFileName(args.ResultFilePath);
        if (string.IsNullOrWhiteSpace(name)) name = "download";
        if (DownloadPolicy.NeedsConfirmation(name))
        {
            var deferral = args.GetDeferral();
            try
            {
                bool allowed = await ShowConfirmAsync(
                    "Executable download",
                    "The page wants to download a program or script. " +
                    "Only allow files you expected from a source you trust.",
                    $"{name}\r\n{args.DownloadOperation.Uri}",
                    timeoutSeconds: 60);
                if (!allowed)
                {
                    args.Cancel = true;
                    return;
                }
            }
            catch { args.Cancel = true; return; }
            finally { deferral.Complete(); }
        }
        string downloads = _settings.EffectiveDownloadFolder;
        try { Directory.CreateDirectory(downloads); }
        catch
        {
            downloads = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
        }
        string target = UniquePath(Path.Combine(downloads, name));
        args.ResultFilePath = target;
        args.Handled = true;
        _activeDownloads++;
        LocalCounters.Download();
        args.DownloadOperation.StateChanged += (_, _) =>
        {
            if (args.DownloadOperation.State is
                CoreWebView2DownloadState.Completed or
                CoreWebView2DownloadState.Interrupted)
                _activeDownloads = Math.Max(0, _activeDownloads - 1);
            if (args.DownloadOperation.State ==
                CoreWebView2DownloadState.Completed)
            {
                _downloadBalloonFolder = downloads;
                ShowBalloon(BalloonKind.Download, 4000,
                    $"Download finished: {Path.GetFileName(target)}" +
                    "\r\nClick to open the folder.", ToolTipIcon.Info);
                _announcer.Announce(
                    $"Download finished: {Path.GetFileName(target)}");
            }
            else if (args.DownloadOperation.State ==
                     CoreWebView2DownloadState.Interrupted)
            {
                ShowBalloon(BalloonKind.Info, 4000,
                    $"Download failed: {Path.GetFileName(target)} " +
                    $"({args.DownloadOperation.InterruptReason})",
                    ToolTipIcon.Warning);
            }
        };
    }

    /// <summary>Real child window for muse.ai popups and about:blank
    /// sign-in shells: same profile/environment, dark shell, external
    /// https navigation allowed inside (identity providers), app
    /// protocols still confirmed, dangerous schemes blocked.</summary>
    private async Task OpenChildWindowAsync(
        CoreWebView2NewWindowRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var form = new Form
            {
                Text = "Mem",
                BackColor = Bg,
                ForeColor = TextMain,
                Width = 900,
                Height = 700,
                StartPosition = FormStartPosition.CenterScreen,
                Icon = _iconOff
            };
            var child = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Bg
            };
            // Identity strip: the real host is always visible, so a
            // sign-in popup cannot impersonate another site.
            var identity = new Label
            {
                Dock = DockStyle.Top,
                Height = 30,
                BackColor = BarBg,
                ForeColor = TextMain,
                Font = new Font("Segoe UI Semibold", 10f),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(12, 0, 12, 0),
                Text = "Mem — popup"
            };
            form.Controls.Add(child);
            form.Controls.Add(identity);
            form.Shown += (_, _) => DarkTitleBar.Apply(form.Handle);
            await child.EnsureCoreWebView2Async(_webEnv);
            var core = child.CoreWebView2;
            ApplyWebViewPolicy(core);
            void UpdateIdentity()
            {
                if (form.IsDisposed) return;
                string host = Uri.TryCreate(core.Source, UriKind.Absolute,
                    out var u) ? u.Host : core.Source;
                identity.Text = $"Mem — popup — {host}";
                form.Text = core.DocumentTitle.Length > 0
                    ? $"{core.DocumentTitle} — {host}"
                    : $"Mem — {host}";
            }
            core.DocumentTitleChanged += (_, _) => UpdateIdentity();
            core.SourceChanged += (_, _) => UpdateIdentity();
            UpdateIdentity();
            core.WindowCloseRequested += (_, _) =>
            {
                if (!form.IsDisposed) form.Close();
            };
            core.NavigationStarting += (_, nav) =>
            {
                switch (UrlClassifier.Classify(nav.Uri))
                {
                    case UrlKind.Internal:
                    case UrlKind.ChildWindow:
                    case UrlKind.ExternalWeb:
                        break; // sign-in providers navigate inside
                    case UrlKind.ExternalSchemeAllowed:
                        nav.Cancel = true;
                        OpenExternalWithFeedback(nav.Uri);
                        break;
                    case UrlKind.ExternalSchemeConfirm:
                        nav.Cancel = true;
                        ConfirmExternalScheme(nav.Uri);
                        break;
                    default:
                        nav.Cancel = true;
                        break;
                }
            };
            core.PermissionRequested += (_, perm) =>
            {
                // Child windows never get device permissions silently.
                perm.State = CoreWebView2PermissionState.Deny;
            };
            core.DownloadStarting += (_, dl) => HandleDownloadStarting(dl);
            // Popup windows never raise tray notifications.
            core.NotificationReceived += (_, n) => n.Handled = true;
            core.ProcessFailed += (_, pf) =>
            {
                if (ProcessFailurePolicy.Decide(
                        pf.ProcessFailedKind.ToString(), false) ==
                    ProcessRecovery.Recreate && !form.IsDisposed)
                {
                    ShowBalloon(BalloonKind.Info, 5000,
                        "The popup browser process stopped; the popup was closed.",
                        ToolTipIcon.Warning);
                    form.Close();
                }
            };
            core.NewWindowRequested += async (_, nw) =>
            {
                switch (UrlClassifier.Classify(nw.Uri))
                {
                    case UrlKind.Internal:
                    case UrlKind.ChildWindow:
                        await OpenChildWindowAsync(nw);
                        break;
                    case UrlKind.ExternalWeb:
                    case UrlKind.ExternalSchemeAllowed:
                        nw.Handled = true;
                        OpenExternalWithFeedback(nw.Uri);
                        break;
                    case UrlKind.ExternalSchemeConfirm:
                        nw.Handled = true;
                        ConfirmExternalScheme(nw.Uri);
                        break;
                    default:
                        nw.Handled = true;
                        break;
                }
            };
            try
            {
                core.LaunchingExternalUriScheme += (_, ext) =>
                {
                    switch (UrlClassifier.Classify(ext.Uri))
                    {
                        case UrlKind.ExternalSchemeAllowed:
                            break;
                        case UrlKind.ExternalSchemeConfirm:
                            ext.Cancel = true;
                            ConfirmExternalScheme(ext.Uri);
                            break;
                        default:
                            ext.Cancel = true;
                            break;
                    }
                };
            }
            catch { /* older runtime */ }
            args.NewWindow = core;
            args.Handled = true;
            form.Show(this);
        }
        catch
        {
            args.Handled = true;
            ShowBalloon(BalloonKind.Info, 6000,
                "Mem could not open that popup window.", ToolTipIcon.Warning);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void SaveLastUrl(string? url)
    {
        if (!AppSettings.IsMuseUrl(url)) return;
        if (_settings.LastUrl == url && _pendingLastUrl is null) return;
        // Debounced: SPA navigation fires this constantly; writing
        // settings (twice, with backup) per event is waste.
        _pendingLastUrl = url;
        _urlSaveTimer.Stop();
        _urlSaveTimer.Start();
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

}
