using AgentAtrium.Core.Domain;

namespace AgentAtrium.Web.Localization;

/// <summary>The Czech audit catalog. Every key in <see cref="AuditText"/> is overridden.</summary>
public sealed class CzechAuditText : AuditText
{
    public override string RunAudit => "Spustit audit";
    public override string RunAuditTitle => "Spustit audit projektu pouze pro čtení";
    public override string DialogTitle => "Spustit audit pouze pro čtení";
    public override string DialogHint => "Audit pročte projekt a vrátí nálezy. Nikdy nemění kód, úkoly ani znalosti. Nálezy jsou návrhy.";
    public override string Scope => "Rozsah";
    public override string Mode => "Režim";
    public override string Threshold => "Automaticky vytvořit od";
    public override string MaxTasks => "Maximum automatických úkolů";
    public override string Budget => "Rozpočet auditu (USD, volitelné)";
    public override string Focus => "Zaměření (volitelné)";
    public override string FocusPlaceholder => "Například: autentizace a nasazovací brána";
    public override string Start => "Spustit audit";
    public override string Starting => "Spouští se…";
    public override string Cancel => "Zrušit";
    public override string StartFailed => "Audit se nepodařilo spustit.";
    public override string OrchestratorMissing => "Projekt nemá agenta Orchestrator. Nejdřív obsazte roli Orchestrator.";
    public override string Archived => "Archivovaný projekt nemůže spustit audit.";
    public override string SecretRefused => "Zaměření vypadá, že obsahuje přihlašovací údaj. Odstraňte ho a zkuste to znovu.";
    public override string DialogMaxHint => "1 až 20; nálezy nad limit zůstanou otevřené pro ruční výběr.";
    public override string DialogAutoHint => "Automatické vytváření zahrne jen nálezy na zvolené závažnosti a výš.";

    public override string ListPageTitle => "AgentAtrium — Audity";
    public override string ListKicker => "Audity projektu";
    public override string ListHeading => "Nálezy pouze pro čtení, rozhodnutí na člověku";
    public override string ListDescription => "Audit prozkoumá projekt, aniž by ho měnil. Projděte nálezy a vytvořte běžné opravné úkoly, nebo je zamítněte.";
    public override string ListEmptyTitle => "Zatím žádné audity";
    public override string ListEmptyHeading => "Spusťte první audit pouze pro čtení";
    public override string ListEmptyHint => "Zvolte kód, dokumentaci nebo obojí. Report se objeví tady; nic se nevytvoří, dokud nevyberete nálezy.";
    public override string ListLoading => "Načítá se historie auditů…";
    public override string ListLoadFailed => "Historii auditů se nepodařilo načíst.";
    public override string History => "Historie auditů";
    public override string OpenReport => "Otevřít report";
    public override string FindingCount => "{0} nálezů";
    public override string CreatedAt => "Spuštěno";
    public override string CompletedAt => "Dokončeno";
    public override string AutoSummary => "Automaticky: {0} a výš, max {1}";
    public override string CreatedTasksSummary => "Vytvořeno úkolů: {0}";

    public override string ReportPageTitle => "Report auditu";
    public override string ReportKicker => "Report auditu pouze pro čtení";
    public override string BackToList => "Všechny audity";
    public override string ReportLoading => "Načítá se report auditu…";
    public override string ReportNotFound => "Report auditu nebyl nalezen nebo k němu nemáte přístup.";
    public override string ReportLoadFailed => "Report auditu se nepodařilo načíst.";
    public override string ReadOnlyBannerTitle => "Tento audit je pouze pro čtení";
    public override string ReadOnlyBanner => "Audit projekt pouze četl. Nezměnil kód, úkoly, znalosti ani konfiguraci. Nálezy jsou návrhy, ne akce.";
    public override string ProposalNote => "Vytvoření úkolu z něj udělá běžný připravený úkol. Projde stavbou, recenzí a sloučením v normálním procesu; není to automatické schválení.";
    public override string AutoNote => "Automatické vytváření vytvořilo úkoly pro nálezy na nakonfigurované závažnosti a výš. Nálezy nad limitem zůstaly otevřené pro ruční výběr.";
    public override string Summary => "Shrnutí";
    public override string FocusNote => "Zaměření";
    public override string ThresholdLabel => "Práh automatického vytváření";
    public override string MaxTasksLabel => "Automatické maximum";
    public override string AuditTask => "Úkol auditu";
    public override string AuditTaskLink => "Otevřít úkol auditu na nástěnce";
    public override string LatestRun => "Poslední běh auditu";
    public override string ErrorLabel => "Chyba auditu";
    public override string RawReport => "Surový report agenta";
    public override string RawReportHint => "Ve výchozím stavu sbalené. Hlavní plochou jsou strukturované nálezy výše.";
    public override string NoRawReport => "Není uložen žádný surový souhrn běhu.";
    public override string Findings => "Nálezy";
    public override string FindingsHint => "Vyberte otevřené nálezy a vytvořte běžné opravné úkoly. Nález s úkolem se nikdy neduplikuje.";
    public override string FindingsTable => "Nálezy";
    public override string NoFindings => "Audit nevrátil žádné nálezy.";
    public override string NoFindingsHint => "Audit skončil bez strukturovaného nálezu. Nevznikl žádný úkol.";
    public override string Severity => "Závažnost";
    public override string Area => "Oblast";
    public override string TitleColumn => "Název";
    public override string Evidence => "Důkaz";
    public override string Impact => "Dopad";
    public override string SuggestedFix => "Navržená oprava";
    public override string TestGap => "Chybějící test";
    public override string SuggestedRole => "Navržená role";
    public override string Priority => "Priorita";
    public override string Status => "Stav";
    public override string Task => "Úkol";
    public override string Select => "Vybrat";
    public override string SelectAllAbove => "Vybrat vše od";
    public override string SelectNone => "Zrušit výběr";
    public override string SelectedCount => "Vybráno: {0}";
    public override string CreateSelected => "Vytvořit vybrané úkoly";
    public override string Creating => "Vytváří se…";
    public override string CreateSucceeded => "Vytvořeno {0} úkolů, {1} už existovalo, {2} přeskočeno, {3} rolí nenalezeno.";
    public override string CreateFailed => "Vybrané úkoly se nepodařilo všechny vytvořit; nálezy zůstaly otevřené.";
    public override string DismissSelected => "Zamítnout vybrané";
    public override string Dismissing => "Zamítá se…";
    public override string DismissReason => "Důvod zamítnutí (volitelné)";
    public override string DismissReasonPlaceholder => "Proč tento nález neřešíme?";
    public override string DismissSucceeded => "Zamítnuto nálezů: {0}.";
    public override string DismissFailed => "Vybrané nálezy se nepodařilo zamítnout.";
    public override string DismissHint => "Zamítnout lze jen otevřené nálezy. Nález s úkolem si úkol ponechá.";
    public override string ManagerOnly => "Úkoly může vytvářet nebo nálezy zamítat jen správce projektu. Report můžete číst.";
    public override string NoSelection => "Vyberte alespoň jeden otevřený nález.";
    public override string RoleUnresolved => "Žádná vhodná role";
    public override string TaskCreated => "Úkol vytvořen";
    public override string ViewTask => "Otevřít úkol";
    public override string DismissedReason => "Zamítnuto: {0}";

    public override string AuditBadge => "Report auditu";
    public override string AuditTaskBadge => "Audit";
    public override string AuditReportLink => "Otevřít report auditu";
    public override string AuditStatusTitle => "Stav auditu: {0}";

    public override string ScopeLabel(AuditScope scope) => scope switch
    {
        AuditScope.Code => "Kód",
        AuditScope.Docs => "Dokumentace",
        AuditScope.All => "Vše (kód a dokumentace)",
        _ => scope.ToString()
    };

    public override string ModeLabel(AuditMode mode) => mode switch
    {
        AuditMode.ReportOnly => "Pouze report",
        AuditMode.AutoCreate => "Automaticky vytvořit úkoly",
        _ => mode.ToString()
    };

    public override string SeverityLabel(AuditSeverity severity) => severity switch
    {
        AuditSeverity.Critical => "Kritická",
        AuditSeverity.High => "Vysoká",
        AuditSeverity.Medium => "Střední",
        AuditSeverity.Low => "Nízká",
        AuditSeverity.Info => "Informační",
        _ => severity.ToString()
    };

    public override string StatusLabel(ProjectAuditStatus status) => status switch
    {
        ProjectAuditStatus.Queued => "Ve frontě",
        ProjectAuditStatus.Running => "Běží",
        ProjectAuditStatus.ReportReady => "Report připraven",
        ProjectAuditStatus.Completed => "Dokončeno",
        ProjectAuditStatus.Failed => "Selhalo",
        ProjectAuditStatus.Cancelled => "Zrušeno",
        _ => status.ToString()
    };

    public override string FindingStatusLabel(AuditFindingStatus status) => status switch
    {
        AuditFindingStatus.Open => "Otevřený",
        AuditFindingStatus.Created => "Úkol vytvořen",
        AuditFindingStatus.Dismissed => "Zamítnutý",
        _ => status.ToString()
    };

    public override string SeverityCounts(int critical, int high, int medium, int low, int info) =>
        $"{critical} kritických · {high} vysokých · {medium} středních · {low} nízkých · {info} informačních";
}
