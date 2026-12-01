using AgentAtrium.Core.OpenCode;
using Microsoft.Extensions.Configuration;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// Deployment-specific values for the first-run seed. The defaults are the local development
/// project and the documented per-role models, so an absent <c>AgentAtrium:Seed</c> section
/// changes nothing. A preview deployment overrides the project path, verify command, agent name
/// and demo-data flag through configuration.
/// </summary>
public sealed class AtriumSeedOptions
{
    public const string SectionName = "AgentAtrium:Seed";

    public const string DefaultProjectName = "AgentAtrium";
    public const string DefaultRepoPath = @"D:\dev\agentatrium";
    public const string DefaultBranchName = "dev";
    public const string DefaultSetupCommand = "dotnet restore AgentAtrium.slnx";
    public const string DefaultVerifyCommand = "dotnet test AgentAtrium.slnx";

    public string ProjectName { get; set; } = DefaultProjectName;
    public string RepoPath { get; set; } = DefaultRepoPath;
    public string DefaultBranch { get; set; } = DefaultBranchName;
    public string SetupCommand { get; set; } = DefaultSetupCommand;
    public string VerifyCommand { get; set; } = DefaultVerifyCommand;

    /// <summary>
    /// Optional model override for every seeded role, in <c>provider/id</c> form with an
    /// optional <c>#variant</c>. Blank keeps the documented per-role defaults.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>
    /// Optional OpenCode agent name applied to every seeded role, for example <c>build</c>.
    /// <see langword="null"/> (the default) keeps the per-role names such as <c>programmer</c>.
    /// A non-null value must not be blank.
    /// </summary>
    public string? AgentName { get; set; }

    /// <summary>
    /// When true (the default) the seed also creates the demo tasks, runs, events and approval.
    /// Set false for a deployment where the demo Running rows would look like real work or leave
    /// a fake active run for the supervisor to poll. A clean seed creates only the project,
    /// roles, idle agents and the Stopped loop row.
    /// </summary>
    public bool IncludeDemoData { get; set; } = true;

    /// <summary>Reads and validates the optional <c>AgentAtrium:Seed</c> section.</summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown with the offending key when a required value is blank, the model reference is
    /// malformed, or an explicitly supplied agent name is blank. Startup must fail loudly instead
    /// of seeding an unusable project.
    /// </exception>
    public static AtriumSeedOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = configuration.GetSection(SectionName).Get<AtriumSeedOptions>() ?? new AtriumSeedOptions();
        options.Normalize();
        options.Validate();
        return options;
    }

    /// <summary>Trims surrounding whitespace and treats a blank model as "no override".</summary>
    public void Normalize()
    {
        ProjectName = (ProjectName ?? string.Empty).Trim();
        RepoPath = (RepoPath ?? string.Empty).Trim();
        DefaultBranch = (DefaultBranch ?? string.Empty).Trim();
        SetupCommand = (SetupCommand ?? string.Empty).Trim();
        VerifyCommand = (VerifyCommand ?? string.Empty).Trim();
        Model = string.IsNullOrWhiteSpace(Model) ? null : Model.Trim();

        // An explicitly empty AgentName is an error rather than "keep the defaults", so that a
        // typo in a deployment env file cannot silently seed roles that OpenCode does not have.
        AgentName = AgentName?.Trim();
    }

    /// <summary>Validates the values without touching the database.</summary>
    public void Validate()
    {
        Require(ProjectName, nameof(ProjectName));
        Require(RepoPath, nameof(RepoPath));
        Require(DefaultBranch, nameof(DefaultBranch));
        Require(VerifyCommand, nameof(VerifyCommand));

        if (AgentName is not null)
        {
            Require(AgentName, nameof(AgentName));
        }

        if (Model is not null && !OpenCodeModelRefParser.TryParse(Model, out _, out var error))
        {
            throw new InvalidOperationException(
                $"AgentAtrium:Seed:Model '{Model}' is not a valid OpenCode model reference: {error} " +
                "Use 'provider/id' with an optional '#variant', for example 'anthropic/claude-sonnet-5-5'.");
        }
    }

    /// <summary>
    /// Returns the normalized model reference, or <see langword="null"/> to keep the per-role
    /// defaults. Validation must have run first; this repeats the parse defensively.
    /// </summary>
    public string? ResolveModel()
    {
        if (Model is null)
        {
            return null;
        }

        if (!OpenCodeModelRefParser.TryParse(Model, out var parsed, out var error))
        {
            throw new InvalidOperationException(
                $"AgentAtrium:Seed:Model '{Model}' is not a valid OpenCode model reference: {error}");
        }

        return parsed!.Variant is null
            ? $"{parsed.ProviderId}/{parsed.Id}"
            : $"{parsed.ProviderId}/{parsed.Id}#{parsed.Variant}";
    }

    private static void Require(string value, string property)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"AgentAtrium:Seed:{property} must not be blank when the AgentAtrium:Seed section is used.");
        }
    }
}
