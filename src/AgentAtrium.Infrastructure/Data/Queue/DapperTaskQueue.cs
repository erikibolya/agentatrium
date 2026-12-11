using System.Data.Common;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using Dapper;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data.Queue;

/// <summary>
/// PostgreSQL implementation of <see cref="ITaskQueue"/>.
/// </summary>
/// <remarks>
/// Claims are one statement inside a transaction:
/// <c>UPDATE ... WHERE "Id" = (SELECT ... FOR UPDATE SKIP LOCKED) RETURNING *</c>. The subquery is
/// scoped to the project and matches the partial index <c>ix_tasks_claim</c>
/// (<c>"ProjectId", "Priority", "CreatedAt", "AvailableAt"</c> where the task is Ready), so two
/// claimants never receive the same row. Every mutation after the claim is guarded by
/// <c>"LeaseOwner" = @owner</c>: a stale owner changes nothing.
/// </remarks>
public sealed class DapperTaskQueue(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider? time = null,
    int maxInfrastructureFailures = 5,
    IRecoveredRunSessionInterrupter? recoveryInterrupter = null) : ITaskQueue
{
    /// <summary>
    /// Infrastructure failures (including an expired lease) allowed before recovery blocks a task.
    /// Mirrors the supervisor default so the queue and the lifecycle apply the same budget.
    /// </summary>
    public const int DefaultMaxInfrastructureFailures = 5;

    /// <summary>
    /// Delay before a task whose lease expired becomes claimable again. A fixed delay keeps the
    /// retry deterministic; the run itself carries the failure evidence.
    /// </summary>
    public static readonly TimeSpan RecoveryBackoff = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Upper bound for interrupting an orphaned session during recovery. The interrupt runs inside
    /// the recovery transaction, before the task is requeued, so a new attempt can never overlap the
    /// old session; the bound keeps an unreachable worker from holding the row locks indefinitely.
    /// </summary>
    private static readonly TimeSpan RecoveryInterruptTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly int _maxInfrastructureFailures = Math.Max(1, maxInfrastructureFailures);

    private static readonly JsonSerializerOptions EventJsonOptions = new(JsonSerializerDefaults.Web);

    private const int MaxOwnerLength = 200;

    /// <summary>
    /// The predicate a <c>Ready</c> row must satisfy to be claimable. The claim, the count and the
    /// next-ready read all embed this one fragment, so the supervisor can never observe a
    /// different queue from the claimant.
    /// </summary>
    /// <remarks>
    /// Design Studio: a design task is not claimable until its study has an approved brief. The
    /// study, not the task status alone, is the gate: <c>BriefApproved</c> starts the first design
    /// run and <c>RevisionRequested</c> starts a later round. A normal task has no study row and is
    /// unaffected.
    /// Dependencies: every id in the row's jsonb <c>DependsOnTaskIds</c> array must resolve to a
    /// task whose status is <c>Done</c>. A missing id is never treated as satisfied, so a dangling
    /// dependency can only hold a task back.
    /// Work scope: a non-null scope is serialized oldest-first. The row is not claimable while an
    /// earlier row of the same scope and project is <c>Ready</c>, <c>Running</c> or
    /// <c>Review</c>. <c>Done</c>, <c>Blocked</c>, <c>Cancelled</c> and non-queue states release
    /// the next row. Null scopes are independent and are never compared with each other.
    /// </remarks>
    private const string ClaimablePredicateSql = """
        t."Status" = 'Ready'
          AND t."AgentAttempts" < t."MaxAttempts"
          AND (
              t."Kind" <> 'DesignStudy'
              OR EXISTS (
                  SELECT 1
                  FROM "DesignStudies" AS design_study
                  WHERE design_study."TaskId" = t."Id"
                    AND design_study."Status" IN ('BriefApproved', 'RevisionRequested')
              )
          )
          AND NOT EXISTS (
              SELECT 1
              FROM jsonb_array_elements_text(t."DependsOnTaskIds") AS dependency(id)
              LEFT JOIN "TaskItems" AS dependency_task
                     ON dependency_task."Id" = dependency.id::uuid
              WHERE dependency_task."Id" IS NULL
                 OR dependency_task."Status" <> 'Done'
          )
          AND (
              t."WorkScope" IS NULL
              OR NOT EXISTS (
                  SELECT 1
                  FROM "TaskItems" AS earlier
                  WHERE earlier."ProjectId" = t."ProjectId"
                    AND earlier."WorkScope" = t."WorkScope"
                    AND earlier."Id" <> t."Id"
                    -- An explicit dependency outranks the scope's oldest-first order. Without
                    -- this, two same-scope tasks created in the same instant can deadlock when
                    -- the dependent's UUID sorts first: it waits for its dependency while the
                    -- dependency is deferred to it as the scope head.
                    AND NOT (earlier."DependsOnTaskIds" ? t."Id"::text)
                    AND (
                        earlier."CreatedAt" < t."CreatedAt"
                        OR (
                            earlier."CreatedAt" = t."CreatedAt"
                            AND earlier."Id" < t."Id"
                        )
                    )
                    AND earlier."Status" IN ('Ready', 'Running', 'Review')
              )
          )
        """;

    /// <summary>
    /// The cap actually enforced for a worker. A stored effective value wins; otherwise the
    /// recommendation; otherwise the conservative no-profile default. This is the SQL twin of
    /// <see cref="AgentAtrium.Core.Workers.WorkerHardwareCapacity.EffectiveOrDefault"/> so the page,
    /// the pool and the claim predicate cannot disagree. The expression references
    /// <c>cap_worker</c> and is embedded by every query that reads a worker cap.
    /// </summary>
    private const string WorkerEffectiveCapacitySql =
        """GREATEST(COALESCE(NULLIF(cap_worker."EffectiveSessionCapacity", 0), NULLIF(cap_worker."RecommendedSessionCapacity", 0), 2), 1)""";

    /// <summary>
    /// The self-update guard window in seconds, embedded into the claim predicate below so the
    /// SQL and <see cref="AgentAtrium.Core.Workers.WorkerCommandTimeouts.UpdateGuardWindow"/> agree.
    /// </summary>
    private static readonly string WorkerUpdateGuardSeconds =
        ((long)WorkerCommandTimeouts.UpdateGuardWindow.TotalSeconds).ToString(
            System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Blocks a candidate when the worker its agent targets already has its effective session
    /// capacity fully claimed. The load is the project's <c>Running</c> tasks (the claim sets that
    /// state in the same transaction) whose agent resolves to the same worker, plus any active run
    /// row on the worker. Counting the claimed task rather than only <c>Runs</c> closes the window
    /// between the claim and the executor inserting the run row, so a worker can never be
    /// oversubscribed by a create-session storm. A worker without a hardware profile is capped by
    /// the same conservative default the page shows, never left unbounded.
    /// </summary>
    private static readonly string WorkerCapacityPredicateSql = $"""
        NOT EXISTS (
            SELECT 1
            FROM "Workers" AS cap_worker
            WHERE cap_worker."Id" = COALESCE(
                      a."WorkerId",
                      (SELECT cap_project."DefaultWorkerId"
                       FROM "Projects" AS cap_project
                       WHERE cap_project."Id" = t."ProjectId"))
              AND cap_worker."RevokedAt" IS NULL
              AND (
                  (
                  SELECT COUNT(*)
                  FROM "TaskItems" AS busy_task
                  JOIN "Agents" AS busy_agent
                    ON busy_agent."Id" = busy_task."ClaimedAgentId"
                  WHERE busy_task."Status" = 'Running'
                    AND COALESCE(
                            busy_agent."WorkerId",
                            (SELECT busy_project."DefaultWorkerId"
                             FROM "Projects" AS busy_project
                             WHERE busy_project."Id" = busy_task."ProjectId"))
                        = cap_worker."Id"
              ) >= {WorkerEffectiveCapacitySql}
              OR EXISTS (
                  SELECT 1
                  FROM "WorkerCommands" AS update_command
                  WHERE update_command."WorkerId" = cap_worker."Id"
                    AND update_command."Kind" = 'worker.update'
                    AND (
                        update_command."Status" IN ('Pending', 'Running')
                        OR (
                            update_command."Status" = 'Completed'
                            AND update_command."CompletedAt" IS NOT NULL
                            AND update_command."CompletedAt" >= @now
                                - interval '{WorkerUpdateGuardSeconds} seconds'
                            AND (
                                cap_worker."LastSeenAt" IS NULL
                                OR cap_worker."LastSeenAt" <= update_command."CompletedAt"
                            )
                        )
                    )
              )
          )
        )
        """;

    /// <summary>
    /// The workers that can run work for a project. The claim takes a transaction-scoped advisory
    /// lock for each one, so two supervisor instances (or a direct queue caller) cannot both see
    /// <c>count &lt; cap</c> and claim different tasks onto the same worker. The ids are sorted so
    /// two projects sharing several workers acquire the locks in the same order and cannot deadlock.
    /// </summary>
    private const string ProjectWorkerIdsSql = """
        SELECT DISTINCT COALESCE(a."WorkerId", p."DefaultWorkerId") AS "WorkerId"
        FROM "Agents" AS a
        JOIN "Projects" AS p ON p."Id" = a."ProjectId"
        WHERE a."ProjectId" = @projectId
          AND (a."TemporaryUntil" IS NULL OR a."TemporaryUntil" > @now)
          AND COALESCE(a."WorkerId", p."DefaultWorkerId") IS NOT NULL
        ORDER BY 1;
        """;

    /// <summary>
    /// Claims one task together with one idle agent of that task's role. The roster is the
    /// concurrency source: a role with N agents can have at most N claimed tasks, and an agent can
    /// hold at most one active run. An agent is idle when no other Running task reserved it and no
    /// active run row belongs to it. The task order is unchanged (priority, then oldest); the agent
    /// order is desk order, so an idle agent is preferred and a busy agent is never reused while an
    /// idle same-role agent exists. When every agent of the role is busy, the join returns no row
    /// and the task simply waits.
    /// </summary>
    /// <remarks>
    /// <c>FOR UPDATE OF t, a SKIP LOCKED</c> locks the selected task and agent in one statement, so
    /// two concurrent claimants can never reserve the same agent. A locked agent makes the
    /// candidate skip to another agent or to no claim at all; it never blocks the caller.
    /// </remarks>
    private static readonly string ClaimSql = $"""
        WITH candidate AS (
            SELECT t."Id" AS task_id, a."Id" AS agent_id
            FROM "TaskItems" AS t
            JOIN "Agents" AS a
              ON a."ProjectId" = t."ProjectId"
             AND a."RoleId" = t."RoleId"
             AND (a."TemporaryUntil" IS NULL OR a."TemporaryUntil" > @now)
             AND (
                 a."TemporaryBoostId" IS NULL
                 OR EXISTS (
                     SELECT 1
                     FROM "TemporaryBoosts" AS boost
                     WHERE boost."Id" = a."TemporaryBoostId"
                       AND boost."Status" = 'Active'
                       AND (boost."ExpiresAt" IS NULL OR boost."ExpiresAt" > @now)
                       AND (
                           boost."Mode" IN ('Duration', 'Auto')
                           OR boost."TaskSetTaskIds" ? t."Id"::text
                       )
                 )
             )
            LEFT JOIN "Roles" AS task_role ON task_role."Id" = t."RoleId"
            WHERE t."ProjectId" = @projectId
              AND t."AvailableAt" <= @now
              AND (task_role."TeamId" IS NULL OR a."TeamId" = task_role."TeamId")
              AND {ClaimablePredicateSql}
              AND NOT EXISTS (
                  SELECT 1
                  FROM "TaskItems" AS busy
                  WHERE busy."ProjectId" = t."ProjectId"
                    AND busy."ClaimedAgentId" = a."Id"
                    AND busy."Status" = 'Running'
              )
              AND NOT EXISTS (
                  SELECT 1
                  FROM "Runs" AS active_run
                  WHERE active_run."AgentInstanceId" = a."Id"
                    AND active_run."Status" IN ('Starting', 'Running', 'WaitingForApproval')
              )
              AND EXISTS (
                  SELECT 1
                  FROM "Projects"
                  WHERE "Id" = @projectId
                    AND "ArchivedAt" IS NULL
              )
              AND (
                  COALESCE(
                      a."WorkerId",
                      (SELECT live_project."DefaultWorkerId"
                       FROM "Projects" AS live_project
                       WHERE live_project."Id" = t."ProjectId")) IS NULL
                  OR EXISTS (
                      SELECT 1
                      FROM "Workers" AS live_worker
                      WHERE live_worker."Id" = COALESCE(
                                a."WorkerId",
                                (SELECT live_project."DefaultWorkerId"
                                 FROM "Projects" AS live_project
                                 WHERE live_project."Id" = t."ProjectId"))
                        AND live_worker."RevokedAt" IS NULL
                        AND live_worker."LastSeenAt" IS NOT NULL
                        AND live_worker."LastSeenAt" >= @now - make_interval(
                            secs => GREATEST(
                                180,
                                COALESCE(live_worker."HeartbeatSeconds", 60) * 3))
                  )
              )
              AND {WorkerCapacityPredicateSql}
            ORDER BY t."Priority" ASC, t."CreatedAt" ASC, t."Id" ASC, a."DeskIndex" ASC, a."Id" ASC
            LIMIT 1
            FOR UPDATE OF t, a SKIP LOCKED
        )
        UPDATE "TaskItems" AS t
        SET "Status" = 'Running',
            "Attempts" = "Attempts" + 1,
            "AgentAttempts" = "AgentAttempts" + 1,
            "LeaseOwner" = @owner,
            "LeaseUntil" = @leaseUntil,
            "StartedAt" = @now,
            "ClaimedAgentId" = candidate.agent_id
        FROM candidate
        WHERE t."Id" = candidate.task_id
        RETURNING t.*;
        """;

    private const string RenewSql = """
        UPDATE "TaskItems"
        SET "LeaseUntil" = @leaseUntil
        WHERE "Id" = @taskId
          AND "LeaseOwner" = @owner
          AND "Attempts" = @attempt
          AND "Status" = 'Running';
        """;

    private const string ReleaseSql = """
        UPDATE "TaskItems"
        SET "Status" = 'Ready',
            "LeaseOwner" = NULL,
            "LeaseUntil" = NULL,
            "StartedAt" = NULL,
            "ClaimedAgentId" = NULL
        WHERE "Id" = @taskId
          AND "LeaseOwner" = @owner
          AND "Attempts" = @attempt
          AND "Status" = 'Running';
        """;

    private const string RequeueSql = """
        UPDATE "TaskItems"
        SET "Status" = 'Ready',
            "LeaseOwner" = NULL,
            "LeaseUntil" = NULL,
            "StartedAt" = NULL,
            "ClaimedAgentId" = NULL,
            "AvailableAt" = @availableAt
        WHERE "Id" = @taskId
          AND "LeaseOwner" = @owner
          AND "Attempts" = @attempt
          AND "Status" = 'Running';
        """;

    private const string RequeueInfrastructureSql = """
        UPDATE "TaskItems"
        SET "Status" = 'Ready',
            "LeaseOwner" = NULL,
            "LeaseUntil" = NULL,
            "StartedAt" = NULL,
            "ClaimedAgentId" = NULL,
            "AvailableAt" = @availableAt,
            "AgentAttempts" = GREATEST("AgentAttempts" - 1, 0),
            "InfrastructureAttempts" = "InfrastructureAttempts" + 1
        WHERE "Id" = @taskId
          AND "LeaseOwner" = @owner
          AND "Attempts" = @attempt
          AND "Status" = 'Running';
        """;

    private const string BlockSql = """
        UPDATE "TaskItems"
        SET "Status" = 'Blocked',
            "LeaseOwner" = NULL,
            "LeaseUntil" = NULL,
            "ClaimedAgentId" = NULL,
            "StopReason" = @reason,
            "StopDetail" = @detail
        WHERE "Id" = @taskId
          AND "LeaseOwner" = @owner
          AND "Attempts" = @attempt
          AND "Status" = 'Running';
        """;

    /// <summary>
    /// Removes every exhausted row from the claimable face of the queue. A Ready row at the agent
    /// budget can never be claimed, so leaving it Ready is the bug this statement closes. A stale
    /// Running row is included only when no active run and no live lease can still finish it; the
    /// final allowed attempt keeps its live lease and is never killed by the watchdog.
    /// </summary>
    /// <remarks>
    /// The detail is built in SQL from the row's own counters so one statement repairs every row
    /// with an accurate old value. Only <c>AgentAttempts</c> is compared with <c>MaxAttempts</c>;
    /// <c>Attempts</c> is the monotonic claim sequence and may legitimately exceed the maximum
    /// after infrastructure retries.
    /// </remarks>
    private const string EnforceAttemptBudgetSql = """
        UPDATE "TaskItems" AS t
        SET "Status" = 'Blocked',
            "LeaseOwner" = NULL,
            "LeaseUntil" = NULL,
            "ClaimedAgentId" = NULL,
            "StopReason" = @reason,
            "StopDetail" = CASE
                WHEN t."Status" = 'Ready' THEN
                    'The agent attempt budget is exhausted after ' || t."AgentAttempts" || ' of ' || t."MaxAttempts"
                    || ' attempts (claim sequence ' || t."Attempts" || '); the task was blocked instead of left Ready, '
                    || 'where the queue could never claim it. A human retry grants a fresh agent budget.'
                ELSE
                    'The task was Running with an exhausted agent attempt budget (' || t."AgentAttempts" || ' of '
                    || t."MaxAttempts" || ', claim sequence ' || t."Attempts" || ') and no active run or live lease; '
                    || 'it was blocked instead of left in an unclaimable state. A human retry grants a fresh agent budget.'
            END
        WHERE t."ProjectId" = @projectId
          AND t."AgentAttempts" >= t."MaxAttempts"
          AND (
              t."Status" = 'Ready'
              OR (
                  t."Status" = 'Running'
                  AND (t."LeaseOwner" IS NULL OR t."LeaseUntil" IS NULL OR t."LeaseUntil" < @now)
                  AND NOT EXISTS (
                      SELECT 1
                      FROM "Runs" AS active_run
                      WHERE active_run."TaskId" = t."Id"
                        AND active_run."Status" IN ('Starting', 'Running', 'WaitingForApproval')
                  )
              )
          );
        """;

    /// <summary>
    /// A Ready row is only claimable when its role has at least one agent on the project roster.
    /// The claim joins the agent, so a role with zero agents (or a task without a role) can never
    /// be claimed; the count and next-ready reads carry the same predicate to stay consistent.
    /// </summary>
    private const string StaffedPredicateSql = """
        EXISTS (
            SELECT 1
            FROM "Agents" AS roster_agent
            JOIN "Roles" AS staffed_role ON staffed_role."Id" = t."RoleId"
            WHERE roster_agent."ProjectId" = t."ProjectId"
              AND roster_agent."RoleId" = t."RoleId"
              AND (staffed_role."TeamId" IS NULL OR roster_agent."TeamId" = staffed_role."TeamId")
              AND (roster_agent."TemporaryUntil" IS NULL OR roster_agent."TemporaryUntil" > @now)
              AND (
                  roster_agent."TemporaryBoostId" IS NULL
                  OR EXISTS (
                      SELECT 1
                      FROM "TemporaryBoosts" AS staffed_boost
                      WHERE staffed_boost."Id" = roster_agent."TemporaryBoostId"
                        AND staffed_boost."Status" = 'Active'
                        AND (staffed_boost."ExpiresAt" IS NULL OR staffed_boost."ExpiresAt" > @now)
                        AND (
                            staffed_boost."Mode" IN ('Duration', 'Auto')
                            OR staffed_boost."TaskSetTaskIds" ? t."Id"::text
                        )
                  )
              )
        )
        """;

    /// <summary>
    /// The queue never hands out work for an archived project, even when its loop row still says
    /// Running. The claim carries its own copy of this guard so it holds in one statement.
    /// </summary>
    private const string ActiveProjectPredicateSql = """
        EXISTS (
              SELECT 1
              FROM "Projects" AS p
              WHERE p."Id" = @projectId
                AND p."ArchivedAt" IS NULL
          )
        """;

    private static readonly string CountReadySql = $"""
        SELECT COUNT(*)::int
        FROM "TaskItems" AS t
        WHERE t."ProjectId" = @projectId
          AND t."AvailableAt" <= @now
          AND {ClaimablePredicateSql}
          AND {StaffedPredicateSql}
          AND {ActiveProjectPredicateSql};
        """;

    private static readonly string NextReadyAtSql = $"""
        SELECT MIN(t."AvailableAt")
        FROM "TaskItems" AS t
        WHERE t."ProjectId" = @projectId
          AND {ClaimablePredicateSql}
          AND {StaffedPredicateSql}
          AND {ActiveProjectPredicateSql};
        """;

    /// <summary>
    /// <summary>
    /// Counts Ready work held back by an unfinished dependency or by an earlier same-scope task.
    /// This is the complement of the claim predicate inside the Ready rows that still have agent
    /// attempts left: backoff, staffing and worker capacity are separate wait states and are not
    /// part of this count.
    /// </summary>
    private static readonly string DeferredReadyCountSql = $"""
        SELECT COUNT(*)::int
        FROM "TaskItems" AS t
        WHERE t."ProjectId" = @projectId
          AND t."Status" = 'Ready'
          AND t."AgentAttempts" < t."MaxAttempts"
          AND NOT ({ClaimablePredicateSql})
          AND {ActiveProjectPredicateSql};
        """;

    /// <summary>
    /// The existence form of the claim, used by keep-alive and platform maintenance. It embeds the
    /// same predicate fragments as <see cref="ClaimSql"/> (due time, attempts, dependencies, work
    /// scope, staffing/boost, an idle agent, worker session capacity and the active-project guard)
    /// so a restart cannot be triggered by a row the claimant would skip.
    /// </summary>
    private static readonly string HasClaimableWorkSql = $"""
        SELECT EXISTS (
            SELECT 1
            FROM "TaskItems" AS t
            JOIN "Agents" AS a
              ON a."ProjectId" = t."ProjectId"
             AND a."RoleId" = t."RoleId"
             AND (a."TemporaryUntil" IS NULL OR a."TemporaryUntil" > @now)
             AND (
                 a."TemporaryBoostId" IS NULL
                 OR EXISTS (
                     SELECT 1
                     FROM "TemporaryBoosts" AS boost
                     WHERE boost."Id" = a."TemporaryBoostId"
                       AND boost."Status" = 'Active'
                       AND (boost."ExpiresAt" IS NULL OR boost."ExpiresAt" > @now)
                       AND (
                           boost."Mode" IN ('Duration', 'Auto')
                           OR boost."TaskSetTaskIds" ? t."Id"::text
                       )
                 )
             )
            LEFT JOIN "Roles" AS task_role ON task_role."Id" = t."RoleId"
            WHERE t."ProjectId" = @projectId
              AND t."AvailableAt" <= @now
              AND (task_role."TeamId" IS NULL OR a."TeamId" = task_role."TeamId")
              AND {ClaimablePredicateSql}
              AND NOT EXISTS (
                  SELECT 1
                  FROM "TaskItems" AS busy
                  WHERE busy."ProjectId" = t."ProjectId"
                    AND busy."ClaimedAgentId" = a."Id"
                    AND busy."Status" = 'Running'
              )
              AND NOT EXISTS (
                  SELECT 1
                  FROM "Runs" AS active_run
                  WHERE active_run."AgentInstanceId" = a."Id"
                    AND active_run."Status" IN ('Starting', 'Running', 'WaitingForApproval')
              )
              AND {WorkerCapacityPredicateSql}
              AND {ActiveProjectPredicateSql}
        );
        """;


    /// <summary>
    /// Finds otherwise-claimable work that is waiting only for a same-role agent. The role name is
    /// reported so the board can say "hire a Designer" instead of a generic claim-race message.
    /// </summary>
    private static readonly string UnstaffedReadySql = $"""
        SELECT COALESCE(role."Name", 'unassigned') AS "Role", COUNT(*)::int AS "ReadyCount"
        FROM "TaskItems" AS t
        LEFT JOIN "Roles" AS role ON role."Id" = t."RoleId"
        WHERE t."ProjectId" = @projectId
          AND t."AvailableAt" <= @now
          AND {ClaimablePredicateSql}
          AND NOT {StaffedPredicateSql}
          AND {ActiveProjectPredicateSql}
        GROUP BY COALESCE(role."Name", 'unassigned')
        ORDER BY MIN(t."Priority") ASC, MIN(t."CreatedAt") ASC, MIN(COALESCE(role."Name", 'unassigned'))
        LIMIT 1;
        """;

    /// <summary>
    /// Groups claimable Ready work by role for the auto boost scheduler. The predicate is the claim
    /// predicate, so the scheduler never staffs a role whose only rows are still waiting on a
    /// dependency or on an earlier same-scope task. The order (highest priority first) is the
    /// scheduler's allocation order when capacity is tight.
    /// </summary>
    private static readonly string ClaimableReadyByRoleSql = $"""
        SELECT t."RoleId" AS "RoleId",
               role."Name" AS "Role",
               COUNT(*)::int AS "ReadyCount"
        FROM "TaskItems" AS t
        JOIN "Roles" AS role ON role."Id" = t."RoleId"
        WHERE t."ProjectId" = @projectId
          AND t."AvailableAt" <= @now
          AND {ClaimablePredicateSql}
          AND {ActiveProjectPredicateSql}
        GROUP BY t."RoleId", role."Name"
        ORDER BY MIN(t."Priority") ASC, MIN(t."CreatedAt") ASC, role."Name";
        """;

    /// <summary>
    /// The ids behind <see cref="ClaimableReadyByRoleSql"/>. The auto scheduler needs task identity
    /// (not only counts) to know whether an idle task-set externalist can actually claim one of the
    /// waiting tasks in its snapshot.
    /// </summary>
    private static readonly string ClaimableReadyTaskIdsSql = $"""
        SELECT t."Id"
        FROM "TaskItems" AS t
        WHERE t."ProjectId" = @projectId
          AND t."AvailableAt" <= @now
          AND {ClaimablePredicateSql}
          AND {ActiveProjectPredicateSql}
        ORDER BY t."Priority" ASC, t."CreatedAt" ASC, t."Id" ASC;
        """;

    /// <summary>
    /// Finds otherwise-claimable work that is waiting only because its worker is at capacity. The
    /// caller reports the worker name and cap so the board can show a precise wait instead of a
    /// generic claim race.
    /// </summary>
    private static readonly string WorkerCapacityBlockedReadySql = $"""
        SELECT cap_worker."Name" AS "Worker",
               COUNT(DISTINCT t."Id")::int AS "ReadyCount",
               {WorkerEffectiveCapacitySql} AS "EffectiveCapacity"
        FROM "TaskItems" AS t
        JOIN "Agents" AS a
          ON a."ProjectId" = t."ProjectId"
         AND a."RoleId" = t."RoleId"
         AND (a."TemporaryUntil" IS NULL OR a."TemporaryUntil" > @now)
        LEFT JOIN "Roles" AS task_role ON task_role."Id" = t."RoleId"
        JOIN "Workers" AS cap_worker
          ON cap_worker."Id" = COALESCE(
                 a."WorkerId",
                 (SELECT cap_project."DefaultWorkerId"
                  FROM "Projects" AS cap_project
                  WHERE cap_project."Id" = t."ProjectId"))
        WHERE t."ProjectId" = @projectId
          AND t."AvailableAt" <= @now
          AND (task_role."TeamId" IS NULL OR a."TeamId" = task_role."TeamId")
          AND {ClaimablePredicateSql}
          AND NOT {WorkerCapacityPredicateSql}
          AND {ActiveProjectPredicateSql}
        GROUP BY cap_worker."Name", {WorkerEffectiveCapacitySql}
        ORDER BY MIN(t."Priority") ASC, MIN(t."CreatedAt") ASC, cap_worker."Name"
        LIMIT 1;
        """;

    private const string SelectExpiredSql = """
        SELECT "Id", "Attempts", "InfrastructureAttempts"
        FROM "TaskItems"
        WHERE "ProjectId" = @projectId
          AND "Status" = 'Running'
          AND "LeaseOwner" IS NOT NULL
          AND "LeaseUntil" IS NOT NULL
          AND "LeaseUntil" < @now
        ORDER BY "LeaseUntil" ASC, "Priority" ASC, "CreatedAt" ASC
        FOR UPDATE SKIP LOCKED;
        """;

    private const string SelectLatestRunSql = """
        SELECT "Id", "Status", "AgentInstanceId", "CommitSha", "CostUsd", "Summary"
        FROM "Runs"
        WHERE "TaskId" = @taskId
        ORDER BY "Attempt" DESC, "StartedAt" DESC, "Id" DESC
        LIMIT 1;
        """;

    /// <summary>
    /// The lifecycle's durable marker for a successful builder run that stays in Review. Lease
    /// recovery writes the same marker for a committed success whose lifecycle never ran, so a
    /// recovered Review carries the same evidence as a normal builder success.
    /// </summary>
    private const string ReviewPendingEventType = "review.pending";

    private static readonly string ReviewPendingMarkerExistsSql = $"""
        SELECT EXISTS (
            SELECT 1
            FROM "RunEvents"
            WHERE "RunId" = @runId
              AND "Type" = '{ReviewPendingEventType}'
        );
        """;

    private const string AddRecoveredAgentCostSql = """
        UPDATE "Agents"
        SET "CostToday" = "CostToday" + @cost
        WHERE "Id" = @agentId;
        """;

    private static readonly string RecordRecoveredReviewPendingSql = $"""
        INSERT INTO "RunEvents" ("Id", "RunId", "Type", "PayloadJson", "CreatedAt")
        VALUES (@id, @runId, '{ReviewPendingEventType}', CAST(@payload AS jsonb), @createdAt);
        """;

    private const string TaskSucceededToReviewSql = """
        UPDATE "TaskItems"
        SET "Status" = 'Review',
            "LeaseOwner" = NULL,
            "LeaseUntil" = NULL,
            "ClaimedAgentId" = NULL,
            "StopReason" = NULL,
            "StopDetail" = NULL
        WHERE "Id" = @taskId
          AND "Status" = 'Running';
        """;

    private const string FailOrphanRunsSql = """
        UPDATE "Runs" AS r
        SET "Status" = 'Failed',
            "EndedAt" = @now,
            "FailureReason" = 'LeaseExpired',
            "Summary" = CASE
                WHEN "Summary" IS NULL OR "Summary" = '' THEN @summary
                ELSE "Summary" || E'\n\n' || @summary
            END
        WHERE r."TaskId" = @taskId
          AND r."Status" IN ('Starting', 'Running', 'WaitingForApproval')
        RETURNING r."Id", r."AgentInstanceId", r."OpenCodeSessionId", r."WorkerId",
                  r."WorktreePath", r."BranchName";
        """;

    /// <summary>
    /// Marks the orphan run's checkout as unsafe to reuse. Recovery writes it only when it cannot
    /// prove the run's OpenCode session stopped; the executor reads it before the next attempt and
    /// removes/recreates the checkout instead of adopting it.
    /// </summary>
    private static readonly string RecordWorktreeUnsafeSql = $"""
        INSERT INTO "RunEvents" ("Id", "RunId", "Type", "PayloadJson", "CreatedAt")
        VALUES (@id, @runId, '{WorktreeEventTypes.Unsafe}', CAST(@payload AS jsonb), @createdAt);
        """;

    private const string ResetRecoveredAgentSql = """
        UPDATE "Agents" AS a
        SET "State" = @state,
            "CurrentTask" = NULL,
            "StateChangedAt" = @now
        WHERE a."Id" = @agentId
          AND NOT EXISTS (
              SELECT 1
              FROM "Runs" AS r
              WHERE r."AgentInstanceId" = a."Id"
                AND r."Status" IN ('Starting', 'Running', 'WaitingForApproval')
          );
        """;

    private const string ExpirePendingApprovalsSql = """
        UPDATE "Approvals"
        SET "Status" = 'Expired',
            "DecidedAt" = @now
        WHERE "RunId" = @runId
          AND "Status" = 'Pending';
        """;

    private const string RecordRunFailedEventSql = """
        INSERT INTO "RunEvents" ("Id", "RunId", "Type", "PayloadJson", "CreatedAt")
        VALUES (@id, @runId, 'run.failed', CAST(@payload AS jsonb), @createdAt);
        """;

    private const string RequeueExpiredInfrastructureSql = """
        UPDATE "TaskItems"
        SET "Status" = 'Ready',
            "LeaseOwner" = NULL,
            "LeaseUntil" = NULL,
            "StartedAt" = NULL,
            "ClaimedAgentId" = NULL,
            "AvailableAt" = @availableAt,
            "AgentAttempts" = GREATEST("AgentAttempts" - 1, 0),
            "InfrastructureAttempts" = "InfrastructureAttempts" + 1
        WHERE "Id" = @taskId
          AND "Status" = 'Running';
        """;

    private const string BlockExpiredSql = """
        UPDATE "TaskItems"
        SET "Status" = 'Blocked',
            "LeaseOwner" = NULL,
            "LeaseUntil" = NULL,
            "ClaimedAgentId" = NULL,
            "StopReason" = @reason,
            "StopDetail" = @detail,
            "InfrastructureAttempts" = @infrastructureFailures
        WHERE "Id" = @taskId
          AND "Status" = 'Running';
        """;

    /// <summary>
    /// Drops the builder budget reservation left by a crashed run. Recovery owns the terminal
    /// decision (the orphan run becomes Failed, or a Succeeded run moves the task to Review), so
    /// the estimate must not keep holding project/daily headroom after the task is recovered.
    /// </summary>
    private const string ReleaseBudgetReservationsSql = """
        DELETE FROM "BudgetReservations"
        WHERE "TaskId" = @taskId;
        """;

    /// <inheritdoc />
    public async Task<TaskClaim?> TryClaimAsync(
        Guid projectId,
        string owner,
        TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (owner.Length > MaxOwnerLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(owner),
                owner,
                $"The lease owner must be at most {MaxOwnerLength} characters.");
        }

        if (lease <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lease), lease, "The lease must be positive.");
        }

        return await InTransactionAsync(
            async (connection, transaction) =>
            {
                // Serialize claims for the same worker before counting its load. The in-process
                // claim gate already serializes the normal supervisor path, but the queue contract
                // allows concurrent claimants (another supervisor instance, a host-only caller).
                await LockProjectWorkersAsync(
                    connection,
                    transaction,
                    projectId,
                    _time.GetUtcNow(),
                    cancellationToken);

                // Read the claim clock only after the worker locks are held. A claimant that waited
                // on another claim must write a lease that is still live when this transaction
                // commits, not one that expired while it was blocked. StartedAt, the claim
                // predicates and LeaseUntil all use this same fresh instant.
                var now = _time.GetUtcNow();
                var leaseUntil = now + lease;

                var row = await connection.QuerySingleOrDefaultAsync<ClaimRow>(
                    new CommandDefinition(
                        ClaimSql,
                        new { projectId, owner, now, leaseUntil },
                        transaction,
                        cancellationToken: cancellationToken));

                if (row is null)
                {
                    return null;
                }

                // The database truncates timestamptz to microseconds. Return the stored value so
                // the caller renews and compares exactly what Postgres holds.
                return new TaskClaim(
                    row.ToTaskItem(),
                    row.Attempts,
                    row.LeaseOwner,
                    AsUtc(row.LeaseUntil));
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> RenewAsync(
        TaskClaim claim,
        DateTimeOffset until,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var rows = await ExecuteAsync(
            RenewSql,
            new
            {
                taskId = claim.TaskId,
                owner = claim.LeaseOwner,
                attempt = claim.Attempt,
                leaseUntil = until
            },
            cancellationToken);

        return rows == 1;
    }

    /// <inheritdoc />
    public async Task<bool> ReleaseAsync(
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        if (TaskAttemptBudget.IsAgentBudgetExhausted(claim.Task))
        {
            return await BlockAsync(
                claim,
                TaskStopReason.MaxAttempts,
                ExhaustedDetail(claim),
                cancellationToken);
        }

        var rows = await ExecuteAsync(
            ReleaseSql,
            new { taskId = claim.TaskId, owner = claim.LeaseOwner, attempt = claim.Attempt },
            cancellationToken);

        return rows == 1;
    }

    /// <inheritdoc />
    public async Task<bool> RequeueAsync(
        TaskClaim claim,
        DateTimeOffset availableAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        if (TaskAttemptBudget.IsAgentBudgetExhausted(claim.Task))
        {
            return await BlockAsync(
                claim,
                TaskStopReason.MaxAttempts,
                ExhaustedDetail(claim),
                cancellationToken);
        }

        var rows = await ExecuteAsync(
            RequeueSql,
            new
            {
                taskId = claim.TaskId,
                owner = claim.LeaseOwner,
                attempt = claim.Attempt,
                availableAt
            },
            cancellationToken);

        return rows == 1;
    }

    /// <inheritdoc />
    public async Task<bool> RequeueInfrastructureAsync(
        TaskClaim claim,
        DateTimeOffset availableAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var rows = await ExecuteAsync(
            RequeueInfrastructureSql,
            new
            {
                taskId = claim.TaskId,
                owner = claim.LeaseOwner,
                attempt = claim.Attempt,
                availableAt
            },
            cancellationToken);

        return rows == 1;
    }

    /// <inheritdoc />
    public async Task<bool> BlockAsync(
        TaskClaim claim,
        TaskStopReason reason,
        string detail,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var rows = await ExecuteAsync(
            BlockSql,
            new
            {
                taskId = claim.TaskId,
                owner = claim.LeaseOwner,
                attempt = claim.Attempt,
                reason = reason.ToString(),
                detail
            },
            cancellationToken);

        return rows == 1;
    }

    /// <inheritdoc />
    public Task<int> EnforceAttemptBudgetAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            EnforceAttemptBudgetSql,
            new { projectId, now, reason = TaskStopReason.MaxAttempts.ToString() },
            cancellationToken);

    /// <inheritdoc />
    public async Task<int> CountReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Database.GetDbConnection().ExecuteScalarAsync<int>(
            new CommandDefinition(
                CountReadySql,
                new { projectId, now = _time.GetUtcNow() },
                cancellationToken: cancellationToken));
    }

    /// <inheritdoc />
    public async Task<bool> HasClaimableWorkAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Database.GetDbConnection().ExecuteScalarAsync<bool>(
            new CommandDefinition(
                HasClaimableWorkSql,
                new { projectId, now = _time.GetUtcNow() },
                cancellationToken: cancellationToken));
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset?> GetNextReadyAtAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var nextReadyAt = await db.Database.GetDbConnection().ExecuteScalarAsync<DateTime?>(
            new CommandDefinition(
                NextReadyAtSql,
                new { projectId, now = _time.GetUtcNow() },
                cancellationToken: cancellationToken));

        return AsUtc(nextReadyAt);
    }

    /// <inheritdoc />
    public async Task<int> CountDeferredReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Database.GetDbConnection().ExecuteScalarAsync<int>(
            new CommandDefinition(
                DeferredReadyCountSql,
                new { projectId, now = _time.GetUtcNow() },
                cancellationToken: cancellationToken));
    }

    /// <inheritdoc />
    public async Task<UnstaffedReadyWork?> GetUnstaffedReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var row = await db.Database.GetDbConnection().QuerySingleOrDefaultAsync<UnstaffedRow>(
            new CommandDefinition(
                UnstaffedReadySql,
                new { projectId, now = _time.GetUtcNow() },
                cancellationToken: cancellationToken));

        return row is null ? null : new UnstaffedReadyWork(row.Role, row.ReadyCount);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RoleReadyWork>> GetClaimableReadyByRoleAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.Database.GetDbConnection().QueryAsync<ClaimableReadyByRoleRow>(
            new CommandDefinition(
                ClaimableReadyByRoleSql,
                new { projectId, now = _time.GetUtcNow() },
                cancellationToken: cancellationToken));

        return rows
            .Select(row => new RoleReadyWork(row.RoleId, row.Role, row.ReadyCount))
            .ToArray();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> GetClaimableReadyTaskIdsAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.Database.GetDbConnection().QueryAsync<Guid>(
            new CommandDefinition(
                ClaimableReadyTaskIdsSql,
                new { projectId, now = _time.GetUtcNow() },
                cancellationToken: cancellationToken));

        return rows.ToArray();
    }

    /// <inheritdoc />
    public async Task<WorkerCapacityReadyWork?> GetWorkerCapacityBlockedReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var row = await db.Database.GetDbConnection().QuerySingleOrDefaultAsync<WorkerCapacityRow>(
            new CommandDefinition(
                WorkerCapacityBlockedReadySql,
                new { projectId, now = _time.GetUtcNow() },
                cancellationToken: cancellationToken));

        return row is null
            ? null
            : new WorkerCapacityReadyWork(row.Worker, row.ReadyCount, row.EffectiveCapacity);
    }

    /// <inheritdoc />
    public Task<int> RecoverExpiredAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        return InTransactionAsync(
            async (connection, transaction) =>
            {
                var expired = (await connection.QueryAsync<ExpiredRow>(
                    new CommandDefinition(
                        SelectExpiredSql,
                        new { projectId, now },
                        transaction,
                        cancellationToken: cancellationToken))).ToList();

                foreach (var task in expired)
                {
                    // Recovery is the terminal decision for this claim; a leftover reservation
                    // would keep the budget held despite the run being failed or reviewed.
                    await connection.ExecuteAsync(
                        new CommandDefinition(
                            ReleaseBudgetReservationsSql,
                            new { taskId = task.Id },
                            transaction,
                            cancellationToken: cancellationToken));

                    var latestRun = await connection.QuerySingleOrDefaultAsync<LatestRunRow>(
                        new CommandDefinition(
                            SelectLatestRunSql,
                            new { taskId = task.Id },
                            transaction,
                            cancellationToken: cancellationToken));

                    if (latestRun is not null &&
                        string.Equals(
                            latestRun.Status,
                            RunStatus.Succeeded.ToString(),
                            StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(latestRun.CommitSha))
                    {
                        // A run finished successfully just before its executor could commit the
                        // task transition. Success wins over expiry: move the task to Review and
                        // never requeue a task whose latest run succeeded. The lifecycle may never
                        // have run in this crash window, so recovery writes its review-pending
                        // marker and agent cost below instead of leaving the Review without the
                        // evidence a normal builder success carries.
                        //
                        // Only a builder success qualifies: it records the commit in the same
                        // transaction as Running -> Review, so this recovery path sees a commit.
                        // An orchestrator run is marked Succeeded without a commit and applies its
                        // goal transition, children and cost in a later lifecycle transaction. A
                        // crash between them leaves exactly that shape, and sending the goal to
                        // code review would fail the reviewer with CommitMissing and reject the
                        // task without replaying the plan. Falling through requeues it on the
                        // infrastructure budget instead, so the orchestrator is asked again.
                        //
                        // The run is terminal, so its agent is Idle; a crash may have left the
                        // Working start state behind.
                        if (!TaskStateMachine.CanTransition(
                                WorkItemStatus.Running,
                                WorkItemStatus.Review))
                        {
                            throw new InvalidOperationException(
                                "Running cannot transition to Review.");
                        }

                        await connection.ExecuteAsync(
                            new CommandDefinition(
                                TaskSucceededToReviewSql,
                                new { taskId = task.Id },
                                transaction,
                                cancellationToken: cancellationToken));

                        // A crash between the executor's success transaction and the lifecycle left
                        // the task Running without the review-pending evidence. Apply the same
                        // durable marker and agent cost the lifecycle would have written, and use
                        // the marker as the idempotency record: a run that already has it (the
                        // lifecycle committed before this recovery, or a second recovery) gets no
                        // second cost. The marker, task transition and cost share this transaction,
                        // so a failed marker insert rolls the cost and transition back.
                        var markerExists = await connection.ExecuteScalarAsync<bool>(
                            new CommandDefinition(
                                ReviewPendingMarkerExistsSql,
                                new { runId = latestRun.Id },
                                transaction,
                                cancellationToken: cancellationToken));

                        var costAdded = 0m;

                        if (!markerExists)
                        {
                            var agentRows = await connection.ExecuteAsync(
                                new CommandDefinition(
                                    AddRecoveredAgentCostSql,
                                    new
                                    {
                                        agentId = latestRun.AgentInstanceId,
                                        cost = latestRun.CostUsd
                                    },
                                    transaction,
                                    cancellationToken: cancellationToken));

                            costAdded = agentRows == 1 ? latestRun.CostUsd : 0m;

                            var detail =
                                $"Run {latestRun.Id} succeeded before its lease expired; recovery moved the task to Review for the M3 reviewer gate.";

                            await connection.ExecuteAsync(
                                new CommandDefinition(
                                    RecordRecoveredReviewPendingSql,
                                    new
                                    {
                                        id = Guid.CreateVersion7(),
                                        runId = latestRun.Id,
                                        payload = JsonSerializer.Serialize(
                                            new
                                            {
                                                taskId = task.Id,
                                                status = WorkItemStatus.Review.ToString(),
                                                actor = "supervisor",
                                                reason = ReviewPendingEventType,
                                                detail,
                                                attempt = task.Attempts,
                                                runId = latestRun.Id,
                                                agentId = latestRun.AgentInstanceId,
                                                costUsd = costAdded,
                                                commitSha = latestRun.CommitSha,
                                                summary = latestRun.Summary,
                                                recovered = true
                                            },
                                            EventJsonOptions),
                                        createdAt = now
                                    },
                                    transaction,
                                    cancellationToken: cancellationToken));
                        }

                        await ResetRecoveredAgentAsync(
                            connection,
                            transaction,
                            latestRun.AgentInstanceId,
                            AgentState.Idle,
                            now,
                            cancellationToken);

                        continue;
                    }

                    // Everything else - including a Succeeded orchestrator run that recorded no
                    // commit because its delegation transaction never ran - is an unfinished
                    // attempt: fail only the active orphan runs (a terminal Succeeded row is left
                    // untouched as evidence) and requeue the task on the infrastructure budget.
                    var failedRuns = (await connection.QueryAsync<OrphanRunRow>(
                        new CommandDefinition(
                            FailOrphanRunsSql,
                            new
                            {
                                taskId = task.Id,
                                now,
                                summary = "The supervisor lease expired before the run finished; the task was recovered."
                            },
                            transaction,
                            cancellationToken: cancellationToken))).ToList();

                    if (failedRuns.Count > 0)
                    {
                        for (var index = 0; index < failedRuns.Count; index++)
                        {
                            var orphan = failedRuns[index];
                            var runId = orphan.Id;

                            await connection.ExecuteAsync(
                                new CommandDefinition(
                                    ExpirePendingApprovalsSql,
                                    new { runId, now },
                                    transaction,
                                    cancellationToken: cancellationToken));

                            // Stop the orphaned session before the task is requeued. The task row is
                            // still locked/Running and no new attempt can be claimed, so this can
                            // never interrupt a newer attempt's session. The interrupt is bounded;
                            // an unreachable worker becomes durable evidence instead of blocking
                            // recovery forever.
                            var interrupt = await TryInterruptRecoveredRunAsync(
                                orphan,
                                cancellationToken);

                            var worktreeUnsafe = recoveryInterrupter is not null &&
                                                 !interrupt.Succeeded &&
                                                 !string.IsNullOrWhiteSpace(orphan.WorktreePath);

                            // The recovery transaction writes the run evidence too: the failed row
                            // is the durable fact and the timeline explains who ended it. The
                            // timestamp is nudged by one microsecond per run so several orphan
                            // runs recovered together keep a stable order.
                            var eventAt = now.AddTicks(10 * (index + 1));

                            await connection.ExecuteAsync(
                                new CommandDefinition(
                                    RecordRunFailedEventSql,
                                    new
                                    {
                                        id = Guid.CreateVersion7(),
                                        runId,
                                        payload = JsonSerializer.Serialize(
                                            new
                                            {
                                                reason = RunFailureReason.LeaseExpired.ToString(),
                                                taskId = task.Id,
                                                attempt = task.Attempts,
                                                recovered = true,
                                                source = "lease-recovery",
                                                sessionId = orphan.OpenCodeSessionId,
                                                workerId = orphan.WorkerId,
                                                interruptAttempted = interrupt.Attempted,
                                                interruptSucceeded = interrupt.Succeeded,
                                                interruptError = interrupt.Error,
                                                worktreeUnsafe
                                            },
                                            EventJsonOptions),
                                        createdAt = eventAt
                                    },
                                    transaction,
                                    cancellationToken: cancellationToken));

                            if (worktreeUnsafe)
                            {
                                await connection.ExecuteAsync(
                                    new CommandDefinition(
                                        RecordWorktreeUnsafeSql,
                                        new
                                        {
                                            id = Guid.CreateVersion7(),
                                            runId,
                                            payload = JsonSerializer.Serialize(
                                                new
                                                {
                                                    runId,
                                                    taskId = task.Id,
                                                    attempt = task.Attempts,
                                                    sessionId = orphan.OpenCodeSessionId,
                                                    workerId = orphan.WorkerId,
                                                    worktreePath = orphan.WorktreePath,
                                                    branch = orphan.BranchName,
                                                    reason = "The orphaned OpenCode session could not be interrupted; the next attempt must recreate this checkout instead of reusing it.",
                                                    error = interrupt.Error,
                                                    recovered = true
                                                },
                                                EventJsonOptions),
                                            createdAt = eventAt.AddTicks(1)
                                        },
                                        transaction,
                                        cancellationToken: cancellationToken));
                            }
                        }
                    }

                    // A lease expiry means the worker died or was unreachable while the run was
                    // still Running: the same worker/OpenCode infrastructure class the executor
                    // classifies as Infrastructure. Recovery therefore gives the agent attempt back
                    // and spends the separate infrastructure budget. The run keeps its
                    // LeaseExpired evidence; only repeated recovery failures block the task.
                    var infrastructureFailures = task.InfrastructureAttempts + 1;
                    var infrastructureExhausted = infrastructureFailures >= _maxInfrastructureFailures;

                    if (infrastructureExhausted)
                    {
                        await connection.ExecuteAsync(
                            new CommandDefinition(
                                BlockExpiredSql,
                                new
                                {
                                    taskId = task.Id,
                                    reason = TaskStopReason.InfrastructureFailed.ToString(),
                                    infrastructureFailures,
                                    detail = $"The task is blocked after {infrastructureFailures} of {_maxInfrastructureFailures} infrastructure failures: the worker lease expired while the task was running, so the worker or OpenCode lane must be fixed before a retry."
                                },
                                transaction,
                                cancellationToken: cancellationToken));
                    }
                    else
                    {
                        await connection.ExecuteAsync(
                            new CommandDefinition(
                                RequeueExpiredInfrastructureSql,
                                new { taskId = task.Id, availableAt = now + RecoveryBackoff },
                                transaction,
                                cancellationToken: cancellationToken));
                    }

                    // The executor publishes Working before it waits for the session, so a crash
                    // can leave the start state behind. The latest run may already be terminal
                    // (Failed/TimedOut/Cancelled) when the process died before the lifecycle ran,
                    // so its agent is part of the reset set even though no new run was failed here.
                    // Recovery owns the task's final decision; the agent returns to Idle because
                    // the run is over. A blocked task keeps its stop reason on the task row, not on
                    // the agent. The NOT EXISTS guard leaves an agent that is still running another
                    // active run untouched.
                    var recoveredState = AgentState.Idle;

                    var agentIds = failedRuns
                        .Select(run => run.AgentInstanceId)
                        .ToList();

                    if (latestRun is not null)
                    {
                        agentIds.Add(latestRun.AgentInstanceId);
                    }

                    foreach (var agentId in agentIds.Distinct())
                    {
                        await ResetRecoveredAgentAsync(
                            connection,
                            transaction,
                            agentId,
                            recoveredState,
                            now,
                            cancellationToken);
                    }
                }

                return expired.Count;
            },
            cancellationToken);
    }

    /// <summary>
    /// Takes a transaction-scoped advisory lock for every worker that can run this project's work.
    /// The lock is released automatically on commit/rollback, so a failed or cancelled claim never
    /// leaves a worker locked. A project with no worker (server-local OpenCode) locks nothing.
    /// </summary>
    private static async Task LockProjectWorkersAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var workerIds = await connection.QueryAsync<Guid>(
            new CommandDefinition(
                ProjectWorkerIdsSql,
                new { projectId, now },
                transaction,
                cancellationToken: cancellationToken));

        foreach (var workerId in workerIds)
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0));",
                    new { key = workerId.ToString("D") },
                    transaction,
                    cancellationToken: cancellationToken));
        }
    }

    /// <summary>
    /// Interrupts one orphaned session while recovery still owns the task row. The result is
    /// evidence, never a recovery failure: an unreachable worker or a missing session id makes the
    /// checkout unsafe instead of rolling back the lease recovery.
    /// </summary>
    private async Task<RecoveryInterrupt> TryInterruptRecoveredRunAsync(
        OrphanRunRow run,
        CancellationToken cancellationToken)
    {
        if (recoveryInterrupter is null)
        {
            // A host without the worker/OpenCode bridge (for example a database-only test host)
            // has no session to interrupt and no way to prove one is gone. Keep the pre-existing
            // recovery shape rather than writing a marker no one can act on.
            return new RecoveryInterrupt(false, false, null);
        }

        if (string.IsNullOrWhiteSpace(run.OpenCodeSessionId))
        {
            return new RecoveryInterrupt(
                false,
                false,
                "No OpenCode session id was recorded for the orphaned run.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RecoveryInterruptTimeout);

        try
        {
            var result = await recoveryInterrupter.InterruptAsync(
                new RecoveredRunSession(run.Id, run.OpenCodeSessionId, run.WorkerId),
                timeout.Token);

            return result.Succeeded
                ? new RecoveryInterrupt(true, true, null)
                : new RecoveryInterrupt(true, false, result.Error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown cancels the whole recovery transaction; it rolls back and retries later.
            throw;
        }
        catch (Exception ex)
        {
            return new RecoveryInterrupt(true, false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static Task<int> ResetRecoveredAgentAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid agentId,
        AgentState state,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        connection.ExecuteAsync(
            new CommandDefinition(
                ResetRecoveredAgentSql,
                new
                {
                    agentId,
                    state = state.ToString(),
                    now
                },
                transaction,
                cancellationToken: cancellationToken));

    private async Task<int> ExecuteAsync(
        string sql,
        object parameters,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Database.GetDbConnection().ExecuteAsync(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken));
    }

    private async Task<T> InTransactionAsync<T>(
        Func<DbConnection, DbTransaction, Task<T>> body,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Database.OpenConnectionAsync(cancellationToken);

        var connection = db.Database.GetDbConnection();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var result = await body(connection, transaction);
        await transaction.CommitAsync(cancellationToken);

        return result;
    }

    private static DateTimeOffset AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => new DateTimeOffset(value),
        DateTimeKind.Local => new DateTimeOffset(value.ToUniversalTime()),
        _ => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc))
    };

    private static DateTimeOffset? AsUtc(DateTime? value) =>
        value is { } present ? AsUtc(present) : null;

    private static string ExhaustedDetail(TaskClaim claim) =>
        TaskAttemptBudget.ExhaustedDetail(
            claim.Task.AgentAttempts,
            claim.Task.MaxAttempts,
            claim.Attempt);

    /// <summary>
    /// The columns the queue needs from <c>RETURNING *</c>. Dapper ignores the rest. Timestamps
    /// stay <see cref="DateTime"/> because Npgsql reads <c>timestamp with time zone</c> that way;
    /// <see cref="AsUtc(DateTime)"/> restores the offset.
    /// </summary>
    private sealed class ClaimRow
    {
        public Guid Id { get; set; }
        public Guid ProjectId { get; set; }
        public Guid? RoleId { get; set; }
        public string Kind { get; set; } = nameof(TaskKind.Implementation);
        public Guid? SourceDesignStudyId { get; set; }
        public string? BaseBranch { get; set; }
        public string? BaseCommit { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string AcceptanceCriteria { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int Priority { get; set; }
        public int Attempts { get; set; }
        public int AgentAttempts { get; set; }
        public int InfrastructureAttempts { get; set; }
        public int MaxAttempts { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime AvailableAt { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public string LeaseOwner { get; set; } = string.Empty;
        public DateTime LeaseUntil { get; set; }
        public Guid? ClaimedAgentId { get; set; }
        public string? StopReason { get; set; }
        public string? StopDetail { get; set; }
        public string? RetryGuidance { get; set; }
        public string? RetryGuidanceActor { get; set; }
        public DateTime? RetryGuidanceUpdatedAt { get; set; }
        public bool RetryGuidancePending { get; set; }
        public DateTime? RetryGuidanceAppliedAt { get; set; }
        public decimal? BudgetUsd { get; set; }
        public string? WorkScope { get; set; }
        public Guid? AutonomySessionId { get; set; }
        public Guid? AutonomyProposalId { get; set; }
        public string DependsOnTaskIds { get; set; } = "[]";

        public TaskItem ToTaskItem() => new()
        {
            Id = Id,
            ProjectId = ProjectId,
            RoleId = RoleId,
            Kind = Enum.Parse<TaskKind>(Kind),
            SourceDesignStudyId = SourceDesignStudyId,
            BaseBranch = BaseBranch,
            BaseCommit = BaseCommit,
            Title = Title,
            Description = Description,
            AcceptanceCriteria = AcceptanceCriteria,
            Status = Enum.Parse<WorkItemStatus>(Status),
            Priority = Priority,
            Attempts = Attempts,
            AgentAttempts = AgentAttempts,
            InfrastructureAttempts = InfrastructureAttempts,
            MaxAttempts = MaxAttempts,
            CreatedAt = AsUtc(CreatedAt),
            AvailableAt = AsUtc(AvailableAt),
            StartedAt = AsUtc(StartedAt),
            CompletedAt = AsUtc(CompletedAt),
            LeaseOwner = LeaseOwner,
            LeaseUntil = AsUtc(LeaseUntil),
            ClaimedAgentId = ClaimedAgentId,
            StopReason = StopReason is null ? null : Enum.Parse<TaskStopReason>(StopReason),
            StopDetail = StopDetail,
            RetryGuidance = RetryGuidance,
            RetryGuidanceActor = RetryGuidanceActor,
            RetryGuidanceUpdatedAt = AsUtc(RetryGuidanceUpdatedAt),
            RetryGuidancePending = RetryGuidancePending,
            RetryGuidanceAppliedAt = AsUtc(RetryGuidanceAppliedAt),
            BudgetUsd = BudgetUsd,
            WorkScope = WorkScope,
            AutonomySessionId = AutonomySessionId,
            AutonomyProposalId = AutonomyProposalId,
            DependsOnTaskIds = JsonSerializer.Deserialize<List<Guid>>(DependsOnTaskIds, EventJsonOptions)
                ?? new List<Guid>()
        };
    }

    private sealed class UnstaffedRow
    {
        public string Role { get; set; } = string.Empty;
        public int ReadyCount { get; set; }
    }

    private sealed class WorkerCapacityRow
    {
        public string Worker { get; set; } = string.Empty;
        public int ReadyCount { get; set; }
        public int EffectiveCapacity { get; set; }
    }

    private sealed class ClaimableReadyByRoleRow
    {
        public Guid RoleId { get; set; }
        public string Role { get; set; } = string.Empty;
        public int ReadyCount { get; set; }
    }

    private sealed class ExpiredRow
    {
        public Guid Id { get; set; }
        public int Attempts { get; set; }
        public int InfrastructureAttempts { get; set; }
    }

    private sealed class OrphanRunRow
    {
        public Guid Id { get; set; }
        public Guid AgentInstanceId { get; set; }
        public string? OpenCodeSessionId { get; set; }
        public Guid? WorkerId { get; set; }
        public string? WorktreePath { get; set; }
        public string? BranchName { get; set; }
    }

    /// <summary>The bounded interrupt result recorded on the recovered run.</summary>
    private readonly record struct RecoveryInterrupt(
        bool Attempted,
        bool Succeeded,
        string? Error);

    private sealed class LatestRunRow
    {
        public Guid Id { get; set; }
        public string? Status { get; set; }
        public Guid AgentInstanceId { get; set; }
        public string? CommitSha { get; set; }
        public decimal CostUsd { get; set; }
        public string? Summary { get; set; }
    }
}
