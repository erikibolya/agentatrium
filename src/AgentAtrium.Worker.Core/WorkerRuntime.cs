using System.Reflection;
using System.Runtime.InteropServices;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

public enum WorkerRuntimeState
{
    Stopped,
    Starting,
    Online,
    Error
}

/// <summary>What the tray icon and settings window display.</summary>
public sealed record WorkerRuntimeStatus(
    WorkerRuntimeState State,
    string Message,
    Guid? WorkerId = null,
    string? WorkerName = null,
    IReadOnlyList<WorkerRepositoryInfo>? Repositories = null,
    DateTimeOffset? LastHeartbeatAt = null,
    string? LastError = null)
{
    public bool IsOnline => State == WorkerRuntimeState.Online;
}

/// <summary>
/// Periodic worker heartbeat. This slice only registers presence and repositories; task claiming
/// and execution are the next worker-fabric slice.
/// </summary>
public sealed class WorkerRuntime : IAsyncDisposable
{
    private readonly Func<WorkerConfig, IWorkerApiClient> _clientFactory;
    private readonly SemaphoreSlim _beatGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private IWorkerApiClient? _client;
    private WorkerConfig? _config;

    public WorkerRuntime(Func<WorkerConfig, IWorkerApiClient>? clientFactory = null)
    {
        _clientFactory = clientFactory ?? WorkerApiClient.Create;
        Status = new WorkerRuntimeStatus(WorkerRuntimeState.Stopped, "Not connected.");
    }

    public event Action<WorkerRuntimeStatus>? StatusChanged;

    public WorkerRuntimeStatus Status { get; private set; }

    public async Task StartAsync(WorkerConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await StopAsync();
        _config = config.Clone();

        if (!config.IsConfigured)
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "Server URL, worker token and repository root are required.",
                LastError: "Configuration is incomplete."));
            return;
        }

        if (!Directory.Exists(config.RepoRoot))
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                $"Repository root '{config.RepoRoot}' does not exist.",
                LastError: "Repository root is missing."));
            return;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            _client = _clientFactory(_config);
        }
        catch (Exception ex)
        {
            _cts.Dispose();
            _cts = null;
            _config = null;
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "The worker client could not be created.",
                LastError: ex.Message));
            return;
        }

        SetStatus(new WorkerRuntimeStatus(
            WorkerRuntimeState.Starting,
            "Connecting to the Atrium server…",
            Repositories: RepoScanner.Scan(_config.RepoRoot)));
        _loop = RunAsync(_cts.Token);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var loop = _loop;
        _cts = null;
        _loop = null;

        if (cts is not null)
        {
            await cts.CancelAsync();
            if (loop is not null)
            {
                try
                {
                    await loop;
                }
                catch (OperationCanceledException)
                {
                    // Expected shutdown.
                }
            }

            cts.Dispose();
        }

        _client?.Dispose();
        _client = null;
        _config = null;
        SetStatus(new WorkerRuntimeStatus(WorkerRuntimeState.Stopped, "Stopped."));
    }

    /// <summary>Send one heartbeat now; used by the tray's "Send heartbeat" action.</summary>
    public async Task HeartbeatNowAsync(CancellationToken cancellationToken = default)
    {
        if (_client is null || _config is null)
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "The worker is not started.",
                LastError: "Not started."));
            return;
        }

        await BeatAsync(_client, _config, cancellationToken);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(_config?.HeartbeatSeconds ?? 30, 5, 3600));
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_client is { } client && _config is { } config)
                {
                    await BeatAsync(client, config, cancellationToken);
                }

                if (!await timer.WaitForNextTickAsync(cancellationToken))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal stop.
        }
        catch (Exception ex)
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "The heartbeat loop stopped unexpectedly.",
                LastError: ex.Message));
        }
    }

    private async Task BeatAsync(
        IWorkerApiClient client,
        WorkerConfig config,
        CancellationToken cancellationToken)
    {
        await _beatGate.WaitAsync(cancellationToken);
        try
        {
            var repositories = RepoScanner.Scan(config.RepoRoot);
            var request = new WorkerHeartbeatRequest(
                Environment.MachineName,
                RuntimeInformation.OSDescription,
                Assembly.GetExecutingAssembly().GetName().Version?.ToString(3),
                repositories);

            var response = await client.HeartbeatAsync(request, cancellationToken);
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Online,
                $"Connected as {response.Name}.",
                response.WorkerId,
                response.Name,
                repositories,
                DateTimeOffset.UtcNow));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "Heartbeat failed; retrying.",
                _config?.Token is null ? null : Status.WorkerId,
                Status.WorkerName,
                Status.Repositories,
                Status.LastHeartbeatAt,
                ex.Message));
        }
        finally
        {
            _beatGate.Release();
        }
    }

    private void SetStatus(WorkerRuntimeStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(status);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _beatGate.Dispose();
    }
}
