using System.Globalization;
using AgentAtrium.Core.Domain;

namespace AgentAtrium.Web.Localization;

/// <summary>
/// The Czech catalog. Every English key is overridden here; the parity test fails when one is
/// missing, so English text can never silently leak into the Czech UI.
/// </summary>
public sealed class CzechText : EnglishText
{
    public static new readonly CzechText Instance = new();

    public override string Code => "cs";

    public override CommonText Common { get; } = new CzechCommonText();
    public override NavText Nav { get; } = new CzechNavText();
    public override HeaderText Header { get; } = new CzechHeaderText();
    public override BoardText Board { get; } = new CzechBoardText();
    public override TaskText Task { get; } = new CzechTaskText();
    public override DesignText Design { get; } = new CzechDesignText();
    public override AuditText Audit { get; } = new CzechAuditText();
    public override PriorityText Priority { get; } = new CzechPriorityText();
    public override SearchText Search { get; } = new CzechSearchText();
    public override IntakeText Intake { get; } = new CzechIntakeText();
    public override HireText Hire { get; } = new CzechHireText();
    public override LoopText Loop { get; } = new CzechLoopText();
    public override ProjectPanelText ProjectPanel { get; } = new CzechProjectPanelText();
    public override AutonomyText Autonomy { get; } = new CzechAutonomyText();
    public override WorkingHoursText WorkingHours { get; } = new CzechWorkingHoursText();
    public override OfficeText Office { get; } = new CzechOfficeText();
    public override DeskText Desk { get; } = new CzechDeskText();
    public override RunsText Runs { get; } = new CzechRunsText();
    public override ReviewText Review { get; } = new CzechReviewText();
    public override SettingsText Settings { get; } = new CzechSettingsText();
    public override ProjectsText Projects { get; } = new CzechProjectsText();
    public override LifecycleText Lifecycle { get; } = new CzechLifecycleText();
    public override WorkersText Workers { get; } = new CzechWorkersText();
    public override ErrorsText Errors { get; } = new CzechErrorsText();
    public override StatusText Status { get; } = new CzechStatusText();
    public override RoleText Roles { get; } = new CzechRoleText();
    public override TeamText Team { get; } = new CzechTeamText();
    public override KnowledgeText Knowledge { get; } = new CzechKnowledgeText();
    public override MessagesText Messages { get; } = new CzechMessagesText();
    public override FailureText Failure { get; } = new CzechFailureText();
    public override RemediationChatText RemediationChat { get; } = new CzechRemediationChatText();
    public override RoleAssistantText RoleAssistant { get; } = new CzechRoleAssistantText();
    public override AdminText Admin { get; } = new CzechAdminText();
    public override AccountText Account { get; } = new CzechAccountText();
    public override PreferencesText Preferences { get; } = new CzechPreferencesText();
    public override InstanceAdminText InstanceAdmin { get; } = new CzechInstanceAdminText();
}

public sealed class CzechFailureText : FailureText
{
    public override string WhyThisStopped => "Proč se to zastavilo";
    public override string Evidence => "Důkazy";
    public override string NextSteps => "Další kroky";
    public override string RawDiagnostics => "Surová diagnostika";
    public override string RawHint => "Ve výchozím stavu sbalené. Tajemství jsou redigována a dlouhý výstup je zkrácen.";
    public override string MissingExplanation => "Pro tento úkol nebylo k dispozici podrobné vysvětlení selhání.";

    public override string CategoryCode => "Kód";
    public override string CategoryReview => "Recenze";
    public override string CategoryBranch => "Větev";
    public override string CategoryTimeout => "Časový limit";
    public override string CategoryBudget => "Rozpočet";
    public override string CategoryInfrastructure => "Infrastruktura";
    public override string CategoryConfiguration => "Konfigurace";
    public override string CategoryCancelled => "Zrušeno";
    public override string CategoryUnknown => "Neznámé";

    public override string SummaryVerifyFailed => "Běh selhal na ověřovacím příkazu (návratový kód {0}), takže kód neprošel vlastní kontrolou.";
    public override string SummaryVerifyFailedNoExit => "Běh selhal při ověření bez zaznamenaného návratového kódu, takže kontrola neprošla.";
    public override string SummaryReviewRejected => "Recenzent běh odmítl: {0}";
    public override string SummaryReviewError => "Recenzent nedokázal vytvořit verdikt, takže branou recenze běh neprošel.";
    public override string SummaryReviewFeedbackSplit => "Recenzent stále vracel stejnou zpětnou vazbu, takže se úkol rozdělil na menší dílčí práci.";
    public override string SummaryReviewFeedbackStalled => "Recenzent stále vracel stejnou zpětnou vazbu a úkol nešlo bezpečně rozdělit, takže se supervisor zastavil.";
    public override string SummaryBranchNotReady => "Checkout není připraven ke sloučení: {0}";
    public override string SummaryMergeFailed => "Schválenou větev nešlo sloučit do {0}.";
    public override string SummaryWorktreeFailed => "Pracovní strom běhu nešlo vytvořit ani znovu použít.";
    public override string SummaryTimeout => "Běh vypršel, než se stihl dokončit.";
    public override string SummaryBudget => "Byl dosažen limit rozpočtu, takže další pokus by dál utrácel.";
    public override string SummaryInfrastructure => "Worker nebo OpenCode lane selhaly dřív, než agent mohl dokončit práci.";
    public override string SummaryConfiguration => "Úkol nelze spustit, dokud se neopraví jeho konfigurace.";
    public override string SummaryCancelled => "Běh byl zrušen, než se stihl dokončit.";
    public override string SummaryMaxAttempts => "Úkol vyčerpal všech {0} pokusů agenta bez úspěšného výsledku.";
    public override string SummaryEmptyDiff => "Běh skončil bez změny kódu.";
    public override string SummaryNoRun => "Pro tento úkol není zaznamenán žádný běh, takže jediným důkazem je uložený důvod zastavení.";
    public override string SummaryUnexpected => "Poslední běh skončil neočekávanou chybou, takže záznamy neuvádějí konkrétnější příčinu.";
    public override string SummarySessionDirectory => "Relace agenta běžela mimo pracovní strom úkolu, takže běhu nelze věřit.";
    public override string SummaryUnknown => "Záznamy neukazují jedinou příčinu; před opakováním projděte surovou diagnostiku.";

    public override string EvidenceLatestRun => "Poslední běh: {0} · pokus {1}";
    public override string EvidenceNoRun => "Pro tento úkol není zaznamenán žádný běh.";
    public override string EvidenceFailureReason => "Důvod selhání: {0}";
    public override string EvidenceVerify => "Ověření: {0} · návratový kód {1}";
    public override string EvidenceVerifyNoExit => "Ověření: {0} · bez zaznamenaného návratového kódu";
    public override string EvidenceVerifyNoCommand => "Ověření: nebyl zaznamenán žádný příkaz.";
    public override string EvidenceStderr => "stderr: {0}";
    public override string EvidenceStdout => "stdout: {0}";
    public override string EvidenceNoVerifyOutput => "Nebyl zaznamenán žádný výstup ověření.";
    public override string EvidenceReviewer => "Recenzent: {0} · {1}";
    public override string EvidenceReviewerFeedback => "Zpětná vazba recenzenta: {0}";
    public override string EvidenceReviewerSummary => "Shrnutí recenzenta: {0}";
    public override string EvidenceReviewerFindings => "Nálezy recenzenta: {0}";
    public override string EvidenceReviewFeedbackSignature => "Podpis zpětné vazby recenzenta {0} · opakování {1}× · {2} různých";
    public override string EvidenceReviewSplitReason => "Důvod rozdělení: {0}";
    public override string EvidenceDecisionError => "Chyba rozhodnutí recenze: {0}";
    public override string EvidenceBranch => "Větev běhu {0} · výchozí větev projektu {1}";
    public override string EvidenceWorktree => "Pracovní strom: {0}";
    public override string EvidenceCommit => "Commit: {0}";
    public override string EvidenceCost => "Cena posledního běhu ${0} · {1} tokenů · {2}";
    public override string EvidenceTaskSpend => "Útrata úkolu ${0} · strop {1}";
    public override string EvidenceAttempts => "Pokusy agenta {0}/{1} · selhání infrastruktury {2}";
    public override string EvidenceLease => "Lease {0} do {1}";
    public override string EvidenceLeaseExpired => "Lease vypršela v {0}";
    public override string EvidenceLeaseNone => "Není zaznamenána žádná lease.";
    public override string EvidenceEvent => "{0} · {1} · {2}";
    public override string EvidenceNoEvents => "Nebyly zaznamenány žádné smysluplné události běhu.";
    public override string EvidenceStopDetail => "Detail zastavení: {0}";
    public override string LabelLatestRun => "Poslední běh";
    public override string LabelFailureReason => "Důvod selhání";
    public override string LabelStopDetail => "Detail zastavení";
    public override string LabelEvents => "Nedávné události";
    public override string LabelBudget => "Rozpočet a lease";
    public override string LabelProjectBudget => "Rozpočet projektu";
    public override string LabelDailyBudget => "Denní rozpočet";
    public override string LabelLease => "Lease";

    public override string BranchWrong => "checkout je na nesprávné větvi";
    public override string BranchDirty => "checkout má necommitované změny";
    public override string BranchBehind => "checkout zaostává za svým remote";
    public override string BranchDiverged => "checkout se rozešel se svým remote";
    public override string BranchNotReady => "checkout není připraven";
    public override string NoCap => "bez stropu";
    public override string NoReviewerFeedback => "nebyla zaznamenána žádná zpětná vazba recenzenta";

    public override string ActionFixVerify => "Opravte selhávající build nebo test a zkuste to znovu.";
    public override string ActionAddressReview => "Zapracujte zpětnou vazbu recenzenta a zkuste to znovu s pokynem.";
    public override string ActionMergeBase => "Sloučte nebo rebaseujte aktuální {0} do větve úkolu a opravte checkout.";
    public override string ActionResetWorktree => "Resetujte nebo znovu vytvořte checkout/pracovní strom projektu a zkuste to znovu.";
    public override string ActionSplitTimeout => "Rozdělte úkol nebo prodlužte časový limit běhu a zkuste to znovu.";
    public override string ActionRaiseBudget => "Zvyšte rozpočet úkolu, projektu nebo dne a zkuste to znovu.";
    public override string ActionRetryWithGuidance => "Zkuste to znovu s pokynem, který pojmenuje očekávanou opravu.";
    public override string ActionFixInfrastructure => "Opravte worker nebo OpenCode lane a zkuste to znovu.";
    public override string ActionFixConfiguration => "Opravte roli, prompt nebo ověřovací příkaz a zkuste to znovu.";
    public override string ActionInspect => "Před opakováním projděte důkazy běhu.";
    public override string ActionRetry => "Zkuste úkol znovu, až bude příčina vyřešená.";
    public override string ActionReviewChildren => "Projděte dílčí úkoly vytvořené rozdělením; původní větev zůstává pro referenci.";

    public override string ResolveDialogTitle => "Vyřešit blokovaný úkol";
    public override string ResolveDialogHint => "Orchestrátor už u tohoto úkolu zastavil automatickou práci. Vyberte zbývající krok člověka; nic se nespustí, dokud nepotvrdíte.";
    public override string ResolveContextTitle => "Kontext úkolu";
    public override string ResolveContextAttempts => "Rozpočet pokusů";
    public override string ResolveContextLatestRun => "Poslední běh";
    public override string ResolveReviewerLabel => "Verdikt recenzenta";
    public override string ResolveDescriptionLabel => "Popis úkolu";
    public override string ResolveAcceptanceLabel => "Kritéria přijetí";
    public override string ResolveNoDescription => "Popis nebyl zaznamenán.";
    public override string ResolveNoAcceptance => "Kritéria přijetí nebyla zaznamenána.";
    public override string ResolveNoRun => "Nebyl zaznamenán žádný běh.";
    public override string ResolveNoVerdict => "Nebyl zaznamenán žádný verdikt recenzenta.";
    public override string ResolveBranchValue => "{0} · výchozí {1}";
    public override string ResolveLatestRunValue => "{0} · pokus {1}";
    public override string ResolveWhatHappened => "Co se stalo";
    public override string ResolveReviewFeedbackTitle => "Zpětná vazba recenzenta napříč pokusy";
    public override string ResolveReviewFeedbackSignature => "Podpis {0} · opakování {1}× napříč {2} různými podpisy";
    public override string ResolveReviewFeedbackExplanation => "Supervisor hashuje verdikt recenzenta, typovanou chybu, shrnutí, zpětnou vazbu a nálezy úrovně blocker/major. Nový podpis znamená, že se zpětná vazba změnila; stejný podpis znamená, že builder uvízl na stejném požadavku.";
    public override string ResolveReviewFeedbackStalled => "Stejná zpětná vazba recenzenta se opakovala nad nakonfigurovaný limit, takže se úkol zastavil, místo aby se slepě opakoval.";
    public override string ResolveSplitTitle => "Rozděleno na menší úkoly";
    public override string ResolveSplitReviewer => "Recenzent stále požadoval: {0}";
    public override string ResolveSplitGoal => "Cíl orchestrace pro nápravu je '{0}' ({1}).";
    public override string ResolveSplitChildren => "Dílčí úkoly: {0}";
    public override string ResolveSplitNoChildren => "Cíl orchestrace zatím plánuje; jeho dílčí úkoly se zde objeví.";
    public override string ResolveSplitOriginalWork => "Původní větev {0} a její pracovní strom zůstávají pro referenci.";
    public override string ResolveSplitReason => "Důvod rozdělení: {0}";
    public override string ResolveSplitReasonSameSignature => "recenzent opakoval stejnou zpětnou vazbu";
    public override string ResolveSplitReasonMultipleBlockers => "recenzent nahlásil několik nezávislých blokátorů";
    public override string ResolveSplitReasonDistinctLimit => "recenzent stále nacházel novou práci";
    public override string ResolveHistoryMergeFailed => "Recenzent kód schválil, ale automatické sloučení do {0} nedokázalo vytvořit build, který projde. Orchestrátor se zastavil po {1} z {2} pokusů agenta, místo aby sloučení vynutil. Obvykle to znamená, že {0} změnil stejné soubory, nebo že větev potřebuje sloučení, které zachová obě změny.";
    public override string ResolveHistoryBranch => "Větev úkolu nebo její checkout nešlo připravit k recenzi, takže se orchestrátor zastavil po {0} z {1} pokusů. Bez rozhodnutí člověka nemůže větev bezpečně obnovit.";
    public override string ResolveHistoryVerify => "Ověřovací příkaz projektu selhal, takže se orchestrátor zastavil po {0} z {1} pokusů agenta. Stejný kód už sám znovu nezkusí.";
    public override string ResolveHistoryEmptyDiff => "Běh skončil bez změny kódu, takže se orchestrátor zastavil po {0} z {1} pokusů. Další pokus potřebuje pokyny, které pojmenují očekávanou změnu.";
    public override string ResolveHistoryConfiguration => "Chybí požadovaná role, model nebo worker a orchestrátor konfiguraci opakováním neopraví. Nejprve ji musí změnit člověk.";
    public override string ResolveHistoryBudget => "Rozpočet úkolu, projektu nebo dne je vyčerpán. Opakování bez zvýšení limitu by dál utrácelo, takže se orchestrátor zastavil.";
    public override string ResolveHistoryInfrastructure => "Worker nebo OpenCode lane selhaly dřív, než agent mohl dokončit práci. Orchestrátor se zastavil; před dalším během zkontrolujte lane.";
    public override string ResolveHistoryReview => "Recenzent běh odmítl a úkol dosáhl limitu pokusů. Orchestrátor se zastavil po {0} z {1} pokusů; další běh musí odpovědět na nálezy recenzenta.";

    public override string ResolveNarrativeGoal => "Úkol měl: {0}";
    public override string ResolveNarrativeTried => "Zkusilo se {0} z {1} pokusů; poslední běh je {2} (pokus {3}).";
    public override string ResolveNarrativeWorktreeBranch => "Checkout úkolu je na branchi '{0}', ale úkol potřebuje '{1}'; supervisor ho znovu nepoužije ani nezahodí, protože může obsahovat práci jiného tasku.";
    public override string ResolveNarrativeWorktreeGeneric => "Checkout úkolu nešlo připravit, takže agent vůbec nezačal. Supervisor se zastavil, místo aby riskoval práci na jiné branchi.";
    public override string ResolveNarrativeMerge => "Recenzent to schválil, ale sloučení do '{0}' po {1} automatickém pokusu nevedlo k buildu, který projde.";
    public override string ResolveNarrativeVerify => "Ověřovací příkaz projektu selhal s exit kódem {0}.";
    public override string ResolveNarrativeVerifyNoExit => "Ověřovací příkaz projektu selhal.";
    public override string ResolveNarrativeReview => "Recenzent poslední pokus odmítl. Hlavní blokery byly: {0}";
    public override string ResolveNarrativeReviewNoBlockers => "Recenzent poslední pokus odmítl, ale neuvedl konkrétní blocker.";
    public override string ResolveNarrativeUnknown => "Supervisor se zastavil s neklasifikovanou chybou; surové důkazy jsou v technických detailech.";
    public override string ResolveNarrativeNoGoal => "Úkol nemá název.";
    public override string ResolveTaskGoal => "Cíl úkolu";
    public override string ResolveInstructionsTitle => "Technické zadání úkolu";
    public override string ResolveInstructionsHint => "Původní popis a acceptance criteria pro referenci. Krátká verze je shrnutí výše.";
    public override string ResolveHistoryReviewSplit => "Recenzent stále vracel stejnou zpětnou vazbu po {0} z {1} pokusů. Supervisor tento úkol zastavil a vytvořil menší cíl orchestrace; práci nesou jeho dílčí úkoly.";
    public override string ResolveHistoryReviewStalled => "Recenzent stále vracel stejnou zpětnou vazbu po {0} z {1} pokusů a úkol nešlo bezpečně rozdělit. Supervisor se zastavil, místo aby slepě opakoval.";

    public override string ResolveHistoryTimeout => "Běh vypršel a orchestrátor se zastavil po {0} z {1} pokusů. Stejný příliš velký krok už sám znovu nezkusí.";
    public override string ResolveHistoryCancelled => "Běh byl zrušen, než se stihl dokončit. Orchestrátor se zastavil a nechal úkol na rozhodnutí člověka.";
    public override string ResolveHistoryUnknown => "Záznamy neuvádějí jedinou příčinu, takže se orchestrátor zastavil, místo aby hádal. Před volbou opakování projděte technické podrobnosti nebo si o tom promluvte.";
    public override string ResolveCardHistoryMergeFailed => "Automatická oprava sloučení se zastavila po {0} z {1} pokusů; konflikt se nevyřešil.";
    public override string ResolveCardHistoryBranch => "Oprava větve se zastavila po {0} z {1} pokusů; je potřeba rozhodnutí člověka.";
    public override string ResolveCardHistoryVerify => "Automatické opakování se zastavilo po {0} z {1} pokusů; selhání ověření se nevyřešilo.";
    public override string ResolveCardHistoryEmptyDiff => "Automatické opakování se zastavilo po {0} z {1} pokusů; běh nevytvořil žádnou změnu kódu.";
    public override string ResolveCardHistoryConfiguration => "Nelze opravit automaticky: chybí požadovaná role, model nebo worker.";
    public override string ResolveCardHistoryBudget => "Nelze opravit automaticky: limit rozpočtu je vyčerpán.";
    public override string ResolveCardHistoryInfrastructure => "Automatické opakování se zastavilo: worker nebo OpenCode lane selhaly.";
    public override string ResolveCardHistoryReview => "Recenzent ho odmítl na limitu pokusů; je potřeba rozhodnutí člověka.";
    public override string ResolveCardHistoryReviewSplit => "Recenzent stále vracel stejnou zpětnou vazbu; úkol se rozdělil na dílčí práci.";
    public override string ResolveCardHistoryReviewStalled => "Recenzent stále vracel stejnou zpětnou vazbu a rozdělení nebylo možné; je potřeba rozhodnutí člověka.";
    public override string ResolveCardHistoryTimeout => "Automatické opakování se zastavilo po {0} z {1} pokusů.";
    public override string ResolveCardHistoryCancelled => "Běh byl zrušen; je potřeba rozhodnutí člověka.";
    public override string ResolveCardHistoryUnknown => "Je potřeba rozhodnutí člověka; záznamy neuvádějí příčinu.";
    public override string ResolveChoose => "Vyberte řešení";
    public override string ResolveChooseHint => "Vybraná akce se provede až po potvrzení.";
    public override string ResolveRecommended => "Doporučeno";
    public override string ResolveOptionRetryGuidanceTitle => "Zkusit znovu s mými pokyny";
    public override string ResolveOptionRetryGuidanceDescription => "Builder dostane přesně to, co napíšete níže, a zkusí to znovu. Použijte, když znáte opravu nebo chcete další pokus nasměrovat.";
    public override string ResolveOptionRetryTitle => "Zkusit znovu";
    public override string ResolveOptionRetryDescription => "Vrátí úkol do fronty připravených s novým rozpočtem pokusů, až bude vnější podmínka v pořádku.";
    public override string ResolveOptionFixConfigurationTitle => "Opravil jsem konfiguraci – zkusit znovu";
    public override string ResolveOptionFixConfigurationDescription => "Vyberte po nastavení požadované role, modelu nebo workeru. Úkol se vrátí do stavu Připraven.";
    public override string ResolveOptionRaiseBudgetTitle => "Zvýšil jsem rozpočet – zkusit znovu";
    public override string ResolveOptionRaiseBudgetDescription => "Vyberte po zvýšení rozpočtu úkolu, projektu nebo dne v nastavení projektu. Úkol se vrátí do stavu Připraven.";
    public override string ResolveOptionReviewTitle => "Zkusit znovu s pokyny k nálezům recenzenta";
    public override string ResolveOptionReviewDescription => "Napište builderovi, jak přesně odpovědět recenzentovi. Text níže se pošle s dalším během.";
    public override string ResolveOptionCancelTitle => "Zrušit tento úkol";
    public override string ResolveOptionCancelDescription => "Úkol zůstane zrušený. Větev a pracovní strom se pro audit zachovají; nic se nemaže.";
    public override string ResolveTechnicalDetails => "Technické podrobnosti";
    public override string ResolveTechnicalHint => "Surový detail zastavení, výstup ověření, větve a cesty. Ve výchozím stavu sbalené a redigované.";
    public override string ResolveDiscussTitle => "Prokonzultovat úkol";
    public override string ResolveDiscussHint => "Před volbou si o selhání promluvte s agentem jen pro čtení. Konverzace úkol nemění.";
    public override string ResolveGuidanceHint => "Toto je vaše vlastní řešení. Vyberte „Zkusit znovu s mými pokyny“, aby se odeslalo.";
    public override string ResolveFallbackSummary => "Úkol se zastavil, než prošel. Otevřete Vyřešit, uvidíte, co se stalo, a vyberete další krok.";
    public override string ConfirmCancelTask => "Zrušit úkol";
    public override string GuidanceLabel => "Napište vlastní pokyny (nepovinné)";
    public override string GuidancePlaceholder => "Pojmenujte selhávající kontrolu, větev nebo co změnit.";
    public override string GuidanceTooLong => "Pokyn může mít nejvýše {0} znaků.";
    public override string ConfirmRetry => "Zkusit úkol znovu";
    public override string DialogNoExplanation => "Pro tento úkol nebyl zaznamenán podrobný důkaz běhu. Výše je uložený důvod zastavení.";
}

public sealed class CzechRemediationChatText : RemediationChatText
{
    public override string Open => "Prokonzultovat";
    public override string Title => "Konzultace k úkolu";
    public override string Subtitle => "Vázané na úkol · agent jen pro čtení";
    public override string ReadOnlyNotice =>
        "Agent může projít dodané důkazy a navrhnout opravu. Nemůže upravovat soubory, spouštět příkazy, měnit úkol ani opakovat běh.";
    public override string ContextLabel => "Vložený kontext";
    public override string ContextHint => "Kritéria přijetí, vysvětlení selhání, důkazy posledního běhu a ověření, statistika diffu a nedávné události. Tajemství jsou redigována.";
    public override string NoRun => "Není zaznamenán žádný běh; konverzace používá jen úkol a důkazy zastavení.";
    public override string MessagesLabel => "Konverzace";
    public override string NoMessages => "Zatím žádné zprávy. Zeptejte se krátce nebo popište opravu, na které se chcete domluvit.";
    public override string EmptyMessage => "Před odesláním napište zprávu.";
    public override string Placeholder => "Zeptejte se na selhání nebo navrhněte opravu…";
    public override string Send => "Odeslat";
    public override string Stop => "Ukončit chat";
    public override string NewConversation => "Nová konverzace";
    public override string UseAsGuidance => "Použít jako mé pokyny";
    public override string GuidanceHandoff => "Odpověď agenta je nyní v pokynech k řešení. Zkontrolujte ji a vyberte „Zkusit znovu s mými pokyny“.";
    public override string GuidanceTruncated =>
        "Odpověď agenta byla delší než limit {0} znaků pro pokyny, takže bylo zkopírováno jen prvních {0} znaků. Zkontrolujte a zkraťte ji, pak vyberte „Zkusit znovu s mými pokyny“.";
    public override string StatusActive => "Připraveno";
    public override string StatusWaiting => "Čeká na chatovou lane…";
    public override string StatusClosed => "Ukončeno";
    public override string StatusUnavailable => "Chat není dostupný";
    public override string WaitingHint => "Chatová lane je obsazená. Konverzace čeká ve své vlastní lane a nebere slot builderovi ani recenzentovi.";
    public override string ClosedHint => "Konverzace je ukončená. Úkol se nezměnil; pro další povídání začněte novou konverzaci.";
    public override string UnavailableHint => "Poslední výměna nedoběhla. Historie zpráv zůstává; zkuste to znovu nebo začněte novou konverzaci.";
    public override string AgentLabel => "Agent";
    public override string HumanLabel => "Vy";
    public override string SystemLabel => "Systém";
    public override string NotFound => "Úkol v tomto projektu nebyl nalezen.";
    public override string Forbidden => "K tomuto projektu nemáte přístup.";
    public override string Closed => "Tato konverzace je ukončená. Začněte novou.";
    public override string Busy => "Agent ještě odpovídá. Počkejte na odpověď nebo konverzaci ukončete.";
    public override string NoReply => "Agent nevrátil čitelnou odpověď. Dotaz je uložený; zkuste to znovu nebo začněte novou konverzaci.";
    public override string Cancelled => "Výměna byla zrušena. Konverzace je připravená na další zprávu.";
    public override string Timeout => "Agent neodpověděl do časového limitu chatu. Zkuste to znovu nebo začněte novou konverzaci.";
    public override string SessionExpired => "Relace agenta vypršela. Další zpráva založí novou relaci jen pro čtení se stejným vloženým kontextem.";
    public override string Unavailable => "OpenCode není pro konzultaci dostupný. Zkuste to, až bude dosažitelný.";
    public override string AgentFailed => "Výměnu v konzultaci nešlo dokončit. Zprávy jsou uložené.";
    public override string ReadOnlyViolation =>
        "Pracovní strom se během výměny jen pro čtení změnil, takže se konzultace zastavila a odpověď agenta byla zahozena. Úkol se nezměnil; začněte novou konverzaci.";
    public override string GuardUnavailable =>
        "Guard jen pro čtení nedokázal zkontrolovat checkout na workeru, takže výměna nebyla považována za bezpečnou a konverzace se zastavila. Žádná odpověď nebyla přijata; začněte novou konverzaci, až bude worker dosažitelný.";
    public override string Stopped => "Konverzaci ukončil člověk. Úkol se nezměnil.";
    public override string UnassignedRole => "Nepřiřazeno";
}

/// <summary>The Czech AI role authoring dialog.</summary>
public sealed class CzechRoleAssistantText : RoleAssistantText
{
    public override string Title => "Navrhnout pomocí AI";
    public override string Subtitle => "Jedna relace jen pro čtení · nic se neuloží, dokud nepotvrdíte";
    public override string Brief => "Krátké zadání";
    public override string BriefHint => "Popište roli jednou nebo dvěma větami. Nejvýše {0} znaků.";
    public override string BriefCounter => "{0} / {1}";
    public override string Context => "Kontext projektu a týmu";
    public override string ContextProject => "Projekt: {0} · větev {1} · {2}";
    public override string ContextTeam => "Tým: {0}";
    public override string ContextLanguage => "Jazyk rozhraní: {0}";
    public override string ContextRoles => "Existující role: {0}";
    public override string ContextAgents => "Existující agenti: {0}";
    public override string Generate => "Navrhnout roli";
    public override string Generating => "Navrhuji…";
    public override string Idle => "Napište krátké zadání a nechte navrhnout jednu roli. Asistent nemůže upravovat soubory, spouštět příkazy ani nic ukládat.";
    public override string Preview => "Náhled návrhu";
    public override string DisplayName => "Zobrazovaný název";
    public override string AgentName => "Název agenta v OpenCode";
    public override string Model => "Model (nepovinné)";
    public override string Prompt => "Systémový prompt";
    public override string Permissions => "Oprávnění JSON";
    public override string Apply => "Použít tento návrh";
    public override string Discard => "Zahodit";
    public override string Cancel => "Zrušit";
    public override string Applied => "Návrh je ve formuláři nové role. Zkontrolujte každé pole a pak roli vytvořte.";
    public override string Error => "Asistent role nedokázal připravit návrh.";
    public override string Unavailable => "Asistent role není dostupný.";
    public override string ReadOnlyNotice => "Jen pro čtení a s omezeními. Zadání i kontext jsou redigované a návrh se neuloží, dokud nestisknete Vytvořit roli.";
    public override string BriefRequired => "Zadejte krátké zadání.";
    public override string BriefTooLong => "Zadání je příliš dlouhé. Zkraťte ho a zkuste to znovu.";
    public override string Busy => "Už běží jiný návrh role. Počkejte na jeho dokončení a zkuste to znovu.";
    public override string Disabled => "Asistent role je vypnutý.";
    public override string RoleMissing => "Nakonfigurovaná role asistenta chybí nebo její agent není nainstalovaný. Nic nebylo uloženo.";
    public override string RoleUnsafe => "Nakonfigurovaná role asistenta není jen pro čtení. Nic nebylo uloženo.";
    public override string ModelInvalid => "Nakonfigurovaná role asistenta má neplatný model. Nic nebylo uloženo.";
    public override string Timeout => "Asistent role neodpověděl do časového limitu. Nic nebylo uloženo.";
    public override string Cancelled => "Návrh byl zrušen. Nic nebylo uloženo.";
    public override string ProtocolError => "Asistenta role nešlo oslovit. Nic nebylo uloženo.";
    public override string EmptyOutput => "Asistent role vrátil prázdnou odpověď. Nic nebylo uloženo.";
    public override string OutputTooLarge => "Odpověď asistenta role byla příliš velká. Nic nebylo uloženo.";
    public override string InvalidOutput => "Odpověď asistenta role nebyla platná role. Nic nebylo uloženo.";
    public override string AdminOnly => "Role mohou navrhovat jen administrátoři.";
    public override string ProjectGone => "Projekt neexistuje; nic nebylo uloženo.";
    public override string TryAgain => "Zkusit znovu";
}

public sealed class CzechCommonText : CommonText
{
    public override string Close => "Zavřít";
    public override string Cancel => "Zrušit";
    public override string Save => "Uložit";
    public override string Remove => "Odebrat";
    public override string Edit => "Upravit";
    public override string Back => "Zpět";
    public override string Reload => "Znovu načíst";
    public override string Loading => "Načítání…";
    public override string None => "Žádný";
    public override string Project => "Projekt";
    public override string Status => "Stav";
    public override string Priority => "Priorita";
    public override string Task => "Úkol";
    public override string Agent => "Agent";
    public override string Role => "Role";
    public override string Attempt => "Pokus";
    public override string Started => "Zahájeno";
    public override string Ended => "Ukončeno";
    public override string Duration => "Trvání";
    public override string Cost => "Náklady";
    public override string Tokens => "Tokeny";
    public override string Commit => "Commit";
    public override string Branch => "Větev";
    public override string Worktree => "Worktree";
    public override string Command => "Příkaz";
    public override string ExitCode => "Návratový kód";
    public override string Failure => "Selhání";
    public override string Feedback => "Zpětná vazba";
    public override string Summary => "Shrnutí";
    public override string Timeline => "Časová osa";
    public override string DiffStat => "Statistika diffu";
    public override string Verify => "Ověření";
    public override string Screenshots => "Snímky obrazovky";
    public override string Findings => "Zjištění";
    public override string Open => "Otevřít";
    public override string Settings => "Nastavení";
    public override string Runs => "Běhy";
    public override string Tasks => "Úkoly";
    public override string Budget => "Rozpočet";
    public override string Repository => "Repozitář";
    public override string Model => "Model";
    public override string Desk => "Stůl";
    public override string Colour => "Barva";
    public override string Look => "Vzhled";
    public override string Worker => "Worker";
    public override string Yes => "Ano";
    public override string No => "Ne";
    public override string Missing => "—";
    public override string Unknown => "Neznámé";
    public override string Exit => "kód";
    public override string Run => "Běh";

    public override string Age(TimeSpan? age) => age switch
    {
        null => "nikdy",
        { TotalSeconds: < 1 } => "právě teď",
        { TotalSeconds: < 60 } value => $"před {value.TotalSeconds:0} s",
        { TotalMinutes: < 60 } value => $"před {value.TotalMinutes:0} min",
        { TotalHours: < 24 } value => $"před {value.TotalHours:0} h",
        { } value => $"před {value.TotalDays:0} d"
    };
}

public sealed class CzechNavText : NavText
{
    public override string Primary => "Hlavní";
    public override string Board => "Nástěnka";
    public override string Office => "Kancelář";
    public override string Designs => "Designy";
    public override string Audits => "Audity";
    public override string Runs => "Běhy";
    public override string Knowledge => "Znalosti";
    public override string Metrics => "Metriky";
    public override string Projects => "Projekty";
    public override string Settings => "Nastavení";
    public override string Workers => "Workeři";
    public override string Admin => "Uživatelé";
    public override string Language => "Jazyk";
    public override string English => "EN";
    public override string Czech => "CS";
    public override string Theme => "Motiv";
    public override string ToggleLightMode => "Přepnout světlý režim";
    public override string EnglishName => "English";
    public override string CzechName => "Čeština";
}

public sealed class CzechHeaderText : HeaderText
{
    public override string Tagline => "Provozní patro AI";
    public override string GitHub => "GitHub";
    public override string Brand => "AgentAtrium";
}

public sealed class CzechBoardText : BoardText
{
    public override string PageTitle => "AgentAtrium — Nástěnka";
    public override string Opening => "Otevírám atrium";
    public override string ReadFailed => "Čtení selhalo";
    public override string EmptyAtrium => "Prázdné atrium";
    public override string BoardCouldNotBeRead => "Nástěnku se nepodařilo načíst.";
    public override string NoProject => "Zatím není uložen žádný projekt.";
    public override string ReadOnlyHint => "Nástěnka je jen pro čtení a zobrazuje výhradně uložený stav. Nikdy nenahrazuje data ukázkou.";
    public override string LiveRefreshFailed => "Obnovení selhalo:";
    public override string ShowingLastGood => " · zobrazen poslední dobrý snímek z ";
    public override string Floor => "Patro 01 / Provoz";
    public override string Subtitle => "Živé provozní patro pro autonomní agenty. Nejprve nástěnka, potom kancelář, pod tím skutečné relace OpenCode.";
    public override string Search => "Hledat";
    public override string SearchTitle => "Hledat úkoly ve frontě, v průběhu a selhané · Ctrl/Cmd+K";
    public override string NewTask => "Nový úkol";
    public override string QueuedTab => "Ve frontě";
    public override string ProgressTab => "V průběhu";
    public override string FailedTab => "Selhané";
    public override string DoneTab => "Hotové";
    public override string QueuedHint => "Backlog a připravené · nejprve priorita";
    public override string ProgressHint => "Nejprve revize · potom běžící";
    public override string FailedHint => "Zablokovaná práce · zkusit znovu nebo vyřešit";
    public override string DoneHint => "Nejnovější první · dokončeno v tomto cyklu";
    public override string BoardTasksAria => "Úkoly nástěnky";
    public override string EmptyQueued => "Zatím nic nečeká ve frontě.";
    public override string EmptyProgress => "Nic není v průběhu.";
    public override string EmptyFailed => "Nic se nezaseklo.";
    public override string EmptyDone => "Zatím nic nebylo dokončeno.";
    public override string SelectedTask => "Vybraný úkol";
    public override string PartOfGoal => "Součást cíle · ";
    public override string FeatureTasks => "Kroky cíle · {0}";
    public override string RunEvidence => "Důkazy běhu";
    public override string NoRunSelected => "Není vybrán žádný běh.";
    public override string NoPersistedRun => "Tento úkol zatím nemá uložený běh. Panel zobrazuje pouze řádky z historie běhů.";
    public override string AttemptHash => "Běh #";
    public override string CommitAndBranch => "Commit a větev";
    public override string Stdout => "stdout";
    public override string Stderr => "stderr";
    public override string NoRunEvents => "Nejsou zaznamenány žádné události běhu.";
    public override string LoadingRunEvidence => "Načítám důkazy běhu…";
    public override string CurrentTask => "Aktuální úkol";
    public override string WaitingForWork => "Čeká na práci";
    public override string DeskToday => "Stůl {0} · dnes ${1}";
    public override string SelectHint => "Vyberte kartu úkolu a zobrazí se jeho poslední uložený běh. Celá historie je v";
    public override string SelectAgentOrTask => "Vyberte agenta nebo úkol a prohlédněte si uložený stav.";
    public override string NewRequest => "Nový požadavek";
    public override string SubmitTask => "Odeslat úkol";
    public override string SubmitTaskTitle => "Zařadit úkol přímo";
    public override string SubmitTaskHint => "Napište úkol sami. Projektem je ten, který právě zobrazujete; server zaznamená váš účet jako tvůrce.";
    public override string TaskTitle => "Název";
    public override string TaskDescription => "Popis";
    public override string TaskAcceptanceCriteria => "Kritéria přijetí";
    public override string TaskRole => "Role";
    public override string TaskPriority => "Priorita (1 je nejvyšší)";
    public override string TaskMaxAttempts => "Maximální počet pokusů";
    public override string SubmitTaskAction => "Zařadit úkol";
    public override string TaskSubmitted => "Úkol byl zařazen do tohoto projektu.";
    public override string TaskFormUnavailable => "Tento projekt nemá agenta, který by mohl úkol převzít. Nejprve najmněte agenta.";
    public override string TalkToAria => "Napište Arii";
    public override string IntakeDescription => "Popište funkci jednou zprávou. Aria ji přečte, rozdělí na úkoly pro správné specialisty a kroky ponechá pod jedním cílem.";
    public override string ComposerPlaceholder => "Co máme postavit? Přidejte snímky, soubory nebo kontext…";
    public override string Attach => "+ Přiložit";
    public override string File => "SOUBOR";
    public override string PasteHint => "Vložte obrázky nebo soubory pomocí Ctrl+V";
    public override string AttachmentCounter => "{0}/{1} · max {2} MB";
    public override string TaskBudget => "Rozpočet úkolu (USD)";
    public override string NoPerTaskCap => "Bez limitu na úkol";
    public override string BudgetHint => "Prázdné pole nechá úkol bez limitu; 0 znamená žádné výdaje.";
    public override string GoalPlanningHint => "Cíl dostane vlastní plánovací běh; každý podúkol získá worktree, recenzenta a merge.";
    public override string GoalAcceptanceCriteria => "Plán orchestrátora pokrývá požadavek a vytváří jeden nebo více proveditelných úkolů.";
    public override string SendToAria => "Poslat Arii";
    public override string PreparingRecruitingDesk => "Připravuji náborový stůl…";
    public override string RecruitingDeskCouldNotOpen => "Náborový stůl se nepodařilo otevřít.";
    public override string RosterCouldNotBeRead => "Soupisku se nepodařilo načíst.";
    public override string ActiveAgents => "Aktivní agenti";
    public override string ActiveAgentsHint => "přemýšlí nebo pracuje";
    public override string InFlight => "V běhu";
    public override string InFlightHint => "běží + revize";
    public override string NeedsYou => "Čeká na vás";
    public override string NeedsYouHint => "revize nebo blokováno";
    public override string SpendToday => "Dnešní útrata";
    public override string SpendTodayHint => "součet dnešních nákladů agentů";
    public override string LiveUpdated => "Živě · aktualizováno {0}";
    public override string PausedLastUpdate => "Pozastaveno · poslední aktualizace {0}";
    public override string PausedNoRead => "Pozastaveno · žádné úspěšné čtení";
    public override string NoSnapshot => "Zatím žádný snímek";
    public override string WaitingForFirstRead => "Čekám na první čtení";
    public override string ReReadsPostgres => "Nástěnka znovu čte Postgres v intervalu obnovení.";
    public override string EmptyBoardMessage => "Databáze odpověděla, ale nemá žádný projekt k vykreslení. Nová databáze se naplní při startu; pokud projekt zmizel, přidejte ho a nástěnka ho zachytí při dalším obnovení.";
    public override string RetryingEvery => "Další pokus za {0} s.";
    public override string RefreshDisabled => "Automatické obnovení je vypnuté; zkuste znovu načíst stránku.";
    public override string PartOfGoalAria => "Součást cíle: {0}";
}

public sealed class CzechTaskText : TaskText
{
    public override string Unassigned => "Nepřiřazeno";
    public override string NoRunYet => "Zatím žádný běh";
    public override string Delegated => "Delegováno";
    public override string Working => "Pracuje";
    public override string ActiveSteps => "Pracuje se na {0} z {1} kroků";
    public override string ActiveStepsTitle => "Pracuje · {0} krok";
    public override string ExpandGoal => "Rozbalit cíl";
    public override string CollapseGoal => "Sbalit cíl";
    public override string PriorityAria => "Priorita P{0}";
    public override string ChangePriorityAria => "Priorita P{0} pro {1}. Změnit prioritu.";
    public override string PriorityLevels => "Úrovně priority";
    public override string MoveUp => "↑ Posunout nahoru";
    public override string MoveDown => "↓ Posunout dolů";
    public override string ExpandSteps => "Rozbalit kroky";
    public override string CollapseSteps => "Sbalit kroky";
    public override string MoveUpAria => "Posunout {0} o úroveň výše";
    public override string MoveDownAria => "Posunout {0} o úroveň níže";
    public override string PriorityHint => "P1 běží první. Při stejné prioritě zůstává nejstarší úkol první.";
    public override string Highest => " (nejvyšší)";
    public override string Lowest => " (nejnižší)";
    public override string BlockedForReason => "Úkol je blokován z uloženého důvodu.";
    public override string BlockedBudget => "blokováno · rozpočet vyčerpán";
    public override string BlockedAttempts => "blokováno · maximální počet pokusů";
    public override string BlockedVerify => "blokováno · ověření selhalo";
    public override string BlockedHuman => "blokováno · člověk";
    public override string BlockedPrefix => "blokováno · ";
    public override string VerifyFailed => "ověření selhalo";
    public override string NoVerify => "bez ověření";
    public override string RunEnded => "ukončeno {0}";
    public override string RunStarted => "zahájeno {0}";
    public override string BranchCommit => "větev {0} · commit {1}";
    public override string NeedsAttention => "Vyžaduje pozornost";
    public override string NeedsAttentionHint => "Blokovaný úkol potřebuje rozhodnutí. Otevřete Vyřešit, uvidíte, co se stalo, a vyberete další krok.";
    public override string Resolve => "Vyřešit";
    public override string Retry => "Zkusit znovu";
    public override string RetryWithGuidance => "Zkusit znovu s poznámkou";
    public override string RetryGuidanceLabel => "Volitelná poznámka pro další běh";
    public override string RetryGuidancePlaceholder => "Co má agent udělat jinak? Je to jen rada; kritéria, revize, ověření a rozpočty platí dál.";
    public override string RetryGuidancePending => "Poznámka čeká · použije se při dalším převzetí";
    public override string RetryGuidanceApplied => "Poznámka použitá v dřívějším běhu";
    public override string RetryGuidanceBy => "od {0}";
    public override string RetryGuidancePendingTitle => "Poznámka čeká na další běh";
    public override string RetryGuidancePendingHint => "Lidská poznámka se přidá do promptu dalšího běhu jako rada. Kritéria, revize, ověření a rozpočty platí dál.";
    public override string AgentAttemptsUsed => "pokusy agenta {0} / {1}";
    public override string AgentAttemptLabel => "Pokus agenta {0}/{1}";
    public override string InfraRetriesLabel => "{0} pokusů infrastruktury";
    public override string TotalRunsLabel => "{0} běhů celkem";
    public override string RunNumber => "běh #{0}";
    public override string GoalBadge => "Cíl {0}/{1}";
    public override string GoalDone => "Cíl · hotovo {0}/{1}";
    public override string RunBadge => "běh {0}";
    public override string FromGoal => "Z cíle · {0}";
    public override string DelegatedFallback => "delegováno";
    public override string PersistedStopReason => "Uložený důvod zastavení";
    public override string Infrastructure => "Infrastruktura";
    public override string BlockedMaxAttempts => "Maximální počet pokusů";
    public override string BudgetExhaustedStop => "Rozpočet vyčerpán";
    public override string AutonomySessionEnded => "Autonomní relace skončila";
    public override string MaxAttemptsStop => "Maximální počet pokusů";
    public override string Assigned => "Přiřazeno {0}";
    public override string NotStarted => "Nezahájeno";
    public override string NotStartedHint => "Nezahájeno — zatím žádný běh";
    public override string WorkingFor => "Pracuje {0}";
    public override string StartedAgo => "Zahájeno před {0}";
    public override string Worked => "Odpracováno {0}";
    public override string EndedLabel => "Ukončeno";
    public override string WorkingSince => "Pracuje {0} od {1} (běh #{2})";
    public override string StartingAt => "Zahájeno {0}; běh se spouští — uplynulo {1} (běh #{2})";
    public override string WaitingAt => "Zahájeno {0}; běh čeká na schválení — uplynulo {1} (běh #{2})";
    public override string WorkedFrom => "Odpracováno {0} od {1} do {2} (běh #{3})";
    public override string EndedNoTime => "Běh #{0} skončil, ale čas ukončení nebyl zaznamenán";
    public override string RunNow => "Spustit teď";
    public override string RunNowTitle => "Spustit tento úkol teď";
    public override string RunNowHint => "Supervizor stále přebírá práci přes trvalou frontu. Spustit teď jen posune úkol na první místo a probudí worker; neobchází brief, rozpočet, revizi ani stavový automat.";
    public override string RunNowFreeCapacity => "Použít volnou kapacitu pro {0}";
    public override string RunNowBoost => "Navýšit externistu pro tento úkol";
    public override string RunNowApproveBrief => "Schválit brief a spustit";
    public override string RunNowResolve => "Nejprve vyřešit";
    public override string RunNowRecommended => "Doporučeno: volný agent role {0} je k dispozici.";
    public override string RunNowBusy => "Úkol už běží nebo je v revizi; Spustit teď nespustí duplicitní běh.";
    public override string RunNowTerminal => "Úkol je hotový nebo zrušený a nelze ho znovu spustit.";
    public override string RunNowBlocked => "Úkol je blokovaný; před dalším spuštěním ho vyřešte.";
    public override string RunNowBriefRequired => "Před spuštěním tohoto úkolu schvalte designový brief.";
    public override string RunNowNeedsBoost => "Pro roli {0} není volný agent ani volný slot builderu. Navýšete externistu nebo počkejte na slot.";
    public override string RunNowQueued => "Úkol je na začátku fronty; supervizor ho hned převezme.";
    public override string RunNowBoosted => "Pro tento úkol byl spuštěn dočasný externista.";
    public override string RunNowUnavailable => "Spustit teď není pro tento úkol dostupné.";
    public override string RunNowNoRole => "Úkol nemá roli, takže k němu nelze přiřadit agenta.";
    public override string RunNowWaitingForEarlier => "Úkol čeká na závislost nebo na dřívější úkol ve stejném pracovním rozsahu.";
    public override string RunNowExhausted => "Úkolu došly pokusy agenta; místo spuštění ho vyřešte.";
    public override string RunNowError => "Spustit teď se nepodařilo.";
    public override string Delete => "Smazat";
    public override string DeleteAria => "Trvale smazat úkol {0}";
    public override string DeleteTitle => "Trvale smazat \"{0}\"?";
    public override string DeleteWarning => "Tuto akci nelze vrátit. Trvalým smazáním tohoto úkolu se odstraní historie běhů, události, verdikty a pokusy recenzenta, schválení, poznámky k opakování, záznamy o obnově a nápravě, složky důkazů a vstupů, zaznamenaný worktree a místní větev atrium/<taskId>. Ostatní úkoly, ostatní projekty a repozitář zůstanou zachovány.";
    public override string DeleteNameLabel => "Napište přesný název úkolu pro potvrzení";
    public override string DeleteNameCaseSensitive => "Název úkolu rozlišuje velká a malá písmena. Mezery na začátku a na konci se oříznou.";
    public override string DeleteNameMismatch => "Název úkolu nesouhlasí. Nic se nesmazalo.";
    public override string DeleteConfirm => "Trvale smazat úkol";
    public override string DeleteBusy => "Mažu \"{0}\"…";
    public override string DeleteError => "Úkol se nepodařilo smazat.";
    public override string Deleted => "Úkol \"{0}\" byl trvale smazán.";
    public override string DeleteRequestFailed => "Úkol se nepodařilo smazat: {0}";
}

public sealed class CzechDesignText : DesignText
{
    public override string PanelTitle => "Designový brief";
    public override string PanelHint => "Brief je designová smlouva. Upravovat ho lze jen když je studie v konceptu.";
    public override string BriefLabel => "Brief";
    public override string SaveBrief => "Uložit brief";
    public override string SavingBrief => "Ukládám…";
    public override string ApproveBriefAction => "Schválit brief a generovat";
    public override string ApproveBriefHint => "Schválení přesune designový úkol do Připraveno a Designér může generovat varianty.";
    public override string BriefApprovedNotice => "Brief je schválený; od teď je jen ke čtení.";
    public override string ReadOnlyNotice => "Brief je po schválení jen ke čtení.";
    public override string VisualChange => "Vizuální změna";
    public override string VisualChangeHint => "Otevře designovou studii místo implementačního úkolu. Zůstane v zásobníku, dokud její brief neschválíte.";
    public override string DesignBadge => "Designová revize";
    public override string FromDesignBadge => "Z designu";
    public override string DesignBadgeTitle => "Designová studie: {0}";
    public override string Round => "Kolo {0} z {1}";
    public override string Variants => "{0} varianty";
    public override string StatusDraft => "Koncept";
    public override string StatusBriefApproved => "Brief schválen";
    public override string StatusGenerating => "Generuje se";
    public override string StatusReview => "Designová revize";
    public override string StatusRevisionRequested => "Vyžádána revize";
    public override string StatusApproved => "Schváleno";
    public override string StatusRejected => "Odmítnuto";
    public override string StatusCancelled => "Zrušeno";
    public override string TitleInvalid => "Název studie je povinný a může mít nejvýše 200 znaků.";
    public override string BriefTooLong => "Brief je příliš dlouhý; zkraťte ho na 20000 znaků.";
    public override string BriefRequired => "Před schválením napište brief.";
    public override string BriefLocked => "Brief je po schválení jen ke čtení.";
    public override string StudyDecided => "O této studii už bylo rozhodnuto.";
    public override string ReviewRequiredForRevision => "Revizi lze vyžádat jen když je studie v designové revizi.";
    public override string ReviewRequiredForApproval => "Variantu lze schválit jen když je studie v designové revizi.";
    public override string RoundLimit => "Studie dosáhla maxima tří kol.";
    public override string VariantLimit => "Kolo může mít nejvýše tři varianty.";
    public override string VariantNotFound => "Varianta v aktuálním kole nebyla nalezena.";
    public override string VariantNotRendered => "Vybrat lze jen vykreslenou variantu.";
    public override string RevisionNoteRequired => "Napište poznámku k revizi nebo nechte nevyřešený komentář.";
    public override string VariantNameInvalid => "Název varianty je povinný a může mít nejvýše 200 znaků.";
    public override string VariantRationaleTooLong => "Odůvodnění varianty může mít nejvýše 2000 znaků.";
    public override string NoteTooLong => "Poznámka může mít nejvýše 4000 znaků.";
    public override string DesignerUnavailable => "Projekt nemá agenta Designéra. Před otevřením studie ho najměte.";
    public override string DefaultAcceptanceCriteria => "Vykreslí se tři varianty v nativním stacku projektu a člověk před implementací jednu schválí.";
    public override string NotFound => "Designová studie v tomto projektu už neexistuje.";
    public override string BranchAlreadyApproved => "Schválenou designovou větev nelze odmítnout ani zrušit.";
    public override string Saved => "Brief byl uložen.";
    public override string SaveFailed => "Brief se nepodařilo uložit. Zkuste znovu.";
    public override string Approved => "Brief je schválený; designový úkol je Připraveno.";
    public override string ApproveFailed => "Brief se nepodařilo schválit. Zkuste znovu.";
    public override string Loading => "Načítám designový brief…";
    public override string LoadFailed => "Designový brief se nepodařilo načíst.";
    public override string NoDesignerNote => "Pro tento úkol neexistuje designová studie.";
    public override string CommentRequired => "Před uložením napište komentář.";
    public override string ListPageTitle => "AgentAtrium — Design";
    public override string ListKicker => "Design Studio";
    public override string ListHeading => "Vizuální změny před kódem";
    public override string ListDescription => "Každá vizuální změna začíná jako designová studie. Porovnejte varianty v nativním stacku projektu, komentujte a schvalte směr dřív, než programátor sáhne na produkční UI.";
    public override string ListEmptyTitle => "Zatím žádné designové studie";
    public override string ListEmptyHeading => "Začněte vizuální změnu briefem";
    public override string ListEmptyHint => "Vytvořte úkol a zaškrtněte Vizuální změna, nebo popište vizuální práci Arii. Studie zůstane v zásobníku, dokud její brief neschválíte.";
    public override string NewStudyAction => "Nová vizuální změna";
    public override string OpenStudio => "Otevřít studio";
    public override string ViewDesign => "Zobrazit design";
    public override string StudioPageTitle => "Design Studio";
    public override string StudioKicker => "Designová revize";
    public override string AllDesigns => "Všechny designy";
    public override string BackToBoard => "Zpět na nástěnku";
    public override string StudioLoading => "Načítám Design Studio…";
    public override string StudioNotFound => "Designová studie nebyla nalezena nebo ji nemůžete číst.";
    public override string StudioLoadFailed => "Design Studio se nepodařilo načíst.";
    public override string BriefSection => "Brief";
    public override string VariantsSection => "Varianty";
    public override string VariantsHint => "Porovnejte tři směry v nativním stacku projektu. Náhledy jsou statické snímky a nikdy nespouštějí skripty.";
    public override string NoVariants => "V tomto kole zatím nejsou vykreslené žádné varianty.";
    public override string VariantRound => "Kolo {0}";
    public override string ViewportLabel => "Šířka náhledu";
    public override string ViewportDesktop => "Desktop";
    public override string ViewportTablet => "Tablet";
    public override string ViewportMobile => "Mobil";
    public override string ViewportPhone => "Telefon";
    public override string VariantTabsAria => "Varianty designu";
    public override string VariantIndexLabel => "Varianta {0}";
    public override string ResizerAria => "Šířka náhledu v pixelech";
    public override string ResizerHint => "Tažením za úchyt nebo šipkami změníte šířku. Šipky mění šířku o 10 px; Shift+šipka o 1 px; Home a End skočí na limity.";
    public override string PreviewWidthValue => "{0} px";
    public override string OpenInNewWindow => "Otevřít v novém okně";
    public override string OpenInNewWindowAria => "Otevřít {0} v novém okně";
    public override string EnterFullScreenAria => "Zobrazit {0} na celou obrazovku";
    public override string ExitFullScreen => "Ukončit celou obrazovku";
    public override string StudioPanels => "Panely studia";
    public override string ClosePanels => "Zavřít panely";
    public override string CommentScopeAria => "Rozsah komentářů";
    public override string CommentScopeVariant => "Tato varianta";
    public override string CommentScopeStudy => "Studie";
    public override string SelectedVariantLabel => "Vybráno ke schválení: {0}";
    public override string NoVariantSelected => "Žádná varianta není vybrána ke schválení.";
    public override string PreviewMissingTitle => "Soubor náhledu chybí";
    public override string PreviewMissingBody => "Vykreslený náhled není v úložišti artefaktů. Data varianty zůstávají dostupná.";
    public override string RebuildPreviewAria => "Znovu vykreslit náhled varianty {0}";
    public override string RebuildMemberNotice => "Chybějící náhled může znovu vykreslit jen správce projektu.";
    public override string FullScreen => "Celá obrazovka";
    public override string FullScreenTitle => "Náhled {0} na celou obrazovku";
    public override string ClosePreview => "Zavřít náhled";
    public override string PreviewUnavailable => "Tato varianta ještě nebyla vykreslena.";
    public override string PreviewMissing => "Uložený soubor náhledu chybí. Obnovte ho ze zachovaného zdroje návrhu.";
    public override string RebuildPreview => "Znovu vykreslit náhled";
    public override string RebuildingPreview => "Vykresluji náhled…";
    public override string RebuildPreviewSucceeded => "Náhled byl znovu vykreslen.";
    public override string RebuildPreviewFailed => "Náhled se nepodařilo znovu vykreslit. Zkuste to znovu.";
    public override string PreviewFrameTitle => "Náhled {0}, kolo {1}";
    public override string SelectForApproval => "Vybrat ke schválení";
    public override string SelectedForApproval => "Vybráno ke schválení";
    public override string ApprovedVariant => "Schválená varianta";
    public override string CommentsSection => "Komentáře";
    public override string CommentsHint => "Komentáře se ukládají ke studii a předávají se dalšímu běhu Designéra.";
    public override string CommentsForVariant => "Komentáře k této variantě";
    public override string CommentsForStudy => "Komentáře ke studii";
    public override string NoComments => "Zatím žádné komentáře.";
    public override string CommentPlaceholder => "Přidat komentář…";
    public override string AddComment => "Komentovat";
    public override string AddingComment => "Ukládám…";
    public override string CommentAdded => "Komentář uložen.";
    public override string CommentFailed => "Komentář se nepodařilo uložit. Zkuste znovu.";
    public override string AgentAuthor => "Agent Designér";
    public override string UnknownAuthor => "Účet";
    public override string AuthorLine => "{0} · kolo {1}";
    public override string DecisionSection => "Rozhodnutí";
    public override string DecisionAdminOnly => "Schválit, odmítnout nebo vyžádat revizi může jen správce projektu. Studii můžete číst a komentovat.";
    public override string DecisionNotInReview => "Ovládání rozhodnutí se zobrazí, když studie přejde do designové revize.";
    public override string RevisionNoteLabel => "Poznámka k revizi (povinná)";
    public override string RevisionNotePlaceholder => "Co má další kolo změnit?";
    public override string RequestRevision => "Vyžádat revizi";
    public override string RequestingRevision => "Žádám revizi…";
    public override string RevisionRequested => "Revize vyžádána; designový úkol je Připraveno na další kolo.";
    public override string RevisionHint => "Revize vrátí designový úkol do Připraveno a spustí další kolo.";
    public override string RoundLimitReached => "Dosažen limit kol. Třetí kolo je poslední; studii schvalte nebo odmítněte.";
    public override string ApproveSelected => "Schválit vybranou";
    public override string Approving => "Schvaluji…";
    public override string ApproveHint => "Před schválením vyberte právě jednu variantu.";
    public override string ApproveSucceeded => "Varianta schválena. Designový úkol je Hotovo bez sloučení.";
    public override string ApproveVariantFailed => "Variantu se nepodařilo schválit. Zkuste znovu.";
    public override string ProgrammerUnavailable => "Projekt nemá Programátora, takže schválená varianta nemůže vytvořit implementační úkol.";
    public override string DesignBranchMissing => "Chybí designová větev nebo commit, takže schválení nemůže vytvořit implementační úkol. Nejprve znovu spusťte design.";
    public override string RejectStudy => "Odmítnout studii";
    public override string RejectNoteLabel => "Důvod (nepovinný)";
    public override string RejectNotePlaceholder => "Proč tento směr odmítáte?";
    public override string ConfirmReject => "Odmítnout";
    public override string Rejecting => "Odmítám…";
    public override string RejectSucceeded => "Studie byla odmítnuta; nevznikl žádný implementační úkol.";
    public override string RejectFailed => "Studii se nepodařilo odmítnout. Zkuste znovu.";
    public override string CancelReject => "Zrušit";
    public override string OwnerLabel => "Vlastník";
    public override string UpdatedLabel => "Aktualizováno";
    public override string VariantCountLabel => "{0}/{1} variant";
    public override string ApprovedNotice => "Varianta byla schválena. Implementace začíná ze schválené designové větve.";
    public override string RejectedNotice => "Tato studie byla odmítnuta; nevznikl žádný implementační úkol.";
    public override string CancelledNotice => "Tato studie byla zrušena.";
    public override string DraftNotice => "Brief je koncept. Schvalte ho, aby mohl Designér generovat varianty.";
    public override string GeneratingNotice => "Designér vykresluje varianty. Studio se obnoví, až budou hotové.";
    public override string RevisionRequestedNotice => "Byla vyžádána revize. Další kolo je ve frontě.";
    public override string RoundOf => "Kolo {0} z {1}";
    public override string NextActionLabel => "Další krok";
    public override string LivePreviewSection => "Živý náhled";
    public override string LivePreviewHint => "Statický snímek je výchozí a záložní. Živý náhled spustí finální variantu v izolované instanci s databází jen pro náhled; platnost vyprší automaticky.";
    public override string LivePreviewAction => "Živý náhled";
    public override string LivePreviewStarting => "Spouštím…";
    public override string LivePreviewStop => "Zastavit živý náhled";
    public override string LivePreviewStopping => "Zastavuji…";
    public override string LivePreviewOpen => "Otevřít živý náhled";
    public override string LivePreviewReady => "Živý náhled je připraven";
    public override string LivePreviewExpires => "Vyprší {0}";
    public override string LivePreviewExpired => "Platnost vypršela; záložní je statický snímek.";
    public override string LivePreviewSelectFirst => "Před spuštěním živého náhledu vyberte finální variantu.";
    public override string LivePreviewUnavailable => "Živý náhled není v tomto nasazení dostupný. Zdroj pravdy zůstává statický snímek.";
    public override string LivePreviewStaticFallback => "Statický snímek";
    public override string LivePreviewStopped => "Živý náhled zastaven; statický snímek zůstává dostupný.";
    public override string LivePreviewStartFailed => "Živý náhled se nepodařilo spustit. Statický snímek zůstává dostupný.";
    public override string LivePreviewStopFailed => "Živý náhled se nepodařilo zastavit. Úklid to zkusí znovu; statický snímek zůstává dostupný.";
    public override string LivePreviewMemberNotice => "Živý náhled může spustit nebo zastavit jen správce projektu.";
    public override string LivePreviewStatusLabel(DesignPreviewStatus status) => status switch
    {
        DesignPreviewStatus.Starting => "Spouští se",
        DesignPreviewStatus.Ready => "Připraveno",
        DesignPreviewStatus.Failed => "Selhalo",
        DesignPreviewStatus.StopFailed => "Zastavení selhalo",
        DesignPreviewStatus.Stopped => "Zastaveno",
        _ => status.ToString()
    };
    public override string LivePreviewExpiredStatus => "Zastaveno úklidem";
    public override string KnowledgeProposalNotice => "Schválený směr a důvody odmítnutí byly zachyceny jako návrh znalosti. Než se stanou znalostí projektu, musí je schválit člověk.";
    public override string KnowledgeProposalActive => "Schválený směr a důvody odmítnutí jsou aktivní znalostí projektu.";
    public override string MetricsCycle => "Průměrný cyklus";
    public override string MetricsRounds => "Průměrná kola";
    public override string MetricsCost => "Náklady na design";
    public override string MetricsApproved => "Schváleno";
    public override string MetricsActivePreviews => "Živé náhledy";
    public override string MetricsHint => "Odvozeno z uložených studií, designových běhů a relací.";

    public override string NextAction(DesignStudyStatus status, bool roundLimitReached) => status switch
    {
        DesignStudyStatus.Draft => "Upravte a schvalte brief",
        DesignStudyStatus.BriefApproved => "Čeká na Designéra",
        DesignStudyStatus.Generating => "Vykreslují se varianty",
        DesignStudyStatus.Review when roundLimitReached => "Schvalte nebo odmítněte studii",
        DesignStudyStatus.Review => "Projděte varianty",
        DesignStudyStatus.RevisionRequested => "Čeká na další kolo",
        DesignStudyStatus.Approved => "Implementace může začít",
        DesignStudyStatus.Rejected => "Uzavřeno bez implementace",
        DesignStudyStatus.Cancelled => "Zrušeno",
        _ => status.ToString()
    };

    public override string VariantStatusLabel(DesignVariantStatus status) => status switch
    {
        DesignVariantStatus.Pending => "Čeká",
        DesignVariantStatus.Rendered => "Vykresleno",
        DesignVariantStatus.Invalid => "Neplatné",
        DesignVariantStatus.Selected => "Vybráno",
        DesignVariantStatus.Rejected => "Odmítnuto",
        _ => status.ToString()
    };

    public override string StatusLabel(DesignStudyStatus status) => base.StatusLabel(status);
}

public sealed class CzechPriorityText : PriorityText
{
    public override string Title => "Priorita";
    public override string P1 => "P1";
    public override string P2 => "P2";
    public override string P3 => "P3";
    public override string P4 => "P4";
    public override string P5 => "P5";
    public override string ReadOnly => "Jen pro čtení";
    public override string Levels => "Úrovně";
    public override string Move => "Posunout";
    public override string PickerTitle => "Priorita · {0}";
    public override string SetPriority => "Nastavit prioritu P{0}{1}";
}

public sealed class CzechSearchText : SearchText
{
    public override string FindWork => "Najít práci";
    public override string Title => "Hledat úkoly ve frontě, v průběhu a selhané";
    public override string Description => "Název, popis, kritéria přijetí, role, agent nebo nadřazený cíl. Hotová a zrušená práce se nezobrazuje.";
    public override string Placeholder => "Hledat úkoly ve frontě, v průběhu a selhané…";
    public override string SuggestionsAria => "Návrhy úkolů ve frontě, v průběhu a selhaných";
    public override string Results => "Výsledky";
    public override string Enter => "Enter";
    public override string Esc => "Esc";
    public override string TitlePrefix => "Začátek názvu";
    public override string MatchedField => "Nalezené pole";
    public override string NoResults => "Žádný úkol ve frontě, v průběhu ani selhaný neodpovídá.";
    public override string Hint => "↑/↓ pohyb · Enter výběr · Esc zavřít";
    public override string ResultCount(int count) => count == 1 ? "1 výsledek" : $"{count} výsledků";
    public override string EmptyHint => "Začněte psát a hledejte úkoly ve frontě, v průběhu a selhané. Zkuste název úkolu, jméno agenta nebo slovo z kritérií přijetí.";
    public override string NoResultsQuery => "Žádný úkol ve frontě, v průběhu ani selhaný neodpovídá \"{0}\". Hotové a zrušené úkoly se nikdy neprohledávají.";
    public override string Navigate => "pohyb";
    public override string Select => "výběr";
    public override string CloseHint => "zavřít";
    public override string MatchedFieldTitle => "Název";
}

public sealed class CzechIntakeText : IntakeText
{
    public override string RemoveAttachmentAria => "Odebrat {0}";
    public override string MaxAttachments => "Povoleno je nejvýše {0} příloh.";
    public override string FileTooLarge => "{0} je větší než limit {1} MB.";
    public override string TotalTooLarge => "Přílohy překračují celkový limit {0} MB.";
    public override string FileReadFailed => "Vybraný soubor se nepodařilo přečíst.";
    public override string PasteReadFailed => "Vložený soubor se nepodařilo přečíst.";
    public override string NoProject => "Nástěnka nemá uložený projekt.";
    public override string NegativeBudget => "Rozpočet úkolu musí být nula nebo více; prázdné pole znamená bez limitu.";
    public override string Sent => "Odesláno Arii · orchestrátor plánuje úkoly.";
    public override string SaveFailed => "Požadavek se nepodařilo uložit do databáze.";
}

public sealed class CzechHireText : HireText
{
    public override string RecruitingDesk => "Náborový stůl";
    public override string Title => "Přijmout agenta";
    public override string ChooseRole => "1 · Vyberte roli";
    public override string CapacityGrows => "kapacita roste o jedna";
    public override string PickLook => "2 · Vyberte vzhled";
    public override string Name => "3 · Jméno";
    public override string NamePlaceholder => "např. Wren";
    public override string Model => "4 · Model";
    public override string ModelHint => "Prázdné pole použije model role.";
    public override string Preview => "Náhled";
    public override string RoleCapacity => "Kapacita role";
    public override string Persists => "Uloží se okamžitě · probudí supervizora";
    public override string NewHire => "Nový přírůstek";
    public override string ChooseRolePlaceholder => "Vyberte roli";
    public override string RoleModel => "model role";
    public override string NameUnique => "Jména v soupisce musí být jedinečná.";
    public override string NameTaken => "Toto jméno už v soupisce je.";
    public override string NameAvailable => "K dispozici.";
    public override string Hire => "Přijmout";
    public override string Preparing => "Připravuji náborový stůl…";
    public override string CouldNotOpen => "Náborový stůl se nepodařilo otevřít.";
    public override string CouldNotRead => "Soupisku se nepodařilo načíst. Zavřete a zkuste znovu.";
    public override string NotSaved => "Přijetí se neuložilo.";
    public override string SaveFailed => "Přijetí se nepodařilo uložit. Zkuste znovu.";
    public override string Joined => "{0} nastoupil jako {1}. Kapacita této role vzrostla o jedna.";
    public override string EveryHire => "Každé přijetí přidá stůl do {0} a jeden paralelní běh pro zvolenou roli.";
    public override string AgentCount => "{0} agentů · {1}";
    public override string AgentRange => "{0} až {1}";
    public override string HireNamed => "Přijmout {0}";
    public override string RoleModelSuffix => "{0} (role)";
}

public sealed class CzechLoopText : LoopText
{
    public override string ReadingLoop => "Načítám smyčku supervizora…";
    public override string Queue => "Fronta";
    public override string ActiveTask => "Aktivní úkol";
    public override string LeaseRecovery => "Obnova lease";
    public override string RosterCapacity => "Kapacita soupisky";
    public override string RosterTooltip => "Aktivní běhy v projektu / agenti v soupisce projektu";
    public override string NoAgents => "V soupisce nejsou žádní agenti. Přijměte agenta a otevře se role.";
    public override string OneRunPerAgent => "Jeden běh na agenta. Přijměte agenta a zvyšte kapacitu role.";
    public override string StopReason => "Důvod zastavení";
    public override string Budget => "Rozpočet";
    public override string Today => "Dnes (UTC)";
    public override string NoDailyLimit => "Bez denního limitu";
    public override string ReviewGate => "Schvalovací brána";
    public override string StartLoop => "Spustit smyčku";
    public override string Pause => "Pozastavit";
    public override string Stop => "Zastavit";
    public override string Resume => "Pokračovat";
    public override string SupervisorAlive => "Supervizor {0} je aktivní";
    public override string SupervisorNotRunning => "Worker supervizora neběží";
    public override string NotRunYet => "zatím neproběhlo";
    public override string Recovered => "obnoveno {0} · selhalo {1}";
    public override string FailedAt => "selhalo {0}";
    public override string RecoveredAt => "obnoveno {0} · {1}";
    public override string QueueEmpty => "Fronta je prázdná";
    public override string BudgetExhausted => "Rozpočet vyčerpán";
    public override string DeadlineReached => "Dosažen termín";
    public override string RepeatedFailures => "Opakovaná selhání";
    public override string PausedByHuman => "Pozastaveno člověkem";
    public override string StoppedByHuman => "Zastaveno člověkem";
    public override string PausedForDeploy => "Pozastaveno kvůli nasazení";
    public override string PausedBySchedule => "Pozastaveno pracovní dobou";
    public override string NoProgress => "Bez pokroku";
    public override string HumansOnly => "Lidské schválení";
    public override string FullAutonomy => "Plná autonomie";
    public override string HumanModeHint => "Recenzentem schválené běhy čekají na vás. Zamítnutí a chyby recenzenta se opakují automaticky.";
    public override string AutonomyModeHint => "Recenzentem schválené běhy se sloučí automaticky. Zamítnutí a chyby recenzenta se opakují automaticky.";
    public override string SwitchToHuman => "Přepnout na lidské schválení";
    public override string EnableAutonomy => "Zapnout plnou autonomii";
    public override string ActiveRuns => "{0} / {1} aktivní";
    public override string ReviewModeNotChanged => "Režim revize se nezměnil.";
    public override string ReviewModeFailed => "Přepnutí režimu revize selhalo. Načtěte stránku znovu.";
    public override string ReviewModeChangedWhileApplying => "Režim revize se změnil během přepnutí; nyní je {0}. Načtěte znovu a zkuste to.";
    public override string ActionNotApplied => "Akce {0} se neprovedla.";
    public override string ActionFailed => "Akce {0} selhala. Načtěte stránku znovu.";
    public override string CouldNotRead => "Smyčku supervizora se nepodařilo načíst.";
    public override string CouldNotReadDb => "Smyčku supervizora se nepodařilo načíst z databáze.";
    public override string SupervisorLoop => "Smyčka supervizora";
    public override string LoopControls => "Ovládání smyčky";
    public override string LoopControlsHint => "Start, pozastavení, zastavení, schvalovací brána a kapacita soupisky. Zavřete klávesou Escape.";
    public override string CloseLoopControls => "Zavřít ovládání smyčky";
    public override string WorkerAlive => "Worker supervizora je aktivní";
    public override string LastTick => "Poslední tik supervizora";
    public override string WorkerStatus => "Stav workera";
    public override string QueueEmptyLabel => "Fronta je prázdná";
    public override string None => "Žádný";
    public override string DeadlineSuffix => " · termín {0}";
    public override string ActiveTaskWithMore => "{0} (+{1})";
    public override string NoProject => "Ovládání smyčky potřebuje uložený projekt. Není vybrán žádný projekt.";
    public override string Tick => "tik {0}";
    public override string ReadyCount => "{0} připravených";
    public override string LastAttemptFailed => "Poslední pokus selhal: {0}";
    public override string BusyCount => "{0}/{1} zaneprázdněno";
    public override string ProjectLabel => "Projekt";
    public override string UpdatedBy => "aktualizováno {0}, autor {1}";
    public override string NoLoopRow => "Záznam smyčky zatím není uložen; vytvoří ho supervizor nebo lidská akce.";
    public override string WaitingForWork => "Čekám na práci · smyčka se automaticky znovu spustí, jakmile bude úkol připraven.";
    public override string ChangedWhileApplying => "Smyčka se změnila během akce {0}; nyní je {1}. Načtěte znovu a zkuste to.";
    public override string CannotApplyWhile => "Akci {0} nelze provést, dokud je smyčka {1}.";
    public override string PlatformHealth => "Stav platformy";
    public override string ClaimsBlocked => "Přidělování práce zablokováno · probíhá nasazení";
    public override string NeedsAttention => "Vyžaduje pozornost";
    public override string NoAssignedWorker => "K tomuto projektu není přiřazen žádný worker.";
    public override string WorkerBuildTitle => "Build commit nahlášený workerem";
    public override string WorkerBuildLabel => "build";
    public override string OpenCodeUnavailable => "OpenCode není dostupný";
    public override string UnexpectedError => "Neočekávaná chyba";
    public override string AttemptBudgetExhausted => "Vyčerpán rozpočet pokusů";
    public override string ReviewMergeFailed => "Sloučení revize selhalo";
    public override string ReviewCheckoutNotReady => "Checkout revize není připraven";
    public override string ReviewerConfigFailed => "Konfigurace recenze zablokována";

    public override string PlatformState(string state) => state switch
    {
        "Running" => "Běží",
        "Paused" => "Pozastaveno",
        "AwaitingWork" => "Čeká na práci",
        "NeedsAttention" => NeedsAttention,
        "StoppedByHuman" => StoppedByHuman,
        "RestartQueueEmpty" or "RestartInfrastructure" => "Připraveno k obnovení",
        "HeldByDrain" => "Pozdrženo probíhajícím nasazením",
        _ => state
    };

    public override string WorkerHealth(string health) => health switch
    {
        "Online" => "Online",
        "Stale" => "Zpožděný",
        "Offline" => "Offline",
        "NeverSeen" => "Nikdy neviděn",
        "Revoked" => "Odvolán",
        _ => health
    };

    public override string PlatformReason(string? reason) => reason switch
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

    public override string ActionName(string action) => action switch
    {
        "start" => "spuštění",
        "pause" => "pozastavení",
        "resume" => "pokračování",
        "stop" => "zastavení",
        _ => action
    };
}

public sealed class CzechWorkingHoursText : WorkingHoursText
{
    public override string Heading => "Pracovní doba";
    public override string Subtitle => "Spouštět supervizora tohoto projektu jen v nastavených místních časových oknech.";
    public override string Enabled => "Zapnout pracovní dobu";
    public override string EnabledHint => "V okně supervizor spustí zastavenou smyčku, pokud čeká práce. Mimo všechna okna pozastaví běžící smyčku; již spuštěné běhy a recenze se dokončí.";
    public override string TimeZone => "Časové pásmo";
    public override string Windows => "Okna";
    public override string AddWindow => "Přidat okno";
    public override string RemoveWindow => "Odebrat";
    public override string Start => "Začátek";
    public override string End => "Konec";
    public override string Monday => "Po";
    public override string Tuesday => "Út";
    public override string Wednesday => "St";
    public override string Thursday => "Čt";
    public override string Friday => "Pá";
    public override string Saturday => "So";
    public override string Sunday => "Ne";
    public override string FinishInProgress => "Dokončit rozdělanou práci";
    public override string FinishInProgressHint => "Běhy a recenze, které už běží, se na konci okna dokončí. Tvrdé zastavení ani zrušení zatím není k dispozici.";
    public override string SafetyNote => "Pracovní doba nikdy nepřekoná lidské pozastavení ani zastavení, nasazovací drain, rozpočet, opakované selhání ani zastavení kvůli absenci pokroku. Zastavenou smyčku spustí jen tehdy, když existuje přidělitelná práce.";
    public override string NextStart => "Další začátek";
    public override string NextStop => "Další konec";
    public override string NotScheduled => "není naplánováno";
    public override string ManualOverride => "Ruční výjimka do {0}: pracovní doba smyčku do vypršení nepozastaví.";
    public override string PausedBySchedule => "Smyčka je pozastavena mimo pracovní dobu. Rozdělané běhy se dokončí a pracovní doba ji spustí v dalším okně.";
    public override string NoRow => "Záznam pracovní doby zatím není uložen. Uložením se vytvoří.";
    public override string LastSaved => "Naposledy uloženo {0}, autor {1}.";
    public override string Saved => "Pracovní doba uložena.";
    public override string ValidationMsg(SupervisorScheduleError error) => error switch
    {
        SupervisorScheduleError.NoWindows => "Když je pracovní doba zapnutá, přidejte alespoň jedno okno.",
        SupervisorScheduleError.TooManyWindows => $"Nejvýše {SupervisorScheduleLimits.MaxWindows} oken.",
        SupervisorScheduleError.InvalidDayMask => "Každé okno potřebuje alespoň jeden platný den.",
        SupervisorScheduleError.InvalidStartTime => "Začátek zapište ve tvaru HH:mm.",
        SupervisorScheduleError.InvalidEndTime => "Konec zapište ve tvaru HH:mm.",
        SupervisorScheduleError.StartNotBeforeEnd => "Okno musí končit po začátku; okna přes půlnoc nejsou podporována.",
        SupervisorScheduleError.InvalidTimeZone => "Vyberte platné IANA časové pásmo.",
        SupervisorScheduleError.HardStopNotSupported => "Tvrdé zastavení ani zrušení zatím není k dispozici; rozdělané běhy se vždy dokončí.",
        _ => "Pracovní doba nebyla uložena."
    };
}

public sealed class CzechProjectPanelText : ProjectPanelText
{
    public override string Project => "Projekt";
    public override string Agents => "Agenti";
    public override string Tasks => "Úkoly";
    public override string RailMeta => "{0} agentů · {1} úkolů";
    public override string Team => "Tým";
    public override string HireAgent => "Přijmout agenta";
    public override string StatusRings => "Stavové prstence";
    public override string RingLegend => "Prstenec · štítek · symbol";
    public override string Selected => "Vybráno";
    public override string SelectionDescription => "Limetkový stůl + prstenec postavy a značka";
    public override string Supervisor => "Supervizor";
    public override string OpenCode => "OpenCode";
    public override string RepositorySync => "Synchronizace repozitáře";
    public override string PullRequest => "Otevřít pull request";
    public override string NeedsApproval => "Čeká na schválení";
    public override string Reasoning => "Uvažuje";
    public override string StreamLive => "stream živě";
    public override string StreamOffline => "stream offline";
    public override string WorkerConnected => "OpenCode workera '{0}' je připojen; žádná relace není aktivní.";
    public override string WorkerStreamOffline => "OpenCode workera '{0}' je dostupný, ale jeho živý stream je offline. Aktuálně není známa žádná živá relace.";
    public override string WorkerOffline => "OpenCode workera '{0}' je offline. Aktuálně není známa žádná živá relace.";
    public override string StreamConnected => "Stream je připojen; žádná relace není aktivní.";
    public override string StreamOfflineHint => "Stream je offline. Aktuálně není známa žádná živá relace.";
    public override string OpenCodeOffline => "OpenCode je offline. Nástěnka zobrazí poslední známý stav pouze tehdy, pokud existuje.";
    public override string WorkerNoAnswer => "Worker zatím neodpověděl na nové živé čtení";
    public override string ActiveWorker => "OpenCode aktivního běhu se čte z tohoto workera";
    public override string NoRun => "Zatím žádný běh";
    public override string RingHint => "Štítek nese stav; prstenec je rychlá pomůcka. Limetkový prstenec znamená výběr.";
    public override string Connected => "Připojeno";
    public override string WorkerPrefix => "worker {0}";
    public override string LastSeen => "naposledy viděn {0} · obnovuji";
    public override string ActiveSessions => "{0} aktivních relací";
    public override string DirectoryUnknown => "adresář neznámý";
    public override string NoTool => "Neběží žádný nástroj";
    public override string WorkerNotConfigured => "OpenCode workera '{0}' není nastaven pro živé čtení.";
    public override string WorkerConnectedSessions => "OpenCode workera '{0}' je připojen s {1} aktivními relacemi.";
    public override string WorkersConnected => "OpenCode workerů {0} je připojeno.";
    public override string WorkerProbeNoAnswer => "Worker '{0}' neodpověděl na živou kontrolu.";
    public override string OpenCodeNotQueried => "OpenCode zatím nebyl dotázán.";
    public override string WorkerUnreachable => "OpenCode workera '{0}' není dostupný: {1}";
    public override string WorkerProbeLate => "OpenCode workera '{0}' neodpověděl na živou kontrolu do {1} s.";
    public override string LiveDelayed => "Živý náhled se zpozdil";
    public override string StreamDelayed => "sonda zpožděna";
    public override string WorkerLiveDelayed => "Worker '{0}' je online, ale jeho živý OpenCode náhled se zpozdil. Zobrazují se poslední známé sessiony.";
    public override string WorkerEmptyState => "Worker vrátil prázdný živý stav.";
    public override string WorkerProbeFailed => "Worker '{0}' nevrátil živý stav OpenCode: {1}";
    public override string RunningTool => "{0} · {1}";
    public override string Running => "běží";
    public override string LastEvent => "poslední událost {0}";
    public override string Teams => "Týmy";
    public override string TeamEmpty => "V tomto snímku nejsou žádné týmy.";
    public override string TeamNoAgents => "V tomto týmu nejsou žádní agenti.";
    public override string TeamToggle => "Zobrazit nebo skrýt tým {0}";
    public override string TeamArchived => "Archivovaný tým";
    public override string PublishNow => "Publikovat teď";
    public override string PublishPolicyLabel => "Politika publikování";
    public override string PublishPending => "{0} nepublikováno · {1}";
    public override string PublishOldestAge => "nejstarší {0} min";
    public override string PublishOldestUnknown => "stáří nejstaršího neznámé";
    public override string PublishNextTrigger => "Další: {0}";
    public override string PublishWaiting => "Čeká: {0}";
    public override string PublishOpenPullRequest => "Otevřít auto-sync pull request";
    public override string PublishPublished => "Publikováno v otevřeném PR {0}";
    public override string SupervisorOpen => "Supervizor / OpenCode";
    public override string SupervisorOpenHint => "Živý stav smyčky supervizora a relací OpenCode pro tento projekt.";
    public override string CloseProjectPanel => "Zavřít panel projektu";
    public override string ProjectPanelToggle => "Projekt";
}

public sealed class CzechAutonomyText : AutonomyText
{
    public override string Autonomy => "Autonomie";
    public override string AutonomousDevelopment => "Autonomní vývoj";
    public override string ReadingState => "Načítám režim projektu a stav relace…";
    public override string Blocked => "Autonomie je blokována";
    public override string SessionRunning => "Relace už běží";
    public override string CheckBeforeStart => "Před spuštěním zkontrolujte:";
    public override string StartWallClock => "Začátek (místní čas)";
    public override string EndWallClock => "Konec (místní čas)";
    public override string Cadence => "Kadence";
    public override string OneOff => "Jednorázově";
    public override string Every30 => "Každých 30 minut";
    public override string Every60 => "Každých 60 minut";
    public override string Daily => "Denně";
    public override string Weekly => "Týdně";
    public override string Timezone => "Časové pásmo (IANA)";
    public override string BudgetCap => "Strop rozpočtu (USD)";
    public override string Budget => "Rozpočet";
    public override string MaxProposals => "Maximální počet návrhů";
    public override string Objective => "Cíl (volitelný)";
    public override string ObjectivePlaceholder => "Navrhněte jedno malé, nezávisle ověřitelné vylepšení…";
    public override string StartAutonomy => "Spustit autonomii";
    public override string CurrentProject => "Aktuální projekt";
    public override string ModeReadFromDb => "Režim projektu se čte z PostgreSQL.";
    public override string AutonomousBlocked => "Režim autonomní revize blokuje autonomii. Přepněte režim revize na lidské schválení v Nastavení; tento dialog ho nikdy nemění potichu.";
    public override string HumanModeReady => "Režim lidského schválení. Relace se uloží a spustí přes API autonomie.";
    public override string CannotStart => "Tento projekt teď nemůže spustit relaci autonomie.";
    public override string StartFailed => "Spuštění autonomie pro projekt {0} selhalo.";
    public override string StartFailedHint => "Relace autonomie se nespustila. Načtěte stránku znovu.";
    public override string ReadFailed => "Čtení stavu autonomie pro projekt {0} selhalo.";
    public override string ReadFailedHint => "Režim projektu a stav relace se nepodařilo načíst. Načtěte stránku znovu.";
    public override string Remaining => "Zbývá";
    public override string Proposals => "Návrhy";
    public override string CurrentTask => "Aktuální úkol";
    public override string Stop => "Zastavit";
    public override string Report => "Zpráva";
    public override string StopFailed => "Relace autonomie se nezastavila.";
    public override string StopFailedHint => "Relace autonomie se nezastavila. Načtěte stránku znovu.";
    public override string CouldNotRead => "Stav autonomie pro projekt {0} se nepodařilo načíst.";
    public override string DatabaseNoAnswer => "Databáze neodpověděla.";
    public override string Scheduled => "Naplánováno";
    public override string Ending => "Končí";
    public override string ReportReady => "Zpráva je připravena";
    public override string Stopped => "Zastaveno";
    public override string Refused => "Odmítnuto";
    public override string Active => "Aktivní";
    public override string PageTitle => "AgentAtrium — Zpráva autonomie";
    public override string ReportTitle => "Zpráva autonomie";
    public override string SessionReview => "Revize relace";
    public override string BackToBoard => "Zpět na nástěnku";
    public override string ReadingSession => "Načítám uloženou relaci autonomie…";
    public override string NotFound => "Nenalezeno";
    public override string SessionNotFound => "Žádná relace autonomie s tímto id.";
    public override string Session => "Relace autonomie";
    public override string BudgetUse => "Čerpání rozpočtu";
    public override string Tasks => "Úkoly";
    public override string NoTask => "S touto relací nebyl spojen žádný úkol.";
    public override string NoProposal => "V této relaci nebyl podán žádný návrh.";
    public override string WrittenReports => "Psané zprávy";
    public override string NoWrittenReport => "Nebyla uložena žádná psaná zpráva. Souhrn výše je uložený záznam relace.";
    public override string StillActive => "Stále aktivní";
    public override string EndTimeReached => "Dosažen čas konce";
    public override string StoppedByHuman => "Zastaveno člověkem";
    public override string BudgetExhausted => "Rozpočet vyčerpán";
    public override string RepeatedFailures => "Opakovaná selhání";
    public override string SupervisorPaused => "Supervizor pozastaven";
    public override string SupervisorStopped => "Supervizor zastaven";
    public override string RefusedAutonomous => "Odmítnuto: autonomní režim revize";
    public override string RefusedNoOrchestrator => "Odmítnuto: chybí orchestrátor";
    public override string RefusedMultiTask => "Odmítnuto: návrh s více úkoly";
    public override string ProposalFailed => "Vytvoření návrhu selhalo";
    public override string IdNotFound => "Id neodpovídá uložené relaci autonomie.";
    public override string ReadingFailed => "Čtení relace autonomie {0} selhalo.";
    public override string StateReadFailed => "Stav autonomie se nepodařilo načíst: {0}";
    public override string Window => "Okno {0}";
    public override string NoLinkedTask => "Zatím žádný propojený úkol";
    public override string SupervisorPausedHint => "Supervizor je pozastaven · relace nemůže navrhovat, dokud se smyčka neobnoví.";
    public override string OpenWindow => "otevřeno";
    public override string ScheduleHint => "Naplánujte jednu relaci nebo opakující se kadence. Každý návrh stále čeká na lidské rozhodnutí v režimu lidského schválení.";
    public override string NoProject => "Zatím není uložen žádný projekt. Autonomie potřebuje projekt, který relaci vlastní.";
    public override string ProjectLabel => "Projekt";
}

public sealed class CzechOfficeText : OfficeText
{
    public override string PageTitle => "AgentAtrium — Kancelář";
    public override string RosterAria => "Soupiska stolů kanceláře";
    public override string SelectApprovalDesk => "Vybrat schvalovací stůl";
    public override string OpenBoardReview => "Otevřít revizi na nástěnce";
    public override string HireAgent => "+ Přijmout agenta";
    public override string TemporaryBoost => "+ Dočasné posílení";
    public override string Fit => "Přizpůsobit";
    public override string AgentLookAria => "Vzhled {0}";
    public override string ZoomOut => "Oddálit";
    public override string ZoomIn => "Přiblížit";
    public override string WheelHint => "Kolečko přibližuje · tažením posouváte";
    public override string BackToOffice => "← Zpět do kanceláře";
    public override string DeskCloseUp => "Detail stolu";
    public override string DeskMonitor => "AgentAtrium · monitor stolu";
    public override string OpenCodeOffline => "OpenCode je offline";
    public override string OpenCodeOfflineHint => "Když je OpenCode offline, přepis se nečte. Stůl se obnoví, jakmile další snímek nástěnky ohlásí online stav.";
    public override string ReadingSession => "Načítám uloženou relaci";
    public override string TranscriptError => "Chyba přepisu";
    public override string NoActiveRun => "Žádný aktivní běh";
    public override string NoSession => "Žádná relace";
    public override string NoMessages => "Zatím žádné zprávy";
    public override string NoMessagesHint => "Uložená relace OpenCode existuje, ale zatím nevytvořila čitelnou zprávu.";
    public override string Thinking => "Přemýšlí";
    public override string GeneratedImageAlt => "Vygenerovaný obrázek z relace OpenCode";
    public override string GeneratedImageOnDisk => "Vygenerovaný obrázek na disku";
    public override string GeneratedImagePathOnly => "Část nesla cestu v souborovém systému, ne adresu pro prohlížeč.";
    public override string GeneratedImageUnavailable => "Vygenerovaný obrázek není dostupný";
    public override string WaitingForDeskRead => "Čekám na načtení stolu";
    public override string ActiveRun => "Aktivní běh";
    public override string Run => "Běh";
    public override string Attempt => "Pokus";
    public override string Session => "Relace";
    public override string Started => "Zahájeno";
    public override string Ended => "Ukončeno";
    public override string Project => "Projekt";
    public override string ReadPolicy => "Pravidlo čtení";
    public override string CanvasOffline => "Plátno je offline";
    public override string Snapshot => "Snímek";
    public override string PausedLastGood => "Poslední obnovení nástěnky selhalo; toto je poslední dobrý snímek a stav čtení je pozastaven.";
    public override string CircuitGone => "Obvod prohlížeče zmizel; plátno není živé.";
    public override string ReReads => "Nástěnka znovu čte dashboard v intervalu obnovení.";
    public override string NoSnapshotYet => "Nástěnka zatím nemá úspěšný snímek.";
    public override string EmptyFloor => "Prázdné patro";
    public override string CouldNotRead => "Kancelář se nepodařilo načíst.";
    public override string ShowPersistedOnly => "Kancelář zobrazuje pouze uložený stav.";
    public override string RefreshFailed => "Obnovení kanceláře selhalo:";
    public override string CouldNotReadPreview => "Snímek náhledu kanceláře se nepodařilo načíst.";
    public override string PreviewReReads => "Náhled znovu čte Postgres v intervalu obnovení.";
    public override string PreviewEmpty => "Databáze odpověděla, ale nemá žádný projekt k vykreslení.";
    public override string OfflineLong => "OpenCode je offline. Stůl zobrazuje poslední známý uložený běh, ale žádná relace se nečte a obnovování je zastaveno.";
    public override string PausedLong => "Poslední obnovení nástěnky selhalo. Agent a projekt pocházejí z posledního dobrého snímku; přepis může být zastaralý.";
    public override string OpenCodeUnavailable => "OpenCode není dostupný";
    public override string OpenCodeError => "Chyba OpenCode";
    public override string GeneratedImageUnavailableDetail => "Část obrázku OpenCode neměla použitelnou adresu ani cestu.";
    public override string FloorLabel => "Patro 01 · Provoz";
    public override string RoomsDecoration => "Místnosti jsou dekorace. Koordinace probíhá v úkolech a revizi.";
    public override string DeskTag => "Stůl {0}";
    public override string SelectDesk => "Vybrat {0}";
    public override string ReviewGatePrefix => "Schvalovací brána: {0}";
    public override string Selected => "Vybráno";
    public override string MeetingRoomLabel => "SCHŮZKA";
    public override string MeetingRoomNote => "Dekorace. Zasedací místnost — pouze dekorace. AgentAtrium schůzky neplánuje ani nezaznamenává.";
    public override string MeetingRoomLegend => "{0} — místnost: {1}";
    public override string Lounge => "ODPOČINEK";
    public override string Kitchen => "KUCHYŇKA";
    public override string Rec => "RELAX";
    public override string Coffee => "KÁVA";
    public override string Fridge => "LEDNICE";
    public override string WaterCooler => "VODA";
    public override string Window => "OKNO";
    public override string TableTennis => "STOLNÍ TENIS";
    public override string IdleCoffee => "Káva v kuchyni";
    public override string IdleLounge => "Noviny v odpočívárně";
    public override string IdleFridge => "Návštěva lednice";
    public override string IdleTableTennis => "Stolní tenis";
    public override string IdleWaterCooler => "Přestávka u vody";
    public override string IdleWindow => "Pohled z okna";
    public override string PreviewTitle => "AgentAtrium — Pixelová kancelář";
    public override string OpeningFloor => "Otevírám patro";
    public override string BackToBoard => "Zpět na nástěnku";
    public override string ApprovalLabel => "SCHVÁLENÍ";
    public override string ApprovalSubtitle => "BRÁNA LIDSKÉ KONTROLY";
    public override string NoCurrentTask => "Žádný aktuální úkol";
    public override string Live => "Živě";
    public override string Paused => "Pozastaveno";
    public override string Offline => "Offline";
    public override string NoRead => "Bez čtení";
    public override string NoSnapshot => "Žádný snímek";
    public override string RingWorking => "plný prstenec 2 px na 90 % · klidný";
    public override string RingThinking => "plný prstenec 2 px na 85 % · tři rozložené tečky";
    public override string RingWaiting => "plný prstenec 2 px + vnitřní linka 1 px · pulz 2 s";
    public override string RingError => "dvojitý prstenec: vnější 1 px na 50 % + vnitřní 2 px · jeden záblesk 300 ms";
    public override string RingDone => "plný prstenec 2 px · jedna fajfka 400 ms, potom klid";
    public override string RingOffline => "čárkovaný prstenec 4/4 ve 2 px, 55 % · klidný";
    public override string RingIdle => "plný prstenec 2 px na 40 % · klidný";
    public override string SelectionRingDescription => "limetkový prstenec stolu 3 px + prstenec postavy 2 px + značka · pulz 1,257 s, při omezeném pohybu plný";
    public override string ApprovalPausedZero => "Pozastaveno — v posledním dobrém snímku z {0} nejsou žádné úkoly v revizi.";
    public override string ApprovalPausedCount => "Pozastaveno — {0} v revizi z posledního dobrého snímku z {1}.";
    public override string ApprovalOfflineZero => "Stůl offline — poslední čtení v {0} nemělo žádné úkoly v revizi.";
    public override string ApprovalOfflineCount => "Stůl offline — poslední čtení v {1} mělo {0} v revizi.";
    public override string ApprovalNoTasks => "Žádné úkoly v revizi.";
    public override string ApprovalOne => "1 v revizi";
    public override string ApprovalCount => "{0} v revizi";
    public override string ApprovalNoRead => "Schvalovací brána — zatím žádné čtení.";
    public override string TeamLabel => "Tým";
    public override string TeamArchived => "Archivovaný tým";
    public override string TeamNoAgents => "V tomto týmu nejsou žádní agenti.";
    public override string TeamToggle => "Zobrazit nebo skrýt tým {0}";
    public override string TeamCount(int busy, int total) => total switch
    {
        1 => $"{busy} zaneprázdněno / 1 agent",
        >= 2 and <= 4 => $"{busy} zaneprázdněno / {total} agenti",
        _ => $"{busy} zaneprázdněno / {total} agentů"
    };
}

public sealed class CzechDeskText : DeskText
{
    public override string StateWorking => "Pracuje";
    public override string StateThinking => "Přemýšlí";
    public override string StateNeedsYou => "Čeká na vás";
    public override string StateError => "Chyba";
    public override string StateDone => "Hotovo";
    public override string StateIdle => "Nečinný";
    public override string StateOffline => "Offline";
    public override string OfflineHint => "OpenCode je offline; stůl relaci nečte ani neobnovuje.";
    public override string PausedHint => "Poslední obnovení nástěnky selhalo; agent a projekt pocházejí z posledního dobrého snímku.";
    public override string ErrorHint => "Uložený běh nebo přepis OpenCode se nepodařilo načíst.";
    public override string LiveHint => "Relace OpenCode nejnovějšího aktivního běhu se čte v omezeném intervalu.";
    public override string NoReadHint => "Zatím nebyl načten žádný přepis.";
    public override string RoleDesk => "{0} · stůl {1}";
    public override string WaitingForDeskRead => "Čekám na načtení stolu";
    public override string NoActiveRunEvidence => "Zatím žádné důkazy aktivního běhu k zobrazení.";
    public override string NoCurrentTask => "Tento agent nemá aktuální úkol.";
    public override string ReadPolicy => "Pravidlo čtení";
    public override string ReadPolicyText => "Čte se nejnovější aktivní uložený běh agenta, a to pouze jeho uložená relace OpenCode. Obnovování je omezeno na {0} a zastaví se, když opustíte stůl nebo OpenCode přejde offline.";
    public override string SingleRead => "jedno čtení";
    public override string TranscriptNoRun => "Pro tohoto agenta neexistuje žádný aktivní uložený běh. Monitor zůstane prázdný, dokud skutečný běh nezačne.";
    public override string TranscriptNoSession => "Aktivní běh zatím neuložil id relace OpenCode. Přepis nelze načíst.";
    public override string TranscriptTruncated => "Zobrazuji nejnovějších {0} zpráv relace.";
    public override string TranscriptUnknownSession => "OpenCode už relaci '{0}' nezná. Uložený běh zůstává důkazem.";
    public override string TranscriptUnavailable => "OpenCode není dostupný: {0}";
    public override string TranscriptUnreadable => "OpenCode vrátil nečitelný přepis: {0}";
    public override string TranscriptImageUnavailable => "Vygenerovaný obrázek není dostupný: část OpenCode nemá URL ani cestu.";
    public override string DeskOf => "stůl · {0}";
    public override string ActiveRun => "Aktivní běh";
    public override string UnnamedTask => "Úkol bez názvu";
    public override string Session => "Relace";
    public override string NoReadableParts => "V této zprávě nejsou žádné čitelné části.";
    public override string ThinkingBubble => "Přemýšlí";
    public override string TranscriptUser => "Vy";
    public override string TranscriptAgent => "Agent";
    public override string TranscriptSystem => "Relace";
    public override string TranscriptTool => "Nástroj";
    public override string TranscriptMessage => "Zpráva";
    public override string PartThinking => "Přemýšlí";
    public override string PartToolCall => "Volání nástroje";
    public override string PartGeneratedImage => "Vygenerovaný obrázek";
    public override string ToolStatusUnknown => "stav neznámý";
    public override string TranscriptImageNoSource => "Tato obrazová část neměla použitelnou URL ani cestu.";
}

public sealed class CzechRunsText : RunsText
{
    public override string HistoryTitle => "AgentAtrium — Historie běhů";
    public override string HistoryKicker => "Historie / Běhy";
    public override string HistoryHeading => "Historie běhů";
    public override string HistoryDescription => "Každý uložený pokus, nejnovější první. Tento pohled čte pouze databázi; verdikt recenzenta a rozhodnutí člověka pocházejí z uložených";
    public override string Approvals => "Schválení";
    public override string HistoryDescriptionTail => "řádků. Přehrání přijde v pozdějším milníku.";
    public override string ReadOnly => "Jen pro čtení";
    public override string AllRuns => "Všechny běhy";
    public override string LoadingRuns => "Načítám běhy…";
    public override string EmptyTitle => "Zatím nejsou zaznamenány žádné běhy";
    public override string EmptyHeading => "Historie je prázdná.";
    public override string EmptyHint => "Běh se zde objeví poté, co supervizor převezme úkol a zaznamená první pokus. Nic se negeneruje jen pro zobrazení.";
    public override string BackToBoard => "Zpět na nástěnku";
    public override string Run => "Běh";
    public override string Task => "Úkol";
    public override string Agent => "Agent";
    public override string Attempt => "Pokus";
    public override string Status => "Stav";
    public override string Review => "Revize";
    public override string Started => "Zahájeno";
    public override string Ended => "Ukončeno";
    public override string Duration => "Trvání";
    public override string Cost => "Náklady";
    public override string Failure => "Selhání";
    public override string DetailTitle => "AgentAtrium — Detail běhu";
    public override string NotFound => "Běh nenalezen";
    public override string NotFoundHint => "Žádný běh s tímto id.";
    public override string NotFoundExplanation => "Historie běhů uvádí pouze uložené běhy. Původní záznam mohl být odstraněn spolu s úkolem.";
    public override string BackToHistory => "Zpět na historii běhů";
    public override string LoadingRun => "Načítám běh…";
    public override string AcceptanceCriteria => "Kritéria přijetí";
    public override string RunSummary => "Shrnutí běhu";
    public override string Tokens => "Tokeny";
    public override string StatusTimeline => "Časová osa stavu";
    public override string TimelineHint => "Uložené události běhu seřazené podle času vytvoření a id. Změny stavu zatím nejsou samostatný protokol.";
    public override string NoEvents => "Nejsou zaznamenány žádné události běhu.";
    public override string Payload => "Data";
    public override string Prompt => "Prompt";
    public override string ShowPrompt => "Zobrazit prompt odeslaný agentovi";
    public override string DiffStat => "Statistika diffu";
    public override string CommitAndWorktree => "Commit a worktree";
    public override string Commit => "Commit";
    public override string Branch => "Větev";
    public override string Worktree => "Worktree";
    public override string VerifyEvidence => "Důkazy ověření";
    public override string Command => "Příkaz";
    public override string ExitCode => "Návratový kód";
    public override string BudgetStop => "Zastaveno rozpočtem";
    public override string BudgetStopBody => "Tento běh narazil na limit rozpočtu úkolu, projektu nebo dne. Relace byla jednou přerušena, vzniklá cena byla uložena a úkol je zablokován jako BudgetExhausted místo opakování, protože další pokus by dál utrácel.";
    public override string Feedback => "Zpětná vazba";
    public override string ReviewGate => "Schvalovací brána";
    public override string ReviewGateHint => "Verdikt recenzenta a rozhodnutí člověka jsou uloženy výše.";
    public override string ReviewGateBody => "Tato stránka čte trvalé";
    public override string ReviewGateBodyTail => "řádky a stav úkolu. Schválení sloučí větev běhu do výchozí větve projektu a po úspěšném sloučení odstraní worktree; zamítnutí worktree ponechá a vrátí úkol do fronty se zpětnou vazbou. AgentAtrium nikdy automaticky nesloučí main ani master a neúspěšný merge ponechá úkol v revizi.";
    public override string StartedLabel => "Zahájeno";
    public override string Missing => "—";
    public override string RunCount => "{0} běhů";
    public override string HistoryFor => "Historie běhů pro {0}";
    public override string ArchivedAt => "Archivováno {0}";
    public override string KnowledgeCitations => "Citace znalostí";
    public override string KnowledgeCitationsHint => "Uložený důkaz o dokumentech znalostí, které tento běh použil. Každý dokument byl v okamžiku sestavení promptu aktivní.";
    public override string KnowledgeCitationCount => "{0} citací";
    public override string KnowledgeScopeRole => "Směrnice role";
    public override string KnowledgeScopeProject => "Znalosti projektu";
    public override string RunWithId => "Běh {0}";
    public override string EventCount => "{0} událostí";
    public override string SessionPrefix => "relace {0}";
    public override string ExitBadge => "Návratový kód {0}";
    public override string ExitInline => "kód {0}";
}

public sealed class CzechReviewText : ReviewText
{
    public override string Title => "Revize";
    public override string Pending => "revize čeká";
    public override string NoVerdict => "Žádný verdikt";
    public override string NoApproval => "Nebylo zaznamenáno žádné schválení. Supervizor vrátí běh automaticky do fronty; lidské rozhodnutí není potřeba.";
    public override string RejectedAutomatically => "Recenzent tento běh zamítl; nikdy nečeká na lidské schválení.";
    public override string ReviewerFailed => "Recenzent u tohoto běhu selhal; nikdy nečeká na lidské schválení.";
    public override string EvidenceNotice => "Vizuální důkazy tohoto běhu se nepodařilo obnovit. Revize pokračuje s již uloženými důkazy; podrobnosti zachycení jsou ponechány jako diagnostický důkaz.";
    public override string ReviewerCouldNotVerdict => "Recenzent pro tento běh nevydal verdikt. Uložené podrobnosti recenzenta jsou ponechány jako diagnostický důkaz.";
    public override string ErrorDetailRecorded => "Podrobnosti chyby recenzenta jsou zaznamenány jako diagnostický důkaz.";
    public override string ReturnedToQueue => "Úkol byl automaticky vrácen do fronty.";
    public override string ReturnedNextTick => "Supervizor ho vrátí do fronty při dalším tiku.";
    public override string Findings => "Zjištění";
    public override string ReviewerFeedback => "Zpětná vazba recenzenta";
    public override string ReviewerVerify => "Důkazy ověření recenzenta";
    public override string ReviewerDiff => "Statistika diffu recenzenta";
    public override string Screenshots => "Snímky obrazovky";
    public override string OpenFullSize => "Otevřít {0} v plné velikosti";
    public override string RetryPrune => "Zkusit úklid znovu";
    public override string WorktreeKept => "Worktree a větev byly ponechány pro další pokus.";
    public override string FeedbackLabel => "Zpětná vazba pro další pokus (povinná při zamítnutí nebo vrácení k úpravám)";
    public override string Approve => "Schválit a sloučit";
    public override string Reject => "Zamítnout";
    public override string RequestChanges => "Vrátit k úpravám";
    public override string Unavailable => "Lidské rozhodnutí pro tento běh není dostupné. Schválit, zamítnout nebo vrátit k úpravám lze pouze nejnovější úspěšný běh schválený recenzentem, jehož úkol je stále v revizi; zamítnuté a selhané revize se opakují automaticky.";
    public override string ApprovedByHuman => "schváleno člověkem";
    public override string RejectedByHuman => "zamítnuto člověkem";
    public override string ChangesRequestedByHuman => "vráceno k úpravám člověkem";
    public override string AutoApproved => "automaticky schválil supervizor";
    public override string AutoRetried => "automaticky vrátil supervizor";
    public override string ReviewerApproved => "recenzent schválil";
    public override string ReviewerRejected => "recenzent zamítl";
    public override string ReviewerError => "recenzent selhal";
    public override string Blocker => "blokující";
    public override string Major => "závažné";
    public override string Minor => "menší";
    public override string Nit => "detail";
    public override string Decision => "Rozhodnutí";
    public override string Verified => "ověřeno";
    public override string FindingCount => "{0} zjištění";
    public override string TaskRunLine => "Úkol {0} · běh {1}";
    public override string MergeInto => " · sloučit do {0}";
    public override string SessionPrefix => " · relace {0}";
    public override string Merged => "sloučeno {0}";
    public override string MergedAt => " v {0}";
    public override string WorktreeState => " · worktree {0}";
    public override string BranchState => " · větev {0}";
    public override string Pruned => "odstraněn";
    public override string Kept => "ponechán";
    public override string Deleted => "smazána";
    public override string PruneFailed => "Úklid selhal: {0}";
    public override string DecisionHint => "Zde se nabízí pouze běh schválený recenzentem. Schválení sloučí větev běhu do {0} a po úspěšném sloučení odstraní worktree. AgentAtrium nikdy automaticky nesloučí main ani master. Zamítnutí ponechá worktree a vrátí úkol do fronty s touto zpětnou vazbou.";
    public override string DefaultBranch => "výchozí větve projektu";
    public override string PendingHint => "Verdikt recenzenta zatím není zaznamenán. Ovládací prvky schválit/zamítnout se odemknou, až schvalovací brána zapíše trvalý verdikt (včetně typované chyby recenzenta).";
    public override string DecisionPersisted => "Rozhodnutí bylo uloženo.";
    public override string DecisionNotApplied => "Rozhodnutí nebylo použito.";
    public override string DecisionAppliedNoRead => "Rozhodnutí bylo použito, ale běh se nepodařilo znovu načíst.";
    public override string CouldNotRead => "Běh a jeho revizi se nepodařilo načíst.";
}

public sealed class CzechSettingsText : SettingsText
{
    public override string PageTitle => "AgentAtrium — Nastavení";
    public override string Heading => "Nastavení projektu";
    public override string BackToBoard => "Zpět na nástěnku";
    public override string NoProject => "Zatím není uložen žádný projekt. Nastavení je dostupné po vytvoření prvního projektu.";
    public override string ArchivedProject => "Archivovaný projekt";
    public override string Project => "Projekt";
    public override string ProjectName => "Název projektu";
    public override string RepositoryPath => "Cesta k repozitáři";
    public override string DefaultBranch => "Výchozí větev";
    public override string WorktreeRoot => "Kořen worktree (volitelné)";
    public override string SetupCommand => "Příkaz nastavení (volitelné)";
    public override string VerifyCommand => "Ověřovací příkaz (volitelné)";
    public override string ProjectBudget => "Rozpočet projektu (USD)";
    public override string DailyBudget => "Denní rozpočet (USD, prázdné = vypnuto)";
    public override string ReviewMode => "Režim revize";
    public override string HumanReview => "Lidské schválení";
    public override string AutonomousReview => "Autonomní revize";
    public override string ReviewerRole => "Role recenzenta";
    public override string DefaultWorker => "Výchozí worker";
    public override string LocalOpenCode => "Místní OpenCode (server)";
    public override string SaveProject => "Uložit projekt";
    public override string Agents => "Agenti";
    public override string AgentsSubtitle => "Kdo je připojen k tomuto projektu";
    public override string AgentsHint => "Prázdný model použije model role. Nevyprázdněný model ho pro tento projekt přepíše.";
    public override string DisplayName => "Zobrazované jméno";
    public override string Initials => "Iniciály";
    public override string Role => "Role";
    public override string ModelOverride => "Přepsání modelu (volitelné)";
    public override string Desk => "Stůl";
    public override string Colour => "Barva";
    public override string Look => "Vzhled";
    public override string Worker => "Worker";
    public override string ProjectDefault => "Výchozí projektu";
    public override string SaveAgent => "Uložit agenta";
    public override string AddAnAgent => "Přidat agenta";
    public override string AddAgent => "+ Přidat agenta";
    public override string RoleLibrary => "Knihovna rolí";
    public override string RoleLibrarySubtitle => "Znovupoužitelné definice agentů";
    public override string RoleLibraryHint => "Role je sdílená všemi projekty. Změna zde je výchozí hodnotou pro každého agenta bez přepsání modelu; modely pro jednotlivé projekty se upravují na kartách agentů výše.";
    public override string OpenCodeAgentName => "Název agenta v OpenCode";
    public override string Model => "Model";
    public override string SystemPrompt => "Systémový prompt";
    public override string PermissionsJson => "Oprávnění JSON";
    public override string SaveRole => "Uložit roli";
    public override string NewRole => "Nová role";
    public override string DraftWithAi => "Navrhnout pomocí AI";
    public override string NewRoleSubtitle => "Vytvořit znovupoužitelnou roli";
    public override string NewRoleHint => "Asistent AI navrhne celou roli z krátkého zadání. Nic se neuloží, dokud pole nezkontrolujete a nestisknete Vytvořit roli.";
    public override string CreateRole => "Vytvořit roli";
    public override string RoleCreated => "Role vytvořena.";
    public override string RoleName => "Název role";
    public override string RoleNamePlaceholder => "Například Release manager";
    public override string RoleNameRequired => "Název role je povinný.";
    public override string RoleNameTooLong => "Název role může mít nejvýše {0} znaků.";
    public override string RoleNameTaken => "Role s názvem '{0}' už existuje. Zvolte jiný název.";
    public override string RolePromptTooLong => "Systémový prompt role může mít nejvýše {0} znaků.";
    public override string Lifecycle => "Životní cyklus";
    public override string DangerZone => "Nebezpečná zóna";
    public override string RestoreProject => "Obnovit projekt";
    public override string ArchiveProject => "Archivovat projekt";
    public override string DeleteProject => "Trvale smazat projekt";
    public override string CouldNotRead => "Nastavení projektu se nepodařilo načíst.";
    public override string CouldNotReadDb => "Nastavení projektu se nepodařilo načíst z databáze.";
    public override string CountCouldNotRead => "Počet aktivních projektů se pro nastavení nepodařilo načíst.";
    public override string LifecycleCouldNotRead => "Možnosti životního cyklu projektu se nepodařilo načíst.";
    public override string LifecycleCouldNotReadDb => "Možnosti životního cyklu projektu se nepodařilo načíst z databáze.";
    public override string ProjectSaved => "Projekt uložen.";
    public override string AgentSaved => "Agent uložen.";
    public override string AgentAdded => "Agent přidán.";
    public override string AgentRemoved => "Agent odebrán.";
    public override string RoleSaved => "Role uložena.";
    public override string ChangeNotApplied => "Změna se neprovedla.";
    public override string WriteFailed => "Zápis nastavení projektu selhal.";
    public override string WriteFailedHint => "Změna selhala. Načtěte stránku znovu.";
    public override string PersistedHint => "Vše na této stránce se ukládá do PostgreSQL. Model agenta přepisuje model role pouze pro tento projekt.";
    public override string ReviewModeSuffix => "režim {0}";
    public override string ArchivedBanner => "Archivovaný projekt. Toto je historie jen pro čtení. Obnovte projekt, aby znovu běžela práce.";
    public override string ArchivedReadOnly => "Smyčka je zastavená a všechny ovládací prvky jsou po dobu archivace jen pro čtení.";
    public override string Online => "· online";
    public override string OfflineSuffix => "· offline";
    public override string AutonomyWarning => "Autonomní sloučení je na main/master odmítnuto. Schválené běhy zablokují s ReviewMergeFailed; použijte větev dev/release nebo ponechte lidské schválení.";
    public override string AgentRowSummary => "{0} · {1} · {2} běhů";
    public override string AgentRuns => "{0} · {1} běhů · efektivní {2}";
    public override string AgentsInProject => "{0} agentů";
    public override string ProviderModel => "provider/model";
    public override string LifecycleNote => "Archivace je vratná. Smazání je trvalé. Obě akce se zaznamenají s člověkem jako aktérem.";
    public override string LastLifecycleArchived => "Poslední akce životního cyklu: archivováno člověkem {0}.";
    public override string LastLifecycleNone => "Poslední akce životního cyklu: žádná zaznamenaná.";
    public override string ActorNote => "Projekt může archivovat, obnovit nebo smazat pouze člověk. Agenti, supervizor ani API klienti to nemohou.";
    public override string RestoreAria => "Obnovit projekt {0}";
    public override string ArchiveAria => "Archivovat projekt {0}";
    public override string DeleteAria => "Trvale smazat projekt {0}";
    public override string AgentColourInvalid => "Barva agenta je povinná a může mít nejvýše {0} znaků.";
    public override string AgentDeskNegative => "Index stolu nesmí být záporný.";
    public override string AgentDeskTaken => "Stůl {0} už obsadil jiný agent.";
    public override string ChangeSavedNoRead => "Změna byla uložena, ale projekt se nepodařilo znovu načíst.";
    public override string People => "Lidé s přístupem";
    public override string PeopleSubtitle => "Sdílejte projekt a určete, kdo může rozhodovat o revizích";
    public override string PeopleHint => "Administrátor vidí každý projekt. Uživatel vidí jen projekty zde sdílené. Přístup k revizím umožňuje členovi schválit nebo odmítnout recenzentem schválenou práci.";
    public override string PeopleEmpty => "K tomuto projektu zatím nemá nikdo další přístup.";
    public override string AddMember => "Sdílet projekt";
    public override string MemberAccount => "Účet";
    public override string MemberEmail => "E-mailová adresa";
    public override string MemberEmailPlaceholder => "jmeno@example.com";
    public override string MemberCanReview => "Může rozhodovat o revizích";
    public override string MemberSave => "Uložit přístup";
    public override string MemberGrant => "Udělit přístup";
    public override string MemberRemove => "Odvolat přístup";
    public override string MemberRemoveAria => "Odvolat přístup pro {0}";
    public override string MemberUpdated => "Přístup změněn {0}, provedl {1}.";
    public override string MemberUpdatedNoActor => "Přístup změněn {0}.";
    public override string MemberInactive => "Deaktivovaný účet";
    public override string AdminBypass => "Administrátor (všechny projekty)";
    public override string MemberReviewYes => "Rozhodování o revizích povoleno";
    public override string MemberReviewNo => "Jen čtení a zadávání";
    public override string AdminOnlyPage => "Tato stránka je dostupná pouze administrátorům.";
    public override string ProjectAccessDenied => "K tomuto projektu nemáte přístup.";
    public override string PublishPolicy => "Politika auto-sync publikování";
    public override string PublishPolicyStable => "Stabilní (publikovat po úkolu)";
    public override string PublishPolicyRapid => "Rychlá (dávkové PR)";
    public override string PublishMinCommits => "Rychlé minimum nepublikovaných commitů";
    public override string PublishMaxAgeMinutes => "Rychlé maximum stáří nejstaršího commitu (minuty)";
    public override string PublishBoundsHint => "Rychlé meze: minimum 1–100 commitů, maximum stáří 1–1440 minut. Výchozí: 5 commitů, 60 minut. Rychlá politika také publikuje, když je fronta prázdná a neběží žádný běh; Publikovat teď funguje vždy.";
    public override string PublishPolicyInvalid => "Zvolte Stabilní nebo Rychlou politiku auto-sync publikování.";
    public override string PublishMinCommitsInvalid => "Rychlé minimum nepublikovaných commitů musí být mezi {0} a {1}.";
    public override string PublishMaxAgeInvalid => "Rychlé maximum stáří nejstaršího commitu musí být mezi {0} a {1} minutami.";
    public override string PublishBatchHeading => "Dávka auto-sync publikování";
    public override string PublishBatchSubtitle => "Trvalá politika publikování a stav čekající dávky z poslední synchronizace platformy.";
    public override string PublishBatchPolicy => "Politika";
    public override string PublishBatchPending => "Čekající nepublikované commity";
    public override string PublishBatchOldest => "Nejstarší nepublikovaný commit";
    public override string PublishBatchWaiting => "Další spouštěč / proč publikování čeká";
    public override string PublishBatchNone => "Pro tento projekt zatím není zaznamenána žádná synchronizace platformy.";
    public override string PublishBatchState => "Poslední stav";
    public override string PublishBatchLastSync => "Poslední synchronizace";
    public override string PublishNow => "Publikovat teď";
    public override string PublishNowBusy => "Publikuji…";
    public override string PublishNowRequested => "Publikovat teď vyžádáno.";
    public override string PublishNowUnavailable => "Služba synchronizace projektu není v tomto hostu dostupná.";
    public override string PublishNowFailed => "Publikovat teď selhalo.";
    public override string Never => "nikdy";
}

public sealed class CzechProjectsText : ProjectsText
{
    public override string PageTitle => "AgentAtrium — Projekty";
    public override string Heading => "Projekty";
    public override string BackToBoard => "Zpět na nástěnku";
    public override string Workspace => "Pracovní prostor";
    public override string FilterAria => "Filtr životního cyklu projektu";
    public override string Active => "Aktivní";
    public override string Archived => "Archivované";
    public override string Actions => "Akce projektu";
    public override string ArchiveProject => "Archivovat projekt";
    public override string DeleteProject => "Trvale smazat projekt";
    public override string RestoreProject => "Obnovit projekt";
    public override string Branch => "Větev";
    public override string Budget => "Rozpočet";
    public override string Repository => "Repozitář";
    public override string Tasks => "Úkoly";
    public override string Runs => "Běhy";
    public override string ReadOnlyOverview => "Přehled jen pro čtení";
    public override string Open => "Otevřít";
    public override string Settings => "Nastavení";
    public override string Office => "Kancelář";
    public override string ProjectName => "Název projektu";
    public override string RepositoryPath => "Cesta k repozitáři (lokální pro workera)";
    public override string DefaultBranch => "Výchozí větev";
    public override string DefaultWorker => "Výchozí worker";
    public override string LocalOpenCode => "Místní OpenCode (server)";
    public override string SetupCommand => "Příkaz nastavení (volitelné)";
    public override string VerifyCommand => "Ověřovací příkaz (volitelné)";
    public override string ReviewMode => "Režim revize";
    public override string ProjectBudget => "Rozpočet projektu (USD)";
    public override string CreateProject => "Vytvořit projekt";
    public override string CouldNotRead => "Projekty se nepodařilo načíst z databáze.";
    public override string SaveFailed => "Projekt se nepodařilo uložit do databáze.";
    public override string Empty => "Zatím není uložen žádný projekt.";
    public override string NewProject => "Nový projekt";
    public override string ArchivedHidden => "Archivované projekty jsou historie jen pro čtení.";
    public override string Subtitle => "Každý projekt vlastní repozitář, přiřazení workera, soupisku agentů a vlastní zásady revize. Otevřete projekt na nástěnce nebo vytvořte nový níže.";
    public override string EmptyArchived => "Žádné archivované projekty. Archivované projekty zachovávají úkoly, běhy a pracovní artefakty a lze je obnovit.";
    public override string EmptyActive => "Žádné aktivní projekty. Vytvořte jeden přes Nový projekt nebo obnovte archivovaný projekt v nastavení projektu.";
    public override string ActionsFor => "Akce projektu {0}";
    public override string ViewRunHistory => "Zobrazit historii běhů";
    public override string NewProjectHint => "Nový projekt dostane výchozí soupisku z globální knihovny rolí (Aria, Milo, Nova, Iris, Lina). Smyčka startuje zastavená; spusťte ji na nástěnce, až bude první úkol připraven.";
    public override string RoleLibraryEmpty => "Knihovna rolí je prázdná; nejprve naplňte databázi.";
    public override string ReviewerRoleMissingNoName => "Knihovna rolí nemá roli Recenzent.";
    public override string DefaultBranchNotSingle => "Výchozí větev je povinná a musí to být jediný název větve.";
    public override string WorkerRevoked => "Vybraný worker neexistuje nebo je odvolaný.";
    public override string SwitcherAria => "Přepnout projekt";
    public override string SwitcherCurrent => "Aktuální projekt";
    public override string SwitcherSearch => "Hledat projekty";
    public override string SwitcherEmpty => "Žádný odpovídající projekt.";
    public override string SwitcherSwitchTo => "Přepnout na {0}";
    public override string SwitcherNoProject => "Žádný projekt";
    public override string SwitcherSettings => "Nastavení projektu";
}

public sealed class CzechLifecycleText : LifecycleText
{
    public override string Title => "Životní cyklus projektu";
    public override string WhatKept => "Co zůstane";
    public override string ArchiveKeptEvidence => "Důkazy v .atrium/evidence a vstupní soubory v .atrium/intake.";
    public override string ArchiveKeptBody => "Smyčka se zastaví a po dobu archivace se nezačíná nová práce. Běh, který už probíhá, dokončí a zůstane v historii.";
    public override string WhatRemoved => "Co bude odstraněno";
    public override string DeleteRemovedBody => "Řádek projektu, jeho nastavení, rozpočet a stav smyčky.";
    public override string DeleteKeptOpenCode => "Historie relací OpenCode na serveru OpenCode. AgentAtrium odstraní jen své uložené identifikátory relací.";
    public override string DeleteKeptOther => "Každý jiný projekt a každá cesta mimo zaznamenané worktree, důkazy a vstupní složky tohoto projektu.";
    public override string Replacement => "Náhradní projekt";
    public override string ReplacementArchivedSuffix => " (archivováno — bude obnoveno)";
    public override string NameCaseSensitive => "Název projektu rozlišuje velká a malá písmena.";
    public override string ArchiveQuestion => "Archivovat \"{0}\"?";
    public override string DeleteQuestion => "Trvale smazat \"{0}\"?";
    public override string RestoreQuestion => "Obnovit \"{0}\"?";
    public override string ArchiveDescription => "Archivace zastaví smyčku projektu a skryje {0} z přepínače projektů a výchozí nástěnky. Úkoly, běhy, agenti, schválení, důkazy, vstupní soubory, worktree a větve zůstanou jako historie jen pro čtení. Projekt {0} můžete kdykoli obnovit.";
    public override string DeleteDescription => "Tuto akci nelze vrátit. Smazáním {0} se odstraní řádek projektu a pracovní artefakty uvedené níže. Repozitář se nikdy nemaže.";
    public override string RestoreDescription => "Obnovení znovu aktivuje {0} a vrátí ho do přepínače projektů. Smyčka zůstane zastavená, takže žádná práce nezačne, dokud nestisknete Start. Úkoly, běhy, agenti, důkazy, vstupní soubory, worktree a větve se nemění.";
    public override string KeepActive => "Ponechat projekt aktivní";
    public override string KeepArchived => "Ponechat projekt archivovaný";
    public override string WorkingArchive => "Archivuji {0}…";
    public override string WorkingDelete => "Mažu {0}…";
    public override string WorkingRestore => "Obnovuji {0}…";
    public override string ArchiveBlocked => "Archivace je blokována";
    public override string DeleteBlocked => "Smazání je blokováno";
    public override string ResolveArchive => "Před archivací projektu vyřešte tyto položky:";
    public override string ResolveDelete => "Před smazáním projektu vyřešte tyto položky:";
    public override string HumanOnly => "Archivace a smazání projektu jsou akce pouze pro člověka. Nic se nezměnilo.";
    public override string RaceConflict => "Projekt se během otevřeného potvrzení změnil. Nic se nearchivovalo ani nesmazalo. Zkontrolujte aktuální stav a zkuste znovu.";
    public override string LastActive => "Toto je jediný aktivní projekt. Alespoň jeden projekt musí zůstat aktivní, proto archivace není dostupná. Smažte ho s náhradou.";
    public override string ReplacementRequired => "Před smazáním vyberte náhradní projekt. Alespoň jeden projekt musí zůstat aktivní.";
    public override string ReplacementInvalid => "Náhradní projekt už není platný. Nic se nesmazalo. Načtěte seznam projektů a vyberte znovu.";
    public override string InvalidPath => "Nic se nesmazalo. AgentAtrium odmítlo cestu, která není zaznamenaným worktree tohoto projektu. Repozitář zůstal nedotčen.";
    public override string OpenCodeUnreachable => "AgentAtrium nemůže dosáhnout OpenCode, takže nemůže prokázat, že není aktivní žádná relace. Obnovte připojení k OpenCode a zkuste znovu.";
    public override string NameMismatchHint => "Název projektu nesouhlasí. Napište přesně \"{0}\", aby se povolilo trvalé smazání projektu.";
    public override string DeletedWithErrors => "Nic se nesmazalo. {0} Projekt zůstal nezměněn.";
    public override string ArchiveRace => "Nic se nearchivovalo. {0} Projekt zůstal nezměněn.";
    public override string RestoreFailed => "Projekt se nepodařilo obnovit. {0}";
    public override string CleanupFailed => "Řádek projektu a jeho závislé řádky byly smazány, ale některé pracovní artefakty se nepodařilo odstranit: {0}. Repozitář zůstal zachován.";
    public override string ActiveRunBlocker => "Běh {0} je {1} pro \"{2}\". Zastavte běh a počkejte, až skončí, než smažete \"{3}\".";
    public override string LeaseBlocker => "Supervizor drží živý lease na \"{0}\" do {1}. Zastavte smyčku nebo počkejte, až lease vyprší, a zkuste znovu.";
    public override string SessionBlocker => "OpenCode hlásí relaci {0} jako aktivní pro \"{1}\". Přerušte ji a počkejte, až bude nečinná, než smažete \"{2}\".";
    public override string SomeArtifacts => "některé pracovní artefakty";
    public override string CouldNotBeRemoved => "se nepodařilo odstranit: ";
    public override string CheckoutKept => ". Repozitář zůstal zachován.";
    public override string KeptTasks => "{0} úkolů, {1} běhů a {2} agentů včetně jejich verdiktů recenzenta a rozhodnutí.";
    public override string KeptWorktrees => "{0} worktree a {1} místních větví atrium.";
    public override string KeptCheckout => "Repozitář na {0}; nikdy se nemaže.";
    public override string KeptCheckoutFull => "Repozitář na {0} včetně adresáře .git a všech souborů, které AgentAtrium nevytvořilo.";
    public override string RemovedAgents => "{0} agentů a jejich stolů.";
    public override string RemovedTasks => "{0} úkolů, {1} běhů, {2} událostí běhů a {3} schválení revize.";
    public override string RemovedWorktrees => "{0} worktree pod {1}.";
    public override string RemovedBranches => "{0} místních větví pojmenovaných atrium/<taskId> ({1} nesloučených do {2}).";
    public override string RemovedEvidence => "Důkazy v .atrium/evidence/<runId> ({0} složek běhů).";
    public override string RemovedIntake => "Vstupní soubory v .atrium/intake/<taskId> ({0} složek úkolů).";
    public override string ReplacementHint => "Toto je jediný aktivní projekt. Vyberte projekt, který se má na nástěnce otevřít po smazání {0}. K dispozici jsou pouze archivované projekty; vybraný projekt se při potvrzení obnoví.";
    public override string ReplacementNone => "Neexistuje jiný projekt, který by mohl být náhradou. Před smazáním tohoto projektu vytvořte nebo obnovte jiný projekt.";
    public override string ReplacementSelected => "Nástěnka po smazání otevře {0}.";
    public override string TypeConfirm => "Napište \"{0}\" pro potvrzení";
    public override string RestoreNote => "Smyčka zůstane zastavená, takže žádná práce nezačne, dokud nestisknete Start. Úkoly, běhy, agenti, důkazy, vstupní soubory, worktree a větve se nemění.";
    public override string ArchivedNotice => "Projekt \"{0}\" byl archivován. Obnovte ho v nastavení projektu.";
    public override string DeletedNotice => "Projekt \"{0}\" byl smazán. Repozitář v {1} byl zachován.";
    public override string RestoredNotice => "Projekt \"{0}\" byl obnoven. Až budete chtít, aby smyčka běžela, stiskněte Start.";
    public override string RequestFailed => "Požadavek selhal dřív, než se dostal do databáze. Nic se nezměnilo.";
    public override string ActiveRunBlockerPlain => "Projekt má aktivní běh. Zastavte běh a počkejte, až skončí, než projekt smažete.";
    public override string LeaseBlockerPlain => "Supervizor drží živý pronájem úkolu v projektu \"{0}\". Zastavte smyčku nebo počkejte, až pronájem vyprší, a zkuste to znovu.";
    public override string SessionBlockerPlain => "OpenCode hlásí aktivní relaci pro \"{0}\". Přerušte ji a počkejte, až bude nečinná, než projekt smažete.";
    public override string ArchiveProject => "Archivovat projekt";
    public override string DeleteProject => "Trvale smazat projekt";
    public override string RestoreProject => "Obnovit projekt";
}

public sealed class CzechWorkersText : WorkersText
{
    public override string PageTitle => "AgentAtrium — Workeři";
    public override string Heading => "Registr workerů";
    public override string ProjectSettings => "Nastavení projektu";
    public override string Cluster => "Cluster";
    public override string NewWorkerName => "Název nového workera";
    public override string NewWorkerPlaceholder => "erik-pc";
    public override string CreateToken => "Vytvořit token";
    public override string TokenShownOnce => "Token se zobrazí jednou";
    public override string TokenHint => "Vložte ho do aplikace AgentAtrium Worker na tom počítači. Neukládá se v otevřené podobě.";
    public override string HideToken => "Skrýt token";
    public override string LastSeen => "Naposledy viděn";
    public override string Repositories => "Repozitáře";
    public override string NoneReported => "žádné nahlášeno";
    public override string RevokeToken => "Odvolat token";
    public override string Created => "Worker '{0}' vytvořen. Zkopírujte token hned.";
    public override string Revoked => "Worker '{0}' odvolán.";
    public override string CouldNotRead => "Registr workerů se nepodařilo načíst.";
    public override string NoWorkers => "Zatím není zaregistrován žádný worker.";
    public override string Subtitle => "Worker je počítač, který může spouštět úkoly projektu s vlastním lokálním repozitářem a OpenCode. Tato část registruje workery, srdeční tep a viditelnost repozitářů. Nároky na úkoly a vzdálené běhy přijdou následně.";
    public override string UnknownMachine => "neznámý stroj";
    public override string UnknownOs => "neznámý OS";
    public override string Never => "nikdy";
    public override string NameInvalid => "Název workera je povinný a může mít nejvýše {0} znaků.";
    public override string NameTaken => "Worker jménem '{0}' už existuje.";
    public override string Gone => "Worker už neexistuje.";
    public override string Hardware => "Hardware";
    public override string SessionCapacity => "Kapacita relací";
    public override string Recommended => "doporučeno";
    public override string Effective => "účinné";
    public override string Override => "přepis";
    public override string CapacityOverrideLabel => "Operátorský strop";
    public override string CapacityOverrideHint => "Prázdné pole zachová doporučení hardwaru. Strop ho může pouze snížit; plánovač nikdy nevyžádá více relací, než kolik dovoluje tento strop.";
    public override string SaveOverride => "Uložit strop";
    public override string ClearOverride => "Vymazat";
    public override string CapacityOverrideSaved => "Strop relací pro '{0}' byl upraven.";
    public override string CapacityOverrideInvalid => "Operátorský strop musí být mezi {0} a {1} relacemi, nebo prázdný.";
    public override string CapacityNotReported => "zatím žádný hardwarový profil";
    public override string CapacityFormula => "Vzorec doporučení";
    public override string TestSuiteCapacity => "Plné testovací sady";
    public override string TestSuiteCapacityHint => "Doporučeny 2-4 plné sady. Tento limit je oddělený od kódovacích relací: jeho snížení nikdy nesníží počet spouštěných běhů.";
    public override string TestSuiteCapacityLabel => "Strop sad";
    public override string TestSuiteCapacitySaved => "Strop plných sad pro '{0}' byl upraven.";
    public override string TestSuiteCapacityInvalid => "Strop plných sad musí být mezi {0} a {1}, nebo prázdný.";
    public override string ExpectedBuild => "očekáváno";
    public override string UpdateWorker => "Aktualizovat workera";
    public override string UpdateRequested => "Aktualizace zařazena pro '{0}' (očekávaný build {1}). Worker nahlásí nový commit při dalším srdečním tepu.";
    public override string UpdateRefused => "Worker teď nelze aktualizovat: {0}.";
    public override string UpdateUnavailable => "Služba aktualizace není dostupná.";
    public override string UnknownSource => "vlastní checkout workera";

    public override string BuildStateLabel(string state) => state switch
    {
        "Current" => "Build aktuální",
        "Stale" => "Zastaralý build",
        _ => "Build neznámý"
    };

    public override string UpdateRefusal(string refusal) => refusal switch
    {
        "WorkerNotFound" => "worker neexistuje",
        "WorkerRevoked" => "worker je odvolán",
        "WorkerOffline" => "worker je offline",
        "RunsActive" => "běží úloha",
        "ReviewerSessionActive" => "běží revizní relace",
        "UpdateAlreadyQueued" => "aktualizace už je zařazená",
        "UpdateUnsupported" => "worker nenajde vlastní zdrojový checkout",
        _ => refusal
    };

    public override string Health(string health) => health switch
    {
        "Online" => "Online",
        "Stale" => "Zpožděný · online",
        "Offline" => "Offline",
        "NeverSeen" => "Nikdy neviděn",
        "Revoked" => "Odvolán",
        _ => health
    };
}

public sealed class CzechErrorsText : ErrorsText
{
    public override string GenericTitle => "Chyba";
    public override string GenericHeading => "Chyba.";
    public override string GenericBody => "Při zpracování požadavku došlo k chybě.";
    public override string RequestId => "ID požadavku:";
    public override string DevelopmentMode => "Vývojový režim";
    public override string DevelopmentHint => "Přepnutí do vývojového prostředí zobrazí podrobnější informace o vzniklé chybě.";
    public override string DevelopmentWarning => "Vývojové prostředí by nemělo být zapnuté u nasazených aplikací.";
    public override string DevelopmentWarningBody => "Může zobrazit citlivé informace z výjimek koncovým uživatelům.";
    public override string DevelopmentEnable => "Pro místní ladění zapněte vývojové prostředí nastavením proměnné ASPNETCORE_ENVIRONMENT na Development a restartujte aplikaci.";
    public override string NotFoundTitle => "AgentAtrium — Nenalezeno";
    public override string NotFoundHeading => "Nenalezeno";
    public override string NotFoundBody => "Omlouváme se, hledaný obsah neexistuje.";
    public override string SomethingWentWrong => "Něco se pokazilo.";
    public override string Reload => "Znovu načíst";
    public override string Reconnecting => "Znovu se připojuji k serveru…";
    public override string ReconnectFailed => "Opětovné připojení selhalo… další pokus za";
    public override string Seconds => "s.";
    public override string ReconnectFailedHint => "Opětovné připojení selhalo. Zkuste to znovu nebo načtěte stránku.";
    public override string Retry => "Zkusit znovu";
    public override string SessionPaused => "Relaci pozastavil server.";
    public override string ResumeFailed => "Obnovení relace selhalo. Zkuste to znovu nebo načtěte stránku.";
    public override string Resume => "Pokračovat";
    public override string TeamNameRequired => "Zadejte název týmu.";
    public override string TeamNameTooLong => "Název týmu je delší než 60 znaků.";
    public override string TeamNameInvalid => "Název týmu obsahuje nepovolené znaky.";
    public override string TeamNameTaken => "Tým s tímto názvem už v projektu existuje.";
    public override string TeamNameMismatch => "Název nesouhlasí. Nic nebylo smazáno.";
    public override string TeamSlugInvalid => "Použijte pouze malá písmena, číslice a pomlčky.";
    public override string TeamSlugTaken => "Tento slug už je v projektu použitý.";
    public override string TeamSlugReserved => "Tento slug je vyhrazený.";
    public override string TeamColorInvalid => "Použijte barvu ve formátu #rrggbb.";
    public override string TeamDescriptionTooLong => "Popis je delší než 400 znaků.";
    public override string TeamLastActive => "Projekt musí mít alespoň jeden aktivní tým.";
    public override string TeamDefault => "Výchozí tým nelze archivovat.";
    public override string TeamArchived => "Tým je archivovaný. Nejprve jej obnovte.";
    public override string TeamInUse => "Tým má agenty, úkoly, role nebo navýšení. Místo smazání jej archivujte.";
    public override string TeamInvariantBroken => "Projekt nemá platné přiřazení týmu. Načtěte stránku znovu nebo kontaktujte správce.";
    public override string TeamGone => "Tým už neexistuje. Načtěte stránku znovu.";
    public override string ProjectGone => "Projekt už neexistuje. Načtěte stránku znovu.";
    public override string ProjectArchived => "Projekt je archivovaný. Nejprve jej obnovte.";
    public override string AdminOnly => "Týmy a role může měnit pouze správce.";
    public override string AgentGone => "Agent už neexistuje. Načtěte stránku znovu.";
    public override string AgentBusy => "Agent právě běží nebo je rezervovaný pro úkol. Zkuste to znovu, až bude volný.";
    public override string AgentTeamMismatch => "Roli týmu lze přiřadit pouze v rámci jejího týmu.";
    public override string RoleGone => "Role už neexistuje. Načtěte stránku znovu.";
    public override string RoleTeamMismatch => "Tato role patří jinému týmu.";
    public override string RoleNameRequired => "Zadejte název role.";
    public override string RoleNameTooLong => "Název role je delší než 120 znaků.";
    public override string RoleNameInvalid => "Název role obsahuje nepovolené znaky.";
    public override string RoleNameTaken => "Role s tímto názvem už v tomto rozsahu existuje.";
    public override string RoleAgentNameInvalid => "Použijte 1–120 písmen, číslic, teček, podtržítek nebo pomlček; začněte písmenem nebo číslicí.";
    public override string RoleModelInvalid => "Model musí být platná reference OpenCode, například provider/model.";
    public override string RolePromptRequired => "Zadejte systémový prompt.";
    public override string RolePromptTooLong => "Systémový prompt je delší než 16 384 znaků.";
    public override string RolePermissionsInvalid => "Použijte JSON objekt pouze s klíči edit, shell a subagent a hodnotami allow, ask nebo deny.";
    public override string RoleInUseAgents => "Roli používá agent, a proto ji nelze smazat.";
    public override string RoleInUseRuns => "Role má historii běhů, a proto ji nelze smazat.";
    public override string RoleInUseTasks => "Roli používá otevřený úkol, a proto ji nelze smazat.";
    public override string RoleScopeImmutable => "Role nemůže změnit rozsah mezi sdílenou a týmovou. Vytvořte novou roli.";
}

public sealed class CzechStatusText : StatusText
{
    public override string Working => "Pracuje";
    public override string Thinking => "Přemýšlí";
    public override string NeedsYou => "Čeká na vás";
    public override string Error => "Chyba";
    public override string Done => "Hotovo";
    public override string Offline => "Offline";
    public override string Idle => "Nečinný";
    public override string Backlog => "Zásobník";
    public override string Ready => "Připraveno";
    public override string Running => "Běží";
    public override string Starting => "Spouští se";
    public override string Review => "Revize";
    public override string Blocked => "Blokováno";
    public override string Cancelled => "Zrušeno";
    public override string Delegated => "Delegováno";
    public override string Succeeded => "Úspěch";
    public override string Failed => "Selhal";
    public override string TimedOut => "Vypršel čas";
    public override string Queued => "Ve frontě";
    public override string Verified => "ověřeno";
    public override string VerifyFailed => "ověření selhalo";
    public override string NoVerify => "bez ověření";
    public override string StopMaxAttempts => "Vyčerpán počet pokusů";
    public override string StopVerifyFailed => "Ověření selhalo";
    public override string StopWorktreeFailed => "Worktree selhal";
    public override string StopOpenCodeFailed => "OpenCode selhal";
    public override string StopTimeout => "Běhu vypršel čas";
    public override string StopCancelled => "Zrušeno";
    public override string StopHumanBlocked => "Konfigurace zablokována";
    public override string StopEmptyDiff => "Prázdný diff";
    public override string StopSessionDirectory => "Adresář relace";
    public override string StopReviewMergeFailed => "Sloučení selhalo";
    public override string StopAutonomySessionEnded => "Autonomní relace skončila";
    public override string StopReviewCheckoutNotReady => "Checkout není připraven";
    public override string StopReviewerConfigFailed => "Konfigurace recenze zablokována";
    public override string StopReviewFeedbackSplit => "Zpětná vazba recenzenta uvízla - rozděleno";
    public override string StopReviewFeedbackStalled => "Zpětná vazba recenzenta uvízla";
    public override string StopSuperseded => "Nahrazeno";
    public override string StopNone => "Zastaveno";
    public override string StopOther => "Blokováno";
    public override string Stopped => "Zastaveno";
    public override string Live => "Živě";
    public override string Paused => "Pozastaveno";
    public override string NoRead => "Bez čtení";
    public override string Unknown => "Neznámé";

    public override string TaskLabel(WorkItemStatus status) => status switch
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

    public override string LoopLabel(LoopStatus status) => status switch
    {
        LoopStatus.Running => Running,
        LoopStatus.Paused => Paused,
        _ => Stopped
    };

    public override string AutonomyLabel(AutonomySessionStatus status) => status switch
    {
        AutonomySessionStatus.Planned => "Naplánováno",
        AutonomySessionStatus.Running => Running,
        AutonomySessionStatus.WaitingForDecision => "Čeká na rozhodnutí",
        AutonomySessionStatus.Completed => Done,
        AutonomySessionStatus.Failed => Error,
        AutonomySessionStatus.Cancelled => Cancelled,
        AutonomySessionStatus.Skipped => "Přeskočeno",
        _ => status.ToString()
    };

    public override string RunLabel(RunStatus status) => status switch
    {
        RunStatus.Starting => Starting,
        RunStatus.Running => Running,
        RunStatus.WaitingForApproval => "Čeká na schválení",
        RunStatus.Succeeded => Succeeded,
        RunStatus.Failed => Failed,
        RunStatus.TimedOut => TimedOut,
        RunStatus.Cancelled => Cancelled,
        _ => status.ToString()
    };

    public override string AgentLabel(AgentState state) => state switch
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

public sealed class CzechRoleText : RoleText
{
    public override string Display(string? roleName) => roleName switch
    {
        "Orchestrator" => "Orchestrátor",
        "Programmer" => "Programátor",
        "Designer" => "Designér",
        "Reviewer" => "Recenzent",
        "QA" => "QA",
        _ => roleName ?? string.Empty
    };

    public override string Orchestrator => "Orchestrátor";
    public override string Programmer => "Programátor";
    public override string Designer => "Designér";
    public override string Reviewer => "Recenzent";
    public override string QA => "QA";
}

public sealed class CzechTeamText : TeamText
{
    public override string Title => "Týmy";
    public override string Subtitle => "Skupiny agentů a rolí v tomto projektu";
    public override string New => "Nový tým";
    public override string Name => "Název týmu";
    public override string Slug => "Slug";
    public override string SlugHint => "Malá písmena, číslice a pomlčky. Později je nelze změnit.";
    public override string Color => "Barva";
    public override string Description => "Popis";
    public override string DescriptionPlaceholder => "Co tento tým zajišťuje (nepovinné)";
    public override string Preset => "Předvolba";
    public override string PresetDevelopment => "Vývoj";
    public override string PresetMarketing => "Marketing";
    public override string PresetHr => "Lidské zdroje";
    public override string PresetAccounting => "Účetnictví";
    public override string PresetCustom => "Vlastní";
    public override string DefaultBadge => "Výchozí";
    public override string ArchivedBadge => "Archivováno";
    public override string Edit => "Upravit tým";
    public override string Archive => "Archivovat tým";
    public override string Restore => "Obnovit tým";
    public override string Delete => "Smazat tým";
    public override string Save => "Uložit tým";
    public override string Cancel => "Zrušit";
    public override string DeleteTitle => "Smazat tým „{0}“?";
    public override string DeleteWarning => "Tým bude trvale smazán. Týmy s agenty, úkoly, rolemi nebo navýšeními smazat nelze; místo toho je archivujte.";
    public override string DeleteNameLabel => "Potvrďte napsáním názvu týmu";
    public override string DeleteConfirm => "Trvale smazat tým";
    public override string DeleteNameMismatch => "Název nesouhlasí. Nic nebylo smazáno.";
    public override string Loading => "Načítání týmů…";
    public override string Empty => "Zatím žádné týmy. Vytvořte první tým.";
    public override string Roles => "Role týmu";
    public override string RolesEmpty => "Tým zatím nemá žádné role.";
    public override string RolesLoading => "Načítání rolí…";
    public override string NewRole => "Nová role";
    public override string NoAgents => "V tomto týmu nejsou žádní agenti.";
    public override string ArchivedHint => "Tým je archivovaný. Nová práce, nábor a změny rolí jsou pozastaveny.";
    public override string SharedLibrary => "Sdílená knihovna";
    public override string SharedLibraryHint => "Role dostupné všem týmům ve všech projektech.";
    public override string SharedRolesEmpty => "Žádné sdílené role.";
    public override string AdminOnly => "Pouze správce";
    public override string ScopeTeam => "Role týmu";
    public override string ScopeShared => "Sdílená role";
    public override string MoveAgent => "Přesunout do týmu";
    public override string MoveAgentTitle => "Přesunout agenta {0} do jiného týmu";
    public override string MoveAgentBusy => "Agent právě běží nebo je rezervovaný pro úkol.";
    public override string MoveAgentTemporary => "Dočasný agent patří svému navýšení.";
    public override string AgentTeam => "Tým";
    public override string HireInto => "Nabrat do týmu";
    public override string RoleName => "Název role";
    public override string RoleAgentName => "Název agenta v OpenCode";
    public override string RoleModel => "Model (nepovinné)";
    public override string RolePrompt => "Systémový prompt";
    public override string RolePermissions => "Oprávnění (JSON)";
    public override string RoleScope => "Rozsah";
    public override string RoleSave => "Uložit roli";
    public override string RoleDelete => "Smazat roli";
    public override string RoleDeleteTitle => "Smazat roli „{0}“?";
    public override string RoleDeleteBlocked => "Role má agenty nebo historii běhů, a proto ji nelze smazat.";
    public override string RolesHeader => "Role";
    public override string AgentsHeader => "Agenti";
    public override string AgentCount(int count) => count switch
    {
        1 => "1 agent",
        >= 2 and <= 4 => $"{count} agenti",
        _ => $"{count} agentů"
    };
    public override string RoleCount(int count) => count switch
    {
        1 => "1 role",
        >= 2 and <= 4 => $"{count} role",
        _ => $"{count} rolí"
    };
    public override string TaskCount(int count) => count switch
    {
        1 => "1 aktivní úkol",
        >= 2 and <= 4 => $"{count} aktivní úkoly",
        _ => $"{count} aktivních úkolů"
    };
    public override string Capacity(int busy, int total) => total switch
    {
        1 => $"{busy} zaneprázdněno / 1 agent",
        >= 2 and <= 4 => $"{busy} zaneprázdněno / {total} agenti",
        _ => $"{busy} zaneprázdněno / {total} agentů"
    };
    public override string RetainedAgents(int count) => count switch
    {
        1 => "1 pozdržený dočasný agent",
        >= 2 and <= 4 => $"{count} pozdržení dočasní agenti",
        _ => $"{count} pozdržených dočasných agentů"
    };
}

public sealed class CzechKnowledgeText : KnowledgeText
{
    public override string ProjectPageTitle => "AgentAtrium — Znalosti projektu";
    public override string RolePageTitle => "AgentAtrium — Znalosti role";
    public override string InboxPageTitle => "AgentAtrium — Schránka návrhů";
    public override string EntryPageTitle => "AgentAtrium — Záznam znalostí";
    public override string ProposalPageTitle => "AgentAtrium — Návrh znalostí";
    public override string ProjectHeading => "Znalosti projektu";
    public override string RoleHeading => "Znalosti role";
    public override string InboxHeading => "Schránka návrhů";
    public override string ProjectSubtitle =>
        "Kurátorovaná doporučení vkládaná do každého běhu v tomto projektu. Používají se jen schválené záznamy.";
    public override string RoleSubtitle =>
        "Doporučení vkládaná jen agentům s vybranou rolí.";
    public override string InboxSubtitle =>
        "Nové záznamy a úpravy čekající na rozhodnutí. Rozhodnutí nezmění živý záznam, dokud není schváleno.";
    public override string Floor => "Podlaží 01 / Znalosti";
    public override string ProjectContext => "Projekt";
    public override string RoleKnowledgeFor => "Znalosti role: {0}";
    public override string NavAria => "Sekce znalostí";
    public override string NavProject => "Znalosti projektu";
    public override string NavRoles => "Znalosti role";
    public override string NavInbox => "Schránka návrhů";
    public override string BackToProject => "Zpět na znalosti projektu";
    public override string BackToInbox => "Zpět do schránky návrhů";

    public override string NewEntry => "Nový záznam";
    public override string NewRoleEntry => "Nový záznam role";
    public override string OpenInbox => "Schránka návrhů";
    public override string SubmitProposal => "Odeslat k revizi";
    public override string SaveAndApprove => "Uložit a schválit";
    public override string ProposeEdit => "Navrhnout úpravu";
    public override string EditProposal => "Upravit návrh";
    public override string Approve => "Schválit";
    public override string Reject => "Odmítnout";
    public override string Withdraw => "Stáhnout";
    public override string Pin => "Připnout";
    public override string Unpin => "Odepnout";
    public override string ConfirmReview => "Potvrdit revizi";
    public override string Archive => "Archivovat";
    public override string Restore => "Obnovit";
    public override string Supersede => "Nahradit";
    public override string Review => "Zkontrolovat";
    public override string OpenEntry => "Otevřít záznam";
    public override string OpenSource => "Otevřít zdroj";
    public override string ClearFilters => "Zrušit filtry";
    public override string Retry => "Zkusit znovu";
    public override string BackToCurrent => "Zpět na aktuální verzi";
    public override string UpdateProposal => "Aktualizovat návrh";
    public override string CreateNewProposal => "Vytvořit nový návrh";

    public override string StatusApproved => "Schváleno";
    public override string StatusReviewDue => "K revizi";
    public override string StatusArchived => "Archivováno";
    public override string StatusSuperseded => "Nahrazeno";
    public override string StatusPinned => "Připnuto";
    public override string StatusPending => "Čeká na revizi";
    public override string StatusRejected => "Odmítnuto";
    public override string StatusWithdrawn => "Staženo";
    public override string StatusStale => "Zastaralé";
    public override string StatusNew => "Nový záznam";
    public override string StatusEdit => "Úprava";
    public override string ActorHuman => "Člověk";
    public override string ActorAgent => "Agent";

    public override string SearchPlaceholder => "Hledat v názvu, textu, štítcích nebo zdroji";
    public override string SearchAria => "Hledat znalosti";
    public override string ClearSearch => "Vymazat hledání";
    public override string FilterStatus => "Stav";
    public override string FilterScope => "Rozsah";
    public override string FilterRole => "Role";
    public override string FilterSort => "Řadit";
    public override string FilterAll => "Vše";
    public override string FilterClear => "Zrušit";
    public override string Filters => "Filtry";
    public override string ShowFilters => "Zobrazit filtry";
    public override string HideFilters => "Skrýt filtry";
    public override string SortDefault => "Připnuté, pak k revizi, pak nejnovější";
    public override string SortReviewDue => "Nejprve k revizi";
    public override string SortUpdated => "Nedávno upravené";
    public override string SortTitle => "Název A–Z";
    public override string SortOldest => "Nejstarší první";
    public override string SortNewest => "Nejnovější první";
    public override string ResultsCount => "Výsledky: {0}";
    public override string PageOf => "Strana {0} z {1}";
    public override string Previous => "Předchozí";
    public override string Next => "Další";
    public override string RoleSelectorAria => "Vyberte roli";
    public override string RoleAgentCount => "Agentů: {0}";
    public override string StatApproved => "Schváleno";
    public override string StatReviewDue => "K revizi";
    public override string StatPinned => "Připnuto";
    public override string StatPending => "Čekající";
    public override string StatProposals => "Čeká na revizi";
    public override string StatProposalsHint => "Návrhy projektu i role";
    public override string StatNew => "Nové záznamy";
    public override string StatEdits => "Úpravy";
    public override string StatStale => "Zastaralé";

    public override string EmptyProject =>
        "Zatím žádné znalosti projektu. Přidejte první záznam, aby každý běh začínal se stejným kontextem.";
    public override string EmptyRole => "Pro roli {0} zatím nejsou žádné znalosti.";
    public override string EmptyFiltered => "Žádné záznamy neodpovídají filtrům.";
    public override string EmptyArchived => "Žádné archivované záznamy.";
    public override string EmptyReviewDue => "Nic k revizi.";
    public override string EmptyInbox => "Žádné návrhy nečekají na rozhodnutí.";
    public override string EmptyInboxFiltered => "Žádné návrhy neodpovídají filtrům.";
    public override string EmptyVersions => "Zatím žádné schválené verze.";
    public override string EmptySource => "Zdroj není zaznamenán.";
    public override string EmptyCitations => "Do tohoto běhu nebyly vloženy žádné uložené znalosti.";
    public override string CitationNotRecorded => "Citace pro tento běh nebyly zaznamenány.";
    public override string EmptyHistory => "Nejsou zaznamenány žádné návrhy.";
    public override string LoadFailed => "Znalosti se nepodařilo načíst.";
    public override string LoadFailedDb => "Znalosti se nepodařilo načíst z databáze.";
    public override string EntryNotFound =>
        "Tento záznam znalostí neexistuje nebo k němu nemáte přístup.";
    public override string ProposalNotFound =>
        "Tento návrh neexistuje nebo k němu nemáte přístup.";
    public override string RoleNotFound => "Tato role v projektu neexistuje.";
    public override string ProjectNotFound =>
        "Tento projekt neexistuje nebo k němu nemáte přístup.";
    public override string SaveFailed => "Návrh se nepodařilo uložit.";
    public override string DecisionFailed => "Rozhodnutí se nepodařilo uložit.";
    public override string ActionFailed => "Akci se nepodařilo dokončit.";
    public override string ConflictReload => "Někdo jiný změnil tento záznam. Načtěte stránku znovu a zkuste to.";
    public override string StaleProposal =>
        "Tento záznam se změnil po napsání návrhu. Před rozhodnutím návrh aktualizujte.";
    public override string Forbidden => "K této akci nemáte oprávnění.";
    public override string Curation => "Kurátorství";
    public override string AdminOnly => "Tuto akci může provést jen administrátor.";
    public override string ReviewerOnly => "O návrzích může rozhodnout jen recenzent nebo administrátor.";
    public override string AgentNoDecision
 => "Agenti nemohou schvalovat ani odmítat návrhy znalostí.";
    public override string RefreshFailed => "Obnovení selhalo. Zobrazuji poslední platný výsledek.";
    public override string CitationLoadFailed => "Vložené znalosti se nepodařilo načíst.";
    public override string CitationRetry => "Znovu načtěte běh a zkuste to znovu.";
    public override string ProjectArchived =>
        "Tento projekt je archivovaný. Znalosti jsou až do obnovení projektu jen pro čtení.";
    public override string NoProject =>
        "Zatím není uložen žádný projekt. Znalosti jsou dostupné po vytvoření prvního projektu.";
    public override string AccessDenied => "K tomuto projektu nemáte přístup.";

    public override string EntryEyebrow => "Záznam znalostí";
    public override string Scope => "Rozsah";
    public override string ScopeProject => "Projekt";
    public override string ScopeRole => "Role";
    public override string Version => "Verze";
    public override string VersionNumber => "Verze {0}";
    public override string CurrentVersion => "Aktuální verze";
    public override string ViewingVersion => "Prohlížíte verzi {0} z {1}. Toto není živá verze.";
    public override string Body => "Text";
    public override string MissingBody => "Tato verze nemá text.";
    public override string Source => "Zdroj";
    public override string SourceKind => "Druh zdroje";
    public override string SourceManual => "Ručně";
    public override string SourceTask => "Úkol";
    public override string SourceRun => "Běh";
    public override string SourceTaskLink => "Úkol: {0}";
    public override string SourceRunLink => "Běh: {0}";
    public override string SourceTaskMissing => "Zdrojový úkol už neexistuje.";
    public override string SourceRunMissing => "Zdrojový běh už neexistuje.";
    public override string Tags => "Štítky";
    public override string NoTags => "Bez štítků.";
    public override string ReviewAfter => "Revize po";
    public override string ReviewDueBanner =>
        "Revize je splatná {0}. Potvrďte, že záznam je stále správný, nebo navrhněte úpravu.";
    public override string ReviewDueShort => "K revizi {0}";
    public override string ReviewNoDate => "Revize není naplánována.";
    public override string ReviewConfirmed => "Revize potvrzena. Další revize: {0}.";
    public override string ReviewConfirmedNoDate => "Revize potvrzena. Další revize není naplánována.";
    public override string ConfirmReviewTitle => "Potvrďte, že záznam je stále správný";
    public override string ConfirmReviewBody =>
        "Tímto se zaznamená lidská revize v aktuálním čase. Nastavte datum další revize, nebo jej nechte prázdné.";
    public override string NextReviewDate => "Datum další revize (nepovinné)";
    public override string ReviewNote => "Poznámka k revizi (nepovinné)";
    public override string Confirm => "Potvrdit";
    public override string VersionHistory => "Historie verzí";
    public override string VersionHistoryHint =>
        "Schválené verze jsou neměnné. Každé rozhodnutí si zachovává autora a čas.";
    public override string VersionApprovedAt => "Schváleno {0}, {1}";
    public override string VersionView => "Zobrazit verzi";
    public override string VersionCurrentBadge => "Aktuální";
    public override string ProposalHistory => "Historie návrhů";
    public override string ProposalHistoryHint => "Odeslané a rozhodnuté návrhy tohoto záznamu.";
    public override string SubmittedAt => "Odesláno {0}, {1}";
    public override string DecidedAt => "Rozhodnuto {0}, {1}";
    public override string DecisionNote => "Poznámka k rozhodnutí";
    public override string SupersededBy => "Nahrazeno záznamem {0}";
    public override string Supersedes => "Nahrazuje {0}";
    public override string ArchivedAt => "Archivováno {0}, {1}";
    public override string PinnedAt => "Připnuto {0}, {1}";
    public override string CreatedAt => "Vytvořeno {0}";
    public override string UpdatedAt => "Upraveno {0}";
    public override string CreatedBy => "Vytvořil {0}";
    public override string ApprovedBy => "Schválil {0}";
    public override string CreatedLabel => "Vytvořeno";
    public override string ApprovedLabel => "Schválil";

    public override string EditorNewTitle => "Nový záznam znalostí";
    public override string EditorEditTitle => "Upravit záznam znalostí";
    public override string EditorProposalTitle => "Navrhnout úpravu";
    public override string TitleLabel => "Název";
    public override string TitlePlaceholder => "Krátké a konkrétní doporučení";
    public override string BodyLabel => "Text (Markdown)";
    public override string BodyHint =>
        "Pouze Markdown. Surové HTML, obrázky a vložený obsah se nevykreslují.";
    public override string WriteTab => "Psát";
    public override string PreviewTab => "Náhled";
    public override string PreviewEmpty => "Zatím není co zobrazit.";
    public override string ScopeHint =>
        "Znalosti projektu se vkládají do každého běhu. Znalosti role se vkládají jen agentům s vybranou rolí.";
    public override string ScopeImmutable =>
        "Rozsah a roli nelze po schválení změnit. Vytvořte nový záznam a tento nahraďte.";
    public override string RoleHint =>
        "Znalosti role sdílí každý agent s touto rolí v tomto projektu.";
    public override string TagsHint => "Nejvýše 10 štítků. Malá písmena, čísla a pomlčky.";
    public override string AddTag => "Přidat štítek";
    public override string RemoveTag => "Odebrat štítek {0}";
    public override string TagPlaceholder => "např. nasazení";
    public override string SourceHint =>
        "Odkud tyto znalosti pocházejí. Zdroj zůstane na záznamu propojený.";
    public override string SelectTask => "Vyberte úkol";
    public override string SelectRun => "Vyberte běh";
    public override string NoTasks => "Tento projekt nemá žádné úkoly.";
    public override string NoTaskMatches => "Žádné úkoly neodpovídají.";
    public override string NoRuns => "Tento úkol nemá žádné běhy.";
    public override string TaskFilterPlaceholder => "Hledat úkoly";
    public override string ReviewAfterHint =>
        "Datum revize připomíná člověku, aby záznam znovu zkontroloval. Stav se tím automaticky nemění.";
    public override string Review90 => "90 dní";
    public override string ReviewYear => "1 rok";
    public override string ReviewNone => "Bez revize";
    public override string ValidationTitle => "Název je povinný a může mít nejvýše 120 znaků.";
    public override string ValidationBody => "Text je povinný a může mít nejvýše 20 000 znaků.";
    public override string ValidationTags =>
        "Použijte nejvýše 10 štítků o délce 1–32 znaků: malá písmena, čísla nebo pomlčky.";
    public override string ValidationTask => "Vyberte úkol pro zdroj typu úkol.";
    public override string ValidationRun => "Vyberte běh pro zdroj typu běh.";
    public override string ValidationReviewAfter => "Datum revize musí být dnešní nebo pozdější.";
    public override string ValidationRole => "Vyberte roli pro znalosti role.";
    public override string UnsavedTitle => "Zahodit změny?";
    public override string UnsavedBody => "Tento záznam má neuložené změny.";
    public override string UnsavedReasonBody => "Důvod odmítnutí nebyl uložen.";
    public override string Discard => "Zahodit";
    public override string KeepEditing => "Pokračovat v úpravách";

    public override string ProposalNewTitle => "Návrh nového záznamu";
    public override string ProposalEditTitle => "Návrh úpravy záznamu {0}";
    public override string ProposalEyebrow => "Návrh znalostí";
    public override string ProposedBy => "Navrhl {0}";
    public override string CurrentContent => "Aktuální";
    public override string ProposedContent => "Navržené";
    public override string MetadataChanges => "Změny metadat";
    public override string NoMetadataChanges => "Žádné změny metadat.";
    public override string ProposalStaleBanner =>
        "Tento záznam se změnil po napsání návrhu. Návrh nelze schválit, dokud nebude aktualizován.";
    public override string ProposalDecidedApproved => "Tento návrh byl schválen. Záznam je živý.";
    public override string ProposalDecidedRejected => "Tento návrh byl odmítnut. Živý záznam se nezměnil.";
    public override string ProposalDecidedWithdrawn => "Tento návrh byl stažen. Živý záznam se nezměnil.";
    public override string ApproveProposalTitle => "Schválit návrh";
    public override string ApproveProposalBody =>
        "Tím se použije navržený obsah a vytvoří se verze {0}.";
    public override string RejectProposalTitle => "Odmítnout návrh";
    public override string RejectProposalBody => "Návrh zůstane v historii. Živý záznam se nezmění.";
    public override string RejectReason => "Důvod odmítnutí";
    public override string RejectReasonHint => "3–500 znaků. Navrhovatel tento důvod uvidí.";
    public override string RejectReasonRequired => "Zadejte důvod o délce 3–500 znaků.";
    public override string WithdrawProposalTitle => "Stáhnout návrh";
    public override string WithdrawProposalBody =>
        "Návrh nebude zkontrolován. Můžete odeslat nový.";
    public override string UpdateProposalTitle => "Aktualizovat návrh";
    public override string UpdateProposalBody =>
        "Aktuální návrh bude nahrazen novým návrhem vycházejícím z aktuálního záznamu.";

    public override string ArchiveTitle => "Archivovat záznam znalostí";
    public override string ArchiveBody =>
        "Záznam se přestane vkládat do nových běhů. Existující citace a historie zůstanou čitelné. Administrátor jej může obnovit.";
    public override string ArchiveConfirmLabel => "Pro potvrzení napište název záznamu: {0}";
    public override string ArchiveConfirm => "Archivovat záznam";
    public override string ArchiveDone => "Záznam byl archivován.";
    public override string RestoreTitle => "Obnovit záznam znalostí";
    public override string RestoreBody => "Záznam bude znovu živý a bude se vkládat do nových běhů.";
    public override string RestoreConfirm => "Obnovit záznam";
    public override string RestoreDone => "Záznam byl obnoven.";
    public override string SupersedeTitle => "Nahradit záznam znalostí";
    public override string SupersedeBody =>
        "Vyberte schválený záznam, který tento nahradí. Starý záznam se přestane vkládat, ale zůstane v historii.";
    public override string Successor => "Nástupnický záznam";
    public override string NoSuccessor =>
        "V tomto rozsahu není žádný schválený záznam. Nejprve schvalte náhradu.";
    public override string SupersedeReason => "Důvod (nepovinné)";
    public override string SupersedeConfirmLabel => "Pro potvrzení napište název záznamu: {0}";
    public override string SupersedeConfirm => "Nahradit záznam";
    public override string SupersedeDone => "Záznam byl nahrazen.";
    public override string ArchivedBanner =>
        "Archivováno {0}, {1}. Tento záznam se nevkládá do nových běhů.";
    public override string SupersededBanner =>
        "Nahrazeno záznamem {0} dne {1}. Historické citace stále ukazují sem.";

    public override string CitationsHeading => "Znalosti použité v tomto běhu";
    public override string CitationsHint =>
        "Citace jsou snímky. Pozdější úprava nebo archivace tento běh nepřepíše.";
    public override string CitationsCount => "Citace: {0}";
    public override string CitationMarker => "Citace {0}";
    public override string CitationVersion => "v{0}";
    public override string CitationStale => "Revize byla splatná {0}";
    public override string CitationSuperseded => "Od tohoto běhu nahrazeno záznamem {0}";
    public override string CitationArchived => "Od tohoto běhu archivováno";
    public override string CitationChanged => "Záznam se od tohoto běhu změnil";
    public override string SettingsRoleLink => "Znalosti";
    public override string SettingsRoleLinkAria => "Otevřít znalosti role {0}";
    public override string SettingsRoleCount => "Schváleno: {0}";
    public override string SettingsRolePending => "Čeká: {0}";
    public override string BoardButton => "Znalosti";
    public override string BoardButtonAria => "Otevřít znalosti projektu";
    public override string BoardProposalCount => "Návrhy: {0}";
    public override string TaskKnowledgeHeading => "Znalosti z tohoto úkolu";
    public override string TaskKnowledgeCount => "Záznamy: {0}";
    public override string TaskKnowledgeEmpty => "Z tohoto úkolu zatím nebyly zaznamenány žádné znalosti.";
    public override string TaskKnowledgePropose => "Navrhnout znalost";

    public override string ProposalSubmitted => "Návrh byl odeslán k revizi.";
    public override string EntryApproved => "Záznam byl schválen.";
    public override string ProposalRejected => "Návrh byl odmítnut.";
    public override string ProposalWithdrawn => "Návrh byl stažen.";
    public override string EntryPinned => "Záznam byl připnut.";
    public override string EntryUnpinned => "Záznam byl odepnut.";
    public override string EditProposed => "Úprava byla odeslána k revizi.";
    public override string VersionApplied => "Verze {0} je nyní živá.";
    public override string Loading => "Načítání znalostí…";
    public override string LoadingInbox => "Načítání návrhů…";
    public override string LoadingEntry => "Načítání záznamu…";
    public override string LoadingCitations => "Načítání vložených znalostí…";
    public override string SearchShortcut => "Stiskněte / pro hledání";

    public override string PageTitle => "Znalosti";
    public override string Kicker => "Patro 01 / Znalosti";
    public override string Heading => "Směrnice znalostí";
    public override string Subtitle => "Směrnice projektu a rolí, které se vkládají do každého běhu. Tyto dokumenty spravuje důvěryhodný auto-kurátor Orchestrátoru; člověk je může upravit nebo vypnout.";
    public override string TabProject => "Projekt";
    public override string Active => "Aktivní";
    public override string Author => "Autor";
    public override string Updated => "Aktualizováno";
    public override string SourceAutoCurator => "Auto-kurátor Orchestrátoru";
    public override string SourceHuman => "Úprava člověkem";
    public override string Citations => "Citace";
    public override string CitationCount => "Použito v {0} bězích";
    public override string StableKey => "Klíč";
    public override string LegacyApprovedByLabel => "Schválil";
    public override string Stale => "Revize po termínu";
    public override string Edit => "Upravit směrnici";
    public override string Disable => "Vypnout";
    public override string DisableHint => "Vypnutím se směrnice přestane vkládat do dalšího promptu. Řádek a jeho citace zůstávají jako historie.";
    public override string EditTitle => "Název";
    public override string EditBody => "Tělo";
    public override string EditHint => "Pouze krátké odrážky: nejvýše 12 odrážek a 4 KB. Tělo s tajemstvím bude odmítnuto.";
    public override string Save => "Uložit směrnici";
    public override string Saving => "Ukládám…";
    public override string Cancel => "Zrušit";
    public override string Saved => "Směrnice uložena. Další běh použije nový text.";
    public override string LegacySaveFailed => "Směrnici se nepodařilo uložit.";
    public override string SecretRefused => "Směrnice obsahuje možná tajemství, a proto nebyla uložena.";
    public override string Disabled => "Směrnice vypnuta. Další prompt ji už nevloží.";
    public override string DisableFailed => "Směrnici se nepodařilo vypnout.";
    public override string LegacyLoadFailed => "Směrnice znalostí se nepodařilo načíst.";
    public override string NotFound => "Tento projekt nemá stránku znalostí, nebo ji nemůžete číst.";
    public override string LegacyForbidden => "Pro tento projekt nemáte oprávnění měnit směrnice znalostí.";
    public override string ReadOnlyArchived => "Tento projekt je archivovaný. Směrnice znalostí jsou pouze historie ke čtení.";
    public override string RoleNotConfigured => "Tento projekt nemá v knihovně rolí roli {0}, takže zatím neexistuje směrnice role.";
    public override string EmptyTitle => "Zatím žádná aktivní směrnice";
    public override string EmptyHint => "Důvěryhodný auto-kurátor Orchestrátoru tento dokument zapíše po dokončení úkolu nebo po odmítnutí běhu recenzentem. Nikdy nezapisuje libovolné klíče ani neomezený text.";
    public override string RecentRevisions => "Nedávné revize";
    public override string NoRevisions => "Zatím nejsou zaznamenány žádné revize.";
    public override string Proposals => "Navržené znalosti";
    public override string ProposalsHint => "Lekce navržené programátory a recenzenty zde čekají na člověka. Do promptu se nevkládají.";
    public override string NoProposals => "Žádné navržené znalosti nečekají.";
    public override string OpenFromSettings => "Otevřít znalosti";
    public override string ProposalsCount => "Čeká {0}";
}


public sealed class CzechMessagesText : MessagesText
{
    public override string PriorityNoProject => "Prioritu nelze uložit, protože nástěnka nemá projekt.";
    public override string PriorityNotSaved => "Priorita se neuložila. Zkuste znovu.";
    public override string PrioritySet => "Priorita nastavena na P{0}. Nástěnka byla znovu načtena.";
    public override string PrioritySetNoRead => "Priorita nastavena na P{0}. Nástěnku se nepodařilo znovu načíst.";
    public override string PriorityFailed => "Priorita se neuložila: {0}";
    public override string RunGone => "Poslední běh už v databázi není.";
    public override string RunEvidenceFailed => "Důkazy běhu se nepodařilo načíst: {0}";
    public override string LatestRunNotFound => "Poslední běh už v databázi není.";
    public override string SettingsNotRegistered => "Nastavení projektu není zaregistrováno.";
    public override string TaskRetryFailed => "Úkol se nepodařilo zkusit znovu.";
    public override string TaskRetried => "Zkouším znovu \"{0}\" · úkol je zpět ve frontě připravených.";
    public override string TaskRetriedLoop => "Zkouším znovu \"{0}\" · úkol je zpět ve frontě připravených a smyčka projektu se znovu spustila.";
    public override string TaskRetryFailedDetail => "Úkol se nepodařilo zkusit znovu: {0}";
    public override string TaskResolved => "Vyřešeno \"{0}\" · úkol je zpět ve frontě připravených.";
    public override string TaskResolvedLoop => "Vyřešeno \"{0}\" · úkol je zpět ve frontě připravených a smyčka projektu se znovu spustila.";
    public override string TaskCancelled => "Zrušeno \"{0}\" · větev a pracovní strom se pro audit zachovají.";
    public override string TaskCancelFailed => "Úkol se nepodařilo zrušit.";
    public override string TaskCancelFailedDetail => "Úkol se nepodařilo zrušit: {0}";
    public override string TaskCancelOnlyBlocked => "Zrušit lze jen blokovaný úkol; tento úkol je {0}.";
    public override string TaskCancelChanged => "Úkol se změnil během rušení; načtěte znovu a zkuste to.";
    public override string CouldNotReadProject => "Projekt se nepodařilo načíst.";
    public override string CouldNotReadProjects => "Projekty se nepodařilo načíst.";
    public override string CouldNotReadRun => "Běh se nepodařilo načíst.";
    public override string CouldNotReadSettings => "Nastavení se nepodařilo načíst.";
    public override string CouldNotReadWorkers => "Registr workerů se nepodařilo načíst.";
    public override string InvalidInput => "Zkontrolujte zvýrazněná pole a zkuste znovu.";
    public override string NotAllowed => "Tato akce není povolena.";
    public override string SaveFailed => "Změnu se nepodařilo uložit. Zkuste znovu.";
    public override string ValidationNameRequired => "Název je povinný.";
    public override string ValidationRepoRequired => "Cesta k repozitáři je povinná.";
    public override string ValidationBranchRequired => "Výchozí větev je povinná.";
    public override string ValidationBudget => "Rozpočet musí být nula nebo více.";
    public override string ValidationDailyBudget => "Denní rozpočet musí být nula nebo více.";
    public override string ValidationPriority => "Priorita musí být mezi 1 a 5.";
    public override string ValidationTitleRequired => "Název úkolu je povinný.";
    public override string ValidationMessageRequired => "Nejprve napište zprávu pro Arii.";
    public override string ValidationAgentName => "Zobrazované jméno agenta je povinné.";
    public override string ValidationInitials => "Iniciály jsou povinné.";
    public override string ValidationRoleRequired => "Vyberte roli.";
    public override string ValidationWorkerName => "Název workera je povinný.";
    public override string ValidationReviewerRole => "Role recenzenta je povinná.";
    public override string SampleText => "Text";
    public override string PriorityRange => "Priorita musí být mezi 1 (nejvyšší) a 5.";
    public override string TaskGone => "Tento úkol už v projektu neexistuje.";
    public override string TaskTerminalPriority => "Hotové a zrušené úkoly nelze přeřadit.";
    public override string TaskTitleInvalid => "Název je povinný a může mít nejvýše 200 znaků.";
    public override string TaskDescriptionInvalid => "Popis je povinný a může mít nejvýše 4000 znaků.";
    public override string TaskAcceptanceInvalid => "Kritéria přijetí jsou povinná a mohou mít nejvýše 2000 znaků.";
    public override string TaskMaxAttemptsInvalid => "Maximální počet pokusů musí být mezi 1 a 10.";
    public override string BudgetNotNegative => "Rozpočet úkolu musí být nula nebo více; prázdné pole znamená bez limitu.";
    public override string ProjectGone => "Projekt už neexistuje.";
    public override string RoleGone => "Vybraná role neexistuje.";
    public override string RoleMissingAgent => "Vybraná role nemá v tomto projektu agenta. Nejprve přidejte agenta pro roli.";
    public override string IntakeMessageInvalid => "Požadavek je povinný a může mít nejvýše {0} znaků.";
    public override string IntakeAttachmentTotal => "Přílohy překračují limit 10 MB celkem / 5 MB na soubor.";
    public override string IntakeAttachmentHeading => "Přílohy (vzhledem k repozitáři):";
    public override string NoOrchestrator => "Tento projekt nemá agenta Orchestrátor. Nejprve přidejte agenta pro roli Orchestrátor.";
    public override string AttachmentPathEscaped => "Cesta přílohy unikla mimo repozitář projektu.";
    public override string WorkerOffline => "Worker projektu je offline: {0}";
    public override string WorkerStoreFailed => "Worker nemohl přílohu uložit: {0}";
    public override string WorkerTimedOut => "Workerovi vypršel čas při ukládání přílohy: {0}";
    public override string OrchestratorWorkerOffline => "Worker orchestrátora je offline: {0}";
    public override string OrchestratorWorkerStoreFailed => "Worker orchestrátora nemohl přílohu uložit: {0}";
    public override string OrchestratorWorkerTimedOut => "Workerovi orchestrátora vypršel čas při ukládání přílohy: {0}";
    public override string AttachmentStoreFailed => "Přílohu se nepodařilo uložit: {0}";
    public override string ProjectNameInvalid => "Název projektu je povinný a může mít nejvýše {0} znaků.";
    public override string RepositoryPathInvalid => "Cesta k repozitáři je povinná a může mít nejvýše {0} znaků.";
    public override string DefaultBranchInvalid => "Výchozí větev je povinná a může mít nejvýše {0} znaků.";
    public override string CommandTooLong => "Příkaz může mít nejvýše {0} znaků.";
    public override string WorktreeRootTooLong => "Kořen worktree může mít nejvýše {0} znaků.";
    public override string BudgetsNegative => "Rozpočty nesmí být záporné.";
    public override string ReviewerRoleRequired => "Role recenzenta je povinná.";
    public override string ProjectNameTaken => "Jiný projekt už se jmenuje '{0}'.";
    public override string ReviewerRoleMissing => "Role recenzenta '{0}' neexistuje.";
    public override string ReviewerRoleNoAgent => "Role recenzenta '{0}' nemá název agenta v OpenCode.";
    public override string DefaultWorkerInvalid => "Vybraný výchozí worker neexistuje nebo je odvolaný.";
    public override string ChooseExistingRole => "Pro nového agenta vyberte existující roli.";
    public override string RoleNoOpenCodeAgent => "Role '{0}' nemá název agenta v OpenCode. Nastavte ho nejprve v knihovně rolí.";
    public override string AgentNameInvalid => "Název agenta je povinný a může mít nejvýše {0} znaků.";
    public override string AgentNameTaken => "V soupisce už je agent jménem '{0}'. Vyberte jiné jméno.";
    public override string AgentLookInvalid => "Vyberte jeden z dostupných vzhledů agenta.";
    public override string AgentModelInvalid => "Model agenta musí být platná reference modelu OpenCode, nebo prázdný pro model role.";
    public override string AgentGone => "Agent už v tomto projektu neexistuje.";
    public override string AgentHasHistory => "Tento agent má historii běhů a nelze ho smazat. Přejmenujte ho nebo ho nechte nečinný.";
    public override string AgentMinimum => "Projekt potřebuje alespoň jednoho agenta.";
    public override string RoleModelInvalid => "Model role musí být platná reference modelu OpenCode, například provider/model.";
    public override string RolePromptRequired => "Systémový prompt role je povinný.";
    public override string RolePermissionsInvalid => "Oprávnění role musí být objekt JSON, například {\"edit\":\"deny\"}.";
    public override string RoleGoneGeneric => "Role už neexistuje.";
    public override string InitialsInvalid => "Iniciály agenta jsou povinné a mohou mít nejvýše {0} znaků.";
    public override string AutonomyFields => "Zkontrolujte zvýrazněná pole a zkuste znovu.";
    public override string AutonomyOneOffDuration => "Jednorázová relace musí trvat 1 až 480 minut.";
    public override string AutonomyNotStarted => "Autonomie se nespustila.";
    public override string AutonomyNotStopped => "Autonomie se nezastavila.";
    public override string AutonomyStarted => "Relace autonomie spuštěna.";
    public override string AutonomyStopped => "Relace autonomie zastavena.";
    public override string ScheduleSaved => "Plán uložen. První relace začíná {0}.";
    public override string ChooseProject => "Vyberte projekt.";
    public override string EnterStart => "Zadejte čas začátku.";
    public override string EnterEnd => "Zadejte čas konce.";
    public override string EndAfterStart => "Konec musí být po začátku.";
    public override string ChooseCadence => "Vyberte kadenci.";
    public override string ChooseSupportedCadence => "Vyberte podporovanou kadenci.";
    public override string WeeklyNeedsDay => "Týdenní plán potřebuje alespoň jeden den v týdnu.";
    public override string ChooseTimeZone => "Vyberte časové pásmo IANA.";
    public override string UnknownTimeZone => "Neznámé časové pásmo '{0}'.";
    public override string EnterBudgetCap => "Zadejte strop rozpočtu.";
    public override string BudgetCapRange => "Strop rozpočtu musí být mezi ${0:0.00} a ${1:0.00}.";
    public override string EnterMaxProposals => "Zadejte maximální počet návrhů.";
    public override string MaxProposalsRange => "Maximální počet návrhů musí být mezi {0} a {1}.";
    public override string TaskRetryGone => "Úkol už neexistuje.";
    public override string TaskRetryOnlyBlocked => "Znovu zkusit lze jen blokovaný úkol; tento úkol je {0}.";
    public override string TaskRetryChanged => "Úkol se změnil během opakování; načtěte znovu a zkuste to.";
    public override string TaskRetryGuidanceTooLong => "Poznámka k opakování může mít nejvýše {0} znaků.";
    public override string TaskRetryGuidanceUnusable => "Poznámka k opakování neobsahuje čitelný text. Napište poznámku, nebo opakujte bez ní.";
    public override string TaskRetryGuidanceRequiresHuman => "Poznámku k opakování může přidat jen člověk.";
    public override string ProjectGoneWithId => "Neexistuje žádný projekt s id {0}.";
    public override string AutonomyAlreadyActive => "Pro tento projekt už běží relace. Než spustíte další, zastavte ji v banneru.";
    public override string AdminOnly => "Tuto akci může provést pouze administrátor.";
    public override string ProjectAccessDenied => "K tomuto projektu nemáte přístup.";
    public override string ReviewPermissionRequired =>
        "Vaše členství v projektu nezahrnuje rozhodování o revizích. Požádejte administrátora o přístup k revizím.";
    public override string MemberAccountRequired => "Vyberte účet, se kterým chcete projekt sdílet.";
    public override string MemberEmailInvalid => "Zadejte platnou e-mailovou adresu.";
    public override string MemberEmailUnknown => "Takovou e-mailovou adresu žádný účet nepoužívá.";
    public override string MemberAccountInactive => "Tento účet je deaktivovaný. Před sdílením projektu ho znovu aktivujte.";
    public override string MemberAccountMissing => "Takový účet neexistuje.";
    public override string MemberSaved => "Přístup k projektu uložen.";
    public override string MemberAccessUpdated => "Tento účet už přístup měl; oprávnění k revizím bylo aktualizováno.";
    public override string MemberRemoved => "Přístup k projektu odvolán.";
    public override string MemberMissing => "Tento účet nemá k projektu přístup.";
    public override string AdminUserRoleUpdated => "Globální role účtu byla změněna.";
    public override string AdminUserRoleUnchanged => "Účet už tuto roli má.";
    public override string AdminUserDeactivated => "Účet byl deaktivován. Historie jeho projektů zůstala zachována.";
    public override string AdminUserReactivated => "Účet byl znovu aktivován.";
    public override string AdminUserNotFound => "Takový účet neexistuje.";
    public override string AdminUserLastAdmin => "Posledního aktivního administrátora nelze degradovat ani deaktivovat. Nejprve povyšte jiného administrátora.";
    public override string AdminUserInvalidRole => "Vyberte platnou roli účtu.";
    public override string AdminUserAlreadyActive => "Účet už je aktivní.";
    public override string AdminUserAlreadyDeactivated => "Účet už je deaktivovaný.";
    public override string TeamSaved => "Tým byl uložen.";
    public override string TeamCreated => "Tým byl vytvořen.";
    public override string TeamArchived => "Tým byl archivován.";
    public override string TeamRestored => "Tým byl obnoven.";
    public override string TeamDeleted => "Tým byl smazán.";
    public override string TeamDefaultChanged => "Výchozí tým byl změněn.";
    public override string AgentMoved => "Agent byl přesunut do týmu {0}.";
    public override string RoleSaved => "Role byla uložena.";
    public override string RoleDeleted => "Role byla smazána.";
}

/// <summary>The Czech administrator user and access surface.</summary>
public sealed class CzechAccountText : AccountText
{
    public override string MenuAria => "Nabídka účtu";
    public override string TriggerTitle => "Účet";
    public override string IdentityLabel => "Přihlášen jako";
    public override string Profile => "Profil";
    public override string Administration => "Správa";
    public override string AdministrationHint => "Nastavení Atria";
    public override string SignOut => "Odhlásit se";
    public override string RoleAdmin => "Administrátor";
    public override string RoleUser => "Uživatel";
}

public sealed class CzechPreferencesText : PreferencesText
{
    public override string Heading => "Předvolby";
    public override string Subtitle => "Jazyk a vzhled se ukládají pro tento prohlížeč a zůstanou po obnovení stránky.";
    public override string Language => "Jazyk";
    public override string LanguageHint => "Okamžitě přepne texty rozhraní.";
    public override string Theme => "Motiv";
    public override string ThemeHint => "Vybere tmavou nebo světlou paletu.";
    public override string Dark => "Tmavý";
    public override string Light => "Světlý";
}

public sealed class CzechInstanceAdminText : InstanceAdminText
{
    public override string PageTitle => "AgentAtrium — Správa";
    public override string Kicker => "Správa";
    public override string Heading => "Nastavení Atria";
    public override string Subtitle => "Nastavení celé instance Atria: workeři, mechanismus najímání a další možnosti celé instance.";
    public override string BackToBoard => "Zpět na nástěnku";
    public override string Forbidden => "Tato stránka je dostupná jen administrátorům.";
    public override string JumpWorkers => "Workeři";
    public override string JumpHiring => "Mechanismus najímání";
    public override string JumpUsers => "Uživatelské účty";
    public override string WorkersSection => "Správa workerů a nastavení workerů";
    public override string WorkersHint => "Zaregistrujte počítače, spravujte tokeny workerů, limity kapacity a aktualizace.";
    public override string HiringKicker => "Metriky a najímání";
    public override string HiringHeading => "Mechanismus najímání";
    public override string HiringSubtitle => "Stránka metrik doporučí najmout roli jen tehdy, když splní vzorek, udržené okno a práh vytížení nebo čekání při plné kapacitě. Backoff při opakování se nikdy nepočítá jako důkaz kapacity. Chybějící důkaz hlásí No hire needed nebo Not enough data; tyto hodnoty nikdy nevytvářejí práci.";
    public override string OpenMetrics => "Otevřít metriky";
    public override string UsersHeading => "Uživatelské účty";
    public override string UsersHint => "Spravujte globální role, stav účtů a přístup k projektům.";
    public override string UsersLink => "Otevřít uživatele a přístupy";
    public override string CouldNotRead => "Nastavení instance se nepodařilo načíst z databáze.";
    public override string HiringSaved => "Prahy najímání byly uloženy.";
    public override string HiringSaveFailed => "Prahy najímání se nepodařilo uložit. Načtěte znovu a zkuste to.";
    public override string HiringNotSaved => "Prahy nebyly uloženy.";
}

public sealed class CzechAdminText : AdminText
{
    public override string PageTitle => "AgentAtrium — Uživatelé";
    public override string Heading => "Uživatelé a přístup";
    public override string Subtitle => "Spravujte globální role, stav účtů a sdílení projektů.";
    public override string BackToBoard => "Zpět na nástěnku";
    public override string Loading => "Načítání uživatelů…";
    public override string Forbidden => "Tato stránka je dostupná pouze administrátorům.";
    public override string NoUsers => "Zatím neexistují žádné uživatelské účty.";
    public override string ColumnUser => "Uživatel";
    public override string ColumnRole => "Globální role";
    public override string ColumnStatus => "Stav";
    public override string ColumnProjects => "Přístup k projektům";
    public override string ColumnAudit => "Audit";
    public override string Administrator => "Administrátor";
    public override string User => "Uživatel";
    public override string Active => "Aktivní";
    public override string Deactivated => "Deaktivovaný";
    public override string Promote => "Povýšit na administrátora";
    public override string Demote => "Degradovat na uživatele";
    public override string Deactivate => "Deaktivovat";
    public override string Reactivate => "Znovu aktivovat";
    public override string LastAdminNote => "Posledního aktivního administrátora nelze degradovat ani deaktivovat.";
    public override string NoProjects => "Žádný přístup k projektu.";
    public override string ProjectReviewYes => "rozhodování o revizích";
    public override string ProjectReviewNo => "čtení a zadávání";
    public override string AccessChanged => "Přístup změněn {0}, provedl {1}.";
    public override string AccessChangedNoActor => "Přístup změněn {0}.";
    public override string RoleChanged => "Role změněna {0}, provedl {1}.";
    public override string RoleInitiallySet => "Role nastavena při vytvoření účtu ({0}).";
    public override string AccountCreated => "Vytvořeno {0}.";
    public override string LastSignIn => "Poslední přihlášení {0}.";
    public override string NeverSignedIn => "Zatím žádné přihlášení.";
    public override string DeactivatedAt => "Deaktivováno {0}, provedl {1}.";
    public override string PageInfo => "Strana {0} z {1} · {2} účtů";
    public override string Previous => "Předchozí";
    public override string Next => "Další";
    public override string PaginationAria => "Stránky seznamu uživatelů";
    public override string UserListReadFailed => "Seznam uživatelů se nepodařilo načíst z databáze.";
    public override string RoleChangeFailed => "Změna role se nezdařila. Načtěte znovu a zkuste to.";
    public override string AccountChangeFailed => "Změna účtu se nezdařila. Načtěte znovu a zkuste to.";
}
