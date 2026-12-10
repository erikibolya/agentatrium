using System.Diagnostics;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Worker;

/// <summary>The Windows tray shell around the worker heartbeat runtime.</summary>
public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly WorkerConfigStore _store = new();
    private readonly WorkerRuntime _runtime = new();
    private readonly SynchronizationContext _sync;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _heartbeatItem;
    private SettingsForm? _settings;
    private WorkerRuntimeState _lastState;

    public TrayApplicationContext()
    {
        _sync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _statusItem = new ToolStripMenuItem("Not connected") { Enabled = false };
        _heartbeatItem = new ToolStripMenuItem("Send heartbeat now", null, async (_, _) => await HeartbeatNowAsync());
        var settingsItem = new ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings());
        var openItem = new ToolStripMenuItem("Open Atrium", null, (_, _) => OpenServer());
        var exitItem = new ToolStripMenuItem("Exit", null, (_, _) => ExitThread());

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_heartbeatItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "AgentAtrium Worker — starting",
            Visible = true,
            ContextMenuStrip = menu
        };
        _icon.DoubleClick += (_, _) => ShowSettings();

        _runtime.StatusChanged += OnStatusChanged;
        _runtime.RestartRequested += OnRestartRequested;

        var config = _store.Load();
        if (config.IsConfigured)
        {
            _ = StartAsync(config);
        }
        else
        {
            ShowSettings();
        }
    }

    public WorkerRuntime Runtime => _runtime;

    public WorkerConfigStore Store => _store;

    public async Task StartAsync(WorkerConfig config)
    {
        try
        {
            await _store.SaveAsync(config);
            await _runtime.StartAsync(config, WorkerCommandRuntimeOptions.FromConfig(config));
        }
        catch (Exception ex)
        {
            UpdateStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "The worker could not start.",
                LastError: ex.Message));
        }
    }

    public async Task StopAsync()
    {
        await _runtime.StopAsync();
    }

    public async Task HeartbeatNowAsync()
    {
        try
        {
            await _runtime.HeartbeatNowAsync();
        }
        catch (Exception ex)
        {
            UpdateStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "Heartbeat failed.",
                LastError: ex.Message));
        }
    }

    public void ShowSettings()
    {
        if (_settings is { IsDisposed: false })
        {
            _settings.Activate();
            return;
        }

        _settings = new SettingsForm(this, _store.Load());
        _settings.FormClosed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    private void OnStatusChanged(WorkerRuntimeStatus status) =>
        _sync.Post(_ => UpdateStatus(status), null);

    private void OnRestartRequested() =>
        // The detached applier is waiting for this process to exit. End the tray loop so the
        // applier can swap the staged build and start the new worker.
        _sync.Post(_ => ExitThread(), null);

    private void UpdateStatus(WorkerRuntimeStatus status)
    {
        var previous = _lastState;
        _lastState = status.State;
        _statusItem.Text = status.ActiveCommand is { Length: > 0 } command
            ? $"{status.State}: running {command}"
            : $"{status.State}: {status.Message}";
        _heartbeatItem.Enabled = status.State is WorkerRuntimeState.Online or WorkerRuntimeState.Error;
        _icon.Text = Truncate($"AgentAtrium Worker — {status.State}", 63);

        if (status.State == WorkerRuntimeState.Error &&
            previous != WorkerRuntimeState.Error &&
            status.LastError is { Length: > 0 } error)
        {
            _icon.ShowBalloonTip(
                5000,
                "AgentAtrium Worker",
                Truncate(error, 250),
                ToolTipIcon.Warning);
        }

        _settings?.UpdateStatus(status);
    }

    private void OpenServer()
    {
        var url = _store.Load().ServerUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _runtime.StatusChanged -= OnStatusChanged;
            _runtime.RestartRequested -= OnRestartRequested;
            _settings?.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            _runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        base.Dispose(disposing);
    }
}
