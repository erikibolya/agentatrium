using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// The status projection of the durable single-supervisor lease. <see cref="IsOwner"/> is the
/// process-local view: true only while this process holds an unexpired lease and may schedule work.
/// </summary>
public sealed record SupervisorLeaseSnapshot(
    bool IsOwner,
    string InstanceId,
    string? OwnerId,
    string? WorkerId,
    DateTimeOffset? LeaseExpiresAt,
    DateTimeOffset? AcquiredAt,
    DateTimeOffset? ReleasedAt,
    DateTimeOffset? UpdatedAt,
    string? LastError = null)
{
    /// <summary>True while this instance owns the lease.</summary>
    public bool Active => IsOwner;

    /// <summary>Human-readable owner/passive state for status endpoints.</summary>
    public string State => IsOwner ? "owner" : "passive";
}

/// <summary>
/// Owns the durable single-supervisor lease. The app may run several instances for the web UI and
/// API, but exactly one process may schedule supervisor work at a time. The lease row is a
/// singleton; acquisition and renewal are conditional database statements on the PostgreSQL clock.
/// A second instance stays passive and retries until the owner releases the lease or lets it
/// expire, at which point it takes over.
/// </summary>
/// <remarks>
/// <para>
/// The lease is renewed by a dedicated hosted timer, not by the pool pass. A 30-minute run would
/// otherwise stop the renewal and let another instance take over while the first is still running.
/// Renewal is conditional on the recorded owner and on the lease not having expired, so a process
/// that was paused past the deadline cannot extend its old claim; the next owner may already have
/// taken it.
/// </para>
/// <para>
/// The local <see cref="IsOwner"/> view expires a renewal interval before the database lease does.
/// That safety margin absorbs host clock skew and ensures the worker stops scheduling before another
/// instance is allowed to acquire the same row, instead of briefly overlapping it.
/// </para>
/// <para>
/// The same instance also implements <see cref="IWorktreeMutationAuthority"/> for
/// <see cref="ProjectCheckoutMutationGate"/>: a passive instance must not merge or sync a shared
/// checkout even if a human request reaches its web process.
/// </para>
/// </remarks>
public sealed class SupervisorLeaseService : IHostedService, IWorktreeMutationAuthority, IDisposable
{
    private readonly IDbContextFactory<AtriumDbContext> _factory;
    private readonly IOptions<SupervisorOptions> _options;
    private readonly AtriumInstance _instance;
    private readonly SupervisorSignal _signal;
    private readonly SupervisorState _state;
    private readonly TimeProvider _time;
    private readonly ILogger<SupervisorLeaseService> _logger;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();

    private bool _isOwner;
    private DateTimeOffset _validUntil;
    private SupervisorLeaseSnapshot _snapshot;
    private Task? _loop;
    private bool _started;
    private int _disposed;

    public SupervisorLeaseService(
        IDbContextFactory<AtriumDbContext> factory,
        IOptions<SupervisorOptions> options,
        AtriumInstance instance,
        SupervisorSignal signal,
        SupervisorState state,
        TimeProvider time,
        ILogger<SupervisorLeaseService> logger)
    {
        _factory = factory;
        _options = options;
        _instance = instance;
        _signal = signal;
        _state = state;
        _time = time;
        _logger = logger;
        _snapshot = new SupervisorLeaseSnapshot(
            IsOwner: false,
            InstanceId: instance.Id,
            OwnerId: null,
            WorkerId: options.Value.WorkerId,
            LeaseExpiresAt: null,
            AcquiredAt: null,
            ReleasedAt: null,
            UpdatedAt: null);
    }

    /// <summary>Identity of this app process, the value written as the lease owner.</summary>
    public string InstanceId => _instance.Id;

    private TimeSpan Lease =>
        TimeSpan.FromSeconds(Math.Max(1, _options.Value.SupervisorLeaseSeconds));

    private TimeSpan RenewInterval
    {
        get
        {
            var seconds = Math.Max(1, _options.Value.SupervisorLeaseRenewSeconds);
            return TimeSpan.FromSeconds(Math.Min(seconds, Math.Max(1, Lease.TotalSeconds - 1)));
        }
    }

    /// <summary>
    /// The safety margin kept between the local deadline and the database lease. A second instance
    /// can acquire only after the database lease expires; by then this instance has stopped
    /// scheduling for at least this margin.
    /// </summary>
    private TimeSpan RenewalSafetyMargin
    {
        get
        {
            var requested = RenewInterval;
            var half = TimeSpan.FromTicks(Lease.Ticks / 2);
            return requested < half ? requested : half;
        }
    }

    /// <summary>
    /// Whether this process currently owns the supervisor lease. A local deadline slightly shorter
    /// than the database lease makes the process step back before a takeover is possible.
    /// </summary>
    public bool IsOwner
    {
        get
        {
            lock (_gate)
            {
                if (!_isOwner)
                {
                    return false;
                }

                if (_time.GetUtcNow() < _validUntil)
                {
                    return true;
                }

                // The local safety window elapsed. Step back locally; the lease timer can still
                // renew the same database row if no other process took it over.
                _isOwner = false;
                return false;
            }
        }
    }

    /// <summary>True while this instance may mutate a shared project checkout.</summary>
    public bool CanMutateProjectCheckout => IsOwner;

    /// <summary>The latest lease/status projection. Safe to call from the board or an API read.</summary>
    public SupervisorLeaseSnapshot Snapshot()
    {
        lock (_gate)
        {
            if (_isOwner && _time.GetUtcNow() >= _validUntil)
            {
                _isOwner = false;
                return _snapshot with
                {
                    IsOwner = false,
                    LastError = "The supervisor lease renewal is overdue; this instance is passive."
                };
            }

            return _snapshot with { IsOwner = IsOwner };
        }
    }

    /// <summary>
    /// Starts the renewal/retry timer. Acquisition is attempted once before the timer starts so a
    /// single-instance host can claim on startup; a database failure is logged and retried by the
    /// timer instead of failing host startup.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _logger.LogInformation(
            "Supervisor lease starting for instance {InstanceId} worker {WorkerId}; lease {LeaseSeconds}s, renewal every {RenewSeconds}s.",
            _instance.Id,
            _options.Value.WorkerId,
            Lease.TotalSeconds,
            RenewInterval.TotalSeconds);

        if (await TryAcquireAsync(cancellationToken))
        {
            _logger.LogInformation(
                "Supervisor lease acquired by instance {InstanceId} worker {WorkerId}; this instance schedules supervisor work.",
                _instance.Id,
                _options.Value.WorkerId);
        }
        else
        {
            _logger.LogInformation(
                "Supervisor lease is held by {OwnerId}; instance {InstanceId} worker {WorkerId} is passive and will retry every {RenewSeconds}s.",
                Snapshot().OwnerId,
                _instance.Id,
                _options.Value.WorkerId,
                RenewInterval.TotalSeconds);
        }

        _loop = RunRenewalLoopAsync(_stop.Token);
    }

    /// <summary>
    /// Stops renewal and releases the lease so a graceful restart does not wait for expiry. A crash
    /// skips this path; the expiry is the takeover safety net.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The provider disposed the service before hosting stopped it.
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }

        await ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Tries to take or re-take the lease. Returns true only when this instance now owns it. A
    /// database error is reported as passive and left to the next timer tick; startup must not fail
    /// because the database is briefly unavailable.
    /// </summary>
    public async Task<bool> TryAcquireAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO "SupervisorLeases"
                    ("Id", "OwnerId", "WorkerId", "LeaseExpiresAt", "AcquiredAt", "RenewedAt", "ReleasedAt", "UpdatedAt")
                VALUES
                    ({SupervisorLease.SingletonId}, {_instance.Id}, {_options.Value.WorkerId},
                     now() + {Lease}, now(), now(), NULL, now())
                ON CONFLICT ("Id") DO UPDATE
                SET "OwnerId" = EXCLUDED."OwnerId",
                    "WorkerId" = EXCLUDED."WorkerId",
                    "LeaseExpiresAt" = EXCLUDED."LeaseExpiresAt",
                    "AcquiredAt" = CASE
                        WHEN "SupervisorLeases"."OwnerId" = EXCLUDED."OwnerId"
                             AND "SupervisorLeases"."ReleasedAt" IS NULL
                             AND "SupervisorLeases"."LeaseExpiresAt" > now()
                        THEN "SupervisorLeases"."AcquiredAt"
                        ELSE now()
                    END,
                    "RenewedAt" = now(),
                    "ReleasedAt" = NULL,
                    "UpdatedAt" = now()
                WHERE "SupervisorLeases"."LeaseExpiresAt" <= now()
                   OR "SupervisorLeases"."OwnerId" = EXCLUDED."OwnerId"
                """,
                cancellationToken);

            var row = await ReadRowAsync(db, cancellationToken);
            if (row is not null && string.Equals(row.OwnerId, _instance.Id, StringComparison.Ordinal))
            {
                SetOwned(row);
                return true;
            }

            SetPassive(row, error: null);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Supervisor lease acquisition failed for instance {InstanceId}; remaining passive until the next retry.",
                _instance.Id);
            SetPassive(row: null, error: ex);
            return false;
        }
    }

    /// <summary>
    /// Extends the lease only while this instance still owns an unexpired row. Returns false and
    /// steps back when another process has taken over or the row has expired.
    /// </summary>
    public async Task<bool> RenewAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var now = _time.GetUtcNow();
            var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "SupervisorLeases"
                SET "LeaseExpiresAt" = now() + {Lease},
                    "RenewedAt" = now(),
                    "UpdatedAt" = now()
                WHERE "Id" = {SupervisorLease.SingletonId}
                  AND "OwnerId" = {_instance.Id}
                  AND "ReleasedAt" IS NULL
                  AND "LeaseExpiresAt" > now()
                """,
                cancellationToken);

            var row = await ReadRowAsync(db, cancellationToken);
            if (rows == 1 &&
                row is not null &&
                string.Equals(row.OwnerId, _instance.Id, StringComparison.Ordinal))
            {
                SetOwned(row);
                return true;
            }

            SetPassive(row, error: null);
            _logger.LogWarning(
                "Supervisor lease renewal for instance {InstanceId} worker {WorkerId} lost at {Now:O}; this instance is now passive. Current owner: {OwnerId}.",
                _instance.Id,
                _options.Value.WorkerId,
                now,
                row?.OwnerId);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Supervisor lease renewal failed for instance {InstanceId}; remaining passive until the next retry.",
                _instance.Id);
            SetPassive(row: null, error: ex);
            return false;
        }
    }

    /// <summary>
    /// Releases the lease if this instance still owns it. Idempotent and safe on shutdown; a lease
    /// that was already taken over is never released by the old owner.
    /// </summary>
    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "SupervisorLeases"
                SET "ReleasedAt" = now(),
                    "LeaseExpiresAt" = now(),
                    "UpdatedAt" = now()
                WHERE "Id" = {SupervisorLease.SingletonId}
                  AND "OwnerId" = {_instance.Id}
                  AND "ReleasedAt" IS NULL
                """,
                cancellationToken);

            var row = await ReadRowAsync(db, cancellationToken);
            SetPassive(row, error: null);
            if (rows == 1)
            {
                _logger.LogInformation(
                    "Supervisor lease released by instance {InstanceId} worker {WorkerId}.",
                    _instance.Id,
                    _options.Value.WorkerId);
            }
            else
            {
                _logger.LogDebug(
                    "Supervisor lease release for instance {InstanceId} was a no-op; current owner is {OwnerId}.",
                    _instance.Id,
                    row?.OwnerId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Supervisor lease release failed for instance {InstanceId}; the lease will expire instead.",
                _instance.Id);
            SetPassive(row: null, error: ex);
        }
    }

    private async Task RunRenewalLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RenewInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (IsOwner)
                {
                    await RenewAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await TryAcquireAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Supervisor lease renewal loop stopped unexpectedly for instance {InstanceId}.",
                _instance.Id);
        }
    }

    private static async Task<SupervisorLease?> ReadRowAsync(
        AtriumDbContext db,
        CancellationToken cancellationToken)
    {
        return await db.SupervisorLeases
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.Id == SupervisorLease.SingletonId,
                cancellationToken);
    }

    private void SetOwned(SupervisorLease row)
    {
        SupervisorLeaseSnapshot snapshot;
        bool becameOwner;
        lock (_gate)
        {
            becameOwner = !_isOwner;
            _isOwner = true;
            _validUntil = _time.GetUtcNow() + Lease - RenewalSafetyMargin;
            _snapshot = new SupervisorLeaseSnapshot(
                IsOwner: true,
                InstanceId: _instance.Id,
                OwnerId: row.OwnerId,
                WorkerId: row.WorkerId,
                LeaseExpiresAt: row.LeaseExpiresAt,
                AcquiredAt: row.AcquiredAt,
                ReleasedAt: row.ReleasedAt,
                UpdatedAt: row.UpdatedAt);
            snapshot = _snapshot;
        }

        _state.SetLease(snapshot);
        if (becameOwner)
        {
            _signal.Signal();
        }
    }

    private void SetPassive(SupervisorLease? row, Exception? error)
    {
        SupervisorLeaseSnapshot snapshot;
        bool wasOwner;
        lock (_gate)
        {
            wasOwner = _isOwner;
            _isOwner = false;
            _validUntil = default;
            var previous = _snapshot;
            _snapshot = new SupervisorLeaseSnapshot(
                IsOwner: false,
                InstanceId: _instance.Id,
                OwnerId: row?.OwnerId ?? previous.OwnerId,
                WorkerId: row?.WorkerId ?? previous.WorkerId ?? _options.Value.WorkerId,
                LeaseExpiresAt: row?.LeaseExpiresAt ?? previous.LeaseExpiresAt,
                AcquiredAt: row?.AcquiredAt ?? previous.AcquiredAt,
                ReleasedAt: row?.ReleasedAt ?? previous.ReleasedAt,
                UpdatedAt: row?.UpdatedAt ?? previous.UpdatedAt,
                LastError: error?.Message);
            snapshot = _snapshot;
        }

        _state.SetLease(snapshot);
        if (wasOwner)
        {
            _signal.Signal();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _stop.Dispose();
    }
}
