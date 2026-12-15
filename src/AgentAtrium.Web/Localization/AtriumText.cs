using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Localization;

namespace AgentAtrium.Web.Localization;

/// <summary>
/// The type-safe EN/CS catalog. Each group exposes one property per user-facing string, so a
/// missing translation is a compile error and the parity test also fails on it. English is the
/// base class; the Czech catalog derives from it and overrides every key.
/// </summary>
public abstract class AtriumText
{
    public abstract string Code { get; }

    public abstract CommonText Common { get; }
    public abstract NavText Nav { get; }
    public abstract HeaderText Header { get; }
    public abstract BoardText Board { get; }
    public abstract TaskText Task { get; }
    public abstract DesignText Design { get; }
    public abstract AuditText Audit { get; }
    public abstract PriorityText Priority { get; }
    public abstract SearchText Search { get; }
    public abstract IntakeText Intake { get; }
    public abstract HireText Hire { get; }
    public abstract LoopText Loop { get; }
    public abstract ProjectPanelText ProjectPanel { get; }
    public abstract AutonomyText Autonomy { get; }
    public abstract WorkingHoursText WorkingHours { get; }
    public abstract OfficeText Office { get; }
    public abstract DeskText Desk { get; }
    public abstract RunsText Runs { get; }
    public abstract ReviewText Review { get; }
    public abstract SettingsText Settings { get; }
    public abstract ProjectsText Projects { get; }
    public abstract LifecycleText Lifecycle { get; }
    public abstract WorkersText Workers { get; }
    public abstract ErrorsText Errors { get; }
    public abstract StatusText Status { get; }
    public abstract RoleText Roles { get; }
    public abstract TeamText Team { get; }
    public abstract KnowledgeText Knowledge { get; }
    public abstract MessagesText Messages { get; }
    public abstract FailureText Failure { get; }
    public abstract RemediationChatText RemediationChat { get; }
    public abstract RoleAssistantText RoleAssistant { get; }
    public abstract AdminText Admin { get; }
    public abstract AccountText Account { get; }
    public abstract PreferencesText Preferences { get; }
    public abstract InstanceAdminText InstanceAdmin { get; }

    /// <summary>The catalog for a culture; anything unknown falls back to English.</summary>
    public static AtriumText For(CultureInfo? culture) =>
        AtriumLanguages.IsUiCzech(culture?.Name) ? CzechText.Instance : EnglishText.Instance;
}

/// <summary>
/// Short static access for Razor and code-behind: <c>UiText.Board.Search</c> resolves against the
/// current UI culture, so a request or a test culture changes the whole rendered page.
/// </summary>
public static class UiText
{
    public static AtriumText Current => AtriumText.For(CultureInfo.CurrentUICulture);

    public static CommonText Common => Current.Common;
    public static NavText Nav => Current.Nav;
    public static HeaderText Header => Current.Header;
    public static BoardText Board => Current.Board;
    public static TaskText Task => Current.Task;
    public static DesignText Design => Current.Design;
    public static AuditText Audit => Current.Audit;
    public static PriorityText Priority => Current.Priority;
    public static SearchText Search => Current.Search;
    public static IntakeText Intake => Current.Intake;
    public static HireText Hire => Current.Hire;
    public static LoopText Loop => Current.Loop;
    public static ProjectPanelText ProjectPanel => Current.ProjectPanel;
    public static AutonomyText Autonomy => Current.Autonomy;
    public static WorkingHoursText WorkingHours => Current.WorkingHours;
    public static OfficeText Office => Current.Office;
    public static DeskText Desk => Current.Desk;
    public static RunsText Runs => Current.Runs;
    public static ReviewText Review => Current.Review;
    public static SettingsText Settings => Current.Settings;
    public static ProjectsText Projects => Current.Projects;
    public static LifecycleText Lifecycle => Current.Lifecycle;
    public static WorkersText Workers => Current.Workers;
    public static ErrorsText Errors => Current.Errors;
    public static StatusText Status => Current.Status;
    public static RoleText Roles => Current.Roles;
    public static TeamText Team => Current.Team;
    public static KnowledgeText Knowledge => Current.Knowledge;
    public static MessagesText Messages => Current.Messages;
    public static FailureText Failure => Current.Failure;
    public static RemediationChatText RemediationChat => Current.RemediationChat;
    public static RoleAssistantText RoleAssistant => Current.RoleAssistant;
    public static AdminText Admin => Current.Admin;
    public static AccountText Account => Current.Account;
    public static PreferencesText Preferences => Current.Preferences;
    public static InstanceAdminText InstanceAdmin => Current.InstanceAdmin;
}

public class CommonText
{
    public virtual string Close => "Close";
    public virtual string Cancel => "Cancel";
    public virtual string Save => "Save";
    public virtual string Remove => "Remove";
    public virtual string Edit => "Edit";
    public virtual string Back => "Back";
    public virtual string Reload => "Reload";
    public virtual string Loading => "Loading…";
    public virtual string None => "None";
    public virtual string Project => "Project";
    public virtual string Status => "Status";
    public virtual string Priority => "Priority";
    public virtual string Task => "Task";
    public virtual string Agent => "Agent";
    public virtual string Role => "Role";
    public virtual string Attempt => "Attempt";
    public virtual string Started => "Started";
    public virtual string Ended => "Ended";
    public virtual string Duration => "Duration";
    public virtual string Cost => "Cost";
    public virtual string Tokens => "Tokens";
    public virtual string Commit => "Commit";
    public virtual string Branch => "Branch";
    public virtual string Worktree => "Worktree";
    public virtual string Command => "Command";
    public virtual string ExitCode => "Exit code";
    public virtual string Failure => "Failure";
    public virtual string Feedback => "Feedback";
    public virtual string Summary => "Summary";
    public virtual string Timeline => "Timeline";
    public virtual string DiffStat => "Diff stat";
    public virtual string Verify => "Verify";
    public virtual string Screenshots => "Screenshots";
    public virtual string Findings => "Findings";
    public virtual string Open => "Open";
    public virtual string Settings => "Settings";
    public virtual string Runs => "Runs";
    public virtual string Tasks => "Tasks";
    public virtual string Budget => "Budget";
    public virtual string Repository => "Repository";
    public virtual string Model => "Model";
    public virtual string Desk => "Desk";
    public virtual string Colour => "Colour";
    public virtual string Look => "Look";
    public virtual string Worker => "Worker";
    public virtual string Yes => "Yes";
    public virtual string No => "No";
    public virtual string Missing => "—";
    public virtual string Unknown => "Unknown";
    public virtual string Exit => "exit";
    public virtual string Run => "Run";

    /// <summary>A relative age for a heartbeat, build or other freshness label.</summary>
    public virtual string Age(TimeSpan? age) => age switch
    {
        null => "never",
        { TotalSeconds: < 1 } => "just now",
        { TotalSeconds: < 60 } value => $"{value.TotalSeconds:0}s ago",
        { TotalMinutes: < 60 } value => $"{value.TotalMinutes:0}m ago",
        { TotalHours: < 24 } value => $"{value.TotalHours:0}h ago",
        { } value => $"{value.TotalDays:0}d ago"
    };
}

public class NavText
{
    public virtual string Primary => "Primary";
    public virtual string Board => "Board";
    public virtual string Office => "Office";
    public virtual string Designs => "Designs";
    public virtual string Audits => "Audits";
    public virtual string Runs => "Runs";
    public virtual string Knowledge => "Knowledge";
    public virtual string Metrics => "Metrics";
    public virtual string Projects => "Projects";
    public virtual string Settings => "Settings";
    public virtual string Workers => "Workers";
    public virtual string Admin => "Users";
    public virtual string Language => "Language";
    public virtual string English => "EN";
    public virtual string Czech => "CS";
    public virtual string Theme => "Theme";
    public virtual string ToggleLightMode => "Toggle light mode";
    public virtual string EnglishName => "English";
    public virtual string CzechName => "Čeština";
}

public class HeaderText
{
    public virtual string Tagline => "AI operations floor";
    public virtual string GitHub => "GitHub";
    public virtual string Brand => "AgentAtrium";
}

public class BoardText
{
    public virtual string PageTitle => "AgentAtrium — Board";
    public virtual string Opening => "Opening the atrium";
    public virtual string ReadFailed => "Read failed";
    public virtual string EmptyAtrium => "Empty atrium";
    public virtual string BoardCouldNotBeRead => "The board could not be read.";
    public virtual string NoProject => "No project is persisted yet.";
    public virtual string ReadOnlyHint => "The board is read-only and shows persisted state only. It never substitutes demo data.";
    public virtual string LiveRefreshFailed => "Live refresh failed:";
    public virtual string ShowingLastGood => " · showing the last good snapshot from ";
    public virtual string Floor => "Floor 01 / Operations";
    public virtual string Subtitle => "A live operations floor for autonomous agents. Board first, office second, real OpenCode sessions underneath.";
    public virtual string Search => "Search";
    public virtual string SearchTitle => "Search queued, in-progress and failed tasks · Ctrl/Cmd+K";
    public virtual string NewTask => "New task";
    public virtual string QueuedTab => "Queued";
    public virtual string ProgressTab => "In progress";
    public virtual string FailedTab => "Failed";
    public virtual string DoneTab => "Done";
    public virtual string QueuedHint => "Backlog and ready work · priority first";
    public virtual string ProgressHint => "Review first · then running";
    public virtual string FailedHint => "Blocked work · retry or resolve";
    public virtual string DoneHint => "Newest first · shipped this cycle";
    public virtual string BoardTasksAria => "Board tasks";
    public virtual string EmptyQueued => "Nothing queued yet.";
    public virtual string EmptyProgress => "Nothing in progress.";
    public virtual string EmptyFailed => "Nothing is stuck right now.";
    public virtual string EmptyDone => "Nothing has shipped yet.";
    public virtual string SelectedTask => "Selected task";
    public virtual string PartOfGoal => "Part of goal · ";
    public virtual string FeatureTasks => "Feature tasks · {0}";
    public virtual string RunEvidence => "Run evidence";
    public virtual string NoRunSelected => "No run selected.";
    public virtual string NoPersistedRun => "This task has no persisted run yet. The panel only shows rows from the run history.";
    public virtual string AttemptHash => "Run #";
    public virtual string CommitAndBranch => "Commit and branch";
    public virtual string Stdout => "stdout";
    public virtual string Stderr => "stderr";
    public virtual string NoRunEvents => "No run events recorded.";
    public virtual string LoadingRunEvidence => "Loading run evidence…";
    public virtual string CurrentTask => "Current task";
    public virtual string WaitingForWork => "Waiting for work";
    public virtual string DeskToday => "Desk {0} · ${1} today";
    public virtual string SelectHint => "Select a task card to see its latest persisted run. The full history is on";
    public virtual string SelectAgentOrTask => "Select an agent or a task to inspect persisted state.";
    public virtual string NewRequest => "New request";
    public virtual string SubmitTask => "Submit task";
    public virtual string SubmitTaskTitle => "Queue a task directly";
    public virtual string SubmitTaskHint => "Write the task yourself. The project is the one you are viewing; the server records your account as its creator.";
    public virtual string TaskTitle => "Title";
    public virtual string TaskDescription => "Description";
    public virtual string TaskAcceptanceCriteria => "Acceptance criteria";
    public virtual string TaskRole => "Role";
    public virtual string TaskPriority => "Priority (1 is highest)";
    public virtual string TaskMaxAttempts => "Max attempts";
    public virtual string SubmitTaskAction => "Queue task";
    public virtual string TaskSubmitted => "Task queued in this project.";
    public virtual string TaskFormUnavailable => "This project has no agent that can own a task. Hire an agent first.";
    public virtual string TalkToAria => "Talk to Aria";
    public virtual string IntakeDescription => "Describe the feature in one message. Aria will read it, split it into tasks for the right specialists, and keep the steps under one goal.";
    public virtual string ComposerPlaceholder => "What should we build? Add screenshots, files or context…";
    public virtual string Attach => "+ Attach";
    public virtual string File => "FILE";
    public virtual string PasteHint => "Paste images or files with Ctrl+V";
    public virtual string AttachmentCounter => "{0}/{1} · max {2} MB";
    public virtual string TaskBudget => "Task budget (USD)";
    public virtual string NoPerTaskCap => "No per-task cap";
    public virtual string BudgetHint => "Blank leaves the task uncapped; 0 means no spend.";
    public virtual string GoalPlanningHint => "The goal gets its own planning run; every child task gets a worktree, reviewer and merge.";
    public virtual string GoalAcceptanceCriteria => "The orchestrator plan covers the request and creates one or more executable tasks.";
    public virtual string SendToAria => "Send to Aria";
    public virtual string PreparingRecruitingDesk => "Preparing the recruiting desk…";
    public virtual string RecruitingDeskCouldNotOpen => "The recruiting desk could not open.";
    public virtual string RosterCouldNotBeRead => "The roster could not be read.";
    public virtual string ActiveAgents => "Active agents";
    public virtual string ActiveAgentsHint => "thinking or working";
    public virtual string InFlight => "In flight";
    public virtual string InFlightHint => "running + review";
    public virtual string NeedsYou => "Needs you";
    public virtual string NeedsYouHint => "review or blocked";
    public virtual string SpendToday => "Spend today";
    public virtual string SpendTodayHint => "sum of agent cost today";
    public virtual string LiveUpdated => "Live · updated {0}";
    public virtual string PausedLastUpdate => "Paused · last update {0}";
    public virtual string PausedNoRead => "Paused · no successful read";
    public virtual string NoSnapshot => "No snapshot yet";
    public virtual string WaitingForFirstRead => "Waiting for the first read";
    public virtual string ReReadsPostgres => "The board re-reads Postgres on the refresh interval.";
    public virtual string EmptyBoardMessage => "The database answered but has no project to draw. A fresh database is seeded on startup; if the project is gone, add one and the board will pick it up on the next refresh.";
    public virtual string RetryingEvery => "Retrying every {0} s.";
    public virtual string RefreshDisabled => "Automatic refresh is disabled; reload to retry.";
    public virtual string PartOfGoalAria => "Part of goal: {0}";
}

public class TaskText
{
    public virtual string Unassigned => "Unassigned";
    public virtual string NoRunYet => "No run yet";
    public virtual string Delegated => "Delegated";
    public virtual string Working => "Working";
    public virtual string ActiveSteps => "{0} of {1} steps is being worked on";
    public virtual string ActiveStepsTitle => "Working · {0} step";
    public virtual string ExpandGoal => "Expand goal";
    public virtual string CollapseGoal => "Collapse goal";
    public virtual string PriorityAria => "Priority P{0}";
    public virtual string ChangePriorityAria => "Priority P{0} for {1}. Change priority.";
    public virtual string PriorityLevels => "Priority levels";
    public virtual string MoveUp => "↑ Move up";
    public virtual string MoveDown => "↓ Move down";
    public virtual string ExpandSteps => "Expand steps";
    public virtual string CollapseSteps => "Collapse steps";
    public virtual string MoveUpAria => "Move {0} up one priority level";
    public virtual string MoveDownAria => "Move {0} down one priority level";
    public virtual string PriorityHint => "P1 runs first. Equal priorities keep the oldest task first.";
    public virtual string Highest => " (highest)";
    public virtual string Lowest => " (lowest)";
    public virtual string BlockedForReason => "This task is blocked for the persisted reason.";
    public virtual string BlockedBudget => "blocked · budget exhausted";
    public virtual string BlockedAttempts => "blocked · max attempts";
    public virtual string BlockedVerify => "blocked · verify failed";
    public virtual string BlockedHuman => "blocked · human";
    public virtual string BlockedPrefix => "blocked · ";
    public virtual string VerifyFailed => "verify failed";
    public virtual string NoVerify => "no verify";
    public virtual string RunEnded => "ended {0}";
    public virtual string RunStarted => "started {0}";
    public virtual string BranchCommit => "branch {0} · commit {1}";
    public virtual string NeedsAttention => "Needs attention";
    public virtual string NeedsAttentionHint => "A blocked task needs a decision. Open Resolve to see what happened and choose the next step.";
    public virtual string Resolve => "Resolve";
    public virtual string Retry => "Retry";
    public virtual string RetryWithGuidance => "Retry with guidance";
    public virtual string RetryGuidanceLabel => "Optional note for the next run";
    public virtual string RetryGuidancePlaceholder => "What should the agent do differently? Advice only; acceptance, review, verify and budgets still apply.";
    public virtual string RetryGuidancePending => "Guidance pending · applies on the next claim";
    public virtual string RetryGuidanceApplied => "Guidance applied to an earlier run";
    public virtual string RetryGuidanceBy => "by {0}";
    public virtual string RetryGuidancePendingTitle => "Guidance pending for the next run";
    public virtual string RetryGuidancePendingHint => "A human note will be added to the next run prompt as advice. Acceptance, review, verify and budgets still apply.";
    public virtual string AgentAttemptsUsed => "agent attempts {0} / {1}";
    public virtual string AgentAttemptLabel => "Agent attempt {0}/{1}";
    public virtual string InfraRetriesLabel => "{0} infra retries";
    public virtual string TotalRunsLabel => "{0} total runs";
    public virtual string RunNumber => "run #{0}";
    public virtual string GoalBadge => "Goal {0}/{1}";
    public virtual string GoalDone => "Goal · {0}/{1} done";
    public virtual string RunBadge => "run {0}";
    public virtual string FromGoal => "From goal · {0}";
    public virtual string DelegatedFallback => "delegated";
    public virtual string PersistedStopReason => "Persisted stop reason";
    public virtual string Infrastructure => "Infrastructure";
    public virtual string BlockedMaxAttempts => "Max attempts";
    public virtual string BudgetExhaustedStop => "Budget exhausted";
    public virtual string MaxAttemptsStop => "Max attempts";
    public virtual string AutonomySessionEnded => "Autonomy session ended";
    public virtual string Assigned => "Assigned {0}";
    public virtual string NotStarted => "Not started";
    public virtual string NotStartedHint => "Not started — no run yet";
    public virtual string WorkingFor => "Working {0}";
    public virtual string StartedAgo => "Started {0} ago";
    public virtual string Worked => "Worked {0}";
    public virtual string EndedLabel => "Ended";
    public virtual string WorkingSince => "Working {0} since {1} (run #{2})";
    public virtual string StartingAt => "Started {0}; the run is starting — {1} elapsed (run #{2})";
    public virtual string WaitingAt => "Started {0}; the run is waiting for approval — {1} elapsed (run #{2})";
    public virtual string WorkedFrom => "Worked {0} from {1} to {2} (run #{3})";
    public virtual string EndedNoTime => "Run #{0} ended but no end time was recorded";
    public virtual string RunNow => "Run now";
    public virtual string RunNowTitle => "Run this task now";
    public virtual string RunNowHint => "The supervisor still claims through the durable queue. Run now makes this task first in line and wakes the worker; it never bypasses the brief, budget, review or state machine.";
    public virtual string RunNowFreeCapacity => "Use free capacity for {0}";
    public virtual string RunNowBoost => "Boost an external for this task";
    public virtual string RunNowApproveBrief => "Approve brief and run";
    public virtual string RunNowResolve => "Resolve first";
    public virtual string RunNowRecommended => "Recommended: an idle {0} agent is available.";
    public virtual string RunNowBusy => "This task is already running or in review; Run now does not start a duplicate run.";
    public virtual string RunNowTerminal => "This task is Done or Cancelled and cannot run again.";
    public virtual string RunNowBlocked => "This task is blocked; resolve it before running it again.";
    public virtual string RunNowBriefRequired => "Approve the design brief before running this task.";
    public virtual string RunNowNeedsBoost => "No idle {0} agent or free builder slot is available. Boost an external or wait for a slot.";
    public virtual string RunNowQueued => "Task queued at the top of the queue; the supervisor will claim it now.";
    public virtual string RunNowBoosted => "A temporary externalist was started for this task.";
    public virtual string RunNowUnavailable => "Run now is not available for this task.";
    public virtual string RunNowNoRole => "This task has no role, so no agent can be matched to it.";
    public virtual string RunNowWaitingForEarlier => "This task is waiting for a dependency or an earlier task in its work scope.";
    public virtual string RunNowExhausted => "This task has no agent attempts left; resolve it instead.";
    public virtual string RunNowError => "Run now could not start this task.";
    public virtual string Delete => "Delete";
    public virtual string DeleteAria => "Delete task {0} permanently";
    public virtual string DeleteTitle => "Delete \"{0}\" permanently?";
    public virtual string DeleteWarning => "This cannot be undone. Deleting this task permanently removes its run history, events, review verdicts and attempts, approvals, retry guidance, recovery and remediation records, its evidence and intake folders, its recorded worktree and its local atrium/<taskId> branch. Other tasks, other projects and the repository checkout are kept.";
    public virtual string DeleteNameLabel => "Type the exact task title to confirm";
    public virtual string DeleteNameCaseSensitive => "The task title is case-sensitive. Leading and trailing spaces are trimmed.";
    public virtual string DeleteNameMismatch => "The task title does not match. Nothing was deleted.";
    public virtual string DeleteConfirm => "Delete task permanently";
    public virtual string DeleteBusy => "Deleting \"{0}\"…";
    public virtual string DeleteError => "The task could not be deleted.";
    public virtual string Deleted => "Task \"{0}\" was permanently deleted.";
    public virtual string DeleteRequestFailed => "The task could not be deleted: {0}";
}

public class DesignText
{
    public virtual string PanelTitle => "Design brief";
    public virtual string PanelHint => "The brief is the design contract. It can be edited only while the study is a draft.";
    public virtual string BriefLabel => "Brief";
    public virtual string SaveBrief => "Save brief";
    public virtual string SavingBrief => "Saving…";
    public virtual string ApproveBriefAction => "Approve brief and generate";
    public virtual string ApproveBriefHint => "Approval moves the design task to Ready and lets the Designer generate variants.";
    public virtual string BriefApprovedNotice => "The brief is approved; it is read-only from here on.";
    public virtual string ReadOnlyNotice => "The brief is read-only after approval.";
    public virtual string VisualChange => "Visual change";
    public virtual string VisualChangeHint => "Open a design study instead of an implementation task. It stays in Backlog until its brief is approved.";
    public virtual string DesignBadge => "Design review";
    public virtual string FromDesignBadge => "From design";
    public virtual string DesignBadgeTitle => "Design study: {0}";
    public virtual string Round => "Round {0} of {1}";
    public virtual string Variants => "{0} variants";
    public virtual string StatusDraft => "Draft";
    public virtual string StatusBriefApproved => "Brief approved";
    public virtual string StatusGenerating => "Generating";
    public virtual string StatusReview => "Design review";
    public virtual string StatusRevisionRequested => "Revision requested";
    public virtual string StatusApproved => "Approved";
    public virtual string StatusRejected => "Rejected";
    public virtual string StatusCancelled => "Cancelled";
    public virtual string TitleInvalid => "A study title is required and must be at most 200 characters.";
    public virtual string BriefTooLong => "The brief is too long; shorten it to 20000 characters.";
    public virtual string BriefRequired => "Write the brief before approving it.";
    public virtual string BriefLocked => "The brief is read-only after approval.";
    public virtual string StudyDecided => "This study was already decided.";
    public virtual string ReviewRequiredForRevision => "A revision can be requested only while the study is in design review.";
    public virtual string ReviewRequiredForApproval => "A variant can be approved only while the study is in design review.";
    public virtual string RoundLimit => "The study reached its maximum of three rounds.";
    public virtual string VariantLimit => "A round can hold at most three variants.";
    public virtual string VariantNotFound => "The variant was not found in the current round.";
    public virtual string VariantNotRendered => "Only a rendered variant can be selected.";
    public virtual string RevisionNoteRequired => "Write a revision note or leave an unresolved comment.";
    public virtual string VariantNameInvalid => "A variant name is required and must be at most 200 characters.";
    public virtual string VariantRationaleTooLong => "A variant rationale must be at most 2000 characters.";
    public virtual string NoteTooLong => "A note must be at most 4000 characters.";
    public virtual string DesignerUnavailable => "This project has no Designer agent. Hire one before opening a design study.";
    public virtual string DefaultAcceptanceCriteria => "Three project-native variants are rendered and a human approves one before implementation.";
    public virtual string NotFound => "The design study no longer exists in this project.";
    public virtual string BranchAlreadyApproved => "The approved design branch cannot be rejected or cancelled.";
    public virtual string Saved => "The brief was saved.";
    public virtual string SaveFailed => "The brief could not be saved. Try again.";
    public virtual string Approved => "The brief is approved; the design task is Ready.";
    public virtual string ApproveFailed => "The brief could not be approved. Try again.";
    public virtual string Loading => "Loading the design brief…";
    public virtual string LoadFailed => "The design brief could not be read.";
    public virtual string NoDesignerNote => "No design study exists for this task.";
    public virtual string CommentRequired => "Write a comment before saving it.";
    public virtual string ListPageTitle => "AgentAtrium — Design";
    public virtual string ListKicker => "Design Studio";
    public virtual string ListHeading => "Visual changes before code";
    public virtual string ListDescription => "Every visual change starts as a design study. Compare project-native variants, comment and approve a direction before a programmer touches production UI.";
    public virtual string ListEmptyTitle => "No design studies yet";
    public virtual string ListEmptyHeading => "Start a visual change with a brief";
    public virtual string ListEmptyHint => "Create a task and tick Visual change, or describe the visual work to Aria. The study stays in Backlog until its brief is approved.";
    public virtual string NewStudyAction => "New visual change";
    public virtual string OpenStudio => "Open studio";
    public virtual string ViewDesign => "View design";
    public virtual string StudioPageTitle => "Design Studio";
    public virtual string StudioKicker => "Design review";
    public virtual string AllDesigns => "All designs";
    public virtual string BackToBoard => "Back to board";
    public virtual string StudioLoading => "Loading the design studio…";
    public virtual string StudioNotFound => "The design study was not found or you cannot read it.";
    public virtual string StudioLoadFailed => "The design studio could not be read.";
    public virtual string BriefSection => "Brief";
    public virtual string VariantsSection => "Variants";
    public virtual string VariantsHint => "Compare the three project-native directions. The previews are static snapshots and never run scripts.";
    public virtual string NoVariants => "No variants are rendered in this round yet.";
    public virtual string VariantRound => "Round {0}";
    public virtual string ViewportLabel => "Preview width";
    public virtual string ViewportDesktop => "Desktop";
    public virtual string ViewportTablet => "Tablet";
    public virtual string ViewportMobile => "Mobile";
    public virtual string ViewportPhone => "Phone";
    public virtual string VariantTabsAria => "Design variants";
    public virtual string VariantIndexLabel => "Variant {0}";
    public virtual string ResizerAria => "Preview width in pixels";
    public virtual string ResizerHint => "Drag the handle or use the arrow keys. Arrow keys change width by 10 px; Shift+Arrow by 1 px; Home and End jump to the limits.";
    public virtual string PreviewWidthValue => "{0} px";
    public virtual string OpenInNewWindow => "Open in new window";
    public virtual string OpenInNewWindowAria => "Open {0} in a new window";
    public virtual string EnterFullScreenAria => "Enter full screen for {0}";
    public virtual string ExitFullScreen => "Exit full screen";
    public virtual string StudioPanels => "Studio panels";
    public virtual string ClosePanels => "Close panels";
    public virtual string CommentScopeAria => "Comment scope";
    public virtual string CommentScopeVariant => "This variant";
    public virtual string CommentScopeStudy => "Study";
    public virtual string SelectedVariantLabel => "Selected for approval: {0}";
    public virtual string NoVariantSelected => "No variant is selected for approval.";
    public virtual string PreviewMissingTitle => "Preview file is missing";
    public virtual string PreviewMissingBody => "The rendered preview is not in the artifact store. The variant data is still available.";
    public virtual string RebuildPreviewAria => "Rebuild preview for {0}";
    public virtual string RebuildMemberNotice => "Only a project administrator can rebuild a missing preview.";
    public virtual string FullScreen => "Full screen";
    public virtual string FullScreenTitle => "Full-screen preview of {0}";
    public virtual string ClosePreview => "Close preview";
    public virtual string PreviewUnavailable => "This variant has not been rendered yet.";
    public virtual string PreviewMissing => "The stored preview file is missing. Rebuild it from the retained design source.";
    public virtual string RebuildPreview => "Rebuild preview";
    public virtual string RebuildingPreview => "Rebuilding preview…";
    public virtual string RebuildPreviewSucceeded => "Preview rebuilt.";
    public virtual string RebuildPreviewFailed => "The preview could not be rebuilt. Try again.";
    public virtual string PreviewFrameTitle => "Preview of {0}, round {1}";
    public virtual string SelectForApproval => "Select for approval";
    public virtual string SelectedForApproval => "Selected for approval";
    public virtual string ApprovedVariant => "Approved variant";
    public virtual string CommentsSection => "Comments";
    public virtual string CommentsHint => "Comments are saved with the study and passed to the next Designer run.";
    public virtual string CommentsForVariant => "Comments on this variant";
    public virtual string CommentsForStudy => "Study comments";
    public virtual string NoComments => "No comments yet.";
    public virtual string CommentPlaceholder => "Add a comment…";
    public virtual string AddComment => "Comment";
    public virtual string AddingComment => "Saving…";
    public virtual string CommentAdded => "Comment saved.";
    public virtual string CommentFailed => "The comment could not be saved. Try again.";
    public virtual string AgentAuthor => "Designer agent";
    public virtual string UnknownAuthor => "Account";
    public virtual string AuthorLine => "{0} · round {1}";
    public virtual string DecisionSection => "Decision";
    public virtual string DecisionAdminOnly => "Only a project administrator can approve, reject or request a revision. You can read the study and add comments.";
    public virtual string DecisionNotInReview => "The decision controls appear when the study reaches design review.";
    public virtual string RevisionNoteLabel => "Revision note (required)";
    public virtual string RevisionNotePlaceholder => "What should the next round change?";
    public virtual string RequestRevision => "Request revision";
    public virtual string RequestingRevision => "Requesting…";
    public virtual string RevisionRequested => "Revision requested; the design task is Ready for the next round.";
    public virtual string RevisionHint => "A revision returns the design task to Ready and starts the next round.";
    public virtual string RoundLimitReached => "Round limit reached. The third round is final; approve or reject the study.";
    public virtual string ApproveSelected => "Approve selected";
    public virtual string Approving => "Approving…";
    public virtual string ApproveHint => "Select exactly one variant before approving.";
    public virtual string ApproveSucceeded => "Variant approved. The design task is Done without a merge.";
    public virtual string ApproveVariantFailed => "The variant could not be approved. Try again.";
    public virtual string ProgrammerUnavailable => "The project has no Programmer agent, so an approved variant cannot create an implementation task.";
    public virtual string DesignBranchMissing => "The design branch or commit is missing, so approval cannot create an implementation task. Re-run the design first.";
    public virtual string RejectStudy => "Reject study";
    public virtual string RejectNoteLabel => "Reason (optional)";
    public virtual string RejectNotePlaceholder => "Why is this direction rejected?";
    public virtual string ConfirmReject => "Reject";
    public virtual string Rejecting => "Rejecting…";
    public virtual string RejectSucceeded => "The study was rejected; no implementation task was created.";
    public virtual string RejectFailed => "The study could not be rejected. Try again.";
    public virtual string CancelReject => "Cancel";
    public virtual string OwnerLabel => "Owner";
    public virtual string UpdatedLabel => "Updated";
    public virtual string VariantCountLabel => "{0}/{1} variants";
    public virtual string ApprovedNotice => "A variant was approved. Implementation starts from the approved design branch.";
    public virtual string RejectedNotice => "This study was rejected; no implementation task was created.";
    public virtual string CancelledNotice => "This study was cancelled.";
    public virtual string DraftNotice => "The brief is a draft. Approve it to let the Designer generate variants.";
    public virtual string GeneratingNotice => "The Designer is rendering variants. The studio refreshes when they are ready.";
    public virtual string RevisionRequestedNotice => "A revision was requested. The next round is queued.";
    public virtual string RoundOf => "Round {0} of {1}";
    public virtual string NextActionLabel => "Next action";
    public virtual string LivePreviewSection => "Live preview";
    public virtual string LivePreviewHint => "The static snapshot is the default and the fallback. A live preview runs the final variant in an isolated instance with a preview-only database; it expires automatically.";
    public virtual string LivePreviewAction => "Live preview";
    public virtual string LivePreviewStarting => "Starting…";
    public virtual string LivePreviewStop => "Stop live preview";
    public virtual string LivePreviewStopping => "Stopping…";
    public virtual string LivePreviewOpen => "Open live preview";
    public virtual string LivePreviewReady => "Live preview ready";
    public virtual string LivePreviewExpires => "Expires {0}";
    public virtual string LivePreviewExpired => "Expired; the static snapshot is the fallback.";
    public virtual string LivePreviewSelectFirst => "Select the final variant before starting a live preview.";
    public virtual string LivePreviewUnavailable => "Live preview is not available for this deployment. The static snapshot is still the source of truth.";
    public virtual string LivePreviewStaticFallback => "Static snapshot";
    public virtual string LivePreviewStopped => "Live preview stopped; the static snapshot stays available.";
    public virtual string LivePreviewStartFailed => "The live preview could not start. The static snapshot stays available.";
    public virtual string LivePreviewStopFailed => "The live preview could not be stopped. Cleanup will retry; the static snapshot stays available.";
    public virtual string LivePreviewMemberNotice => "Only a project administrator can start or stop a live preview.";
    public virtual string LivePreviewStatusLabel(DesignPreviewStatus status) => status switch
    {
        DesignPreviewStatus.Starting => "Starting",
        DesignPreviewStatus.Ready => "Ready",
        DesignPreviewStatus.Failed => "Failed",
        DesignPreviewStatus.StopFailed => "Stop failed",
        DesignPreviewStatus.Stopped => "Stopped",
        _ => status.ToString()
    };
    public virtual string LivePreviewExpiredStatus => "Stopped by cleanup";
    public virtual string KnowledgeProposalNotice => "The approved direction and the rejected reasons were captured as a knowledge proposal. A human must approve it before it becomes project knowledge.";
    public virtual string KnowledgeProposalActive => "The approved direction and the rejected reasons are active project knowledge.";
    public virtual string MetricsCycle => "Avg cycle";
    public virtual string MetricsRounds => "Avg rounds";
    public virtual string MetricsCost => "Design cost";
    public virtual string MetricsApproved => "Approved";
    public virtual string MetricsActivePreviews => "Live previews";
    public virtual string MetricsHint => "Derived from persisted studies, design runs and sessions.";

    public virtual string NextAction(DesignStudyStatus status, bool roundLimitReached) => status switch
    {
        DesignStudyStatus.Draft => "Edit and approve the brief",
        DesignStudyStatus.BriefApproved => "Waiting for the Designer",
        DesignStudyStatus.Generating => "Rendering variants",
        DesignStudyStatus.Review when roundLimitReached => "Approve or reject the study",
        DesignStudyStatus.Review => "Review the variants",
        DesignStudyStatus.RevisionRequested => "Waiting for the next round",
        DesignStudyStatus.Approved => "Implementation can start",
        DesignStudyStatus.Rejected => "Closed without implementation",
        DesignStudyStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public virtual string VariantStatusLabel(DesignVariantStatus status) => status switch
    {
        DesignVariantStatus.Pending => "Pending",
        DesignVariantStatus.Rendered => "Rendered",
        DesignVariantStatus.Invalid => "Invalid",
        DesignVariantStatus.Selected => "Selected",
        DesignVariantStatus.Rejected => "Rejected",
        _ => status.ToString()
    };

    public virtual string StatusLabel(DesignStudyStatus status) => status switch
    {
        DesignStudyStatus.Draft => StatusDraft,
        DesignStudyStatus.BriefApproved => StatusBriefApproved,
        DesignStudyStatus.Generating => StatusGenerating,
        DesignStudyStatus.Review => StatusReview,
        DesignStudyStatus.RevisionRequested => StatusRevisionRequested,
        DesignStudyStatus.Approved => StatusApproved,
        DesignStudyStatus.Rejected => StatusRejected,
        DesignStudyStatus.Cancelled => StatusCancelled,
        _ => status.ToString()
    };
}

public class AuditText
{
    public virtual string RunAudit => "Run audit";
    public virtual string RunAuditTitle => "Run a read-only audit of this project";
    public virtual string DialogTitle => "Run a read-only audit";
    public virtual string DialogHint => "The audit reads the project and returns findings. It never changes code, tasks or knowledge. Findings are proposals.";
    public virtual string Scope => "Scope";
    public virtual string Mode => "Mode";
    public virtual string Threshold => "Auto-create at or above";
    public virtual string MaxTasks => "Maximum auto tasks";
    public virtual string Budget => "Audit budget (USD, optional)";
    public virtual string Focus => "Focus note (optional)";
    public virtual string FocusPlaceholder => "For example: authentication and the deploy gate";
    public virtual string Start => "Start audit";
    public virtual string Starting => "Starting…";
    public virtual string Cancel => "Cancel";
    public virtual string StartFailed => "The audit could not be started.";
    public virtual string OrchestratorMissing => "This project has no Orchestrator agent. Staff the Orchestrator role before running an audit.";
    public virtual string Archived => "An archived project cannot start an audit.";
    public virtual string SecretRefused => "The focus note looks like it contains a credential. Remove it and try again.";
    public virtual string DialogMaxHint => "1 to 20; findings beyond the maximum stay Open for manual selection.";
    public virtual string DialogAutoHint => "Auto-create only creates tasks at or above the selected severity.";

    public virtual string ListPageTitle => "AgentAtrium — Audits";
    public virtual string ListKicker => "Project audits";
    public virtual string ListHeading => "Read-only findings, human decisions";
    public virtual string ListDescription => "Audits inspect the project without changing it. Review the findings, then create ordinary remediation tasks or dismiss them.";
    public virtual string ListEmptyTitle => "No audits yet";
    public virtual string ListEmptyHeading => "Run the first read-only audit";
    public virtual string ListEmptyHint => "Choose code, docs or both. The report appears here; nothing is created until you select findings.";
    public virtual string ListLoading => "Loading the audit history…";
    public virtual string ListLoadFailed => "The audit history could not be read.";
    public virtual string History => "Audit history";
    public virtual string OpenReport => "Open report";
    public virtual string FindingCount => "{0} finding(s)";
    public virtual string CreatedAt => "Started";
    public virtual string CompletedAt => "Completed";
    public virtual string AutoSummary => "Auto-create: {0} and above, max {1}";
    public virtual string CreatedTasksSummary => "{0} task(s) created";

    public virtual string ReportPageTitle => "Audit report";
    public virtual string ReportKicker => "Read-only audit report";
    public virtual string BackToList => "All audits";
    public virtual string ReportLoading => "Loading the audit report…";
    public virtual string ReportNotFound => "The audit report was not found or you cannot read it.";
    public virtual string ReportLoadFailed => "The audit report could not be read.";
    public virtual string ReadOnlyBannerTitle => "This audit is read-only";
    public virtual string ReadOnlyBanner => "The audit only read the project. It did not change code, tasks, knowledge or configuration. Findings are proposals, not actions.";
    public virtual string ProposalNote => "Creating a task makes it an ordinary Ready task. It will be built, reviewed and merged through the normal pipeline; it is not an automatic approval.";
    public virtual string AutoNote => "Auto-create created tasks for findings at or above the configured threshold. Findings beyond the maximum remain Open for manual selection.";
    public virtual string Summary => "Summary";
    public virtual string FocusNote => "Focus note";
    public virtual string ThresholdLabel => "Auto-create threshold";
    public virtual string MaxTasksLabel => "Auto maximum";
    public virtual string AuditTask => "Audit task";
    public virtual string AuditTaskLink => "Open the audit task on the board";
    public virtual string LatestRun => "Latest audit run";
    public virtual string ErrorLabel => "Audit error";
    public virtual string RawReport => "Raw agent report";
    public virtual string RawReportHint => "Collapsed by default. The structured findings above are the primary surface.";
    public virtual string NoRawReport => "No raw run summary is stored.";
    public virtual string Findings => "Findings";
    public virtual string FindingsHint => "Select Open findings to create ordinary remediation tasks. A finding with a task is never duplicated.";
    public virtual string FindingsTable => "Findings";
    public virtual string NoFindings => "No findings were reported.";
    public virtual string NoFindingsHint => "The audit completed without a structured finding. No task was created.";
    public virtual string Severity => "Severity";
    public virtual string Area => "Area";
    public virtual string TitleColumn => "Title";
    public virtual string Evidence => "Evidence";
    public virtual string Impact => "Impact";
    public virtual string SuggestedFix => "Suggested fix";
    public virtual string TestGap => "Test gap";
    public virtual string SuggestedRole => "Suggested role";
    public virtual string Priority => "Priority";
    public virtual string Status => "Status";
    public virtual string Task => "Task";
    public virtual string Select => "Select";
    public virtual string SelectAllAbove => "Select all at or above";
    public virtual string SelectNone => "Clear selection";
    public virtual string SelectedCount => "{0} selected";
    public virtual string CreateSelected => "Create selected tasks";
    public virtual string Creating => "Creating…";
    public virtual string CreateSucceeded => "{0} task(s) created, {1} already existed, {2} skipped, {3} role(s) unresolved.";
    public virtual string CreateFailed => "The selected tasks could not all be created; the findings remain Open.";
    public virtual string DismissSelected => "Dismiss selected";
    public virtual string Dismissing => "Dismissing…";
    public virtual string DismissReason => "Dismiss reason (optional)";
    public virtual string DismissReasonPlaceholder => "Why is this finding not being actioned?";
    public virtual string DismissSucceeded => "{0} finding(s) dismissed.";
    public virtual string DismissFailed => "The selected findings could not be dismissed.";
    public virtual string DismissHint => "Only Open findings can be dismissed. A finding with a task keeps its task.";
    public virtual string ManagerOnly => "Only a project manager can create or dismiss findings. You can read the report.";
    public virtual string NoSelection => "Select at least one Open finding.";
    public virtual string RoleUnresolved => "No eligible role";
    public virtual string TaskCreated => "Task created";
    public virtual string ViewTask => "Open task";
    public virtual string DismissedReason => "Dismissed: {0}";

    public virtual string AuditBadge => "Audit report";
    public virtual string AuditTaskBadge => "Audit";
    public virtual string AuditReportLink => "Open audit report";
    public virtual string AuditStatusTitle => "Audit status: {0}";

    public virtual string ScopeLabel(AuditScope scope) => scope switch
    {
        AuditScope.Code => "Code",
        AuditScope.Docs => "Docs",
        AuditScope.All => "All (code and docs)",
        _ => scope.ToString()
    };

    public virtual string ModeLabel(AuditMode mode) => mode switch
    {
        AuditMode.ReportOnly => "Report only",
        AuditMode.AutoCreate => "Auto-create tasks",
        _ => mode.ToString()
    };

    public virtual string SeverityLabel(AuditSeverity severity) => severity switch
    {
        AuditSeverity.Critical => "Critical",
        AuditSeverity.High => "High",
        AuditSeverity.Medium => "Medium",
        AuditSeverity.Low => "Low",
        AuditSeverity.Info => "Info",
        _ => severity.ToString()
    };

    public virtual string StatusLabel(ProjectAuditStatus status) => status switch
    {
        ProjectAuditStatus.Queued => "Queued",
        ProjectAuditStatus.Running => "Running",
        ProjectAuditStatus.ReportReady => "Report ready",
        ProjectAuditStatus.Completed => "Completed",
        ProjectAuditStatus.Failed => "Failed",
        ProjectAuditStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public virtual string FindingStatusLabel(AuditFindingStatus status) => status switch
    {
        AuditFindingStatus.Open => "Open",
        AuditFindingStatus.Created => "Task created",
        AuditFindingStatus.Dismissed => "Dismissed",
        _ => status.ToString()
    };

    public virtual string SeverityCounts(int critical, int high, int medium, int low, int info) =>
        $"{critical} critical · {high} high · {medium} medium · {low} low · {info} info";
}

public class PriorityText
{
    public virtual string Title => "Priority";
    public virtual string P1 => "P1";
    public virtual string P2 => "P2";
    public virtual string P3 => "P3";
    public virtual string P4 => "P4";
    public virtual string P5 => "P5";
    public virtual string ReadOnly => "Read-only";
    public virtual string Levels => "Levels";
    public virtual string Move => "Move";
    public virtual string PickerTitle => "Priority · {0}";
    public virtual string SetPriority => "Set priority P{0}{1}";
}

public class SearchText
{
    public virtual string FindWork => "Find work";
    public virtual string Title => "Search queued, in-progress and failed tasks";
    public virtual string Description => "Title, description, acceptance criteria, role, agent or parent goal. Done and cancelled work stays out.";
    public virtual string Placeholder => "Search queued, in-progress and failed tasks…";
    public virtual string SuggestionsAria => "Queued, in-progress and failed task suggestions";
    public virtual string Results => "Results";
    public virtual string Enter => "Enter";
    public virtual string Esc => "Esc";
    public virtual string TitlePrefix => "Title prefix";
    public virtual string MatchedField => "Matched field";
    public virtual string NoResults => "No queued, in-progress or failed task matches.";
    public virtual string Hint => "↑/↓ move · Enter select · Esc close";
    public virtual string ResultCount(int count) => count == 1 ? "1 result" : $"{count} results";
    public virtual string EmptyHint => "Type to search queued, in-progress and failed tasks. Try a task title, an agent name or a word from the acceptance criteria.";
    public virtual string NoResultsQuery => "No queued, in-progress or failed task matches \"{0}\". Done and cancelled tasks are never searched.";
    public virtual string Navigate => "navigate";
    public virtual string Select => "select";
    public virtual string CloseHint => "close";
    public virtual string MatchedFieldTitle => "Title";
}

public class IntakeText
{
    public virtual string RemoveAttachmentAria => "Remove {0}";
    public virtual string MaxAttachments => "At most {0} attachments are allowed.";
    public virtual string FileTooLarge => "{0} is larger than the {1} MB limit.";
    public virtual string TotalTooLarge => "Attachments exceed the {0} MB total limit.";
    public virtual string FileReadFailed => "The selected file could not be read.";
    public virtual string PasteReadFailed => "The pasted file could not be read.";
    public virtual string NoProject => "The board has no persisted project.";
    public virtual string NegativeBudget => "The task budget must be zero or greater; leave it blank for no per-task cap.";
    public virtual string Sent => "Sent to Aria · the orchestrator is planning the tasks.";
    public virtual string SaveFailed => "The request could not be saved to the database.";
}

public class HireText
{
    public virtual string RecruitingDesk => "Recruiting desk";
    public virtual string Title => "Hire an agent";
    public virtual string ChooseRole => "1 · Choose a role";
    public virtual string CapacityGrows => "capacity grows by one";
    public virtual string PickLook => "2 · Pick a look";
    public virtual string Name => "3 · Name";
    public virtual string NamePlaceholder => "e.g. Wren";
    public virtual string Model => "4 · Model";
    public virtual string ModelHint => "Empty uses the role model.";
    public virtual string Preview => "Preview";
    public virtual string RoleCapacity => "Role capacity";
    public virtual string Persists => "Persists immediately · wakes the supervisor";
    public virtual string NewHire => "New hire";
    public virtual string ChooseRolePlaceholder => "Choose a role";
    public virtual string RoleModel => "role model";
    public virtual string NameUnique => "Names are unique on this roster.";
    public virtual string NameTaken => "That name is already on the roster.";
    public virtual string NameAvailable => "Available.";
    public virtual string Hire => "Hire";
    public virtual string Preparing => "Preparing the recruiting desk…";
    public virtual string CouldNotOpen => "The recruiting desk could not open.";
    public virtual string CouldNotRead => "The roster could not be read. Close and try again.";
    public virtual string NotSaved => "The hire was not saved.";
    public virtual string SaveFailed => "The hire could not be saved. Try again.";
    public virtual string Joined => "{0} joined as {1}. That role's capacity grew by one.";
    public virtual string EveryHire => "Every hire adds a desk to {0} and one more parallel run for the chosen role.";
    public virtual string AgentCount => "{0} agent(s) · {1}";
    public virtual string AgentRange => "{0} to {1}";
    public virtual string HireNamed => "Hire {0}";
    public virtual string RoleModelSuffix => "{0} (role)";
}

public class LoopText
{
    public virtual string ReadingLoop => "Reading the supervisor loop…";
    public virtual string Queue => "Queue";
    public virtual string ActiveTask => "Active task";
    public virtual string LeaseRecovery => "Lease recovery";
    public virtual string RosterCapacity => "Roster capacity";
    public virtual string RosterTooltip => "Active runs in this project / agents on this project's roster";
    public virtual string NoAgents => "No agents on the roster. Hire one to open a role.";
    public virtual string OneRunPerAgent => "One run per agent. Hire an agent to raise its role.";
    public virtual string StopReason => "Stop reason";
    public virtual string Budget => "Budget";
    public virtual string Today => "Today (UTC)";
    public virtual string NoDailyLimit => "No daily limit";
    public virtual string ReviewGate => "Review gate";
    public virtual string StartLoop => "Start loop";
    public virtual string Pause => "Pause";
    public virtual string Stop => "Stop";
    public virtual string Resume => "Resume";
    public virtual string SupervisorAlive => "Supervisor {0} is alive";
    public virtual string SupervisorNotRunning => "Supervisor worker is not running";
    public virtual string NotRunYet => "not run yet";
    public virtual string Recovered => "{0} recovered · failed {1}";
    public virtual string FailedAt => "failed {0}";
    public virtual string RecoveredAt => "{0} recovered · {1}";
    public virtual string QueueEmpty => "Queue empty";
    public virtual string BudgetExhausted => "Budget exhausted";
    public virtual string DeadlineReached => "Deadline reached";
    public virtual string RepeatedFailures => "Repeated failures";
    public virtual string PausedByHuman => "Paused by human";
    public virtual string StoppedByHuman => "Stopped by human";
    public virtual string PausedForDeploy => "Paused for deploy";
    public virtual string PausedBySchedule => "Paused by working hours";
    public virtual string NoProgress => "No progress";
    public virtual string HumansOnly => "Human approval";
    public virtual string FullAutonomy => "Full autonomy";
    public virtual string HumanModeHint => "Reviewer-approved runs wait for you. Rejects and reviewer errors retry automatically.";
    public virtual string AutonomyModeHint => "Reviewer-approved runs merge automatically. Rejects and reviewer errors retry automatically.";
    public virtual string SwitchToHuman => "Switch to human approval";
    public virtual string EnableAutonomy => "Enable full autonomy";
    public virtual string ActiveRuns => "{0} / {1} active";
    public virtual string ReviewModeNotChanged => "The review mode was not changed.";
    public virtual string ReviewModeFailed => "The review mode switch failed. Reload and try again.";
    public virtual string ReviewModeChangedWhileApplying => "The review mode changed while the switch was being applied; it is now {0}. Reload and try again.";
    public virtual string ActionNotApplied => "The {0} action was not applied.";
    public virtual string ActionFailed => "The {0} action failed. Reload and try again.";
    public virtual string CouldNotRead => "Could not read the supervisor loop.";
    public virtual string CouldNotReadDb => "Could not read the supervisor loop from the database.";
    public virtual string SupervisorLoop => "Supervisor loop";
    public virtual string LoopControls => "Loop controls";
    public virtual string LoopControlsHint => "Start, pause, stop, review gate and the roster capacity. Press Escape to close.";
    public virtual string CloseLoopControls => "Close loop controls";
    public virtual string WorkerAlive => "Supervisor worker is alive";
    public virtual string LastTick => "Last supervisor tick";
    public virtual string WorkerStatus => "Worker status";
    public virtual string QueueEmptyLabel => "Queue empty";
    public virtual string None => "None";
    public virtual string DeadlineSuffix => " · deadline {0}";
    public virtual string ActiveTaskWithMore => "{0} (+{1})";
    public virtual string NoProject => "Loop controls need a persisted project. No project is selected.";
    public virtual string Tick => "tick {0}";
    public virtual string ReadyCount => "{0} ready";
    public virtual string LastAttemptFailed => "Last attempt failed: {0}";
    public virtual string BusyCount => "{0}/{1} busy";
    public virtual string ProjectLabel => "Project";
    public virtual string UpdatedBy => "updated {0} by {1}";
    public virtual string NoLoopRow => "No loop row recorded yet; the supervisor or a human action creates it.";
    public virtual string WaitingForWork => "Waiting for work · the loop restarts automatically when a task is ready.";
    public virtual string ChangedWhileApplying => "The loop changed while {0} was being applied; it is now {1}. Reload and try again.";
    public virtual string CannotApplyWhile => "Cannot {0} the loop while it is {1}.";
    public virtual string PlatformHealth => "Platform health";
    public virtual string ClaimsBlocked => "Claims blocked · deployment drain";
    public virtual string NeedsAttention => "Needs attention";
    public virtual string NoAssignedWorker => "No worker is assigned to this project.";
    public virtual string WorkerBuildTitle => "Build commit reported by the worker";
    public virtual string WorkerBuildLabel => "build";
    public virtual string OpenCodeUnavailable => "OpenCode unavailable";
    public virtual string UnexpectedError => "Unexpected error";
    public virtual string AttemptBudgetExhausted => "Attempt budget exhausted";
    public virtual string ReviewMergeFailed => "Review merge failed";
    public virtual string ReviewCheckoutNotReady => "Review checkout not ready";
    public virtual string ReviewerConfigFailed => "Reviewer configuration blocked";

    /// <summary>The user-facing label of a project platform-health state.</summary>
    public virtual string PlatformState(string state) => state switch
    {
        "Running" => "Running",
        "Paused" => "Paused",
        "AwaitingWork" => "Awaiting work",
        "NeedsAttention" => NeedsAttention,
        "StoppedByHuman" => StoppedByHuman,
        "RestartQueueEmpty" or "RestartInfrastructure" => "Ready to recover",
        "HeldByDrain" => "Held by deployment drain",
        _ => state
    };

    /// <summary>The user-facing label of a worker health state.</summary>
    public virtual string WorkerHealth(string health) => health switch
    {
        "Online" => "Online",
        "Stale" => "Stale",
        "Offline" => "Offline",
        "NeverSeen" => "Never seen",
        "Revoked" => "Revoked",
        _ => health
    };

    /// <summary>The user-facing label of a platform attention reason.</summary>
    public virtual string PlatformReason(string? reason) => reason switch
    {
        null or "" => string.Empty,
        "QueueEmpty" => QueueEmpty,
        "BudgetExhausted" => BudgetExhausted,
        "Deadline" => DeadlineReached,
        "RepeatedFailure" => RepeatedFailures,
        "PausedByHuman" => PausedByHuman,
        "StoppedByHuman" => StoppedByHuman,
        "PausedForDeploy" => PausedForDeploy,
        "PausedBySchedule" => PausedBySchedule,
        "NoProgress" => NoProgress,
        "OpenCodeUnavailable" => OpenCodeUnavailable,
        "UnexpectedError" => UnexpectedError,
        "MaxAttempts" => AttemptBudgetExhausted,
        "ReviewMergeFailed" => ReviewMergeFailed,
        "ReviewCheckoutNotReady" => ReviewCheckoutNotReady,
        "ReviewerConfigFailed" => ReviewerConfigFailed,
        _ => reason
    };

    /// <summary>The user-facing name of a loop action; the action code itself stays unchanged.</summary>
    public virtual string ActionName(string action) => action switch
    {
        "start" => "start",
        "pause" => "pause",
        "resume" => "resume",
        "stop" => "stop",
        _ => action
    };
}

public class WorkingHoursText
{
    public virtual string Heading => "Working hours";
    public virtual string Subtitle => "Run this project's supervisor only inside configured local time windows.";
    public virtual string Enabled => "Enable working hours";
    public virtual string EnabledHint => "Inside a window the supervisor starts a stopped loop with claimable work. Outside every window it pauses a running loop; already-running runs and reviews finish.";
    public virtual string TimeZone => "Time zone";
    public virtual string Windows => "Windows";
    public virtual string AddWindow => "Add window";
    public virtual string RemoveWindow => "Remove";
    public virtual string Start => "Start";
    public virtual string End => "End";
    public virtual string Monday => "Mon";
    public virtual string Tuesday => "Tue";
    public virtual string Wednesday => "Wed";
    public virtual string Thursday => "Thu";
    public virtual string Friday => "Fri";
    public virtual string Saturday => "Sat";
    public virtual string Sunday => "Sun";
    public virtual string FinishInProgress => "Finish in progress";
    public virtual string FinishInProgressHint => "Runs and reviews already in flight finish at the window end. A hard stop or cancel is not available yet.";
    public virtual string SafetyNote => "The schedule never overrides a human pause or stop, a deployment drain, a budget, repeated-failure or no-progress stop. It only starts a stopped loop when claimable work exists.";
    public virtual string NextStart => "Next start";
    public virtual string NextStop => "Next stop";
    public virtual string NotScheduled => "not scheduled";
    public virtual string ManualOverride => "Manual override until {0}: the schedule will not pause the loop until it expires.";
    public virtual string PausedBySchedule => "The loop is paused outside working hours. In-flight runs finish and the schedule resumes it at the next window.";
    public virtual string NoRow => "No working-hours row is stored yet. Saving creates one.";
    public virtual string LastSaved => "Last saved {0} by {1}.";
    public virtual string Saved => "Working hours saved.";
    public virtual string ValidationMsg(SupervisorScheduleError error) => error switch
    {
        SupervisorScheduleError.NoWindows => "Add at least one window when working hours are enabled.",
        SupervisorScheduleError.TooManyWindows => $"At most {SupervisorScheduleLimits.MaxWindows} windows are allowed.",
        SupervisorScheduleError.InvalidDayMask => "Every window needs at least one valid day.",
        SupervisorScheduleError.InvalidStartTime => "A start time must be written as HH:mm.",
        SupervisorScheduleError.InvalidEndTime => "An end time must be written as HH:mm.",
        SupervisorScheduleError.StartNotBeforeEnd => "A window must end after it starts; overnight windows are not supported.",
        SupervisorScheduleError.InvalidTimeZone => "Choose a valid IANA time zone.",
        SupervisorScheduleError.HardStopNotSupported => "A hard stop or cancel is not available yet; in-progress runs always finish.",
        _ => "The working hours were not saved."
    };
}

public class ProjectPanelText
{
    public virtual string Project => "Project";
    public virtual string Agents => "Agents";
    public virtual string Tasks => "Tasks";
    public virtual string RailMeta => "{0} agents · {1} tasks";
    public virtual string Team => "Team";
    public virtual string HireAgent => "Hire agent";
    public virtual string StatusRings => "Status rings";
    public virtual string RingLegend => "Ring · chip · glyph";
    public virtual string Selected => "Selected";
    public virtual string SelectionDescription => "Lime desk + character ring and marker";
    public virtual string Supervisor => "Supervisor";
    public virtual string OpenCode => "OpenCode";
    public virtual string RepositorySync => "Repository sync";
    public virtual string PullRequest => "Open pull request";
    public virtual string NeedsApproval => "Needs approval";
    public virtual string Reasoning => "Reasoning";
    public virtual string StreamLive => "stream live";
    public virtual string StreamOffline => "stream offline";
    public virtual string WorkerConnected => "Worker '{0}' OpenCode is connected; no session is active.";
    public virtual string WorkerStreamOffline => "Worker '{0}' OpenCode is reachable but its live stream is offline. No live session is known right now.";
    public virtual string WorkerOffline => "Worker '{0}' OpenCode is offline. No live session is known right now.";
    public virtual string StreamConnected => "The stream is connected; no session is active.";
    public virtual string StreamOfflineHint => "The stream is offline. No live session is known right now.";
    public virtual string OpenCodeOffline => "OpenCode is offline. The board shows the last known state only when one exists.";
    public virtual string WorkerNoAnswer => "The worker has not answered a fresh live read yet";
    public virtual string ActiveWorker => "The active run's OpenCode is read from this worker";
    public virtual string NoRun => "No run yet";
    public virtual string RingHint => "The chip label is the state; the ring is a glance aid. The lime ring means selected.";
    public virtual string Connected => "Connected";
    public virtual string WorkerPrefix => "worker {0}";
    public virtual string LastSeen => "last seen {0} · refreshing";
    public virtual string ActiveSessions => "{0} active session(s)";
    public virtual string DirectoryUnknown => "directory unknown";
    public virtual string NoTool => "No tool running";
    public virtual string WorkerNotConfigured => "Worker '{0}' OpenCode is not configured for live reads.";
    public virtual string WorkerConnectedSessions => "Worker '{0}' OpenCode is connected with {1} active session(s).";
    public virtual string WorkersConnected => "Workers {0} OpenCode are connected.";
    public virtual string WorkerProbeNoAnswer => "Worker '{0}' did not answer the live probe.";
    public virtual string OpenCodeNotQueried => "OpenCode has not been queried yet.";
    public virtual string WorkerUnreachable => "Worker '{0}' OpenCode is unreachable: {1}";
    public virtual string WorkerProbeLate => "Worker '{0}' OpenCode has not answered the live probe within {1} s.";
    public virtual string LiveDelayed => "Live view delayed";
    public virtual string StreamDelayed => "probe delayed";
    public virtual string WorkerLiveDelayed => "Worker '{0}' is online, but its live OpenCode view is delayed. The last known sessions are shown.";
    public virtual string WorkerEmptyState => "The worker returned an empty live state.";
    public virtual string WorkerProbeFailed => "Worker '{0}' did not return a live OpenCode state: {1}";
    public virtual string RunningTool => "{0} · {1}";
    public virtual string Running => "running";
    public virtual string LastEvent => "last event {0}";
    public virtual string Teams => "Teams";
    public virtual string TeamEmpty => "No teams in this snapshot.";
    public virtual string TeamNoAgents => "No agents in this team.";
    public virtual string TeamToggle => "Show or hide team {0}";
    public virtual string TeamArchived => "Archived team";
    public virtual string PublishNow => "Publish now";
    public virtual string PublishPolicyLabel => "Publish policy";
    public virtual string PublishPending => "{0} unpublished · {1}";
    public virtual string PublishOldestAge => "oldest {0} min old";
    public virtual string PublishOldestUnknown => "oldest age unknown";
    public virtual string PublishNextTrigger => "Next: {0}";
    public virtual string PublishWaiting => "Waiting: {0}";
    public virtual string PublishOpenPullRequest => "Open auto-sync pull request";
    public virtual string PublishPublished => "Published in open PR {0}";
    public virtual string SupervisorOpen => "Supervisor / OpenCode";
    public virtual string SupervisorOpenHint => "Live supervisor loop and OpenCode session state for this project.";
    public virtual string CloseProjectPanel => "Close project panel";
    public virtual string ProjectPanelToggle => "Project";
}

public class AutonomyText
{
    public virtual string Autonomy => "Autonomy";
    public virtual string AutonomousDevelopment => "Autonomous development";
    public virtual string ReadingState => "Reading the project mode and session state…";
    public virtual string Blocked => "Autonomy blocked";
    public virtual string SessionRunning => "Session already running";
    public virtual string CheckBeforeStart => "Check the following before starting:";
    public virtual string StartWallClock => "Start (wall clock)";
    public virtual string EndWallClock => "End (wall clock)";
    public virtual string Cadence => "Cadence";
    public virtual string OneOff => "One-off";
    public virtual string Every30 => "Every 30 minutes";
    public virtual string Every60 => "Every 60 minutes";
    public virtual string Daily => "Daily";
    public virtual string Weekly => "Weekly";
    public virtual string Timezone => "Timezone (IANA)";
    public virtual string BudgetCap => "Budget cap (USD)";
    public virtual string Budget => "Budget";
    public virtual string MaxProposals => "Max proposals";
    public virtual string Objective => "Objective (optional)";
    public virtual string ObjectivePlaceholder => "Propose one small, independently verifiable improvement…";
    public virtual string StartAutonomy => "Start autonomy";
    public virtual string CurrentProject => "Current project";
    public virtual string ModeReadFromDb => "The project mode is read from PostgreSQL.";
    public virtual string AutonomousBlocked => "Autonomous review mode blocks autonomy. Switch Review mode to Human in Settings; this dialog never changes it silently.";
    public virtual string HumanModeReady => "Human review mode. The session will be persisted and started through the autonomy API.";
    public virtual string CannotStart => "This project cannot start an autonomy session right now.";
    public virtual string StartFailed => "Starting autonomy for project {0} failed.";
    public virtual string StartFailedHint => "The autonomy session was not started. Reload and try again.";
    public virtual string ReadFailed => "Reading autonomy state for project {0} failed.";
    public virtual string ReadFailedHint => "The project mode and session state could not be read. Reload and try again.";
    public virtual string Remaining => "Remaining";
    public virtual string Proposals => "Proposals";
    public virtual string CurrentTask => "Current task";
    public virtual string Stop => "Stop";
    public virtual string Report => "Report";
    public virtual string StopFailed => "The autonomy session was not stopped.";
    public virtual string StopFailedHint => "The autonomy session was not stopped. Reload and try again.";
    public virtual string CouldNotRead => "Could not read autonomy state for project {0}.";
    public virtual string DatabaseNoAnswer => "The database did not answer.";
    public virtual string Scheduled => "Scheduled";
    public virtual string Ending => "Ending";
    public virtual string ReportReady => "Report ready";
    public virtual string Stopped => "Stopped";
    public virtual string Refused => "Refused";
    public virtual string Active => "Active";
    public virtual string PageTitle => "AgentAtrium — Autonomy report";
    public virtual string ReportTitle => "Autonomy report";
    public virtual string SessionReview => "Session review";
    public virtual string BackToBoard => "Back to board";
    public virtual string ReadingSession => "Reading the persisted autonomy session…";
    public virtual string NotFound => "Not found";
    public virtual string SessionNotFound => "No autonomy session with this id.";
    public virtual string Session => "Autonomy session";
    public virtual string BudgetUse => "Budget use";
    public virtual string Tasks => "Tasks";
    public virtual string NoTask => "No task was linked to this session.";
    public virtual string NoProposal => "No proposal was submitted in this session.";
    public virtual string WrittenReports => "Written reports";
    public virtual string NoWrittenReport => "No written report was persisted. The summary above is the persisted session record.";
    public virtual string StillActive => "Still active";
    public virtual string EndTimeReached => "End time reached";
    public virtual string StoppedByHuman => "Stopped by human";
    public virtual string BudgetExhausted => "Budget exhausted";
    public virtual string RepeatedFailures => "Repeated failures";
    public virtual string SupervisorPaused => "Supervisor paused";
    public virtual string SupervisorStopped => "Supervisor stopped";
    public virtual string RefusedAutonomous => "Refused: Autonomous review mode";
    public virtual string RefusedNoOrchestrator => "Refused: no Orchestrator";
    public virtual string RefusedMultiTask => "Refused: multi-task proposal";
    public virtual string ProposalFailed => "Proposal creation failed";
    public virtual string IdNotFound => "The id does not match a persisted autonomy session.";
    public virtual string ReadingFailed => "Reading autonomy session {0} failed.";
    public virtual string StateReadFailed => "Autonomy state could not be read: {0}";
    public virtual string Window => "Window {0}";
    public virtual string NoLinkedTask => "No linked task yet";
    public virtual string SupervisorPausedHint => "Supervisor paused · this session cannot propose until the loop resumes.";
    public virtual string OpenWindow => "open";
    public virtual string ScheduleHint => "Schedule one session or a recurring cadence. Every proposal still waits for a human decision in Human review mode.";
    public virtual string NoProject => "No project is persisted yet. Autonomy needs a project to own the session.";
    public virtual string ProjectLabel => "Project";
}

public class OfficeText
{
    public virtual string PageTitle => "AgentAtrium — Office";
    public virtual string RosterAria => "Office desk roster";
    public virtual string SelectApprovalDesk => "Select approval desk";
    public virtual string OpenBoardReview => "Open board review";
    public virtual string HireAgent => "+ Hire agent";
    public virtual string TemporaryBoost => "+ Temporary boost";
    public virtual string Fit => "Fit";
    public virtual string AgentLookAria => "{0} look";
    public virtual string ZoomOut => "Zoom out";
    public virtual string ZoomIn => "Zoom in";
    public virtual string WheelHint => "Wheel zoom · drag to pan";
    public virtual string BackToOffice => "← Back to office";
    public virtual string DeskCloseUp => "Desk close-up";
    public virtual string DeskMonitor => "AgentAtrium · desk monitor";
    public virtual string OpenCodeOffline => "OpenCode offline";
    public virtual string OpenCodeOfflineHint => "No transcript is read while OpenCode is offline. The desk resumes when the next dashboard snapshot reports it online.";
    public virtual string ReadingSession => "Reading the persisted session";
    public virtual string TranscriptError => "Transcript error";
    public virtual string NoActiveRun => "No active run";
    public virtual string NoSession => "No session";
    public virtual string NoMessages => "No messages yet";
    public virtual string NoMessagesHint => "The persisted OpenCode session exists but has not produced a readable message.";
    public virtual string Thinking => "Thinking";
    public virtual string GeneratedImageAlt => "Generated image from the OpenCode session";
    public virtual string GeneratedImageOnDisk => "Generated image on disk";
    public virtual string GeneratedImagePathOnly => "The part carried a filesystem path, not a browser URL.";
    public virtual string GeneratedImageUnavailable => "Generated image unavailable";
    public virtual string WaitingForDeskRead => "Waiting for the desk read";
    public virtual string ActiveRun => "Active run";
    public virtual string Run => "Run";
    public virtual string Attempt => "Attempt";
    public virtual string Session => "Session";
    public virtual string Started => "Started";
    public virtual string Ended => "Ended";
    public virtual string Project => "Project";
    public virtual string ReadPolicy => "Read policy";
    public virtual string CanvasOffline => "Canvas offline";
    public virtual string Snapshot => "Snapshot";
    public virtual string PausedLastGood => "The board's last refresh failed; this is the last good snapshot and the read state is paused.";
    public virtual string CircuitGone => "The browser circuit is gone; the canvas is not live.";
    public virtual string ReReads => "The board re-reads the dashboard on its refresh interval.";
    public virtual string NoSnapshotYet => "The board has no successful snapshot yet.";
    public virtual string EmptyFloor => "Empty floor";
    public virtual string CouldNotRead => "The office could not be read.";
    public virtual string ShowPersistedOnly => "The office shows persisted state only.";
    public virtual string RefreshFailed => "Office refresh failed:";
    public virtual string CouldNotReadPreview => "Could not read the office preview snapshot.";
    public virtual string PreviewReReads => "The preview re-reads Postgres on its refresh interval.";
    public virtual string PreviewEmpty => "The database answered but has no project to draw.";
    public virtual string OfflineLong => "OpenCode is offline. The desk shows the last known persisted run, but no session is read and polling is stopped.";
    public virtual string PausedLong => "The board's last refresh failed. The agent and project are the last good snapshot; the transcript may be stale.";
    public virtual string OpenCodeUnavailable => "OpenCode unavailable";
    public virtual string OpenCodeError => "OpenCode error";
    public virtual string GeneratedImageUnavailableDetail => "The OpenCode image part had no usable URL or path.";
    public virtual string FloorLabel => "Floor 01 · Operations";
    public virtual string RoomsDecoration => "Rooms are decoration. Coordination happens in tasks and review.";
    public virtual string DeskTag => "Desk {0}";
    public virtual string SelectDesk => "Select {0}";
    public virtual string ReviewGatePrefix => "Review gate: {0}";
    public virtual string Selected => "Selected";
    public virtual string MeetingRoomLabel => "MEETING";
    public virtual string MeetingRoomNote => "Decoration. Meeting room — decoration only. AgentAtrium does not schedule or record meetings.";
    public virtual string MeetingRoomLegend => "{0} room: {1}";
    public virtual string Lounge => "LOUNGE";
    public virtual string Kitchen => "KITCHEN";
    public virtual string Rec => "REC";
    public virtual string Coffee => "COFFEE";
    public virtual string Fridge => "FRIDGE";
    public virtual string WaterCooler => "WATER COOLER";
    public virtual string Window => "WINDOW";
    public virtual string TableTennis => "TABLE TENNIS";
    public virtual string IdleCoffee => "Coffee in the kitchen";
    public virtual string IdleLounge => "Newspaper in the lounge";
    public virtual string IdleFridge => "Raiding the fridge";
    public virtual string IdleTableTennis => "Table tennis";
    public virtual string IdleWaterCooler => "Water cooler break";
    public virtual string IdleWindow => "Watching the street";
    public virtual string PreviewTitle => "AgentAtrium — Pixel office";
    public virtual string OpeningFloor => "Opening the floor";
    public virtual string BackToBoard => "Back to board";
    public virtual string ApprovalLabel => "APPROVAL";
    public virtual string ApprovalSubtitle => "HUMAN REVIEW GATE";
    public virtual string NoCurrentTask => "No current task";
    public virtual string Live => "Live";
    public virtual string Paused => "Paused";
    public virtual string Offline => "Offline";
    public virtual string NoRead => "No read";
    public virtual string NoSnapshot => "No snapshot";
    public virtual string RingWorking => "solid 2 px ring at 90% · steady";
    public virtual string RingThinking => "solid 2 px ring at 85% · three staggered dots";
    public virtual string RingWaiting => "solid 2 px ring + 1 px inner line · 2 s pulse";
    public virtual string RingError => "double ring: 1 px outer at 50% + 2 px inner · one 300 ms flash";
    public virtual string RingDone => "solid 2 px ring · one 400 ms check, then steady";
    public virtual string RingOffline => "dashed 4/4 ring at 2 px, 55% · steady";
    public virtual string RingIdle => "solid 2 px ring at 40% · steady";
    public virtual string SelectionRingDescription => "lime desk ring 3 px + character ring 2 px + marker · 1.257 s pulse, solid under reduced motion";
    public virtual string ApprovalPausedZero => "Paused — no tasks in review from the last good snapshot at {0}.";
    public virtual string ApprovalPausedCount => "Paused — {0} in review from the last good snapshot at {1}.";
    public virtual string ApprovalOfflineZero => "Desk offline — last read had no tasks in review at {0}.";
    public virtual string ApprovalOfflineCount => "Desk offline — last read {0} in review at {1}.";
    public virtual string ApprovalNoTasks => "No tasks in review.";
    public virtual string ApprovalOne => "1 in review";
    public virtual string ApprovalCount => "{0} in review";
    public virtual string ApprovalNoRead => "Review gate — no read yet.";
    public virtual string TeamLabel => "Team";
    public virtual string TeamArchived => "Archived team";
    public virtual string TeamNoAgents => "No agents in this team.";
    public virtual string TeamToggle => "Show or hide team {0}";

    /// <summary>The team heading count: busy agents from the persisted snapshot, total roster.</summary>
    public virtual string TeamCount(int busy, int total) =>
        total == 1
            ? $"{busy} busy / 1 agent"
            : $"{busy} busy / {total} agents";
}

public class DeskText
{
    public virtual string StateWorking => "Working";
    public virtual string StateThinking => "Thinking";
    public virtual string StateNeedsYou => "Needs you";
    public virtual string StateError => "Error";
    public virtual string StateDone => "Done";
    public virtual string StateIdle => "Idle";
    public virtual string StateOffline => "Offline";
    public virtual string OfflineHint => "OpenCode is offline; the desk does not read or poll a session.";
    public virtual string PausedHint => "The board's last refresh failed; the agent and project come from the last good snapshot.";
    public virtual string ErrorHint => "The persisted run or OpenCode transcript could not be read.";
    public virtual string LiveHint => "The newest active run's OpenCode session is being read on the bounded interval.";
    public virtual string NoReadHint => "No transcript has been read yet.";
    public virtual string RoleDesk => "{0} · stůl {1}";
    public virtual string WaitingForDeskRead => "Waiting for the desk read";
    public virtual string NoActiveRunEvidence => "No active run evidence to project yet.";
    public virtual string NoCurrentTask => "No current task on this agent.";
    public virtual string ReadPolicy => "Read policy";
    public virtual string ReadPolicyText => "The newest active persisted run by agent is read, then only its stored OpenCode session. Polling is bounded to {0} and stops when you leave the desk or OpenCode goes offline.";
    public virtual string SingleRead => "a single read";
    public virtual string TranscriptNoRun => "No active persisted run for this agent. The monitor stays empty until a real run starts.";
    public virtual string TranscriptNoSession => "The active run has not persisted an OpenCode session id yet. No transcript can be read.";
    public virtual string TranscriptTruncated => "Showing the newest {0} messages of the session.";
    public virtual string TranscriptUnknownSession => "OpenCode no longer knows session '{0}'. The persisted run remains the evidence.";
    public virtual string TranscriptUnavailable => "OpenCode is unavailable: {0}";
    public virtual string TranscriptUnreadable => "OpenCode returned an unreadable transcript: {0}";
    public virtual string TranscriptImageUnavailable => "Generated image unavailable: the OpenCode part has no URL or path.";
    public virtual string DeskOf => "{0}'s desk";
    public virtual string ActiveRun => "Active run";
    public virtual string UnnamedTask => "Unnamed task";
    public virtual string Session => "Session";
    public virtual string NoReadableParts => "No readable parts in this message.";
    public virtual string ThinkingBubble => "Thinking";
    public virtual string TranscriptUser => "You";
    public virtual string TranscriptAgent => "Agent";
    public virtual string TranscriptSystem => "Session";
    public virtual string TranscriptTool => "Tool";
    public virtual string TranscriptMessage => "Message";
    public virtual string PartThinking => "Thinking";
    public virtual string PartToolCall => "Tool call";
    public virtual string PartGeneratedImage => "Generated image";
    public virtual string ToolStatusUnknown => "status unknown";
    public virtual string TranscriptImageNoSource => "This image part carried no usable URL or path.";
}

public class RunsText
{
    public virtual string HistoryTitle => "AgentAtrium — Run history";
    public virtual string HistoryKicker => "History / Runs";
    public virtual string HistoryHeading => "Run history";
    public virtual string HistoryDescription => "Every persisted attempt, newest first. This view reads the database only; the reviewer verdict and the human decision come from persisted";
    public virtual string Approvals => "Approvals";
    public virtual string HistoryDescriptionTail => "rows. Replay arrives with a later milestone.";
    public virtual string ReadOnly => "Read-only";
    public virtual string AllRuns => "All runs";
    public virtual string LoadingRuns => "Loading runs…";
    public virtual string EmptyTitle => "No runs recorded yet";
    public virtual string EmptyHeading => "The history is empty.";
    public virtual string EmptyHint => "A run appears here after the supervisor claims a task and records its first attempt. Nothing is generated for display.";
    public virtual string BackToBoard => "Back to the board";
    public virtual string Run => "Run";
    public virtual string Task => "Task";
    public virtual string Agent => "Agent";
    public virtual string Attempt => "Attempt";
    public virtual string Status => "Status";
    public virtual string Review => "Review";
    public virtual string Started => "Started";
    public virtual string Ended => "Ended";
    public virtual string Duration => "Duration";
    public virtual string Cost => "Cost";
    public virtual string Failure => "Failure";
    public virtual string DetailTitle => "AgentAtrium — Run detail";
    public virtual string NotFound => "Run not found";
    public virtual string NotFoundHint => "No run has that id.";
    public virtual string NotFoundExplanation => "The run history only lists persisted runs. The original record may have been removed with its task.";
    public virtual string BackToHistory => "Back to run history";
    public virtual string LoadingRun => "Loading run…";
    public virtual string AcceptanceCriteria => "Acceptance criteria";
    public virtual string RunSummary => "Run summary";
    public virtual string Tokens => "Tokens";
    public virtual string StatusTimeline => "Status timeline";
    public virtual string TimelineHint => "Persisted run events, ordered by creation time and id. Status changes are not a separate event log yet.";
    public virtual string NoEvents => "No run events recorded.";
    public virtual string Payload => "Payload";
    public virtual string Prompt => "Prompt";
    public virtual string ShowPrompt => "Show the prompt sent to the agent";
    public virtual string DiffStat => "Diff stat";
    public virtual string CommitAndWorktree => "Commit and worktree";
    public virtual string Commit => "Commit";
    public virtual string Branch => "Branch";
    public virtual string Worktree => "Worktree";
    public virtual string VerifyEvidence => "Verify evidence";
    public virtual string Command => "Command";
    public virtual string ExitCode => "Exit code";
    public virtual string BudgetStop => "Budget stop";
    public virtual string BudgetStopBody => "This run reached a task, project or daily budget limit. The session was interrupted once, the accrued cost was persisted, and the task is blocked as BudgetExhausted rather than retried, because another attempt would keep spending.";
    public virtual string Feedback => "Feedback";
    public virtual string ReviewGate => "Review gate";
    public virtual string ReviewGateHint => "The reviewer verdict and the human decision are persisted above.";
    public virtual string ReviewGateBody => "This page reads the durable";
    public virtual string ReviewGateBodyTail => "rows and the task status. Approving merges the run branch into the project default branch and prunes the worktree after a successful merge; rejecting keeps the worktree and returns the task to the queue with the feedback. AgentAtrium never auto-merges main or master, and a failed merge leaves the task in Review.";
    public virtual string StartedLabel => "Started";
    public virtual string Missing => "—";
    public virtual string RunCount => "{0} run(s)";
    public virtual string HistoryFor => "Run history for {0}";
    public virtual string ArchivedAt => "Archived {0}";
    public virtual string RunWithId => "Run {0}";
    public virtual string EventCount => "{0} event(s)";
    public virtual string SessionPrefix => "session {0}";
    public virtual string ExitBadge => "Exit {0}";
    public virtual string ExitInline => "exit {0}";
    public virtual string KnowledgeCitations => "Knowledge citations";
    public virtual string KnowledgeCitationsHint => "Persisted evidence of the knowledge documents this run used. Each document was active when its prompt was rendered.";
    public virtual string KnowledgeCitationCount => "{0} citation(s)";
    public virtual string KnowledgeScopeRole => "Role guideline";
    public virtual string KnowledgeScopeProject => "Project knowledge";
}

public class ReviewText
{
    public virtual string Title => "Review";
    public virtual string Pending => "review pending";
    public virtual string NoVerdict => "No verdict";
    public virtual string NoApproval => "No approval was recorded. The supervisor returns this run to the queue automatically; a human decision is not needed.";
    public virtual string RejectedAutomatically => "The reviewer rejected this run; it never waits for a human approval.";
    public virtual string ReviewerFailed => "The reviewer failed on this run; it never waits for a human approval.";
    public virtual string EvidenceNotice => "Visual evidence for this run was not refreshed. The review continues with the evidence that was already stored; the capture detail is kept as diagnostic evidence.";
    public virtual string ReviewerCouldNotVerdict => "The reviewer did not produce a verdict for this run. The stored reviewer detail is kept as diagnostic evidence.";
    public virtual string ErrorDetailRecorded => "The reviewer error detail is recorded as diagnostic evidence.";
    public virtual string ReturnedToQueue => "The task was returned to the queue automatically.";
    public virtual string ReturnedNextTick => "The supervisor will return it to the queue on the next tick.";
    public virtual string Findings => "Findings";
    public virtual string ReviewerFeedback => "Reviewer feedback";
    public virtual string ReviewerVerify => "Reviewer verify evidence";
    public virtual string ReviewerDiff => "Reviewer diff stat";
    public virtual string Screenshots => "Screenshots";
    public virtual string OpenFullSize => "Open {0} full size";
    public virtual string RetryPrune => "Retry prune";
    public virtual string WorktreeKept => "The worktree and branch were kept for the next attempt.";
    public virtual string FeedbackLabel => "Feedback for the next attempt (required to reject or request changes)";
    public virtual string Approve => "Approve and merge";
    public virtual string Reject => "Reject";
    public virtual string RequestChanges => "Request changes";
    public virtual string Unavailable => "A human decision is not available for this run. Only a reviewer-approved, latest Succeeded run whose task is still in Review can be approved, rejected or sent back for changes; rejected and failed reviews retry automatically.";
    public virtual string ApprovedByHuman => "approved by human";
    public virtual string RejectedByHuman => "rejected by human";
    public virtual string ChangesRequestedByHuman => "changes requested by human";
    public virtual string AutoApproved => "auto-approved by supervisor";
    public virtual string AutoRetried => "auto-retried by supervisor";
    public virtual string ReviewerApproved => "reviewer approved";
    public virtual string ReviewerRejected => "reviewer rejected";
    public virtual string ReviewerError => "reviewer failed";
    public virtual string Blocker => "blocker";
    public virtual string Major => "major";
    public virtual string Minor => "minor";
    public virtual string Nit => "nit";
    public virtual string Decision => "Decision";
    public virtual string Verified => "verified";
    public virtual string FindingCount => "{0} finding(s)";
    public virtual string TaskRunLine => "Task {0} · Run {1}";
    public virtual string MergeInto => " · merge into {0}";
    public virtual string SessionPrefix => " · session {0}";
    public virtual string Merged => "merged {0}";
    public virtual string MergedAt => " at {0}";
    public virtual string WorktreeState => " · worktree {0}";
    public virtual string BranchState => " · branch {0}";
    public virtual string Pruned => "pruned";
    public virtual string Kept => "kept";
    public virtual string Deleted => "deleted";
    public virtual string PruneFailed => "Prune failed: {0}";
    public virtual string DecisionHint => "Only a reviewer-approved run is offered here. Approve merges the run branch into {0} and prunes the worktree after a successful merge. AgentAtrium never auto-merges main or master. A reject keeps the worktree and returns the task to the queue with this feedback.";
    public virtual string DefaultBranch => "the project default branch";
    public virtual string PendingHint => "The reviewer verdict is not recorded yet. The approve/reject controls unlock when the review gate writes its durable verdict (including a typed reviewer error).";
    public virtual string DecisionPersisted => "The decision was persisted.";
    public virtual string DecisionNotApplied => "The decision was not applied.";
    public virtual string DecisionAppliedNoRead => "The decision was applied but the run could not be re-read.";
    public virtual string CouldNotRead => "The run and its review could not be read.";
}

public class SettingsText
{
    public virtual string PageTitle => "AgentAtrium — Settings";
    public virtual string Heading => "Project settings";
    public virtual string BackToBoard => "Back to board";
    public virtual string NoProject => "No project is persisted yet. Settings are available after the first project exists.";
    public virtual string ArchivedProject => "Archived project";
    public virtual string Project => "Project";
    public virtual string ProjectName => "Project name";
    public virtual string RepositoryPath => "Repository path";
    public virtual string DefaultBranch => "Default branch";
    public virtual string WorktreeRoot => "Worktree root (optional)";
    public virtual string SetupCommand => "Setup command (optional)";
    public virtual string VerifyCommand => "Verify command (optional)";
    public virtual string ProjectBudget => "Project budget (USD)";
    public virtual string DailyBudget => "Daily budget (USD, empty = disabled)";
    public virtual string ReviewMode => "Review mode";
    public virtual string HumanReview => "Human review";
    public virtual string AutonomousReview => "Autonomous review";
    public virtual string ReviewerRole => "Reviewer role";
    public virtual string DefaultWorker => "Default worker";
    public virtual string LocalOpenCode => "Local OpenCode (server)";
    public virtual string SaveProject => "Save project";
    public virtual string Agents => "Agents";
    public virtual string AgentsSubtitle => "Who is connected to this project";
    public virtual string AgentsHint => "An empty model uses the role model. A non-empty model overrides it for this project.";
    public virtual string DisplayName => "Display name";
    public virtual string Initials => "Initials";
    public virtual string Role => "Role";
    public virtual string ModelOverride => "Model override (optional)";
    public virtual string Desk => "Desk";
    public virtual string Colour => "Colour";
    public virtual string Look => "Look";
    public virtual string Worker => "Worker";
    public virtual string ProjectDefault => "Project default";
    public virtual string SaveAgent => "Save agent";
    public virtual string AddAnAgent => "Add an agent";
    public virtual string AddAgent => "+ Add agent";
    public virtual string RoleLibrary => "Role library";
    public virtual string RoleLibrarySubtitle => "Reusable agent definitions";
    public virtual string RoleLibraryHint => "A role is shared by every project. A change here is the fallback for every agent that has no model override; per-project models are edited on the agent cards above.";
    public virtual string OpenCodeAgentName => "OpenCode agent name";
    public virtual string Model => "Model";
    public virtual string SystemPrompt => "System prompt";
    public virtual string PermissionsJson => "Permissions JSON";
    public virtual string SaveRole => "Save role";
    public virtual string NewRole => "New role";
    public virtual string DraftWithAi => "Draft with AI";
    public virtual string NewRoleSubtitle => "Create a reusable role";
    public virtual string NewRoleHint => "The AI assistant drafts a complete role from a short brief. Nothing is saved until you review the fields and press Create role.";
    public virtual string CreateRole => "Create role";
    public virtual string RoleCreated => "Role created.";
    public virtual string RoleName => "Role name";
    public virtual string RoleNamePlaceholder => "For example Release manager";
    public virtual string RoleNameRequired => "Role name is required.";
    public virtual string RoleNameTooLong => "Role name must be at most {0} characters.";
    public virtual string RoleNameTaken => "A role named '{0}' already exists. Pick another name.";
    public virtual string RolePromptTooLong => "The role system prompt must be at most {0} characters.";
    public virtual string Lifecycle => "Lifecycle";
    public virtual string DangerZone => "Danger zone";
    public virtual string RestoreProject => "Restore project";
    public virtual string ArchiveProject => "Archive project";
    public virtual string DeleteProject => "Delete project permanently";
    public virtual string CouldNotRead => "Project settings could not be read.";
    public virtual string CouldNotReadDb => "Project settings could not be read from the database.";
    public virtual string CountCouldNotRead => "The active project count could not be read for settings.";
    public virtual string LifecycleCouldNotRead => "Project lifecycle options could not be read.";
    public virtual string LifecycleCouldNotReadDb => "The project lifecycle options could not be read from the database.";
    public virtual string ProjectSaved => "Project saved.";
    public virtual string AgentSaved => "Agent saved.";
    public virtual string AgentAdded => "Agent added.";
    public virtual string AgentRemoved => "Agent removed.";
    public virtual string RoleSaved => "Role saved.";
    public virtual string ChangeNotApplied => "The change was not applied.";
    public virtual string WriteFailed => "A project settings write failed.";
    public virtual string WriteFailedHint => "The change failed. Reload and try again.";
    public virtual string PersistedHint => "Everything on this page is persisted in PostgreSQL. The model on an agent overrides the role model for this project only.";
    public virtual string ReviewModeSuffix => "{0} review";
    public virtual string ArchivedBanner => "Archived project. This is read-only history. Restore the project to run work again.";
    public virtual string ArchivedReadOnly => "The loop is stopped and all controls are read-only while this project is archived.";
    public virtual string Online => "· online";
    public virtual string OfflineSuffix => "· offline";
    public virtual string AutonomyWarning => "Autonomous merge is refused on main/master. Approved runs will block with ReviewMergeFailed; use a dev/release branch or keep Human approval.";
    public virtual string AgentRowSummary => "{0} · {1} · {2} run(s)";
    public virtual string AgentRuns => "{0} · {1} run(s) · effective {2}";
    public virtual string AgentsInProject => "{0} agent(s)";
    public virtual string ProviderModel => "provider/model";
    public virtual string LifecycleNote => "Archive is reversible. Delete is permanent. Both actions are recorded with the human actor.";
    public virtual string LastLifecycleArchived => "Last lifecycle action: archived by human on {0}.";
    public virtual string LastLifecycleNone => "Last lifecycle action: none recorded.";
    public virtual string ActorNote => "Only a human can archive, restore or delete a project. Agents, the supervisor and API clients cannot.";
    public virtual string RestoreAria => "Restore project {0}";
    public virtual string ArchiveAria => "Archive project {0}";
    public virtual string DeleteAria => "Delete project {0} permanently";
    public virtual string AgentColourInvalid => "Agent colour is required and must be at most {0} characters.";
    public virtual string AgentDeskNegative => "Desk index must not be negative.";
    public virtual string AgentDeskTaken => "Desk {0} is already occupied by another agent.";
    public virtual string ChangeSavedNoRead => "The change was saved but the project could not be re-read.";
    public virtual string People => "People with access";
    public virtual string PeopleSubtitle => "Share the project and choose who may decide reviews";
    public virtual string PeopleHint => "An administrator sees every project. A user sees only projects shared here. Review access lets a member approve or reject reviewer-approved work.";
    public virtual string PeopleEmpty => "No one else has access to this project yet.";
    public virtual string AddMember => "Share project";
    public virtual string MemberAccount => "Account";
    public virtual string MemberEmail => "Email address";
    public virtual string MemberEmailPlaceholder => "name@example.com";
    public virtual string MemberCanReview => "Can decide reviews";
    public virtual string MemberSave => "Save access";
    public virtual string MemberGrant => "Grant access";
    public virtual string MemberRemove => "Revoke access";
    public virtual string MemberRemoveAria => "Revoke access for {0}";
    public virtual string MemberUpdated => "Access changed {0} by {1}.";
    public virtual string MemberUpdatedNoActor => "Access changed {0}.";
    public virtual string MemberInactive => "Deactivated account";
    public virtual string AdminBypass => "Administrator (all projects)";
    public virtual string MemberReviewYes => "Review decisions allowed";
    public virtual string MemberReviewNo => "Read and submit only";
    public virtual string AdminOnlyPage => "This page is available to administrators only.";
    public virtual string ProjectAccessDenied => "You do not have access to this project.";
    public virtual string PublishPolicy => "Auto-sync publish policy";
    public virtual string PublishPolicyStable => "Stable (per-task publish)";
    public virtual string PublishPolicyRapid => "Rapid (batched PR)";
    public virtual string PublishMinCommits => "Rapid minimum unpublished commits";
    public virtual string PublishMaxAgeMinutes => "Rapid maximum oldest-commit age (minutes)";
    public virtual string PublishBoundsHint => "Rapid bounds: minimum 1–100 commits, maximum age 1–1440 minutes. Defaults: 5 commits, 60 minutes. Rapid also flushes when the queue is empty and no run is active; Publish now always works.";
    public virtual string PublishPolicyInvalid => "Choose Stable or Rapid as the auto-sync publish policy.";
    public virtual string PublishMinCommitsInvalid => "Rapid minimum unpublished commits must be between {0} and {1}.";
    public virtual string PublishMaxAgeInvalid => "Rapid maximum oldest-commit age must be between {0} and {1} minutes.";
    public virtual string PublishBatchHeading => "Auto-sync publish batch";
    public virtual string PublishBatchSubtitle => "Durable publish policy and pending batch state from the last platform sync.";
    public virtual string PublishBatchPolicy => "Policy";
    public virtual string PublishBatchPending => "Pending unpublished commits";
    public virtual string PublishBatchOldest => "Oldest unpublished commit";
    public virtual string PublishBatchWaiting => "Next trigger / why publication waits";
    public virtual string PublishBatchNone => "No platform synchronization has been recorded for this project yet.";
    public virtual string PublishBatchState => "Last state";
    public virtual string PublishBatchLastSync => "Last sync";
    public virtual string PublishNow => "Publish now";
    public virtual string PublishNowBusy => "Publishing…";
    public virtual string PublishNowRequested => "Publish now requested.";
    public virtual string PublishNowUnavailable => "The platform project sync service is not available in this host.";
    public virtual string PublishNowFailed => "Publish now failed.";
    public virtual string Never => "never";
}

public class ProjectsText
{
    public virtual string PageTitle => "AgentAtrium — Projects";
    public virtual string Heading => "Projects";
    public virtual string BackToBoard => "Back to board";
    public virtual string Workspace => "Workspace";
    public virtual string FilterAria => "Project lifecycle filter";
    public virtual string Active => "Active";
    public virtual string Archived => "Archived";
    public virtual string Actions => "Project actions";
    public virtual string ArchiveProject => "Archive project";
    public virtual string DeleteProject => "Delete project permanently";
    public virtual string RestoreProject => "Restore project";
    public virtual string Branch => "Branch";
    public virtual string Budget => "Budget";
    public virtual string Repository => "Repository";
    public virtual string Tasks => "Tasks";
    public virtual string Runs => "Runs";
    public virtual string ReadOnlyOverview => "Read-only overview";
    public virtual string Open => "Open";
    public virtual string Settings => "Settings";
    public virtual string Office => "Office";
    public virtual string ProjectName => "Project name";
    public virtual string RepositoryPath => "Repository path (worker-local)";
    public virtual string DefaultBranch => "Default branch";
    public virtual string DefaultWorker => "Default worker";
    public virtual string LocalOpenCode => "Local OpenCode (server)";
    public virtual string SetupCommand => "Setup command (optional)";
    public virtual string VerifyCommand => "Verify command (optional)";
    public virtual string ReviewMode => "Review mode";
    public virtual string ProjectBudget => "Project budget (USD)";
    public virtual string CreateProject => "Create project";
    public virtual string CouldNotRead => "Projects could not be read from the database.";
    public virtual string SaveFailed => "The project could not be saved to the database.";
    public virtual string Empty => "No project is persisted yet.";
    public virtual string NewProject => "New project";
    public virtual string ArchivedHidden => "Archived projects are read-only history.";
    public virtual string Subtitle => "Every project owns a repository, a worker assignment, an agent roster and its own review policy. Open a project on the board, or create a new one below.";
    public virtual string EmptyArchived => "No archived projects. Archived projects keep their tasks, runs and workspace artifacts and can be restored.";
    public virtual string EmptyActive => "No active projects. Create one with New project, or restore an archived project from Project settings.";
    public virtual string ActionsFor => "Project actions for {0}";
    public virtual string ViewRunHistory => "View run history";
    public virtual string NewProjectHint => "A new project gets the default roster from the global role library (Aria, Milo, Nova, Iris, Lina). The loop starts stopped; start it on the board when the first task is ready.";
    public virtual string RoleLibraryEmpty => "The role library is empty; seed the database first.";
    public virtual string ReviewerRoleMissingNoName => "The role library has no Reviewer role.";
    public virtual string DefaultBranchNotSingle => "Default branch is required and must be a single branch name.";
    public virtual string WorkerRevoked => "The selected worker does not exist or is revoked.";
    public virtual string SwitcherAria => "Switch project";
    public virtual string SwitcherCurrent => "Current project";
    public virtual string SwitcherSearch => "Search projects";
    public virtual string SwitcherEmpty => "No matching project.";
    public virtual string SwitcherSwitchTo => "Switch to {0}";
    public virtual string SwitcherNoProject => "No project";
    public virtual string SwitcherSettings => "Project settings";
}

public class LifecycleText
{
    public virtual string Title => "Project lifecycle";
    public virtual string WhatKept => "What will be kept";
    public virtual string ArchiveKeptEvidence => "Evidence in .atrium/evidence and intake files in .atrium/intake.";
    public virtual string ArchiveKeptBody => "The loop is stopped and no new work starts while the project is archived. A run already in flight finishes and stays in the history.";
    public virtual string WhatRemoved => "What will be removed";
    public virtual string DeleteRemovedBody => "The project row, its settings, budget and loop state.";
    public virtual string DeleteKeptOpenCode => "OpenCode session history on the OpenCode server. AgentAtrium removes only its stored session ids.";
    public virtual string DeleteKeptOther => "Every other project and every path outside this project's recorded worktrees, evidence and intake folders.";
    public virtual string Replacement => "Replacement project";
    public virtual string ReplacementArchivedSuffix => " (archived — will be restored)";
    public virtual string NameCaseSensitive => "The project name is case-sensitive.";
    public virtual string ArchiveQuestion => "Archive \"{0}\"?";
    public virtual string DeleteQuestion => "Delete \"{0}\" permanently?";
    public virtual string RestoreQuestion => "Restore \"{0}\"?";
    public virtual string ArchiveDescription => "Archiving stops the project loop and hides {0} from the project switcher and the board default. Tasks, runs, agents, approvals, evidence, intake files, worktrees and branches are kept as read-only history. You can restore {0} at any time.";
    public virtual string DeleteDescription => "This cannot be undone. Deleting {0} removes the project row and the workspace artifacts listed below. The repository checkout is never deleted.";
    public virtual string RestoreDescription => "Restoring makes {0} active again and puts it back in the project switcher. The loop stays stopped, so no work starts until you press Start. Tasks, runs, agents, evidence, intake files, worktrees and branches are unchanged.";
    public virtual string KeepActive => "Keep project active";
    public virtual string KeepArchived => "Keep project archived";
    public virtual string WorkingArchive => "Archiving {0}…";
    public virtual string WorkingDelete => "Deleting {0}…";
    public virtual string WorkingRestore => "Restoring {0}…";
    public virtual string ArchiveBlocked => "Archive is blocked";
    public virtual string DeleteBlocked => "Delete is blocked";
    public virtual string ResolveArchive => "Resolve these items before the project can be archived:";
    public virtual string ResolveDelete => "Resolve these items before the project can be deleted:";
    public virtual string HumanOnly => "Project archive and delete are human-only actions. No change was made.";
    public virtual string RaceConflict => "The project changed while this confirmation was open. Nothing was archived or deleted. Review the current state and try again.";
    public virtual string LastActive => "This is the only active project. At least one project must stay active, so archive is unavailable. Delete it with a replacement instead.";
    public virtual string ReplacementRequired => "Choose a replacement project before deleting. At least one project must stay active.";
    public virtual string ReplacementInvalid => "The replacement project is no longer valid. Nothing was deleted. Re-read the project list and choose again.";
    public virtual string InvalidPath => "Nothing was deleted. AgentAtrium refused a path that is not a recorded worktree of this project. The repository checkout is untouched.";
    public virtual string OpenCodeUnreachable => "AgentAtrium cannot reach OpenCode, so it cannot prove that no session is active. Restore the OpenCode connection and try again.";
    public virtual string NameMismatchHint => "The project name does not match. Type \"{0}\" exactly to enable Delete project permanently.";
    public virtual string DeletedWithErrors => "Nothing was deleted. {0} The project is unchanged.";
    public virtual string ArchiveRace => "Nothing was archived. {0} The project is unchanged.";
    public virtual string RestoreFailed => "The project could not be restored. {0}";
    public virtual string CleanupFailed => "The project row and its dependent rows were deleted, but some workspace artifacts could not be removed: {0}. The repository checkout was kept.";
    public virtual string ActiveRunBlocker => "Run {0} is {1} for \"{2}\". Stop the run and wait until it ends before deleting \"{3}\".";
    public virtual string LeaseBlocker => "The supervisor holds a live lease on \"{0}\" until {1}. Stop the loop or wait for the lease to expire, then try again.";
    public virtual string SessionBlocker => "OpenCode reports session {0} as active for \"{1}\". Interrupt it and wait until it is idle before deleting \"{2}\".";
    public virtual string SomeArtifacts => "some workspace artifacts";
    public virtual string CouldNotBeRemoved => "could not be removed: ";
    public virtual string CheckoutKept => ". The repository checkout was kept.";
    public virtual string KeptTasks => "{0} tasks, {1} runs and {2} agents, including their review verdicts and decisions.";
    public virtual string KeptWorktrees => "{0} worktrees and {1} local atrium branches.";
    public virtual string KeptCheckout => "The repository checkout at {0}; it is never deleted.";
    public virtual string KeptCheckoutFull => "The repository checkout at {0}, including its .git directory and every file AgentAtrium did not create.";
    public virtual string RemovedAgents => "{0} agents and their desks.";
    public virtual string RemovedTasks => "{0} tasks, {1} runs, {2} run events and {3} review approvals.";
    public virtual string RemovedWorktrees => "{0} worktrees under {1}.";
    public virtual string RemovedBranches => "{0} local branches named atrium/<taskId> ({1} not merged into {2}).";
    public virtual string RemovedEvidence => "Evidence in .atrium/evidence/<runId> ({0} run folders).";
    public virtual string RemovedIntake => "Intake files in .atrium/intake/<taskId> ({0} task folders).";
    public virtual string ReplacementHint => "This is the last active project. Choose the project the board should open after {0} is deleted. Only archived projects are available; the chosen project is restored when you confirm.";
    public virtual string ReplacementNone => "There is no other project to choose as the replacement. Create or restore another project before deleting this one.";
    public virtual string ReplacementSelected => "The board will open {0} after the delete.";
    public virtual string TypeConfirm => "Type \"{0}\" to confirm";
    public virtual string RestoreNote => "The loop stays stopped, so no work starts until you press Start. Tasks, runs, agents, evidence, intake files, worktrees and branches are unchanged.";
    public virtual string ArchiveProject => "Archive project";
    public virtual string DeleteProject => "Delete project permanently";
    public virtual string RestoreProject => "Restore project";
    public virtual string ArchivedNotice => "Project \"{0}\" archived. Restore it from Project settings.";
    public virtual string DeletedNotice => "Project \"{0}\" deleted. The repository checkout at {1} was kept.";
    public virtual string RestoredNotice => "Project \"{0}\" restored. Press Start when you want the loop to run.";
    public virtual string RequestFailed => "The request failed before it reached the database. Nothing was changed.";
    public virtual string ActiveRunBlockerPlain => "The project has an active run. Stop the run and wait until it ends before deleting \"{0}\".";
    public virtual string LeaseBlockerPlain => "The supervisor holds a live lease on a task in \"{0}\". Stop the loop or wait for the lease to expire, then try again.";
    public virtual string SessionBlockerPlain => "OpenCode reports an active session for \"{0}\". Interrupt it and wait until it is idle before deleting \"{0}\".";
}

public class WorkersText
{
    public virtual string PageTitle => "AgentAtrium — Workers";
    public virtual string Heading => "Worker registry";
    public virtual string ProjectSettings => "Project settings";
    public virtual string Cluster => "Cluster";
    public virtual string NewWorkerName => "New worker name";
    public virtual string NewWorkerPlaceholder => "erik-pc";
    public virtual string CreateToken => "Create token";
    public virtual string TokenShownOnce => "Token shown once";
    public virtual string TokenHint => "Paste this into the AgentAtrium Worker tray app on that computer. It is not stored in plain text.";
    public virtual string HideToken => "Hide token";
    public virtual string LastSeen => "Last seen";
    public virtual string Repositories => "Repositories";
    public virtual string NoneReported => "none reported";
    public virtual string RevokeToken => "Revoke token";
    public virtual string Created => "Worker '{0}' created. Copy the token now.";
    public virtual string Revoked => "Worker '{0}' revoked.";
    public virtual string CouldNotRead => "The worker registry could not be read.";
    public virtual string NoWorkers => "No worker is registered yet.";
    public virtual string Subtitle => "A worker is a computer that can run project tasks with its own local repository and OpenCode. This slice registers workers, heartbeats and repository visibility. Task claims and remote runs follow next.";
    public virtual string UnknownMachine => "unknown machine";
    public virtual string UnknownOs => "unknown OS";
    public virtual string Never => "never";
    public virtual string NameInvalid => "Worker name is required and must be at most {0} characters.";
    public virtual string NameTaken => "A worker named '{0}' already exists.";
    public virtual string Gone => "The worker no longer exists.";
    public virtual string Hardware => "Hardware";
    public virtual string SessionCapacity => "Session capacity";
    public virtual string Recommended => "recommended";
    public virtual string Effective => "effective";
    public virtual string Override => "override";
    public virtual string CapacityOverrideLabel => "Operator cap";
    public virtual string CapacityOverrideHint => "Empty keeps the hardware recommendation. The cap may only lower it; the scheduler never claims more sessions than this cap.";
    public virtual string SaveOverride => "Save cap";
    public virtual string ClearOverride => "Clear";
    public virtual string CapacityOverrideSaved => "Session cap for '{0}' updated.";
    public virtual string CapacityOverrideInvalid => "The operator cap must be between {0} and {1} sessions, or empty.";
    public virtual string CapacityNotReported => "no hardware profile yet";
    public virtual string CapacityFormula => "Recommendation formula";
    public virtual string TestSuiteCapacity => "Full test suites";
    public virtual string TestSuiteCapacityHint => "Recommended 2-4 full suites. This limit is separate from coding sessions: lowering it never reduces how many runs may start.";
    public virtual string TestSuiteCapacityLabel => "Suite cap";
    public virtual string TestSuiteCapacitySaved => "Full-suite cap for '{0}' updated.";
    public virtual string TestSuiteCapacityInvalid => "The full-suite cap must be between {0} and {1}, or empty.";
    public virtual string ExpectedBuild => "expected";
    public virtual string UpdateWorker => "Update worker";
    public virtual string UpdateRequested => "Update queued for '{0}' (expected build {1}). The worker reports its new commit on the next heartbeat.";
    public virtual string UpdateRefused => "The worker cannot update now: {0}.";
    public virtual string UpdateUnavailable => "The update service is not available.";
    public virtual string UnknownSource => "the worker's own checkout";

    /// <summary>The user-facing label of the worker's build comparison.</summary>
    public virtual string BuildStateLabel(string state) => state switch
    {
        "Current" => "Build current",
        "Stale" => "Stale build",
        _ => "Build unknown"
    };

    /// <summary>The user-facing reason an update was refused.</summary>
    public virtual string UpdateRefusal(string refusal) => refusal switch
    {
        "WorkerNotFound" => "the worker does not exist",
        "WorkerRevoked" => "the worker is revoked",
        "WorkerOffline" => "the worker is offline",
        "RunsActive" => "a run is active",
        "ReviewerSessionActive" => "a reviewer session is active",
        "UpdateAlreadyQueued" => "an update is already queued",
        "UpdateUnsupported" => "the worker cannot resolve its own source checkout",
        _ => refusal
    };

    /// <summary>The user-facing label of a worker health state.</summary>
    public virtual string Health(string health) => health switch
    {
        "Online" => "Online",
        "Stale" => "Stale · online",
        "Offline" => "Offline",
        "NeverSeen" => "Never seen",
        "Revoked" => "Revoked",
        _ => health
    };
}

public class ErrorsText
{
    public virtual string GenericTitle => "Error";
    public virtual string GenericHeading => "Error.";
    public virtual string GenericBody => "An error occurred while processing your request.";
    public virtual string RequestId => "Request ID:";
    public virtual string DevelopmentMode => "Development Mode";
    public virtual string DevelopmentHint => "Swapping to Development environment will display more detailed information about the error that occurred.";
    public virtual string DevelopmentWarning => "The Development environment shouldn't be enabled for deployed applications.";
    public virtual string DevelopmentWarningBody => "It can result in displaying sensitive information from exceptions to end users.";
    public virtual string DevelopmentEnable => "For local debugging, enable the Development environment by setting the ASPNETCORE_ENVIRONMENT environment variable to Development and restarting the app.";
    public virtual string NotFoundTitle => "AgentAtrium — Not found";
    public virtual string NotFoundHeading => "Not Found";
    public virtual string NotFoundBody => "Sorry, the content you are looking for does not exist.";
    public virtual string SomethingWentWrong => "Something went wrong.";
    public virtual string Reload => "Reload";
    public virtual string Reconnecting => "Rejoining the server…";
    public virtual string ReconnectFailed => "Rejoin failed… trying again in";
    public virtual string Seconds => "seconds.";
    public virtual string ReconnectFailedHint => "Failed to rejoin. Please retry or reload the page.";
    public virtual string Retry => "Retry";
    public virtual string SessionPaused => "The session has been paused by the server.";
    public virtual string ResumeFailed => "Failed to resume the session. Please retry or reload the page.";
    public virtual string Resume => "Resume";
    public virtual string TeamNameRequired => "Enter a team name.";
    public virtual string TeamNameTooLong => "The team name is longer than 60 characters.";
    public virtual string TeamNameInvalid => "The team name contains characters that are not allowed.";
    public virtual string TeamNameTaken => "A team with this name already exists in this project.";
    public virtual string TeamNameMismatch => "The name does not match. Nothing was deleted.";
    public virtual string TeamSlugInvalid => "Use lower-case letters, digits and hyphens only.";
    public virtual string TeamSlugTaken => "This slug is already used in this project.";
    public virtual string TeamSlugReserved => "This slug is reserved.";
    public virtual string TeamColorInvalid => "Use a colour in #rrggbb form.";
    public virtual string TeamDescriptionTooLong => "The description is longer than 400 characters.";
    public virtual string TeamLastActive => "A project must keep one active team.";
    public virtual string TeamDefault => "The default team cannot be archived.";
    public virtual string TeamArchived => "This team is archived. Restore it first.";
    public virtual string TeamInUse => "The team has agents, tasks, roles or boosts. Archive it instead.";
    public virtual string TeamInvariantBroken => "The project has no valid team assignment. Reload or contact an administrator.";
    public virtual string TeamGone => "The team no longer exists. Reload the page.";
    public virtual string ProjectGone => "The project no longer exists. Reload the page.";
    public virtual string ProjectArchived => "This project is archived. Restore it first.";
    public virtual string AdminOnly => "Only an administrator can change teams and roles.";
    public virtual string AgentGone => "The agent no longer exists. Reload the page.";
    public virtual string AgentBusy => "The agent is running or reserved for a task. Try again when it is idle.";
    public virtual string AgentTeamMismatch => "A team role can only be assigned inside its own team.";
    public virtual string RoleGone => "The role no longer exists. Reload the page.";
    public virtual string RoleTeamMismatch => "This role belongs to another team.";
    public virtual string RoleNameRequired => "Enter a role name.";
    public virtual string RoleNameTooLong => "The role name is longer than 120 characters.";
    public virtual string RoleNameInvalid => "The role name contains characters that are not allowed.";
    public virtual string RoleNameTaken => "A role with this name already exists in this scope.";
    public virtual string RoleAgentNameInvalid => "Use 1–120 letters, digits, dots, underscores or hyphens; start with a letter or digit.";
    public virtual string RoleModelInvalid => "The model must be a valid OpenCode reference, for example provider/model.";
    public virtual string RolePromptRequired => "Enter a system prompt.";
    public virtual string RolePromptTooLong => "The system prompt is longer than 16,384 characters.";
    public virtual string RolePermissionsInvalid => "Use a JSON object with only edit, shell and subagent, each allow, ask or deny.";
    public virtual string RoleInUseAgents => "The role is used by an agent and cannot be deleted.";
    public virtual string RoleInUseRuns => "The role has run history and cannot be deleted.";
    public virtual string RoleInUseTasks => "The role is used by an open task and cannot be deleted.";
    public virtual string RoleScopeImmutable => "A role cannot change between shared and team scope. Create a new role instead.";
}

public class StatusText
{
    public virtual string Working => "Working";
    public virtual string Thinking => "Thinking";
    public virtual string NeedsYou => "Needs you";
    public virtual string Error => "Error";
    public virtual string Done => "Done";
    public virtual string Offline => "Offline";
    public virtual string Idle => "Idle";
    public virtual string Backlog => "Backlog";
    public virtual string Ready => "Ready";
    public virtual string Running => "Running";
    public virtual string Starting => "Starting";
    public virtual string Review => "Review";
    public virtual string Blocked => "Blocked";
    public virtual string Cancelled => "Cancelled";
    public virtual string Delegated => "Delegated";
    public virtual string Succeeded => "Succeeded";
    public virtual string Failed => "Failed";
    public virtual string TimedOut => "Timed out";
    public virtual string Queued => "Queued";
    public virtual string Verified => "verified";
    public virtual string VerifyFailed => "verify failed";
    public virtual string NoVerify => "no verify";
    public virtual string StopMaxAttempts => "Attempt budget exhausted";
    public virtual string StopVerifyFailed => "Verify failed";
    public virtual string StopWorktreeFailed => "Worktree failed";
    public virtual string StopOpenCodeFailed => "OpenCode failed";
    public virtual string StopTimeout => "Run timed out";
    public virtual string StopCancelled => "Cancelled";
    public virtual string StopHumanBlocked => "Configuration blocked";
    public virtual string StopEmptyDiff => "Empty diff";
    public virtual string StopSessionDirectory => "Session directory";
    public virtual string StopReviewMergeFailed => "Merge failed";
    public virtual string StopReviewCheckoutNotReady => "Checkout not ready";
    public virtual string StopReviewerConfigFailed => "Reviewer configuration blocked";
    public virtual string StopAutonomySessionEnded => "Autonomy session ended";
    public virtual string StopReviewFeedbackSplit => "Reviewer feedback stalled - split";
    public virtual string StopReviewFeedbackStalled => "Reviewer feedback stalled";
    public virtual string StopSuperseded => "Superseded";
    public virtual string StopNone => "Stopped";
    public virtual string StopOther => "Blocked";
    public virtual string Stopped => "Stopped";
    public virtual string Live => "Live";
    public virtual string Paused => "Paused";
    public virtual string NoRead => "No read";
    public virtual string Unknown => "Unknown";

    /// <summary>The display label for a persisted task status. The enum code never changes.</summary>
    public virtual string TaskLabel(WorkItemStatus status) => status switch
    {
        WorkItemStatus.Backlog => Backlog,
        WorkItemStatus.Ready => Ready,
        WorkItemStatus.Running => Running,
        WorkItemStatus.Review => Review,
        WorkItemStatus.Blocked => Blocked,
        WorkItemStatus.Done => Done,
        WorkItemStatus.Cancelled => Cancelled,
        _ => status.ToString()
    };

    /// <summary>The display label for a project loop status.</summary>
    public virtual string LoopLabel(LoopStatus status) => status switch
    {
        LoopStatus.Running => Running,
        LoopStatus.Paused => Paused,
        _ => Stopped
    };

    /// <summary>The display label for an autonomy session status.</summary>
    public virtual string AutonomyLabel(AutonomySessionStatus status) => status switch
    {
        AutonomySessionStatus.Planned => "Scheduled",
        AutonomySessionStatus.Running => Running,
        AutonomySessionStatus.WaitingForDecision => "Waiting for decision",
        AutonomySessionStatus.Completed => Done,
        AutonomySessionStatus.Failed => Error,
        AutonomySessionStatus.Cancelled => Cancelled,
        AutonomySessionStatus.Skipped => "Skipped",
        _ => status.ToString()
    };

    /// <summary>The display label for a persisted run status.</summary>
    public virtual string RunLabel(RunStatus status) => status switch
    {
        RunStatus.Starting => Starting,
        RunStatus.Running => Running,
        RunStatus.WaitingForApproval => "Needs approval",
        RunStatus.Succeeded => Succeeded,
        RunStatus.Failed => Failed,
        RunStatus.TimedOut => TimedOut,
        RunStatus.Cancelled => Cancelled,
        _ => status.ToString()
    };

    /// <summary>The display label for a persisted agent state.</summary>
    public virtual string AgentLabel(AgentState state) => state switch
    {
        AgentState.Working => Working,
        AgentState.Thinking => Thinking,
        AgentState.WaitingForApproval => NeedsYou,
        AgentState.Error => Error,
        AgentState.Done => Done,
        AgentState.Idle => Idle,
        _ => Offline
    };
}

public class RoleText
{
    /// <summary>
    /// Czech display names for the seeded roles. Stored role names stay the English identifiers;
    /// this is display only, so prompts, APIs and the database never change.
    /// </summary>
    public virtual string Display(string? roleName) => roleName switch
    {
        "Orchestrator" => "Orchestrator",
        "Programmer" => "Programmer",
        "Designer" => "Designer",
        "Reviewer" => "Reviewer",
        "QA" => "QA",
        _ => roleName ?? string.Empty
    };

    public virtual string Orchestrator => "Orchestrator";
    public virtual string Programmer => "Programmer";
    public virtual string Designer => "Designer";
    public virtual string Reviewer => "Reviewer";
    public virtual string QA => "QA";
}

/// <summary>
/// Team, team-role and role-editor copy. Count methods take the numbers and return the whole
/// phrase, so Razor never concatenates a number with a noun fragment.
/// </summary>
public class TeamText
{
    public virtual string Title => "Teams";
    public virtual string Subtitle => "Groups of agents and roles inside this project";
    public virtual string New => "New team";
    public virtual string Name => "Team name";
    public virtual string Slug => "Slug";
    public virtual string SlugHint => "Lower-case letters, digits and hyphens. It cannot change later.";
    public virtual string Color => "Colour";
    public virtual string Description => "Description";
    public virtual string DescriptionPlaceholder => "What this team owns (optional)";
    public virtual string Preset => "Preset";
    public virtual string PresetDevelopment => "Development";
    public virtual string PresetMarketing => "Marketing";
    public virtual string PresetHr => "HR";
    public virtual string PresetAccounting => "Accounting";
    public virtual string PresetCustom => "Custom";
    public virtual string DefaultBadge => "Default";
    public virtual string ArchivedBadge => "Archived";
    public virtual string Edit => "Edit team";
    public virtual string Archive => "Archive team";
    public virtual string Restore => "Restore team";
    public virtual string Delete => "Delete team";
    public virtual string Save => "Save team";
    public virtual string Cancel => "Cancel";
    public virtual string DeleteTitle => "Delete \"{0}\"?";
    public virtual string DeleteWarning => "This permanently deletes the team. Teams with agents, tasks, roles or boosts cannot be deleted; archive them instead.";
    public virtual string DeleteNameLabel => "Type the team name to confirm";
    public virtual string DeleteConfirm => "Delete team permanently";
    public virtual string DeleteNameMismatch => "The name does not match. Nothing was deleted.";
    public virtual string Loading => "Loading teams…";
    public virtual string Empty => "No teams yet. Create the first team.";
    public virtual string Roles => "Team roles";
    public virtual string RolesEmpty => "This team has no roles yet.";
    public virtual string RolesLoading => "Loading roles…";
    public virtual string NewRole => "New role";
    public virtual string NoAgents => "No agents in this team.";
    public virtual string ArchivedHint => "This team is archived. New work, hires and role changes are paused.";
    public virtual string SharedLibrary => "Shared library";
    public virtual string SharedLibraryHint => "Roles available to every team in every project.";
    public virtual string SharedRolesEmpty => "No shared roles.";
    public virtual string AdminOnly => "Admin only";
    public virtual string ScopeTeam => "Team role";
    public virtual string ScopeShared => "Shared role";
    public virtual string MoveAgent => "Move to team";
    public virtual string MoveAgentTitle => "Move {0} to another team";
    public virtual string MoveAgentBusy => "The agent is running or reserved for a task.";
    public virtual string MoveAgentTemporary => "A temporary agent belongs to its boost.";
    public virtual string AgentTeam => "Team";
    public virtual string HireInto => "Hire into team";
    public virtual string RoleName => "Role name";
    public virtual string RoleAgentName => "OpenCode agent name";
    public virtual string RoleModel => "Model (optional)";
    public virtual string RolePrompt => "System prompt";
    public virtual string RolePermissions => "Permissions JSON";
    public virtual string RoleScope => "Scope";
    public virtual string RoleSave => "Save role";
    public virtual string RoleDelete => "Delete role";
    public virtual string RoleDeleteTitle => "Delete role \"{0}\"?";
    public virtual string RoleDeleteBlocked => "This role has agents or run history and cannot be deleted.";
    public virtual string RolesHeader => "Roles";
    public virtual string AgentsHeader => "Agents";
    public virtual string AgentCount(int count) => count == 1 ? "1 agent" : $"{count} agents";
    public virtual string RoleCount(int count) => count == 1 ? "1 role" : $"{count} roles";
    public virtual string TaskCount(int count) => count == 1 ? "1 active task" : $"{count} active tasks";
    public virtual string Capacity(int busy, int total) =>
        total == 1 ? $"{busy} busy / 1 agent" : $"{busy} busy / {total} agents";
    public virtual string RetainedAgents(int count) =>
        count == 1 ? "1 retained temporary agent" : $"{count} retained temporary agents";
}

/// <summary>
/// Project and role knowledge curation: the list pages, the proposal inbox, entry and proposal
/// detail, the editor, the curation dialogs and the run citation block.
/// </summary>
public class KnowledgeText
{
    public virtual string ProjectPageTitle => "AgentAtrium — Project knowledge";
    public virtual string RolePageTitle => "AgentAtrium — Role knowledge";
    public virtual string InboxPageTitle => "AgentAtrium — Proposal inbox";
    public virtual string EntryPageTitle => "AgentAtrium — Knowledge entry";
    public virtual string ProposalPageTitle => "AgentAtrium — Knowledge proposal";
    public virtual string ProjectHeading => "Project knowledge";
    public virtual string RoleHeading => "Role knowledge";
    public virtual string InboxHeading => "Proposal inbox";
    public virtual string ProjectSubtitle =>
        "Curated guidance injected into every run in this project. Only approved entries are used.";
    public virtual string RoleSubtitle =>
        "Guidance injected only for agents with the selected role.";
    public virtual string InboxSubtitle =>
        "New entries and edits waiting for a decision. A decision never changes the live entry until it is approved.";
    public virtual string Floor => "Floor 01 / Knowledge";
    public virtual string ProjectContext => "Project";
    public virtual string RoleKnowledgeFor => "Role knowledge: {0}";
    public virtual string NavAria => "Knowledge sections";
    public virtual string NavProject => "Project knowledge";
    public virtual string NavRoles => "Role knowledge";
    public virtual string NavInbox => "Proposal inbox";
    public virtual string BackToProject => "Back to project knowledge";
    public virtual string BackToInbox => "Back to proposal inbox";

    public virtual string NewEntry => "New entry";
    public virtual string NewRoleEntry => "New role entry";
    public virtual string OpenInbox => "Proposal inbox";
    public virtual string SubmitProposal => "Submit for review";
    public virtual string SaveAndApprove => "Save and approve";
    public virtual string ProposeEdit => "Propose edit";
    public virtual string EditProposal => "Edit proposal";
    public virtual string Approve => "Approve";
    public virtual string Reject => "Reject";
    public virtual string Withdraw => "Withdraw";
    public virtual string Pin => "Pin";
    public virtual string Unpin => "Unpin";
    public virtual string ConfirmReview => "Confirm review";
    public virtual string Archive => "Archive";
    public virtual string Restore => "Restore";
    public virtual string Supersede => "Supersede";
    public virtual string Review => "Review";
    public virtual string OpenEntry => "Open entry";
    public virtual string OpenSource => "Open source";
    public virtual string ClearFilters => "Clear filters";
    public virtual string Retry => "Retry";
    public virtual string BackToCurrent => "Back to current version";
    public virtual string UpdateProposal => "Update proposal";
    public virtual string CreateNewProposal => "Create new proposal";

    public virtual string StatusApproved => "Approved";
    public virtual string StatusReviewDue => "Review due";
    public virtual string StatusArchived => "Archived";
    public virtual string StatusSuperseded => "Superseded";
    public virtual string StatusPinned => "Pinned";
    public virtual string StatusPending => "Waiting for review";
    public virtual string StatusRejected => "Rejected";
    public virtual string StatusWithdrawn => "Withdrawn";
    public virtual string StatusStale => "Stale";
    public virtual string StatusNew => "New entry";
    public virtual string StatusEdit => "Edit";
    public virtual string ActorHuman => "Human";
    public virtual string ActorAgent => "Agent";

    public virtual string SearchPlaceholder => "Search title, body, tags or source";
    public virtual string SearchAria => "Search knowledge";
    public virtual string ClearSearch => "Clear search";
    public virtual string FilterStatus => "Status";
    public virtual string FilterScope => "Scope";
    public virtual string FilterRole => "Role";
    public virtual string FilterSort => "Sort";
    public virtual string FilterAll => "All";
    public virtual string FilterClear => "Clear";
    public virtual string Filters => "Filters";
    public virtual string ShowFilters => "Show filters";
    public virtual string HideFilters => "Hide filters";
    public virtual string SortDefault => "Pinned, then review due, then newest";
    public virtual string SortReviewDue => "Review due first";
    public virtual string SortUpdated => "Recently updated";
    public virtual string SortTitle => "Title A–Z";
    public virtual string SortOldest => "Oldest first";
    public virtual string SortNewest => "Newest first";
    public virtual string ResultsCount => "Results: {0}";
    public virtual string PageOf => "Page {0} of {1}";
    public virtual string Previous => "Previous";
    public virtual string Next => "Next";
    public virtual string RoleSelectorAria => "Choose a role";
    public virtual string RoleAgentCount => "Agents: {0}";
    public virtual string StatApproved => "Approved";
    public virtual string StatReviewDue => "Review due";
    public virtual string StatPinned => "Pinned";
    public virtual string StatPending => "Pending";
    public virtual string StatProposals => "Waiting for review";
    public virtual string StatProposalsHint => "Project and role proposals";
    public virtual string StatNew => "New entries";
    public virtual string StatEdits => "Edits";
    public virtual string StatStale => "Stale";

    public virtual string EmptyProject =>
        "No project knowledge yet. Add the first entry so every run starts with the same context.";
    public virtual string EmptyRole => "No role knowledge for {0} yet.";
    public virtual string EmptyFiltered => "No entries match these filters.";
    public virtual string EmptyArchived => "No archived entries.";
    public virtual string EmptyReviewDue => "Nothing needs a review.";
    public virtual string EmptyInbox => "No proposals are waiting for a decision.";
    public virtual string EmptyInboxFiltered => "No proposals match these filters.";
    public virtual string EmptyVersions => "No approved versions yet.";
    public virtual string EmptySource => "No source recorded.";
    public virtual string EmptyCitations => "No persisted knowledge was injected into this run.";
    public virtual string CitationNotRecorded => "Citations were not recorded for this run.";
    public virtual string EmptyHistory => "No proposals recorded.";
    public virtual string LoadFailed => "Knowledge could not be read.";
    public virtual string LoadFailedDb => "Knowledge could not be read from the database.";
    public virtual string EntryNotFound =>
        "This knowledge entry does not exist or you do not have access.";
    public virtual string ProposalNotFound =>
        "This proposal does not exist or you do not have access.";
    public virtual string RoleNotFound => "This role does not exist in the project.";
    public virtual string ProjectNotFound =>
        "This project does not exist or you do not have access.";
    public virtual string SaveFailed => "The proposal could not be saved.";
    public virtual string DecisionFailed => "The decision could not be recorded.";
    public virtual string ActionFailed => "The action could not be completed.";
    public virtual string ConflictReload => "Someone else changed this entry. Reload and try again.";
    public virtual string StaleProposal =>
        "This entry changed after the proposal was written. Update the proposal before deciding.";
    public virtual string Forbidden => "You do not have permission to do that.";
    public virtual string Curation => "Curation";
    public virtual string AdminOnly => "Only an administrator can do that.";
    public virtual string ReviewerOnly => "Only a reviewer or administrator can decide proposals.";
    public virtual string AgentNoDecision => "Agents cannot approve or reject knowledge proposals.";
    public virtual string RefreshFailed => "Refresh failed. Showing the last good result.";
    public virtual string CitationLoadFailed => "Injected knowledge could not be read.";
    public virtual string CitationRetry => "Reload this run to retry.";
    public virtual string ProjectArchived =>
        "This project is archived. Knowledge is read-only until the project is restored.";
    public virtual string NoProject =>
        "No project is persisted yet. Knowledge is available after the first project exists.";
    public virtual string AccessDenied => "You do not have access to this project.";

    public virtual string EntryEyebrow => "Knowledge entry";
    public virtual string Scope => "Scope";
    public virtual string ScopeProject => "Project";
    public virtual string ScopeRole => "Role";
    public virtual string Version => "Version";
    public virtual string VersionNumber => "Version {0}";
    public virtual string CurrentVersion => "Current version";
    public virtual string ViewingVersion => "Viewing version {0} of {1}. This is not the live version.";
    public virtual string Body => "Body";
    public virtual string MissingBody => "This version has no body.";
    public virtual string Source => "Source";
    public virtual string SourceKind => "Source kind";
    public virtual string SourceManual => "Manual";
    public virtual string SourceTask => "Task";
    public virtual string SourceRun => "Run";
    public virtual string SourceTaskLink => "Task: {0}";
    public virtual string SourceRunLink => "Run: {0}";
    public virtual string SourceTaskMissing => "The source task no longer exists.";
    public virtual string SourceRunMissing => "The source run no longer exists.";
    public virtual string Tags => "Tags";
    public virtual string NoTags => "No tags.";
    public virtual string ReviewAfter => "Review after";
    public virtual string ReviewDueBanner =>
        "Review due on {0}. Confirm this entry is still accurate or propose an edit.";
    public virtual string ReviewDueShort => "Review due {0}";
    public virtual string ReviewNoDate => "No review scheduled.";
    public virtual string ReviewConfirmed => "Review confirmed. Next review: {0}.";
    public virtual string ReviewConfirmedNoDate => "Review confirmed. No next review scheduled.";
    public virtual string ConfirmReviewTitle => "Confirm this entry is still accurate";
    public virtual string ConfirmReviewBody =>
        "This records a human review at the current time. Set the next review date or leave it empty.";
    public virtual string NextReviewDate => "Next review date (optional)";
    public virtual string ReviewNote => "Review note (optional)";
    public virtual string Confirm => "Confirm";
    public virtual string VersionHistory => "Version history";
    public virtual string VersionHistoryHint =>
        "Approved versions are immutable. Every decision keeps its author and time.";
    public virtual string VersionApprovedAt => "Approved {0} by {1}";
    public virtual string VersionView => "View version";
    public virtual string VersionCurrentBadge => "Current";
    public virtual string ProposalHistory => "Proposal history";
    public virtual string ProposalHistoryHint => "Submitted and decided proposals for this entry.";
    public virtual string SubmittedAt => "Submitted {0} by {1}";
    public virtual string DecidedAt => "Decided {0} by {1}";
    public virtual string DecisionNote => "Decision note";
    public virtual string SupersededBy => "Superseded by {0}";
    public virtual string Supersedes => "Supersedes {0}";
    public virtual string ArchivedAt => "Archived {0} by {1}";
    public virtual string PinnedAt => "Pinned {0} by {1}";
    public virtual string CreatedAt => "Created {0}";
    public virtual string UpdatedAt => "Updated {0}";
    public virtual string CreatedBy => "Created by {0}";
    public virtual string ApprovedBy => "Approved by {0}";
    public virtual string CreatedLabel => "Created";
    public virtual string ApprovedLabel => "Approved by";

    public virtual string EditorNewTitle => "New knowledge entry";
    public virtual string EditorEditTitle => "Edit knowledge entry";
    public virtual string EditorProposalTitle => "Propose a change";
    public virtual string TitleLabel => "Title";
    public virtual string TitlePlaceholder => "Short, specific guidance";
    public virtual string BodyLabel => "Body (Markdown)";
    public virtual string BodyHint =>
        "Markdown only. Raw HTML, images and embedded content are not rendered.";
    public virtual string WriteTab => "Write";
    public virtual string PreviewTab => "Preview";
    public virtual string PreviewEmpty => "Nothing to preview yet.";
    public virtual string ScopeHint =>
        "Project entries are injected into every run. Role entries are injected only for agents with the selected role.";
    public virtual string ScopeImmutable =>
        "Scope and role cannot change after approval. Create a new entry and supersede this one.";
    public virtual string RoleHint =>
        "Role knowledge is shared by every agent with this role in this project.";
    public virtual string TagsHint => "Up to 10 tags. Lowercase letters, numbers and hyphens.";
    public virtual string AddTag => "Add tag";
    public virtual string RemoveTag => "Remove tag {0}";
    public virtual string TagPlaceholder => "e.g. deployment";
    public virtual string SourceHint =>
        "Where this knowledge came from. The source stays linked on the entry.";
    public virtual string SelectTask => "Select a task";
    public virtual string SelectRun => "Select a run";
    public virtual string NoTasks => "This project has no tasks.";
    public virtual string NoTaskMatches => "No tasks match.";
    public virtual string NoRuns => "This task has no runs.";
    public virtual string TaskFilterPlaceholder => "Search tasks";
    public virtual string ReviewAfterHint =>
        "A due date reminds a human to re-check the entry. It never changes the status automatically.";
    public virtual string Review90 => "90 days";
    public virtual string ReviewYear => "1 year";
    public virtual string ReviewNone => "No review";
    public virtual string ValidationTitle => "Title is required and must be at most 120 characters.";
    public virtual string ValidationBody =>
        "Body is required and must be at most 20,000 characters.";
    public virtual string ValidationTags =>
        "Use at most 10 tags of 1–32 lowercase letters, numbers or hyphens.";
    public virtual string ValidationTask => "Choose a task for a task source.";
    public virtual string ValidationRun => "Choose a run for a run source.";
    public virtual string ValidationReviewAfter => "The review date must be today or later.";
    public virtual string ValidationRole => "Choose a role for role knowledge.";
    public virtual string UnsavedTitle => "Discard changes?";
    public virtual string UnsavedBody => "This entry has unsaved changes.";
    public virtual string UnsavedReasonBody => "The rejection reason has not been saved.";
    public virtual string Discard => "Discard";
    public virtual string KeepEditing => "Keep editing";

    public virtual string ProposalNewTitle => "New entry proposal";
    public virtual string ProposalEditTitle => "Edit proposal for {0}";
    public virtual string ProposalEyebrow => "Knowledge proposal";
    public virtual string ProposedBy => "Proposed by {0}";
    public virtual string CurrentContent => "Current";
    public virtual string ProposedContent => "Proposed";
    public virtual string MetadataChanges => "Metadata changes";
    public virtual string NoMetadataChanges => "No metadata changes.";
    public virtual string ProposalStaleBanner =>
        "This entry changed after the proposal was written. The proposal cannot be approved until it is updated.";
    public virtual string ProposalDecidedApproved => "This proposal was approved. The entry is live.";
    public virtual string ProposalDecidedRejected =>
        "This proposal was rejected. The live entry did not change.";
    public virtual string ProposalDecidedWithdrawn =>
        "This proposal was withdrawn. The live entry did not change.";
    public virtual string ApproveProposalTitle => "Approve proposal";
    public virtual string ApproveProposalBody =>
        "This applies the proposed content and creates version {0}.";
    public virtual string RejectProposalTitle => "Reject proposal";
    public virtual string RejectProposalBody =>
        "The proposal stays in history. The live entry does not change.";
    public virtual string RejectReason => "Reason for rejection";
    public virtual string RejectReasonHint => "3–500 characters. The proposer sees this reason.";
    public virtual string RejectReasonRequired => "Enter a reason of 3–500 characters.";
    public virtual string WithdrawProposalTitle => "Withdraw proposal";
    public virtual string WithdrawProposalBody =>
        "The proposal will not be reviewed. You can submit a new one.";
    public virtual string UpdateProposalTitle => "Update proposal";
    public virtual string UpdateProposalBody =>
        "The current proposal will be replaced by a new proposal based on the current entry.";

    public virtual string ArchiveTitle => "Archive knowledge entry";
    public virtual string ArchiveBody =>
        "The entry stops being injected into new runs. Existing citations and history stay readable. An administrator can restore it.";
    public virtual string ArchiveConfirmLabel => "Type the entry title to confirm: {0}";
    public virtual string ArchiveConfirm => "Archive entry";
    public virtual string ArchiveDone => "Entry archived.";
    public virtual string RestoreTitle => "Restore knowledge entry";
    public virtual string RestoreBody =>
        "The entry becomes live again and is injected into new runs.";
    public virtual string RestoreConfirm => "Restore entry";
    public virtual string RestoreDone => "Entry restored.";
    public virtual string SupersedeTitle => "Supersede knowledge entry";
    public virtual string SupersedeBody =>
        "Choose the approved entry that replaces this one. The old entry stops being injected but stays in history.";
    public virtual string Successor => "Successor entry";
    public virtual string NoSuccessor =>
        "No approved entry is available in the same scope. Approve a replacement first.";
    public virtual string SupersedeReason => "Reason (optional)";
    public virtual string SupersedeConfirmLabel => "Type the entry title to confirm: {0}";
    public virtual string SupersedeConfirm => "Supersede entry";
    public virtual string SupersedeDone => "Entry superseded.";
    public virtual string ArchivedBanner =>
        "Archived {0} by {1}. This entry is not injected into new runs.";
    public virtual string SupersededBanner =>
        "Superseded by {0} on {1}. Historical citations still point here.";

    public virtual string CitationsHeading => "Knowledge used in this run";
    public virtual string CitationsHint =>
        "Citations are snapshots. A later edit or archive does not rewrite this run.";
    public virtual string CitationsCount => "Citations: {0}";
    public virtual string CitationMarker => "Citation {0}";
    public virtual string CitationVersion => "v{0}";
    public virtual string CitationStale => "Review was due {0}";
    public virtual string CitationSuperseded => "Superseded since this run by {0}";
    public virtual string CitationArchived => "Archived since this run";
    public virtual string CitationChanged => "Entry changed since this run";
    public virtual string SettingsRoleLink => "Knowledge";
    public virtual string SettingsRoleLinkAria => "Open knowledge for role {0}";
    public virtual string SettingsRoleCount => "Approved: {0}";
    public virtual string SettingsRolePending => "Waiting: {0}";
    public virtual string BoardButton => "Knowledge";
    public virtual string BoardButtonAria => "Open project knowledge";
    public virtual string BoardProposalCount => "Proposals: {0}";
    public virtual string TaskKnowledgeHeading => "Knowledge from this task";
    public virtual string TaskKnowledgeCount => "Entries: {0}";
    public virtual string TaskKnowledgeEmpty => "No knowledge has been recorded from this task.";
    public virtual string TaskKnowledgePropose => "Propose knowledge";

    public virtual string ProposalSubmitted => "Proposal submitted for review.";
    public virtual string EntryApproved => "Entry approved.";
    public virtual string ProposalRejected => "Proposal rejected.";
    public virtual string ProposalWithdrawn => "Proposal withdrawn.";
    public virtual string EntryPinned => "Entry pinned.";
    public virtual string EntryUnpinned => "Entry unpinned.";
    public virtual string EditProposed => "Edit submitted for review.";
    public virtual string VersionApplied => "Version {0} is now live.";
    public virtual string Loading => "Loading knowledge…";
    public virtual string LoadingInbox => "Loading proposals…";
    public virtual string LoadingEntry => "Loading entry…";
    public virtual string LoadingCitations => "Loading injected knowledge…";
    public virtual string SearchShortcut => "Press / to search";

    public virtual string PageTitle => "Knowledge";
    public virtual string Kicker => "Floor 01 / Knowledge";
    public virtual string Heading => "Knowledge guidelines";
    public virtual string Subtitle => "Project and role guidance injected into every run. The trusted Orchestrator auto-curator maintains these documents; a human can edit or disable them.";
    public virtual string TabProject => "Project";
    public virtual string Active => "Active";
    public virtual string Author => "Author";
    public virtual string Updated => "Updated";
    public virtual string SourceAutoCurator => "Orchestrator auto-curator";
    public virtual string SourceHuman => "Human edit";
    public virtual string Citations => "Citations";
    public virtual string CitationCount => "Used in {0} run(s)";
    public virtual string StableKey => "Key";
    public virtual string LegacyApprovedByLabel => "Approved by";
    public virtual string Stale => "Review due";
    public virtual string Edit => "Edit guideline";
    public virtual string Disable => "Disable";
    public virtual string DisableHint => "Disabling removes the guideline from the next prompt. The row and its citations stay as history.";
    public virtual string EditTitle => "Title";
    public virtual string EditBody => "Body";
    public virtual string EditHint => "Short bullets only: at most 12 bullets and 4 KB. A secret-bearing body is refused.";
    public virtual string Save => "Save guideline";
    public virtual string Saving => "Saving…";
    public virtual string Cancel => "Cancel";
    public virtual string Saved => "Guideline saved. The next run uses the new text.";
    public virtual string LegacySaveFailed => "The guideline could not be saved.";
    public virtual string SecretRefused => "The guideline contains a possible secret and was not saved.";
    public virtual string Disabled => "Guideline disabled. The next prompt no longer injects it.";
    public virtual string DisableFailed => "The guideline could not be disabled.";
    public virtual string LegacyLoadFailed => "Knowledge guidelines could not be loaded.";
    public virtual string NotFound => "This project has no knowledge page, or you cannot read it.";
    public virtual string LegacyForbidden => "You do not have permission to change knowledge guidelines for this project.";
    public virtual string ReadOnlyArchived => "This project is archived. Knowledge guidelines are read-only history.";
    public virtual string RoleNotConfigured => "This project has no {0} role in its role library, so there is no role guideline yet.";
    public virtual string EmptyTitle => "No active guideline yet";
    public virtual string EmptyHint => "The trusted Orchestrator auto-curator writes this document after a task completes or a reviewer rejects a run. It never writes arbitrary keys or unbounded text.";
    public virtual string RecentRevisions => "Recent revisions";
    public virtual string NoRevisions => "No revisions recorded yet.";
    public virtual string Proposals => "Proposed knowledge";
    public virtual string ProposalsHint => "Lessons proposed by builders and reviewers wait here for a human. They are not injected.";
    public virtual string NoProposals => "No proposed knowledge is waiting.";
    public virtual string OpenFromSettings => "Open knowledge";
    public virtual string ProposalsCount => "{0} waiting";
}


public class MessagesText
{
    public virtual string PriorityNoProject => "Priority cannot be saved because the board has no project.";
    public virtual string PriorityNotSaved => "Priority wasn't saved. Try again.";
    public virtual string PrioritySet => "Priority set to P{0}. The board was re-read.";
    public virtual string PrioritySetNoRead => "Priority set to P{0}. The board could not be re-read.";
    public virtual string PriorityFailed => "Priority wasn't saved: {0}";
    public virtual string RunGone => "The latest run is no longer in the database.";
    public virtual string RunEvidenceFailed => "Could not load the run evidence: {0}";
    public virtual string LatestRunNotFound => "The latest run is no longer in the database.";
    public virtual string SettingsNotRegistered => "Project settings are not registered.";
    public virtual string TaskRetryFailed => "The task could not be retried.";
    public virtual string TaskRetried => "Retrying \"{0}\" · the task is back in the ready queue.";
    public virtual string TaskRetriedLoop => "Retrying \"{0}\" · the task is back in the ready queue and the project loop restarted.";
    public virtual string TaskRetryFailedDetail => "The task could not be retried: {0}";
    public virtual string TaskResolved => "Resolved \"{0}\" · the task is back in the ready queue.";
    public virtual string TaskResolvedLoop => "Resolved \"{0}\" · the task is back in the ready queue and the project loop restarted.";
    public virtual string TaskCancelled => "Cancelled \"{0}\" · the branch and worktree are kept for audit.";
    public virtual string TaskCancelFailed => "The task could not be cancelled.";
    public virtual string TaskCancelFailedDetail => "The task could not be cancelled: {0}";
    public virtual string TaskCancelOnlyBlocked => "Only a blocked task can be cancelled; this task is {0}.";
    public virtual string TaskCancelChanged => "The task changed while the cancellation was being applied; reload and try again.";
    public virtual string CouldNotReadProject => "The project could not be read.";
    public virtual string CouldNotReadProjects => "The projects could not be read.";
    public virtual string CouldNotReadRun => "The run could not be read.";
    public virtual string CouldNotReadSettings => "The settings could not be read.";
    public virtual string CouldNotReadWorkers => "The worker registry could not be read.";
    public virtual string InvalidInput => "Check the highlighted fields and try again.";
    public virtual string NotAllowed => "This action is not allowed.";
    public virtual string SaveFailed => "The change could not be saved. Try again.";
    public virtual string ValidationNameRequired => "A name is required.";
    public virtual string ValidationRepoRequired => "A repository path is required.";
    public virtual string ValidationBranchRequired => "A default branch is required.";
    public virtual string ValidationBudget => "The budget must be zero or greater.";
    public virtual string ValidationDailyBudget => "The daily budget must be zero or greater.";
    public virtual string ValidationPriority => "Priority must be between 1 and 5.";
    public virtual string ValidationTitleRequired => "A task title is required.";
    public virtual string ValidationMessageRequired => "Write a message for Aria first.";
    public virtual string ValidationAgentName => "An agent display name is required.";
    public virtual string ValidationInitials => "Initials are required.";
    public virtual string ValidationRoleRequired => "Choose a role.";
    public virtual string ValidationWorkerName => "A worker name is required.";
    public virtual string ValidationReviewerRole => "The reviewer role is required.";
    public virtual string SampleText => "Text";
    public virtual string PriorityRange => "Priority must be between 1 (highest) and 5.";
    public virtual string TaskGone => "This task no longer exists in the project.";
    public virtual string TaskTerminalPriority => "Done and cancelled tasks cannot be reprioritised.";
    public virtual string TaskTitleInvalid => "Title is required and must be at most 200 characters.";
    public virtual string TaskDescriptionInvalid => "Description is required and must be at most 4000 characters.";
    public virtual string TaskAcceptanceInvalid => "Acceptance criteria are required and must be at most 2000 characters.";
    public virtual string TaskMaxAttemptsInvalid => "Max attempts must be between 1 and 10.";
    public virtual string BudgetNotNegative => "The task budget must be zero or greater; leave it blank for no per-task cap.";
    public virtual string ProjectGone => "The project no longer exists.";
    public virtual string RoleGone => "The selected role does not exist.";
    public virtual string RoleMissingAgent => "The selected role has no agent in this project. Add an agent for the role first.";
    public virtual string IntakeMessageInvalid => "A request is required and must be at most {0} characters.";
    public virtual string IntakeAttachmentTotal => "Attachments exceed the 10 MB total / 5 MB per-file limit.";
    public virtual string IntakeAttachmentHeading => "Attachments (relative to the repository):";
    public virtual string NoOrchestrator => "This project has no Orchestrator agent. Add an agent for the Orchestrator role first.";
    public virtual string AttachmentPathEscaped => "An attachment path escaped the project checkout.";
    public virtual string WorkerOffline => "The project worker is offline: {0}";
    public virtual string WorkerStoreFailed => "The worker could not store the attachment: {0}";
    public virtual string WorkerTimedOut => "The worker timed out while storing the attachment: {0}";
    public virtual string OrchestratorWorkerOffline => "The orchestrator's worker is offline: {0}";
    public virtual string OrchestratorWorkerStoreFailed => "The orchestrator's worker could not store the attachment: {0}";
    public virtual string OrchestratorWorkerTimedOut => "The orchestrator's worker timed out while storing the attachment: {0}";
    public virtual string AttachmentStoreFailed => "The attachment could not be stored: {0}";
    public virtual string ProjectNameInvalid => "Project name is required and must be at most {0} characters.";
    public virtual string RepositoryPathInvalid => "Repository path is required and must be at most {0} characters.";
    public virtual string DefaultBranchInvalid => "Default branch is required and must be at most {0} characters.";
    public virtual string CommandTooLong => "A command must be at most {0} characters.";
    public virtual string WorktreeRootTooLong => "Worktree root must be at most {0} characters.";
    public virtual string BudgetsNegative => "Budgets must not be negative.";
    public virtual string ReviewerRoleRequired => "A reviewer role is required.";
    public virtual string ProjectNameTaken => "Another project is already named '{0}'.";
    public virtual string ReviewerRoleMissing => "Reviewer role '{0}' does not exist.";
    public virtual string ReviewerRoleNoAgent => "Reviewer role '{0}' has no OpenCode agent name.";
    public virtual string DefaultWorkerInvalid => "The selected default worker does not exist or is revoked.";
    public virtual string ChooseExistingRole => "Choose an existing role for the new agent.";
    public virtual string RoleNoOpenCodeAgent => "Role '{0}' has no OpenCode agent name. Set one in the role library first.";
    public virtual string AgentNameInvalid => "Agent name is required and must be at most {0} characters.";
    public virtual string AgentNameTaken => "The roster already has an agent named '{0}'. Pick another name.";
    public virtual string AgentLookInvalid => "Choose one of the available agent looks.";
    public virtual string AgentModelInvalid => "The agent model must be a valid OpenCode model reference, or empty to use the role model.";
    public virtual string AgentGone => "The agent no longer exists in this project.";
    public virtual string AgentHasHistory => "This agent has run history and cannot be deleted. Rename it or leave it idle.";
    public virtual string AgentMinimum => "A project needs at least one agent.";
    public virtual string RoleModelInvalid => "The role model must be a valid OpenCode model reference, for example provider/model.";
    public virtual string RolePromptRequired => "The role system prompt is required.";
    public virtual string RolePermissionsInvalid => "Role permissions must be a JSON object, for example {\"edit\":\"deny\"}.";
    public virtual string RoleGoneGeneric => "The role no longer exists.";
    public virtual string InitialsInvalid => "Agent initials are required and must be at most {0} characters.";
    public virtual string AutonomyFields => "Check the highlighted fields and try again.";
    public virtual string AutonomyOneOffDuration => "A one-off session must be between 1 and 480 minutes.";
    public virtual string AutonomyNotStarted => "Autonomy was not started.";
    public virtual string AutonomyNotStopped => "Autonomy was not stopped.";
    public virtual string AutonomyStarted => "Autonomy session started.";
    public virtual string AutonomyStopped => "Autonomy session stopped.";
    public virtual string ScheduleSaved => "Schedule saved. The first session starts at {0}.";
    public virtual string ChooseProject => "Choose a project.";
    public virtual string EnterStart => "Enter a start time.";
    public virtual string EnterEnd => "Enter an end time.";
    public virtual string EndAfterStart => "End must be after start.";
    public virtual string ChooseCadence => "Choose a cadence.";
    public virtual string ChooseSupportedCadence => "Choose a supported cadence.";
    public virtual string WeeklyNeedsDay => "A weekly schedule needs at least one weekday.";
    public virtual string ChooseTimeZone => "Choose an IANA timezone.";
    public virtual string UnknownTimeZone => "Unknown timezone '{0}'.";
    public virtual string EnterBudgetCap => "Enter a budget cap.";
    public virtual string BudgetCapRange => "Budget cap must be between ${0:0.00} and ${1:0.00}.";
    public virtual string EnterMaxProposals => "Enter the maximum proposals.";
    public virtual string MaxProposalsRange => "Max proposals must be between {0} and {1}.";
    public virtual string TaskRetryGone => "The task no longer exists.";
    public virtual string TaskRetryOnlyBlocked => "Only a blocked task can be retried; this task is {0}.";
    public virtual string TaskRetryChanged => "The task changed while the retry was being applied; reload and try again.";
    public virtual string TaskRetryGuidanceTooLong => "The retry note must be at most {0} characters.";
    public virtual string TaskRetryGuidanceUnusable => "The retry note has no readable text. Type a note or retry without one.";
    public virtual string TaskRetryGuidanceRequiresHuman => "Only a human can attach a note to a retry.";
    public virtual string ProjectGoneWithId => "No project exists with id {0}.";
    public virtual string AutonomyAlreadyActive => "A session is already active for this project. Stop it from the banner before starting another one.";
    public virtual string AdminOnly => "Only an administrator can perform this action.";
    public virtual string ProjectAccessDenied => "You do not have access to this project.";
    public virtual string ReviewPermissionRequired =>
        "Your project membership does not include review decisions. Ask an administrator to grant review access.";
    public virtual string MemberAccountRequired => "Choose an account to share the project with.";
    public virtual string MemberEmailInvalid => "Enter a valid email address.";
    public virtual string MemberEmailUnknown => "No account uses that email address.";
    public virtual string MemberAccountInactive => "That account is deactivated. Reactivate it before sharing a project.";
    public virtual string MemberAccountMissing => "That account does not exist.";
    public virtual string MemberSaved => "Project access saved.";
    public virtual string MemberAccessUpdated => "That account already had access; the review permission was updated.";
    public virtual string MemberRemoved => "Project access revoked.";
    public virtual string MemberMissing => "That account has no access to this project.";
    public virtual string AdminUserRoleUpdated => "The account role was changed.";
    public virtual string AdminUserRoleUnchanged => "The account already has that role.";
    public virtual string AdminUserDeactivated => "The account was deactivated. Its project history is unchanged.";
    public virtual string AdminUserReactivated => "The account was reactivated.";
    public virtual string AdminUserNotFound => "That account does not exist.";
    public virtual string AdminUserLastAdmin => "The last active administrator cannot be demoted or deactivated. Promote another administrator first.";
    public virtual string AdminUserInvalidRole => "Choose a valid account role.";
    public virtual string AdminUserAlreadyActive => "The account is already active.";
    public virtual string AdminUserAlreadyDeactivated => "The account is already deactivated.";
    public virtual string TeamSaved => "Team saved.";
    public virtual string TeamCreated => "Team created.";
    public virtual string TeamArchived => "Team archived.";
    public virtual string TeamRestored => "Team restored.";
    public virtual string TeamDeleted => "Team deleted.";
    public virtual string TeamDefaultChanged => "Default team changed.";
    public virtual string AgentMoved => "Agent moved to {0}.";
    public virtual string RoleSaved => "Role saved.";
    public virtual string RoleDeleted => "Role deleted.";
}

/// <summary>
/// The "Why this stopped" panel: one short cause sentence, bounded evidence and the next actions.
/// Diagnostic values (commands, statuses, exit codes) stay English; the surrounding copy follows
/// the UI culture.
/// </summary>
public class FailureText
{
    public virtual string WhyThisStopped => "Why this stopped";
    public virtual string Evidence => "Evidence";
    public virtual string NextSteps => "Next steps";
    public virtual string RawDiagnostics => "Raw diagnostics";
    public virtual string RawHint => "Collapsed by default. Secrets are redacted and long output is cut.";
    public virtual string MissingExplanation => "No detailed failure explanation was available for this task.";

    public virtual string CategoryCode => "Code";
    public virtual string CategoryReview => "Review";
    public virtual string CategoryBranch => "Branch";
    public virtual string CategoryTimeout => "Timeout";
    public virtual string CategoryBudget => "Budget";
    public virtual string CategoryInfrastructure => "Infrastructure";
    public virtual string CategoryConfiguration => "Configuration";
    public virtual string CategoryCancelled => "Cancelled";
    public virtual string CategoryUnknown => "Unknown";

    public virtual string SummaryVerifyFailed => "The run failed its verify command (exit {0}), so the code did not pass its own check.";
    public virtual string SummaryVerifyFailedNoExit => "The run failed at verify without a recorded exit code, so the check did not pass.";
    public virtual string SummaryReviewRejected => "The reviewer rejected the run: {0}";
    public virtual string SummaryReviewError => "The reviewer could not produce a verdict, so the review gate never passed.";
    public virtual string SummaryReviewFeedbackSplit => "The reviewer kept returning the same feedback, so the task was split into smaller child work.";
    public virtual string SummaryReviewFeedbackStalled => "The reviewer kept returning the same feedback, and the task could not be split safely, so the supervisor stopped.";
    public virtual string SummaryBranchNotReady => "The merge checkout is not ready: {0}";
    public virtual string SummaryMergeFailed => "The approved branch could not be merged into {0}.";
    public virtual string SummaryWorktreeFailed => "The run worktree could not be created or reused.";
    public virtual string SummaryTimeout => "The run timed out before it could finish.";
    public virtual string SummaryBudget => "A budget limit was reached, so another attempt would keep spending.";
    public virtual string SummaryInfrastructure => "The worker or OpenCode lane failed before the agent could finish.";
    public virtual string SummaryConfiguration => "The task cannot run until its configuration is fixed.";
    public virtual string SummaryCancelled => "The run was cancelled before it finished.";
    public virtual string SummaryMaxAttempts => "The task used all {0} agent attempts without a passing result.";
    public virtual string SummaryEmptyDiff => "The run finished without a code change.";
    public virtual string SummaryNoRun => "No run was recorded for this task, so the stop reason is the only evidence.";
    public virtual string SummaryUnexpected => "The last run ended with an unexpected error, so the records do not name a more specific cause.";
    public virtual string SummarySessionDirectory => "The agent session ran outside the task worktree, so the run could not be trusted.";
    public virtual string SummaryUnknown => "The records do not identify a single cause; inspect the raw diagnostics before retrying.";

    public virtual string EvidenceLatestRun => "Latest run: {0} · attempt {1}";
    public virtual string EvidenceNoRun => "No run is recorded for this task.";
    public virtual string EvidenceFailureReason => "Failure reason: {0}";
    public virtual string EvidenceVerify => "Verify: {0} · exit {1}";
    public virtual string EvidenceVerifyNoExit => "Verify: {0} · no exit code recorded";
    public virtual string EvidenceVerifyNoCommand => "Verify: no command was recorded.";
    public virtual string EvidenceStderr => "stderr: {0}";
    public virtual string EvidenceStdout => "stdout: {0}";
    public virtual string EvidenceNoVerifyOutput => "No verify output was recorded.";
    public virtual string EvidenceReviewer => "Reviewer: {0} · {1}";
    public virtual string EvidenceReviewerFeedback => "Reviewer feedback: {0}";
    public virtual string EvidenceReviewerSummary => "Reviewer summary: {0}";
    public virtual string EvidenceReviewerFindings => "Reviewer findings: {0}";
    public virtual string EvidenceReviewFeedbackSignature => "Reviewer feedback signature {0} · repeated {1}× · {2} distinct";
    public virtual string EvidenceReviewSplitReason => "Split reason: {0}";
    public virtual string EvidenceDecisionError => "Review decision error: {0}";
    public virtual string EvidenceBranch => "Run branch {0} · project default {1}";
    public virtual string EvidenceWorktree => "Worktree: {0}";
    public virtual string EvidenceCommit => "Commit: {0}";
    public virtual string EvidenceCost => "Latest run cost ${0} · {1} tokens · {2}";
    public virtual string EvidenceTaskSpend => "Task spend ${0} · cap {1}";
    public virtual string EvidenceAttempts => "Agent attempts {0}/{1} · infrastructure failures {2}";
    public virtual string EvidenceLease => "Lease {0} until {1}";
    public virtual string EvidenceLeaseExpired => "Lease expired at {0}";
    public virtual string EvidenceLeaseNone => "No lease is recorded.";
    public virtual string EvidenceEvent => "{0} · {1} · {2}";
    public virtual string EvidenceNoEvents => "No meaningful run events were recorded.";
    public virtual string EvidenceStopDetail => "Stop detail: {0}";
    public virtual string LabelLatestRun => "Latest run";
    public virtual string LabelFailureReason => "Failure reason";
    public virtual string LabelStopDetail => "Stop detail";
    public virtual string LabelEvents => "Recent events";
    public virtual string LabelBudget => "Budget and lease";
    public virtual string LabelProjectBudget => "Project budget";
    public virtual string LabelDailyBudget => "Daily budget";
    public virtual string LabelLease => "Lease";

    public virtual string BranchWrong => "the checkout is on the wrong branch";
    public virtual string BranchDirty => "the checkout has uncommitted changes";
    public virtual string BranchBehind => "the checkout is behind its remote";
    public virtual string BranchDiverged => "the checkout diverged from its remote";
    public virtual string BranchNotReady => "the checkout is not ready";
    public virtual string NoCap => "no cap";
    public virtual string NoReviewerFeedback => "no reviewer feedback was recorded";

    public virtual string ActionFixVerify => "Fix the failing build or test, then retry.";
    public virtual string ActionAddressReview => "Address the reviewer feedback, then retry with guidance.";
    public virtual string ActionMergeBase => "Merge or rebase the current {0} into the task branch and repair the checkout.";
    public virtual string ActionResetWorktree => "Reset or recreate the project checkout/worktree, then retry.";
    public virtual string ActionSplitTimeout => "Split the task or extend the run timeout, then retry.";
    public virtual string ActionRaiseBudget => "Raise the task, project or daily budget, then retry.";
    public virtual string ActionRetryWithGuidance => "Retry with guidance that names the expected fix.";
    public virtual string ActionFixInfrastructure => "Fix the worker or OpenCode lane, then retry.";
    public virtual string ActionFixConfiguration => "Fix the role, prompt or verify command, then retry.";
    public virtual string ActionInspect => "Inspect the run evidence before retrying.";
    public virtual string ActionRetry => "Retry the task when the cause is addressed.";
    public virtual string ActionReviewChildren => "Review the child tasks created for the split; the original branch is kept for reference.";

    public virtual string ResolveDialogTitle => "Resolve blocked task";
    public virtual string ResolveDialogHint => "The orchestrator already stopped automatic work on this task. Choose the remaining human action; nothing runs until you confirm.";
    public virtual string ResolveContextTitle => "Task context";
    public virtual string ResolveContextAttempts => "Attempt budget";
    public virtual string ResolveContextLatestRun => "Latest run";
    public virtual string ResolveReviewerLabel => "Reviewer verdict";
    public virtual string ResolveDescriptionLabel => "Task description";
    public virtual string ResolveAcceptanceLabel => "Acceptance criteria";
    public virtual string ResolveNoDescription => "No description was recorded.";
    public virtual string ResolveNoAcceptance => "No acceptance criteria were recorded.";
    public virtual string ResolveNoRun => "No run was recorded.";
    public virtual string ResolveNoVerdict => "No reviewer verdict was recorded.";
    public virtual string ResolveBranchValue => "{0} · default {1}";
    public virtual string ResolveLatestRunValue => "{0} · attempt {1}";
    public virtual string ResolveWhatHappened => "What happened";
    public virtual string ResolveReviewFeedbackTitle => "Reviewer feedback across attempts";
    public virtual string ResolveReviewFeedbackSignature => "Signature {0} · repeated {1}× across {2} distinct signature(s)";
    public virtual string ResolveReviewFeedbackExplanation => "The supervisor hashes the reviewer verdict, typed error, summary, feedback and blocker/major findings. A new signature means the feedback changed; the same signature means the builder is stuck on the same requirement.";
    public virtual string ResolveReviewFeedbackStalled => "The same reviewer feedback repeated beyond the configured limit, so the task was stopped instead of retried blindly.";
    public virtual string ResolveSplitTitle => "Split into smaller tasks";
    public virtual string ResolveSplitReviewer => "The reviewer kept requiring: {0}";
    public virtual string ResolveSplitGoal => "The Orchestrator remediation goal is '{0}' ({1}).";
    public virtual string ResolveSplitChildren => "Child tasks: {0}";
    public virtual string ResolveSplitNoChildren => "The Orchestrator goal is still planning; its child tasks will appear here.";
    public virtual string ResolveSplitOriginalWork => "The original branch {0} and its worktree are kept for reference.";
    public virtual string ResolveSplitReason => "Split reason: {0}";
    public virtual string ResolveSplitReasonSameSignature => "the reviewer repeated the same feedback";
    public virtual string ResolveSplitReasonMultipleBlockers => "the reviewer reported several independent blockers";
    public virtual string ResolveSplitReasonDistinctLimit => "the reviewer kept finding new work";
    public virtual string ResolveHistoryMergeFailed => "The reviewer approved the code, but the automatic merge into {0} could not produce a passing build. The orchestrator stopped after {1} of {2} agent attempts instead of forcing the merge. This usually means {0} changed the same files, or the branch needs a merge that keeps both changes.";
    public virtual string ResolveHistoryBranch => "The task branch or its checkout could not be prepared for review, so the orchestrator stopped after {0} of {1} attempts. It cannot safely rebuild the branch without a human decision.";
    public virtual string ResolveHistoryVerify => "The project verify command failed, so the orchestrator stopped after {0} of {1} agent attempts. It will not retry the same code by itself.";
    public virtual string ResolveHistoryEmptyDiff => "The run finished without a code change, so the orchestrator stopped after {0} of {1} attempts. A retry needs instructions that name the expected change.";
    public virtual string ResolveHistoryConfiguration => "A required role, model or worker is missing, and the orchestrator cannot fix configuration by retrying. A human must change the project configuration first.";
    public virtual string ResolveHistoryBudget => "A task, project or daily budget is exhausted. Retrying without raising the limit would keep spending, so the orchestrator stopped.";
    public virtual string ResolveHistoryInfrastructure => "The worker or OpenCode lane failed before the agent could finish. The orchestrator stopped; check the lane before asking for another run.";
    public virtual string ResolveHistoryReview => "The reviewer rejected the run and the task reached its attempt limit. The orchestrator stopped after {0} of {1} attempts; the next run must answer the reviewer's findings.";
    public virtual string ResolveHistoryReviewSplit => "The reviewer kept returning the same feedback after {0} of {1} attempts. The supervisor stopped this task and created a smaller Orchestrator goal; its child tasks carry the work.";
    public virtual string ResolveHistoryReviewStalled => "The reviewer kept returning the same feedback after {0} of {1} attempts, and the task could not be split safely. The supervisor stopped instead of retrying blindly.";
    public virtual string ResolveHistoryTimeout => "The run timed out and the orchestrator stopped after {0} of {1} attempts. It will not retry the same oversized step by itself.";
    public virtual string ResolveHistoryCancelled => "The run was cancelled before it finished. The orchestrator stopped and left the task for a human decision.";
    public virtual string ResolveHistoryUnknown => "The records do not name a single cause, so the orchestrator stopped instead of guessing. Inspect the technical details or talk it through before choosing a retry.";
    public virtual string ResolveCardHistoryMergeFailed => "Automatic merge repair stopped after {0} of {1} attempts; the conflict did not resolve.";
    public virtual string ResolveCardHistoryBranch => "Branch repair stopped after {0} of {1} attempts; a human decision is needed.";
    public virtual string ResolveCardHistoryVerify => "Automatic retry stopped after {0} of {1} attempts; the verify failure was not resolved.";
    public virtual string ResolveCardHistoryEmptyDiff => "Automatic retry stopped after {0} of {1} attempts; the run produced no code change.";
    public virtual string ResolveCardHistoryConfiguration => "Not repairable automatically: a required role, model or worker is missing.";
    public virtual string ResolveCardHistoryBudget => "Not repairable automatically: a budget limit is exhausted.";
    public virtual string ResolveCardHistoryInfrastructure => "Automatic retry stopped: the worker or OpenCode lane failed.";
    public virtual string ResolveCardHistoryReview => "The reviewer rejected it at the attempt limit; a human decision is needed.";
    public virtual string ResolveCardHistoryReviewSplit => "The reviewer kept returning the same feedback; the task was split into child work.";
    public virtual string ResolveCardHistoryReviewStalled => "The reviewer kept returning the same feedback and the split was not possible; a human decision is needed.";
    public virtual string ResolveCardHistoryTimeout => "Automatic retry stopped after {0} of {1} attempts.";
    public virtual string ResolveCardHistoryCancelled => "The run was cancelled; a human decision is needed.";
    public virtual string ResolveCardHistoryUnknown => "A human decision is needed; the records do not name a cause.";
    public virtual string ResolveNarrativeGoal => "The task was: {0}";
    public virtual string ResolveNarrativeTried => "It was tried {0} of {1} times; the last run is {2} (attempt {3}).";
    public virtual string ResolveNarrativeWorktreeBranch => "The task checkout is on branch '{0}', but the task needs '{1}'; the supervisor will not reuse or discard it because it may contain another task's work.";
    public virtual string ResolveNarrativeWorktreeGeneric => "The task checkout could not be prepared, so the agent never started. The supervisor stopped instead of risking another branch's work.";
    public virtual string ResolveNarrativeMerge => "The reviewer approved it, but merging into '{0}' did not produce a passing build after {1} automatic attempt(s).";
    public virtual string ResolveNarrativeVerify => "The project verify command failed with exit code {0}.";
    public virtual string ResolveNarrativeVerifyNoExit => "The project verify command failed.";
    public virtual string ResolveNarrativeReview => "The reviewer rejected the latest attempt. The main blockers were: {0}";
    public virtual string ResolveNarrativeReviewNoBlockers => "The reviewer rejected the latest attempt without naming a specific blocker.";
    public virtual string ResolveNarrativeUnknown => "The supervisor stopped with an unclassified failure; the technical details hold the raw evidence.";
    public virtual string ResolveNarrativeNoGoal => "The task has no title.";
    public virtual string ResolveTaskGoal => "Task goal";
    public virtual string ResolveInstructionsTitle => "Technical task instructions";
    public virtual string ResolveInstructionsHint => "The original description and acceptance criteria, kept for reference. The plain-language summary above is the short version.";
    public virtual string ResolveChoose => "Choose a resolution";
    public virtual string ResolveChooseHint => "The selected action is applied only after Resolve.";
    public virtual string ResolveRecommended => "Recommended";
    public virtual string ResolveOptionRetryGuidanceTitle => "Retry with my instructions";
    public virtual string ResolveOptionRetryGuidanceDescription => "The builder runs once more with exactly what you write below. Use this when you know the fix or need to steer the next attempt.";
    public virtual string ResolveOptionRetryTitle => "Retry";
    public virtual string ResolveOptionRetryDescription => "Put the task back in the ready queue with a fresh agent budget after the outside condition is healthy.";
    public virtual string ResolveOptionFixConfigurationTitle => "I fixed the configuration - retry";
    public virtual string ResolveOptionFixConfigurationDescription => "Choose this after the required role, model or worker is configured. The task returns to Ready.";
    public virtual string ResolveOptionRaiseBudgetTitle => "I raised the budget - retry";
    public virtual string ResolveOptionRaiseBudgetDescription => "Choose this after raising the task, project or daily budget in project settings. The task returns to Ready.";
    public virtual string ResolveOptionReviewTitle => "Retry with instructions for the reviewer's findings";
    public virtual string ResolveOptionReviewDescription => "Tell the builder exactly how to answer the reviewer. The text below is sent with the next run.";
    public virtual string ResolveOptionCancelTitle => "Cancel this task";
    public virtual string ResolveOptionCancelDescription => "Leave the task cancelled. The branch and worktree are kept for audit; nothing is deleted.";
    public virtual string ResolveTechnicalDetails => "Technical details";
    public virtual string ResolveTechnicalHint => "Raw stop details, verify output, branches and paths. Collapsed by default and redacted.";
    public virtual string ResolveDiscussTitle => "Discuss this task";
    public virtual string ResolveDiscussHint => "Talk the failure through with a read-only agent before choosing. The chat cannot change the task.";
    public virtual string ResolveGuidanceHint => "This is your own solution. Choose Retry with my instructions to send it.";
    public virtual string ResolveFallbackSummary => "This task stopped before it passed. Open Resolve to see what happened and choose the next step.";
    public virtual string ConfirmCancelTask => "Cancel task";
    public virtual string GuidanceLabel => "Write your own instructions (optional)";
    public virtual string GuidancePlaceholder => "Name the failing check, the branch to use or what to change.";
    public virtual string GuidanceTooLong => "Guidance must be at most {0} characters.";
    public virtual string ConfirmRetry => "Retry task";
    public virtual string DialogNoExplanation => "No detailed run evidence was recorded for this task. The persisted stop reason is shown above.";
}

/// <summary>The task-scoped, read-only remediation chat shown from the retry dialog.</summary>
public class RemediationChatText
{
    public virtual string Open => "Talk it through";
    public virtual string Title => "Remediation chat";
    public virtual string Subtitle => "Task-scoped · read-only agent";
    public virtual string ReadOnlyNotice =>
        "The agent can inspect the supplied evidence and propose a fix. It cannot edit files, run commands, change the task or retry.";
    public virtual string ContextLabel => "Seeded context";
    public virtual string ContextHint => "Acceptance criteria, failure explanation, latest run and verify evidence, diff stat and recent events. Secrets are redacted.";
    public virtual string NoRun => "No run is recorded; this conversation uses the task and stop evidence only.";
    public virtual string MessagesLabel => "Conversation";
    public virtual string NoMessages => "No messages yet. Ask a short question or describe the fix you want to agree on.";
    public virtual string EmptyMessage => "Write a message before sending.";
    public virtual string Placeholder => "Ask about the failure or propose a fix…";
    public virtual string Send => "Send";
    public virtual string Stop => "Stop chat";
    public virtual string NewConversation => "New conversation";
    public virtual string UseAsGuidance => "Use this as my instructions";
    public virtual string GuidanceHandoff => "The agent's answer is now in the resolution guidance. Review it, then choose Retry with my instructions.";
    public virtual string GuidanceTruncated =>
        "The agent's answer was longer than the {0}-character guidance limit, so only the first {0} characters were copied. Review and trim it, then choose Retry with my instructions.";
    public virtual string StatusActive => "Ready";
    public virtual string StatusWaiting => "Waiting for the chat lane…";
    public virtual string StatusClosed => "Closed";
    public virtual string StatusUnavailable => "Chat unavailable";
    public virtual string WaitingHint => "The chat lane is busy. This conversation waits on its own lane and does not take a builder or reviewer slot.";
    public virtual string ClosedHint => "This conversation is closed. The task is unchanged; start a new conversation to keep talking.";
    public virtual string UnavailableHint => "The last exchange did not complete. The message history is kept; try again or start a new conversation.";
    public virtual string AgentLabel => "Agent";
    public virtual string HumanLabel => "You";
    public virtual string SystemLabel => "System";
    public virtual string NotFound => "The task could not be found in this project.";
    public virtual string Forbidden => "You do not have access to this project.";
    public virtual string Closed => "This conversation is closed. Start a new conversation.";
    public virtual string Busy => "The agent is still answering. Wait for the reply or stop the conversation.";
    public virtual string NoReply => "The agent did not return a readable reply. Your question is saved; try again or start a new conversation.";
    public virtual string Cancelled => "The exchange was cancelled. The conversation is ready for the next message.";
    public virtual string Timeout => "The agent did not answer before the chat deadline. Try again or start a new conversation.";
    public virtual string SessionExpired => "The agent session has expired. Send the next message to start a fresh read-only session with the same seeded context.";
    public virtual string Unavailable => "OpenCode is unavailable for the remediation chat. Try again when it is reachable.";
    public virtual string AgentFailed => "The remediation chat could not complete the exchange. Your messages are saved.";
    public virtual string ReadOnlyViolation =>
        "The worktree changed during a read-only exchange, so this chat stopped and the agent's answer was discarded. The task was not changed; start a new conversation.";
    public virtual string GuardUnavailable =>
        "The read-only guard could not inspect the worker checkout, so the exchange was not trusted and this chat stopped. No answer was accepted; start a new conversation when the worker is reachable.";
    public virtual string Stopped => "Conversation stopped by the human. The task was not changed.";
    public virtual string UnassignedRole => "Unassigned";
}

/// <summary>The AI role authoring dialog: one brief, one draft, human confirmation always.</summary>
public class RoleAssistantText
{
    public virtual string Title => "Draft with AI";
    public virtual string Subtitle => "One read-only session · nothing is saved until you confirm";
    public virtual string Brief => "Short brief";
    public virtual string BriefHint => "Describe the role in a sentence or two. At most {0} characters.";
    public virtual string BriefCounter => "{0} / {1}";
    public virtual string Context => "Project and team context";
    public virtual string ContextProject => "Project: {0} · branch {1} · {2}";
    public virtual string ContextTeam => "Team: {0}";
    public virtual string ContextLanguage => "UI language: {0}";
    public virtual string ContextRoles => "Existing roles: {0}";
    public virtual string ContextAgents => "Existing agents: {0}";
    public virtual string Generate => "Draft role";
    public virtual string Generating => "Drafting…";
    public virtual string Idle => "Write a short brief, then draft one role. The assistant cannot edit files, run commands or save anything.";
    public virtual string Preview => "Draft preview";
    public virtual string DisplayName => "Display name";
    public virtual string AgentName => "OpenCode agent name";
    public virtual string Model => "Model (optional)";
    public virtual string Prompt => "System prompt";
    public virtual string Permissions => "Permissions JSON";
    public virtual string Apply => "Use this draft";
    public virtual string Discard => "Discard";
    public virtual string Cancel => "Cancel";
    public virtual string Applied => "The draft is in the new-role form. Review every field, then create the role.";
    public virtual string Error => "The role assistant could not produce a draft.";
    public virtual string Unavailable => "The role assistant is not available.";
    public virtual string ReadOnlyNotice => "Read-only and bounded. The brief and context are redacted, and the draft is never persisted until you press Create role.";
    public virtual string BriefRequired => "Enter a short brief.";
    public virtual string BriefTooLong => "The brief is too long. Shorten it and try again.";
    public virtual string Busy => "Another role draft is already running. Wait for it to finish, then try again.";
    public virtual string Disabled => "The role assistant is switched off.";
    public virtual string RoleMissing => "The configured role assistant role is missing or its agent is not installed. Nothing was saved.";
    public virtual string RoleUnsafe => "The configured role assistant role is not read-only. Nothing was saved.";
    public virtual string ModelInvalid => "The configured role assistant role has an invalid model. Nothing was saved.";
    public virtual string Timeout => "The role assistant did not answer before the deadline. Nothing was saved.";
    public virtual string Cancelled => "The draft was cancelled. Nothing was saved.";
    public virtual string ProtocolError => "The role assistant could not be reached. Nothing was saved.";
    public virtual string EmptyOutput => "The role assistant returned an empty answer. Nothing was saved.";
    public virtual string OutputTooLarge => "The role assistant answer was too large. Nothing was saved.";
    public virtual string InvalidOutput => "The role assistant answer was not a valid role. Nothing was saved.";
    public virtual string AdminOnly => "Only administrators can draft roles.";
    public virtual string ProjectGone => "The project does not exist; nothing was saved.";
    public virtual string TryAgain => "Try again";
    public virtual string CharacterCount(int count, int max) => string.Format(
        System.Globalization.CultureInfo.CurrentCulture,
        BriefCounter,
        count,
        max);
}

/// <summary>The administrator's user and project-access surface.</summary>
public class AdminText
{
    public virtual string PageTitle => "AgentAtrium — Users";
    public virtual string Heading => "Users and access";
    public virtual string Subtitle => "Manage global roles, account status and project sharing.";
    public virtual string BackToBoard => "Back to board";
    public virtual string Loading => "Loading users…";
    public virtual string Forbidden => "This page is available to administrators only.";
    public virtual string NoUsers => "No user accounts exist yet.";
    public virtual string ColumnUser => "User";
    public virtual string ColumnRole => "Global role";
    public virtual string ColumnStatus => "Status";
    public virtual string ColumnProjects => "Project access";
    public virtual string ColumnAudit => "Audit";
    public virtual string Administrator => "Administrator";
    public virtual string User => "User";
    public virtual string Active => "Active";
    public virtual string Deactivated => "Deactivated";
    public virtual string Promote => "Promote to administrator";
    public virtual string Demote => "Demote to user";
    public virtual string Deactivate => "Deactivate";
    public virtual string Reactivate => "Reactivate";
    public virtual string LastAdminNote => "The last active administrator cannot be demoted or deactivated.";
    public virtual string NoProjects => "No project access.";
    public virtual string ProjectReviewYes => "review decisions";
    public virtual string ProjectReviewNo => "read and submit";
    public virtual string AccessChanged => "Access changed {0} by {1}.";
    public virtual string AccessChangedNoActor => "Access changed {0}.";
    public virtual string RoleChanged => "Role changed {0} by {1}.";
    public virtual string RoleInitiallySet => "Role set at account creation ({0}).";
    public virtual string AccountCreated => "Created {0}.";
    public virtual string LastSignIn => "Last sign-in {0}.";
    public virtual string NeverSignedIn => "Never signed in.";
    public virtual string DeactivatedAt => "Deactivated {0} by {1}.";
    public virtual string PageInfo => "Page {0} of {1} · {2} account(s)";
    public virtual string Previous => "Previous";
    public virtual string Next => "Next";
    public virtual string PaginationAria => "User list pages";
    public virtual string UserListReadFailed => "The user list could not be read from the database.";
    public virtual string RoleChangeFailed => "The role change failed. Reload and try again.";
    public virtual string AccountChangeFailed => "The account change failed. Reload and try again.";
}

/// <summary>The top-right account menu and profile identity copy.</summary>
public class AccountText
{
    public virtual string MenuAria => "Account menu";
    public virtual string TriggerTitle => "Account";
    public virtual string IdentityLabel => "Signed in as";
    public virtual string Profile => "Profile";
    public virtual string Administration => "Administration";
    public virtual string AdministrationHint => "Atrium settings";
    public virtual string SignOut => "Sign out";
    public virtual string RoleAdmin => "Administrator";
    public virtual string RoleUser => "User";
}

public class PreferencesText
{
    public virtual string Heading => "Preferences";
    public virtual string Subtitle => "Language and appearance are stored for this browser and persist after reload.";
    public virtual string Language => "Language";
    public virtual string LanguageHint => "Switches the interface copy immediately.";
    public virtual string Theme => "Theme";
    public virtual string ThemeHint => "Chooses the dark or light chrome palette.";
    public virtual string Dark => "Dark";
    public virtual string Light => "Light";
}

/// <summary>The instance-wide administration and Atrium settings surface.</summary>
public class InstanceAdminText
{
    public virtual string PageTitle => "AgentAtrium — Administration";
    public virtual string Kicker => "Administration";
    public virtual string Heading => "Atrium settings";
    public virtual string Subtitle => "Instance-wide controls for workers, the hiring mechanism and the whole Atrium instance.";
    public virtual string BackToBoard => "Back to board";
    public virtual string Forbidden => "This page is available to administrators only.";
    public virtual string JumpWorkers => "Workers";
    public virtual string JumpHiring => "Hiring mechanism";
    public virtual string JumpUsers => "User accounts";
    public virtual string WorkersSection => "Worker management and worker settings";
    public virtual string WorkersHint => "Register computers, manage worker tokens, capacity caps and self-updates.";
    public virtual string HiringKicker => "Metrics & hiring";
    public virtual string HiringHeading => "Hiring mechanism";
    public virtual string HiringSubtitle => "The metrics page recommends a hire only when a role clears the sample, the sustained window and the utilization or at-capacity-wait threshold. Retry backoff is never counted as capacity evidence. A missing evidence case says No hire needed or Not enough data; these values never create work.";
    public virtual string OpenMetrics => "Open metrics";
    public virtual string UsersHeading => "User accounts";
    public virtual string UsersHint => "Manage global roles, account status and project access.";
    public virtual string UsersLink => "Open users and access";
    public virtual string CouldNotRead => "Instance settings could not be read from the database.";
    public virtual string HiringSaved => "Hiring thresholds saved.";
    public virtual string HiringSaveFailed => "The hiring thresholds could not be saved. Reload and try again.";
    public virtual string HiringNotSaved => "The thresholds were not saved.";
}
