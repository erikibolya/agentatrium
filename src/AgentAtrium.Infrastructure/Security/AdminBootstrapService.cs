using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Security;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Security;

public enum AdminBootstrapOutcome
{
    Disabled,
    Skipped,
    Created,
    Recovered
}

/// <summary>
/// Creates the first administrator from environment/configuration exactly once: only while the
/// account table is empty. It also fills in ownership for every pre-auth project and task. If the
/// deployment explicitly enables recovery, it promotes and resets the configured existing account
/// instead of creating a new one.
/// </summary>
public sealed class AdminBootstrapService(
    IDbContextFactory<AtriumDbContext> factory,
    AccountManager accounts,
    IOptions<AtriumSecurityOptions> options,
    ILogger<AdminBootstrapService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await EnsureAsync(cancellationToken);
        }
        catch (InvalidOperationException)
        {
            // A missing or weak bootstrap password is a configuration error. Fail startup
            // loudly so a deployment cannot silently boot without its first administrator.
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Admin bootstrap could not run because the database is unavailable; the board will report the read failure until it is back.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Runs the bootstrap once and returns what it did. Tests call this directly.</summary>
    public async Task<AdminBootstrapOutcome> EnsureAsync(CancellationToken cancellationToken = default)
    {
        var plan = BuildPlan();
        if (plan is null)
        {
            return AdminBootstrapOutcome.Disabled;
        }

        if (!await accounts.AnyAccountsAsync(cancellationToken))
        {
            if (!plan.Enabled)
            {
                logger.LogWarning(
                    "Admin recovery was requested but no account exists; recovery never creates an account.");
                return AdminBootstrapOutcome.Skipped;
            }

            var created = await accounts.CreateBootstrapAdminAsync(
                plan.DisplayName,
                plan.Email,
                plan.Password,
                cancellationToken);

            if (created.Status == RegistrationStatus.Success && created.Account is not null)
            {
                await AssignUnownedWorkAsync(created.Account.Id, cancellationToken);
                logger.LogInformation("Bootstrap admin account created.");
                return AdminBootstrapOutcome.Created;
            }

            if (created.Status == RegistrationStatus.DuplicateEmail)
            {
                // A racing first start won the unique index. Do not create a second admin.
                var existing = await accounts.FindByEmailAsync(plan.Email, cancellationToken);
                if (existing is { Role: AccountRole.Admin, IsBootstrapAdmin: true })
                {
                    await AssignUnownedWorkAsync(existing.Id, cancellationToken);
                }

                logger.LogInformation("Bootstrap admin skipped because an account already exists.");
                return AdminBootstrapOutcome.Skipped;
            }

            throw new InvalidOperationException(
                "The bootstrap admin account could not be created. Check the configured display name, email and password policy.");
        }

        if (plan.Recovery)
        {
            if (await accounts.RecoverAdminAsync(plan.Email, plan.Password, cancellationToken))
            {
                var recovered = await accounts.FindByEmailAsync(plan.Email, cancellationToken);
                if (recovered is not null)
                {
                    await AssignUnownedWorkAsync(recovered.Id, cancellationToken);
                }

                logger.LogInformation("Bootstrap admin password recovered from the environment.");
                return AdminBootstrapOutcome.Recovered;
            }

            logger.LogWarning(
                "Admin recovery was requested but no existing account matched the configured bootstrap email; no account was created.");
            return AdminBootstrapOutcome.Skipped;
        }

        var existingBootstrap = await accounts.FindByEmailAsync(plan.Email, cancellationToken);
        if (existingBootstrap is { Role: AccountRole.Admin, IsBootstrapAdmin: true })
        {
            // A previous start may have created the account before ownership was written.
            await AssignUnownedWorkAsync(existingBootstrap.Id, cancellationToken);
        }

        logger.LogInformation("Bootstrap admin skipped because accounts already exist.");
        return AdminBootstrapOutcome.Skipped;
    }

    private BootstrapPlan? BuildPlan()
    {
        var bootstrap = options.Value.BootstrapAdmin;
        if (!bootstrap.Enabled && !bootstrap.RecoveryEnabled)
        {
            return null;
        }

        if (!AccountValidation.TryNormalizeEmail(bootstrap.Email, out var normalizedEmail, out _))
        {
            throw new InvalidOperationException(
                "AgentAtrium:Security:BootstrapAdmin:Email must be a valid email address when bootstrap or recovery is enabled.");
        }

        if (string.IsNullOrWhiteSpace(bootstrap.Password))
        {
            throw new InvalidOperationException(
                "AgentAtrium:Security:BootstrapAdmin:Password must be supplied from the environment when bootstrap or recovery is enabled.");
        }

        var passwordErrors = AtriumPasswordPolicy.Validate(bootstrap.Password);
        if (passwordErrors.Count > 0)
        {
            throw new InvalidOperationException(
                "AgentAtrium:Security:BootstrapAdmin:Password does not meet the password policy: "
                + string.Join(" ", passwordErrors));
        }

        var displayNameValid = AccountValidation.TryNormalizeDisplayName(
            bootstrap.DisplayName,
            out var displayName,
            out var displayNameError);
        if (!displayNameValid)
        {
            throw new InvalidOperationException(
                "AgentAtrium:Security:BootstrapAdmin:DisplayName is invalid: " + displayNameError);
        }

        return new BootstrapPlan(
            normalizedEmail,
            displayName,
            bootstrap.Password,
            bootstrap.Enabled,
            bootstrap.RecoveryEnabled);
    }

    private async Task AssignUnownedWorkAsync(Guid adminId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var projects = await db.Projects
            .Where(x => x.OwnerAccountId == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(x => x.OwnerAccountId, adminId),
                cancellationToken);
        var tasks = await db.TaskItems
            .Where(x => x.OwnerAccountId == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(x => x.OwnerAccountId, adminId),
                cancellationToken);

        if (projects > 0 || tasks > 0)
        {
            logger.LogInformation(
                "Assigned {ProjectCount} existing projects and {TaskCount} existing tasks to the bootstrap admin.",
                projects,
                tasks);
        }
    }

    private sealed record BootstrapPlan(
        string Email,
        string DisplayName,
        string Password,
        bool Enabled,
        bool Recovery);
}
