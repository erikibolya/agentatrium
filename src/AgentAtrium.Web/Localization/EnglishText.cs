namespace AgentAtrium.Web.Localization;

/// <summary>The English catalog. It is the base for the Czech catalog and the fallback language.</summary>
public class EnglishText : AtriumText
{
    public static readonly EnglishText Instance = new();

    public override string Code => "en";

    public override CommonText Common { get; } = new();
    public override NavText Nav { get; } = new();
    public override HeaderText Header { get; } = new();
    public override BoardText Board { get; } = new();
    public override TaskText Task { get; } = new();
    public override DesignText Design { get; } = new();
    public override AuditText Audit { get; } = new();
    public override PriorityText Priority { get; } = new();
    public override SearchText Search { get; } = new();
    public override IntakeText Intake { get; } = new();
    public override HireText Hire { get; } = new();
    public override LoopText Loop { get; } = new();
    public override ProjectPanelText ProjectPanel { get; } = new();
    public override AutonomyText Autonomy { get; } = new();
    public override WorkingHoursText WorkingHours { get; } = new();
    public override OfficeText Office { get; } = new();
    public override DeskText Desk { get; } = new();
    public override RunsText Runs { get; } = new();
    public override ReviewText Review { get; } = new();
    public override SettingsText Settings { get; } = new();
    public override ProjectsText Projects { get; } = new();
    public override LifecycleText Lifecycle { get; } = new();
    public override WorkersText Workers { get; } = new();
    public override ErrorsText Errors { get; } = new();
    public override StatusText Status { get; } = new();
    public override RoleText Roles { get; } = new();
    public override TeamText Team { get; } = new();
    public override KnowledgeText Knowledge { get; } = new();
    public override MessagesText Messages { get; } = new();
    public override FailureText Failure { get; } = new();
    public override RemediationChatText RemediationChat { get; } = new();
    public override RoleAssistantText RoleAssistant { get; } = new();
    public override AdminText Admin { get; } = new();
    public override AccountText Account { get; } = new();
    public override PreferencesText Preferences { get; } = new();
    public override InstanceAdminText InstanceAdmin { get; } = new();
}
