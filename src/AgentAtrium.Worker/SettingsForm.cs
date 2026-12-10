using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Worker;

/// <summary>Connection settings and live heartbeat status for one worker machine.</summary>
public sealed class SettingsForm : Form
{
    private readonly TrayApplicationContext _context;
    private WorkerConfig _config;
    private readonly TextBox _server;
    private readonly TextBox _token;
    private readonly TextBox _repoRoot;
    private readonly TextBox _openCodeUrl;
    private readonly TextBox _openCodeUsername;
    private readonly TextBox _openCodePassword;
    private readonly TextBox _serverPathPrefix;
    private readonly TextBox _localPathPrefix;
    private readonly NumericUpDown _heartbeatSeconds;
    private readonly NumericUpDown _openCodeConcurrency;
    private readonly Label _status;
    private readonly Label _detail;
    private readonly TextBox _log;

    public SettingsForm(TrayApplicationContext context, WorkerConfig config)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(config);
        _context = context;
        // Keep every stored setting the form does not edit (self-update paths, dotnet path and
        // build configuration) so "Save & start" cannot erase them.
        _config = config.Clone();

        Text = "AgentAtrium Worker";
        Width = 620;
        Height = 560;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(520, 500);

        _server = Input(config.ServerUrl);
        _token = Input(config.Token);
        _token.UseSystemPasswordChar = true;
        _repoRoot = Input(config.RepoRoot);
        _openCodeUrl = Input(config.OpenCodeUrl);
        _openCodeUsername = Input(config.OpenCodeUsername);
        _openCodePassword = Input(config.OpenCodePassword);
        _openCodePassword.UseSystemPasswordChar = true;
        var mapping = config.PathMappings.FirstOrDefault();
        _serverPathPrefix = Input(mapping?.ServerPrefix ?? string.Empty);
        _localPathPrefix = Input(mapping?.LocalPrefix ?? string.Empty);
        _heartbeatSeconds = new NumericUpDown
        {
            Minimum = 5,
            Maximum = 3600,
            Value = Math.Clamp(config.HeartbeatSeconds, 5, 3600),
            Dock = DockStyle.Fill
        };
        _openCodeConcurrency = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 64,
            Value = Math.Clamp(config.OpenCodeConcurrency, 1, 64),
            Dock = DockStyle.Fill
        };

        var browse = new Button { Text = "Browse…", AutoSize = true };
        browse.Click += (_, _) => BrowseRepoRoot();

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 3,
            Padding = new Padding(16, 16, 16, 8)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        AddRow(layout, "Server URL", _server);
        AddRow(layout, "Worker token", _token);
        var repoRow = AddRow(layout, "Repository root", _repoRoot);
        layout.Controls.Add(browse, 2, repoRow);
        AddRow(layout, "OpenCode URL", _openCodeUrl);
        AddRow(layout, "OpenCode user", _openCodeUsername);
        AddRow(layout, "OpenCode password", _openCodePassword);
        AddRow(layout, "Server path prefix", _serverPathPrefix);
        AddRow(layout, "Local path prefix", _localPathPrefix);
        AddRow(layout, "Heartbeat (s)", _heartbeatSeconds);
        AddRow(layout, "OpenCode lanes (start)", _openCodeConcurrency);

        var save = new Button { Text = "Save & start", AutoSize = true };
        save.Click += async (_, _) => await SaveAndStartAsync();
        var stop = new Button { Text = "Stop", AutoSize = true };
        stop.Click += async (_, _) => await _context.StopAsync();
        var beat = new Button { Text = "Send heartbeat now", AutoSize = true };
        beat.Click += async (_, _) => await _context.HeartbeatNowAsync();
        var close = new Button { Text = "Close", AutoSize = true };
        close.Click += (_, _) => Close();

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(16, 0, 16, 8)
        };
        buttons.Controls.AddRange([save, stop, beat, close]);

        _status = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Padding = new Padding(16, 4, 16, 0)
        };
        _detail = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(16, 2, 16, 8)
        };
        _log = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Height = 120
        };
        var logHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 0, 16, 16) };
        logHost.Controls.Add(_log);

        Controls.Add(logHost);
        Controls.Add(_detail);
        Controls.Add(_status);
        Controls.Add(buttons);
        Controls.Add(layout);

        UpdateStatus(_context.Runtime.Status);
    }

    public void UpdateStatus(WorkerRuntimeStatus status)
    {
        if (InvokeRequired)
        {
            BeginInvoke(new Action(() => UpdateStatus(status)));
            return;
        }

        _status.Text = status.ActiveCommand is { Length: > 0 } command
            ? $"{status.State}: running {command}"
            : $"{status.State}: {status.Message}";
        _status.ForeColor = status.State switch
        {
            WorkerRuntimeState.Online => Color.ForestGreen,
            WorkerRuntimeState.Error => Color.Firebrick,
            _ => SystemColors.ControlText
        };

        var repositories = status.Repositories is { Count: > 0 }
            ? string.Join(", ", status.Repositories.Select(repository => repository.Name))
            : "none";
        _detail.Text = status.LastHeartbeatAt is { } beat
            ? $"Last heartbeat {beat.ToLocalTime():HH:mm:ss} · repositories: {repositories}"
            : $"Repositories: {repositories}";

        if (status.LastError is { Length: > 0 } error)
        {
            AppendLog($"error: {error}");
        }
        else if (status.State == WorkerRuntimeState.Online)
        {
            AppendLog($"{DateTime.Now:HH:mm:ss} {status.Message}");
        }
    }

    private async Task SaveAndStartAsync()
    {
        var pathMappings = new List<WorkerPathMapping>();
        if (!string.IsNullOrWhiteSpace(_serverPathPrefix.Text) &&
            !string.IsNullOrWhiteSpace(_localPathPrefix.Text))
        {
            pathMappings.Add(new WorkerPathMapping(_serverPathPrefix.Text, _localPathPrefix.Text));
        }

        var config = new WorkerSettingsEdit(
            ServerUrl: _server.Text,
            Token: _token.Text,
            RepoRoot: _repoRoot.Text,
            OpenCodeUrl: _openCodeUrl.Text,
            OpenCodeUsername: _openCodeUsername.Text,
            OpenCodePassword: _openCodePassword.Text,
            HeartbeatSeconds: (int)_heartbeatSeconds.Value,
            OpenCodeConcurrency: (int)_openCodeConcurrency.Value,
            PathMappings: pathMappings)
            .ApplyTo(_config);

        if (!config.IsConfigured)
        {
            MessageBox.Show(
                this,
                "Server URL, worker token and repository root are required.",
                "AgentAtrium Worker",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        if (!Directory.Exists(config.RepoRoot))
        {
            MessageBox.Show(
                this,
                "The repository root does not exist.",
                "AgentAtrium Worker",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        await _context.StartAsync(config);
        // The store now holds this config; a later save must merge onto it, not the stale snapshot.
        _config = config.Clone();
        AppendLog($"{DateTime.Now:HH:mm:ss} settings saved; worker starting");
    }

    private void BrowseRepoRoot()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose the folder that contains your git repositories",
            SelectedPath = Directory.Exists(_repoRoot.Text) ? _repoRoot.Text : string.Empty
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _repoRoot.Text = dialog.SelectedPath;
        }
    }

    private void AppendLog(string line)
    {
        if (InvokeRequired)
        {
            BeginInvoke(new Action(() => AppendLog(line)));
            return;
        }

        _log.AppendText(line + Environment.NewLine);
        if (_log.Lines.Length > 200)
        {
            _log.Lines = _log.Lines[^200..];
        }
    }

    private static TextBox Input(string value) => new()
    {
        Text = value,
        Dock = DockStyle.Fill
    };

    private static int AddRow(TableLayoutPanel layout, string label, Control input)
    {
        var row = layout.RowCount++;
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Padding = new Padding(0, 6, 8, 0)
        }, 0, row);
        layout.Controls.Add(input, 1, row);
        return row;
    }
}
