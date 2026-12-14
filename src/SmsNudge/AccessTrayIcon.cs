using System.Diagnostics;
using System.Drawing;

namespace SmsNudge;

internal sealed class AccessTrayIcon : IDisposable
{
    public event Action? ExitRequested;

    private readonly NotifyIcon _icon;
    private readonly UpdateMonitor _monitor;
    private readonly DedupeStore _dedupe;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _runtimeItem;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly ContextMenuStrip _menu;
    private readonly AppConfig _config;
    private volatile string? _latestStatus;
    private volatile RuntimeHealthReport? _latestHealth;
    private readonly EventWaitHandle _shutdownSignal;

    public AccessTrayIcon(AppConfig config, EventWaitHandle shutdownSignal)
    {
        _config = config;
        _shutdownSignal = shutdownSignal;
        var configDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SMS-autodesk-access-nudge");
        _dedupe = new DedupeStore(Path.Combine(configDir, "notified-state.json"));
        var reader = new AccessStateReader();
        var interval = TimeSpan.FromMinutes(Math.Max(1, config.PollIntervalMinutes));

        _statusItem = new ToolStripMenuItem("Checking…") { Enabled = false };
        _runtimeItem = new ToolStripMenuItem("Autodesk runtime: checking…") { Enabled = false };
        _runtimeItem.Click += (_, _) => PromptRuntimeRepair();
        _autostartItem = new ToolStripMenuItem("Start with Windows")
        {
            Checked = AutoStart.IsEnabled()
        };
        _autostartItem.Click += (_, _) =>
        {
            if (AutoStart.IsEnabled()) AutoStart.Disable();
            else if (Environment.ProcessPath is { } exePath) AutoStart.Enable(exePath);
            _autostartItem.Checked = AutoStart.IsEnabled();
        };

        var menu = new ContextMenuStrip();
        _menu = menu;
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_runtimeItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open Autodesk Access", null, (_, _) => ProductPaths.LaunchAutodeskAccess());
        menu.Items.Add("Open notification settings", null, (_, _) =>
            Process.Start(new ProcessStartInfo("ms-settings:notifications") { UseShellExecute = true }));
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke());
        menu.Opening += (_, _) =>
        {
            ApplyStatusToMenu();
            if (_latestHealth is { } health) ApplyRuntimeToMenu(health);
        };

        _icon = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "SMS Autodesk Access Nudge",
            ContextMenuStrip = menu,
            Visible = false
        };
        _icon.DoubleClick += (_, _) => ProductPaths.LaunchAutodeskAccess();

        _monitor = new UpdateMonitor(reader, _dedupe, interval, status =>
        {
            _latestStatus = status;
            try
            {
                _icon.Text = status;
            }
            catch { }
            ApplyStatusToMenu();
            NudgeLogger.Info($"Status: {status}");
        }, timing: config.Timing, filter: u => config.MatchesPlc(u.Plc), onHealth: OnRuntimeHealth);
    }

    private void OnRuntimeHealth(RuntimeHealthReport health)
    {
        _latestHealth = health;
        try
        {
            _menu.BeginInvoke(() => ApplyRuntimeToMenu(health));
        }
        catch { }
    }

    // Only actionable states are clickable: a healthy runtime is reported for
    // confidence, not offered as a repair target.
    private void ApplyRuntimeToMenu(RuntimeHealthReport health)
    {
        _runtimeItem.Text = health.Severity switch
        {
            RuntimeSeverity.NeedsRepair => $"Autodesk runtime needs repair — {health.Detail}",
            RuntimeSeverity.Warning => $"Autodesk runtime out of sync — {health.Detail}",
            RuntimeSeverity.Healthy => $"Autodesk runtime OK — {health.Detail}",
            _ => "Autodesk runtime: unknown"
        };
        _runtimeItem.Enabled = health.NeedsAttention;
    }

    private void PromptRuntimeRepair()
    {
        var script = RuntimeRepairLauncher.FindScript(_config.RepairScriptPath);
        if (script is null)
        {
            MessageBox.Show(
                $"Could not find {RuntimeRepairLauncher.ScriptFileName}.\n\n" +
                "Reinstall SMS Autodesk Access Nudge, or set RepairScriptPath in config.json.",
                "SMS Autodesk Access Nudge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var detail = _latestHealth?.Detail;
        if (string.IsNullOrEmpty(detail)) detail = "unknown";
        var confirm = MessageBox.Show(
            "Repair the Microsoft Visual C++ 2015-2022 runtime?\n\n" +
            $"Detected: {detail}\n\n" +
            "Close all Autodesk products (Revit, AutoCAD, Autodesk Access, Desktop Connector) first.\n" +
            "Windows will ask for administrator approval.",
            "SMS Autodesk Access Nudge",
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.OK) return;

        var result = RuntimeRepairLauncher.Launch(script);
        if (result == RepairLaunchResult.Failed)
            MessageBox.Show("The repair script could not be started. See nudge.log for details.",
                "SMS Autodesk Access Nudge", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    // Called from the monitor's background thread and again when the menu
    // opens. BeginInvoke marshals to the UI thread when the menu handle
    // exists; if it does not yet, the Opening handler re-applies the latest
    // status on open.
    private void ApplyStatusToMenu()
    {
        if (_latestStatus is not { } status) return;
        try
        {
            _menu.BeginInvoke(() => _statusItem.Text = status);
        }
        catch { }
    }

    private Icon LoadAppIcon()
    {
        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "assets", "app-icon.ico");
            if (File.Exists(icoPath))
                return new Icon(icoPath);
            if (Environment.ProcessPath is { } exe)
                return Icon.ExtractAssociatedIcon(exe) ?? SystemIcons.Application;
        }
        catch (Exception ex)
        {
            NudgeLogger.Error("Falling back to system icon", ex);
        }
        return SystemIcons.Application;
    }

    public bool Visible
    {
        get => _icon.Visible;
        set => _icon.Visible = value;
    }

    public void Start()
    {
        _monitor.Start();
        Task.Run(WaitForShutdownSignal);
    }

    private void WaitForShutdownSignal()
    {
        try
        {
            _shutdownSignal.WaitOne();
            ExitRequested?.Invoke();
        }
        catch { }
    }

    public void Dispose()
    {
        _monitor.Dispose();
        _icon.Dispose();
    }
}

