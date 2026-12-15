using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>Result of creating a worker. The raw token is returned once and never stored.</summary>
public sealed record WorkerCreateResult(WorkerView? Worker, string? Token, string? Error)
{
    public bool Succeeded => Worker is not null && !string.IsNullOrWhiteSpace(Token) && Error is null;
}

/// <summary>Result of a registry mutation such as revoke.</summary>
public sealed record WorkerMutationResult(WorkerView? Worker, string? Error)
{
    public bool Succeeded => Worker is not null && Error is null;
}

/// <summary>
/// Server-side worker registry and heartbeat. The token is hashed at rest; a worker only reports
/// identity, machine details and the repositories it can see. Task claims are a later slice.
/// </summary>
public sealed class WorkerRegistryService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IProjectAccess? access = null,
    IPlatformBuildIdentity? buildIdentity = null)
{
    private const int MaxNameLength = 120;
    private const int MaxRepositoryCount = 50;
    private const int MaxRepositoryKeyLength = 200;
    private const int MaxRepositoryNameLength = 200;
    private const int MaxRepositoryPathLength = 1024;

    /// <summary>The commit every worker is expected to run. The platform always compares against itself.</summary>
    private string? ExpectedBuildCommit =>
        (buildIdentity ?? PlatformBuildIdentity.Instance).Commit;

    public async Task<IReadOnlyList<WorkerView>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return [];
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var workers = await db.Workers
            .AsNoTracking()
            .OrderBy(worker => worker.CreatedAt)
            .ThenBy(worker => worker.Id)
            .ToListAsync(cancellationToken);

        return workers.Select(worker => ToView(worker, now, ExpectedBuildCommit)).ToArray();
    }

    public async Task<WorkerView?> GetAsync(Guid workerId, CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
        return worker is null ? null : ToView(worker, time.GetUtcNow(), ExpectedBuildCommit);
    }

    public async Task<WorkerCreateResult> CreateAsync(
        string? name,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return new WorkerCreateResult(null, null, UiText.Messages.AdminOnly);
        }

        var cleaned = name?.Trim() ?? string.Empty;
        if (cleaned.Length == 0 || cleaned.Length > MaxNameLength)
        {
            return new WorkerCreateResult(
                null,
                null,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Workers.NameInvalid, MaxNameLength));
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (await db.Workers.AnyAsync(
                row => row.Name.ToLower() == cleaned.ToLower(),
                cancellationToken))
        {
            return new WorkerCreateResult(
                null,
                null,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Workers.NameTaken, cleaned));
        }

        var token = WorkerTokens.Create();
        var worker = new Core.Domain.WorkerNode
        {
            Name = cleaned,
            TokenHash = WorkerTokens.Hash(token),
            RepositoriesJson = "[]",
            CapabilitiesJson = """["worker"]""",
            PathMappingsJson = "[]",
            CreatedAt = time.GetUtcNow()
        };

        db.Workers.Add(worker);
        await db.SaveChangesAsync(cancellationToken);

        return new WorkerCreateResult(ToView(worker, time.GetUtcNow(), ExpectedBuildCommit), token, null);
    }

    /// <summary>
    /// Sets or clears the operator's session cap for a worker. The override is a maximum lower than
    /// the hardware recommendation; an attempt to raise it is rejected instead of silently widening
    /// the machine. Clearing it returns to the recommendation (or the conservative no-profile
    /// default). Both values stay on the card so nothing changes without being visible.
    /// </summary>
    public async Task<WorkerMutationResult> SetCapacityOverrideAsync(
        Guid workerId,
        int? overrideSessions,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return new WorkerMutationResult(null, UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers.SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
        if (worker is null)
        {
            return new WorkerMutationResult(null, UiText.Workers.Gone);
        }

        var hardware = ParseHardware(worker.HardwareProfileJson);
        var recommendation = WorkerHardwareCapacity.Recommend(hardware, overrideSessions);
        var maximum = recommendation.RecommendedSessions;

        if (overrideSessions is { } requested &&
            (requested < WorkerHardwareCapacity.MinimumSessions || requested > maximum))
        {
            return new WorkerMutationResult(
                null,
                string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    UiText.Workers.CapacityOverrideInvalid,
                    WorkerHardwareCapacity.MinimumSessions,
                    maximum));
        }

        worker.SessionCapacityOverride = overrideSessions is > 0 ? overrideSessions : null;
        // A worker without a profile keeps its recommendation null; the conservative effective
        // default is still stored so the persisted cap matches what the scheduler enforces.
        if (hardware is not null)
        {
            worker.RecommendedSessionCapacity = recommendation.RecommendedSessions;
        }

        worker.EffectiveSessionCapacity = recommendation.EffectiveSessions;
        await db.SaveChangesAsync(cancellationToken);

        return new WorkerMutationResult(ToView(worker, time.GetUtcNow(), ExpectedBuildCommit), null);
    }

    /// <summary>
    /// Sets or clears the operator's separate full-test-suite cap. It is deliberately independent
    /// of the session cap: lowering how many suites build at once never reduces coding runs.
    /// </summary>
    public async Task<WorkerMutationResult> SetTestSuiteCapacityOverrideAsync(
        Guid workerId,
        int? overrideSuites,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return new WorkerMutationResult(null, UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers.SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
        if (worker is null)
        {
            return new WorkerMutationResult(null, UiText.Workers.Gone);
        }

        if (overrideSuites is { } requested &&
            (requested < WorkerTestSuiteCapacity.Minimum || requested > WorkerTestSuiteCapacity.HardCeiling))
        {
            return new WorkerMutationResult(
                null,
                string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    UiText.Workers.TestSuiteCapacityInvalid,
                    WorkerTestSuiteCapacity.Minimum,
                    WorkerTestSuiteCapacity.HardCeiling));
        }

        var effective = WorkerTestSuiteCapacity.EffectiveOrDefault(
            overrideSuites,
            worker.ReportedTestSuiteCapacity);
        worker.TestSuiteCapacityOverride = overrideSuites is > 0 ? overrideSuites : null;
        worker.EffectiveTestSuiteCapacity = effective;
        await db.SaveChangesAsync(cancellationToken);

        return new WorkerMutationResult(ToView(worker, time.GetUtcNow(), ExpectedBuildCommit), null);
    }

    /// <summary>
    /// Revokes a worker and applies the command kill switch. Setting <see cref="Core.Domain.WorkerNode.RevokedAt"/>
    /// alone is not enough: the worker-facing endpoints authenticate the token before they claim a
    /// command, so a command could otherwise be claimed in the auth-to-claim window and keep
    /// running after the revocation. Every Pending command is therefore terminally failed here,
    /// while Running commands are abandoned to the lease/maintenance path (the revoked token can
    /// no longer heartbeat, so their leases stop being renewed and the sweep fails them with the
    /// same typed reason).
    /// </summary>
    public async Task<WorkerMutationResult> RevokeAsync(
        Guid workerId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return new WorkerMutationResult(null, UiText.Messages.AdminOnly);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers.SingleOrDefaultAsync(row => row.Id == workerId, cancellationToken);
        if (worker is null)
        {
            return new WorkerMutationResult(null, UiText.Workers.Gone);
        }

        var now = time.GetUtcNow();
        worker.RevokedAt ??= now;
        await db.SaveChangesAsync(cancellationToken);

        // Kill switch for the queued half of the bridge. The Pending predicate is repeated on the
        // update, so a command claimed concurrently keeps its Running state and is settled by the
        // revoked branch of the maintenance sweep instead of being overwritten here. Auditing only
        // after the conditional update changed a row keeps the evidence authoritative (W9).
        var pending = await db.WorkerCommands
            .AsNoTracking()
            .Where(command =>
                command.WorkerId == workerId &&
                command.Status == WorkerCommandStatus.Pending)
            .OrderBy(command => command.CreatedAt)
            .Select(command => new { command.Id, command.Kind })
            .ToListAsync(cancellationToken);

        var error =
            $"The worker '{worker.Name}' was revoked; the pending command was failed without being claimed.";
        foreach (var command in pending)
        {
            var applied = await db.WorkerCommands
                .Where(row =>
                    row.Id == command.Id &&
                    row.Status == WorkerCommandStatus.Pending)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(row => row.Status, WorkerCommandStatus.Failed)
                        .SetProperty(row => row.Error, error)
                        .SetProperty(
                            row => row.FailureReason,
                            (WorkerCommandFailureReason?)WorkerCommandFailureReason.WorkerRevoked)
                        .SetProperty(row => row.CompletedAt, now)
                        .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null),
                    cancellationToken);
            if (applied == 0)
            {
                continue;
            }

            db.PlatformMaintenanceActions.Add(new PlatformMaintenanceAction
            {
                Kind = PlatformMaintenanceActionKinds.WorkerCommandRevoked,
                WorkerId = workerId,
                WorkerCommandId = command.Id,
                Reason = nameof(WorkerCommandFailureReason.WorkerRevoked),
                Detail = $"Command '{command.Kind}' was pending when the worker was revoked.",
                IdempotencyKey = $"worker-command.revoked:{command.Id}",
                CreatedAt = now
            });
        }

        if (pending.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return new WorkerMutationResult(ToView(worker, time.GetUtcNow(), ExpectedBuildCommit), null);
    }

    /// <summary>Reads the worker identified by a bearer token without touching presence.</summary>
    public async Task<WorkerView?> GetByTokenAsync(
        string? token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var hash = WorkerTokens.Hash(token);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.TokenHash == hash && row.RevokedAt == null,
                cancellationToken);
        return worker is null ? null : ToView(worker, time.GetUtcNow(), ExpectedBuildCommit);
    }

    /// <summary>
    /// Authenticates a worker by bearer token and updates its presence. The token is never stored
    /// in plain text; an unknown or revoked token returns <see langword="null"/>.
    /// </summary>
    public async Task<WorkerHeartbeatResponse?> HeartbeatAsync(
        string? token,
        WorkerHeartbeatRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var hash = WorkerTokens.Hash(token);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var worker = await db.Workers.SingleOrDefaultAsync(
            row => row.TokenHash == hash && row.RevokedAt == null,
            cancellationToken);
        if (worker is null)
        {
            return null;
        }

        var now = time.GetUtcNow();
        worker.MachineName = Cap(request.MachineName, 200);
        worker.OperatingSystem = Cap(request.OperatingSystem, 100);
        worker.AppVersion = Cap(request.AppVersion, 40);
        worker.BuildCommit = Cap(request.BuildCommit, 64);
        // An older worker does not report its interval; keep the last known value instead of
        // clearing it. The value derives both the stale warning and the presence window, and it is
        // bounded so a malformed interval cannot make the worker effectively immortal.
        if (request.HeartbeatSeconds is { } heartbeatSeconds && heartbeatSeconds > 0)
        {
            worker.HeartbeatSeconds = Math.Clamp(
                heartbeatSeconds,
                1,
                WorkerTokens.MaxHeartbeatSeconds);
        }

        worker.RepositoriesJson = JsonSerializer.Serialize(NormalizeRepositories(request.Repositories));
        worker.PathMappingsJson = JsonSerializer.Serialize(NormalizePathMappings(request.PathMappings));
        worker.CapabilitiesJson = JsonSerializer.Serialize(WorkerCapabilities.Normalize(request.Capabilities));

        // The worker reports its physical run + review + live lane width. A temporary boost uses it
        // so a human cannot ask for more sessions than this worker can actually serve.
        if (request.OpenCodeLaneCapacity > 0)
        {
            worker.OpenCodeLaneCapacity = Math.Clamp(request.OpenCodeLaneCapacity, 1, 256);
        }

        // A heartbeat without hardware comes from an older worker. Keep the profile we already
        // know instead of replacing it with null; the recommendation stays current for the stored
        // profile and the operator override is never touched by a heartbeat. A worker that has
        // never reported a profile is recommended the conservative default, and that default is
        // also stored as effective so the page and the scheduler agree.
        WorkerHardwareProfile? profile;
        if (request.Hardware is { } hardware)
        {
            profile = NormalizeHardware(hardware, now);
            worker.HardwareProfileJson = JsonSerializer.Serialize(profile);
            worker.HardwareProbedAt = now;
        }
        else
        {
            profile = ParseHardware(worker.HardwareProfileJson);
        }

        worker.LastSeenAt = now;
        await db.SaveChangesAsync(cancellationToken);

        // Presence and the hardware profile are saved above. The capacity columns are written
        // separately and conditionally on the operator override the recommendation was computed
        // from: an override that commits while this heartbeat is in flight must win, otherwise the
        // heartbeat would widen the scheduler past the just-lowered operator cap (W17).
        var capacity = await ApplyAuthoritativeCapacityAsync(
            db,
            worker.Id,
            profile,
            cancellationToken);

        // The full-suite cap is a separate limit. Its report is written on its own conditional
        // update so an operator override committed while this heartbeat is in flight wins, and
        // the response always carries the value the verify lane actually enforces.
        var testSuiteCapacity = await ApplyAuthoritativeTestSuiteCapacityAsync(
            db,
            worker.Id,
            request.TestSuiteCapacity,
            cancellationToken);

        // The roster total is the supervisor's logical pool. It includes the active temporary
        // externalists (so a boost is additive) but excludes stopped boosts and expired rows,
        // which are history. The worker lane is the smaller of that total and this worker's
        // effective session capacity, so a hire cannot widen a machine past what its hardware can
        // safely run.
        var roster = Math.Max(
            1,
            await db.Agents.CountAsync(
                agent => agent.Project.ArchivedAt == null
                    && (agent.TemporaryUntil == null || agent.TemporaryUntil > now)
                    && (agent.TemporaryBoostId == null
                        || agent.TemporaryBoost!.Status == AgentAtrium.Core.Domain.TemporaryBoostStatus.Active),
                cancellationToken));
        var effective = capacity.EffectiveSessions;
        var agentCapacity = Math.Min(roster, effective);

        return new WorkerHeartbeatResponse(
            worker.Id,
            worker.Name,
            now,
            WorkerTokens.OnlineSecondsFor(worker.HeartbeatSeconds),
            ParseCapabilities(worker.CapabilitiesJson),
            agentCapacity,
            capacity.RecommendedSessions,
            effective,
            ExpectedBuildCommit,
            WorkerTokens.MaxHeartbeatSeconds,
            testSuiteCapacity);
    }

    /// <summary>
    /// Writes the hardware recommendation and the effective cap without losing a concurrent
    /// operator override. The update is conditional on the override value the recommendation was
    /// computed from; if <see cref="SetCapacityOverrideAsync"/> commits in between, the update
    /// matches no row and the recommendation is recomputed from the now-current override. The
    /// returned values are read back from the row, so the heartbeat response agrees with what the
    /// page and the scheduler enforce.
    /// </summary>
    private static async Task<WorkerCapacityState> ApplyAuthoritativeCapacityAsync(
        AtriumDbContext db,
        Guid workerId,
        WorkerHardwareProfile? profile,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (!await TryWriteCapacityAsync(db, workerId, profile, cancellationToken))
            {
                continue;
            }

            return await ReadCapacityAsync(db, workerId, cancellationToken);
        }

        // A burst of operator changes kept winning the conditional update. Do not overwrite the
        // operator's latest value; report the stored row so the response cannot disagree with it.
        return await ReadCapacityAsync(db, workerId, cancellationToken);
    }

    private static async Task<bool> TryWriteCapacityAsync(
        AtriumDbContext db,
        Guid workerId,
        WorkerHardwareProfile? profile,
        CancellationToken cancellationToken)
    {
        var overrideSessions = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.Id == workerId)
            .Select(worker => worker.SessionCapacityOverride)
            .SingleAsync(cancellationToken);

        var recommendation = WorkerHardwareCapacity.Recommend(profile, overrideSessions);
        var query = db.Workers.Where(worker => worker.Id == workerId);
        query = overrideSessions is { } expected
            ? query.Where(worker => worker.SessionCapacityOverride == expected)
            : query.Where(worker => worker.SessionCapacityOverride == null);

        // A worker without a profile keeps its last recommendation; only the effective default is
        // stored so the page and the scheduler agree. A profile heartbeat refreshes both values.
        var applied = profile is null
            ? await query.ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    worker => worker.EffectiveSessionCapacity,
                    recommendation.EffectiveSessions),
                cancellationToken)
            : await query.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                        worker => worker.RecommendedSessionCapacity,
                        recommendation.RecommendedSessions)
                    .SetProperty(
                        worker => worker.EffectiveSessionCapacity,
                        recommendation.EffectiveSessions),
                cancellationToken);
        return applied > 0;
    }

    /// <summary>
    /// Writes the reported suite width and the effective suite cap without losing a concurrent
    /// operator override. A zero report from an older worker keeps the last known width and the
    /// conservative default, never an invented number.
    /// </summary>
    private static async Task<int> ApplyAuthoritativeTestSuiteCapacityAsync(
        AtriumDbContext db,
        Guid workerId,
        int reportedSuites,
        CancellationToken cancellationToken)
    {
        var reported = reportedSuites > 0
            ? (int?)WorkerTestSuiteCapacity.Clamp(reportedSuites)
            : null;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var overrideSuites = await db.Workers
                .AsNoTracking()
                .Where(worker => worker.Id == workerId)
                .Select(worker => worker.TestSuiteCapacityOverride)
                .SingleAsync(cancellationToken);
            var storedReport = reported ?? await db.Workers
                .AsNoTracking()
                .Where(worker => worker.Id == workerId)
                .Select(worker => worker.ReportedTestSuiteCapacity)
                .SingleAsync(cancellationToken);
            var effective = WorkerTestSuiteCapacity.EffectiveOrDefault(overrideSuites, storedReport);

            var query = db.Workers.Where(worker => worker.Id == workerId);
            query = overrideSuites is { } expected
                ? query.Where(worker => worker.TestSuiteCapacityOverride == expected)
                : query.Where(worker => worker.TestSuiteCapacityOverride == null);

            var applied = reported is { } width
                ? await query.ExecuteUpdateAsync(
                    update => update
                        .SetProperty(worker => worker.ReportedTestSuiteCapacity, width)
                        .SetProperty(worker => worker.EffectiveTestSuiteCapacity, effective),
                    cancellationToken)
                : await query.ExecuteUpdateAsync(
                    update => update.SetProperty(worker => worker.EffectiveTestSuiteCapacity, effective),
                    cancellationToken);
            if (applied > 0)
            {
                return effective;
            }
        }

        return await db.Workers
            .AsNoTracking()
            .Where(worker => worker.Id == workerId)
            .Select(worker => worker.EffectiveTestSuiteCapacity ?? WorkerTestSuiteCapacity.Default)
            .SingleAsync(cancellationToken);
    }

    private static async Task<WorkerCapacityState> ReadCapacityAsync(
        AtriumDbContext db,
        Guid workerId,
        CancellationToken cancellationToken)
    {
        var row = await db.Workers
            .AsNoTracking()
            .Where(worker => worker.Id == workerId)
            .Select(worker => new
            {
                worker.RecommendedSessionCapacity,
                Effective = worker.EffectiveSessionCapacity
                    ?? WorkerHardwareCapacity.MinimumSessions
            })
            .SingleAsync(cancellationToken);
        return new WorkerCapacityState(row.RecommendedSessionCapacity, row.Effective);
    }

    private sealed record WorkerCapacityState(int? RecommendedSessions, int EffectiveSessions);

    private static WorkerView ToView(
        Core.Domain.WorkerNode worker,
        DateTimeOffset now,
        string? expectedBuildCommit)
    {
        var buildState = WorkerBuildDrift.Classify(
            expectedBuildCommit,
            worker.BuildCommit,
            out var buildReason);
        return new(
            worker.Id,
            worker.Name,
            worker.MachineName,
            worker.OperatingSystem,
            worker.AppVersion,
            ParseRepositories(worker.RepositoriesJson),
            ParseCapabilities(worker.CapabilitiesJson),
            worker.RevokedAt is null &&
            worker.LastSeenAt is { } lastSeen &&
            now - lastSeen <= WorkerHealthPolicy.OnlineWindowFor(worker.HeartbeatSeconds),
            worker.LastSeenAt,
            worker.CreatedAt,
            worker.RevokedAt,
            ParsePathMappings(worker.PathMappingsJson),
            ParseHardware(worker.HardwareProfileJson),
            worker.RecommendedSessionCapacity,
            worker.SessionCapacityOverride,
            worker.EffectiveSessionCapacity,
            worker.BuildCommit,
            WorkerHealthPolicy.Age(worker.LastSeenAt, now),
            WorkerHealthPolicy.Classify(
                worker.LastSeenAt,
                now,
                worker.RevokedAt is not null,
                worker.HeartbeatSeconds).ToString(),
            expectedBuildCommit,
            buildState.ToString(),
            buildReason.ToString(),
            worker.ReportedTestSuiteCapacity,
            worker.TestSuiteCapacityOverride,
            worker.EffectiveTestSuiteCapacity);
    }

    /// <summary>
    /// Validates and bounds a reported profile. A value the host did not report stays null; the
    /// server never fills in a GPU, physical-core count or memory figure on its own.
    /// </summary>
    private static WorkerHardwareProfile NormalizeHardware(
        WorkerHardwareProfile hardware,
        DateTimeOffset now) =>
        new(
            LogicalCores: hardware.LogicalCores > 0 ? Math.Min(hardware.LogicalCores, 4096) : 1,
            PhysicalCores: hardware.PhysicalCores is > 0 ? Math.Min(hardware.PhysicalCores.Value, 4096) : null,
            TotalRamBytes: hardware.TotalRamBytes is > 0 and < long.MaxValue
                ? hardware.TotalRamBytes
                : 0,
            AvailableRamBytes: hardware.AvailableRamBytes is > 0 and < long.MaxValue
                ? hardware.AvailableRamBytes
                : null,
            GpuName: Cap(hardware.GpuName, 200),
            GpuVramBytes: hardware.GpuVramBytes is > 0 and < long.MaxValue
                ? hardware.GpuVramBytes
                : null,
            OperatingSystem: Cap(hardware.OperatingSystem, 200) ?? "unknown",
            Architecture: Cap(hardware.Architecture, 64) ?? "unknown",
            CapturedAt: hardware.CapturedAt == default ? now : hardware.CapturedAt);

    private static WorkerHardwareProfile? ParseHardware(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerHardwareProfile>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<WorkerRepositoryInfo> NormalizeRepositories(
        IReadOnlyList<WorkerRepositoryInfo>? repositories)
    {
        if (repositories is null || repositories.Count == 0)
        {
            return [];
        }

        var result = new List<WorkerRepositoryInfo>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var repository in repositories.Take(MaxRepositoryCount))
        {
            var key = repository.Key?.Trim() ?? string.Empty;
            var name = repository.Name?.Trim() ?? string.Empty;
            var path = repository.Path?.Trim() ?? string.Empty;
            if (key.Length == 0 ||
                key.Length > MaxRepositoryKeyLength ||
                key.Contains("..", StringComparison.Ordinal) ||
                name.Length == 0 ||
                name.Length > MaxRepositoryNameLength ||
                path.Length == 0 ||
                path.Length > MaxRepositoryPathLength ||
                !keys.Add(key))
            {
                continue;
            }

            result.Add(new WorkerRepositoryInfo(key, name, path));
        }

        return result;
    }

    private static IReadOnlyList<WorkerPathMapping> NormalizePathMappings(
        IReadOnlyList<WorkerPathMapping>? mappings)
    {
        if (mappings is null || mappings.Count == 0)
        {
            return [];
        }

        var result = new List<WorkerPathMapping>();
        foreach (var mapping in mappings.Take(10))
        {
            var server = mapping.ServerPrefix?.Trim();
            var local = mapping.LocalPrefix?.Trim();
            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(local) ||
                server.Length > 1024 || local.Length > 1024)
            {
                continue;
            }

            result.Add(new WorkerPathMapping(server, local));
        }

        return result;
    }

    private static IReadOnlyList<WorkerPathMapping> ParsePathMappings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerPathMapping[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<WorkerRepositoryInfo> ParseRepositories(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerRepositoryInfo[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> ParseCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Cap(string? value, int maxLength)
    {
        var cleaned = value?.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }
}
