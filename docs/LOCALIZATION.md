# AgentAtrium — localization: English and Czech

Status: implementation contract for the EN/CS language modes. The shipped type-safe catalog is
recorded in §10.1 and §11.1; the `.resx` layout there is the original design record, not the
implementation. This document changes no code; the product, API and database rules below are
normative.

This document governs the shared header in `src/AgentAtrium.Web/Components/Layout/AppHeader.razor`
and `src/AgentAtrium.Web/Components/Layout/AppNavigation.razor`, the Board, Office, Runs and run
detail surfaces, the UI string catalog, the durable language setting read by the supervisor, and
the four prompt renderers listed in §7. It complements `docs/SPEC.md` §11 (UI), the test policy and
inventory in `docs/TESTING.md`, the `data-testid` contract in `docs/PROJECT_LIFECYCLE.md` §10.3,
and the navigation/theme rules in `docs/UI_POLISH.md`.

## 1. Decision summary

| Decision | Value |
|---|---|
| Modes | **English** (default) and **Czech** |
| Wire values | `en` and `cs`, stored in the cookie and in the database |
| Formatting cultures | English = `en-GB` (24-hour, day-first); Czech = `cs-CZ` |
| UI cookie | `atrium-language`, value `en` or `cs`, one year, `Path=/`, `SameSite=Lax` |
| Durable setting | One `LanguageSettings` row, `Id = 1`, read by the supervisor on every wake |
| Default order | explicit choice → saved preference → browser `Accept-Language` → English |
| Switcher | labelled native `<select>` with exactly `EN` and `CS` options |
| Switcher location | in `AppNavigation.razor`, immediately after `<ThemeToggle />` |
| Translated | all human-readable chrome, labels, help text, empty/error states, aria-labels, titles |
| Not translated | test IDs, API/JSON fields and values, status/failure codes, role identifiers, code |
| Historical data | existing English task/review/run text is never rewritten |
| New agent output | follows the selected language, with the JSON schema and identifiers unchanged |

English is the default and the compatibility mode for **wording and layout**: navigation, labels,
empty and error states, help text and page structure keep their current English copy. It is **not**
a byte-for-byte formatting freeze. This change routes every human-readable date, time, duration,
number and currency value through the culture formatters in §6, so some English surfaces render
differently on purpose: `RunDisplay.Timestamp` stops emitting
`2026-12-07 14:05:07` and renders `7 Dec 2026 14:05:07`; `RunDisplay.Cost` stops emitting `$12.34`
and renders `12.34 USD`; the Workers and autonomy timestamps follow the same `en-GB` patterns. Those
changes are part of this contract, not a regression, and must not be "fixed" back to a legacy
invariant format. Czech is a complete translation of product copy, not a partial skin; the only
exception is the decorative canvas label listed in §8.7.

## 2. Modes, codes and culture names

`AppLanguage` lives in `AgentAtrium.Core` (`src/AgentAtrium.Core/Localization/AppLanguage.cs`). The
same file owns `LanguageCodes`, the single mapping between the enum, the `en`/`cs` wire codes, the
`en-GB`/`cs-CZ` cultures and the prompt directive; do not duplicate that mapping in Web,
Supervisor or tests. The enum has exactly two values:

```csharp
public enum AppLanguage { En, Cs }
```

| Mode | Cookie / DB value | UI culture | `<html lang>` | `<html data-language>` |
|---|---|---|---|---|
| English | `en` | `en-GB` | `en-GB` | `en` |
| Czech | `cs` | `cs-CZ` | `cs-CZ` | `cs` |

Rules:

- Only `en` and `cs` are valid persisted values. Case-insensitive parsing accepts `EN`/`CS` from
  the cookie, but every write normalizes to lower case.
- Any other value (including `cz`, `sk`, `de`, an empty value or an unknown culture) is treated as
  absent and falls through to the next resolution step. It is never guessed or mapped.
- `sk` is **not** Czech. A Slovak `Accept-Language` header resolves to English unless `cs` is also
  present with a non-zero quality.
- The in-process `CultureInfo` for a request is `CultureInfo.GetCultureInfo("en-GB")` or
  `CultureInfo.GetCultureInfo("cs-CZ")`. Do not use the neutral `en`/`cs` cultures for formatting;
  they do not carry the agreed date and number patterns.
- English is `en-GB` rather than `en-US` on purpose: the existing board already uses day-first,
  24-hour timestamps (`6 Dec 18:42`, `HH:mm:ss`), and `en-GB` preserves that operational look.

## 3. Default resolution order

The order is the same for an initial page request and for a forced reload after the switcher
changes the language. It is evaluated once per request, before any component renders.

| Step | Source | When it applies | Result |
|---|---|---|---|
| 1 | Explicit choice | `atrium-language` cookie exists and holds `en` or `cs` | that language wins over everything |
| 2 | Saved preference | no valid cookie; the single `LanguageSettings` row exists | the stored language |
| 3 | Browser preference | no valid cookie and no settings row; `Accept-Language` contains a usable `en`/`cs` range | the §3.2 mapping: any `cs` or `cs-*` → `cs-CZ`, any `en` or `en-*` → `en-GB`; otherwise skip |
| 4 | Default | nothing above matched | English (`en-GB`) |

Details:

- The cookie represents **this browser's explicit choice**. It is written only by the switcher.
- The `LanguageSettings` row represents the **application's saved preference**. It is the value the
  supervisor and every agent use, and it survives a new browser, a cleared cookie and a restart.
- Step 3 uses the custom quality-value parse in §3.2. `Accept-Language: de-DE, cs;q=0.8` resolves to
  Czech; `en;q=0.5, cs;q=0.9` resolves to Czech (quality beats header order); `cs` on its own
  resolves to Czech; `cs;q=0` is not acceptable and the next entry decides, falling back to English;
  `sk-SK` alone resolves to English.
- The API does not participate in this order. JSON field names, enum values and timestamps stay in
  the invariant machine format described in §6.3 regardless of the request's language.
- The supervisor does not see a browser request. It reads `LanguageSettings` directly and falls
  back to English when the row is absent or invalid; it must never read a cookie, `Accept-Language`
  or `CultureInfo.CurrentCulture` from an unrelated request.

### 3.1 Request pipeline

`src/AgentAtrium.Web/Program.cs` adds request localization before the Razor components run:

1. a custom cookie provider for `atrium-language` (not the default `.AspNetCore.Culture` cookie,
   whose `c=...|uic=...` format does not apply here);
2. a custom provider that reads the `LanguageSettings` row from the request's services (the
   singleton store in §5.1);
3. `AtriumAcceptLanguageProvider`, a custom provider (new,
   `src/AgentAtrium.Web/Localization/AtriumAcceptLanguageProvider.cs`) that performs the `en`/`cs`
   mapping and quality handling of §3.2;
4. `DefaultRequestCulture = en-GB` and supported cultures `en-GB`, `cs-CZ`.

Replace the provider list; do not append to the defaults. The default
`QueryStringRequestCultureProvider` (`?culture=`) and `CookieRequestCultureProvider`
(`.AspNetCore.Culture`) must not stay enabled, or they could outrank the cookie and saved row.
`SupportedCultures` and `SupportedUICultures` are exactly `en-GB` and `cs-CZ`; do not add neutral
`en`/`cs` to that list, because neutral cultures carry no date or number patterns (§2).

Do **not** register the framework `AcceptLanguageHeaderRequestCultureProvider`. It takes only the
first header value up to the first `;`, ignores its quality and every later entry, and the
localization middleware then exact- or parent-matches that one range against `en-GB`/`cs-CZ`. A
neutral `Accept-Language: cs` or `en`, a regional `en-US`/`sk-SK`, a `cs-CZ;q=0` entry and any
second-choice language are therefore all mishandled: the first three never match, `q=0` is still
served, and a lower-quality first entry masks a preferred later one.
`AtriumAcceptLanguageProvider` must replace it in the same slot, so the mapping exists in exactly
one place.

### 3.2 `AtriumAcceptLanguageProvider` rules

The shipped implementation of these rules is `AtriumRequestCultureProvider` in
`src/AgentAtrium.Web/Localization/AtriumRequestCultureProvider.cs`; it also folds in the explicit
query and cookie precedence. The name `AtriumAcceptLanguageProvider` is the original design record
only.

`AtriumAcceptLanguageProvider : RequestCultureProvider` implements
`DetermineProviderCultureResult(HttpContext)` as follows:

1. Read every `Accept-Language` header value and split on `,`; empty entries are dropped.
2. For each entry, split once on `;`. The trimmed left part is the language range; the optional
   right part must be `q=<value>`, parsed with `CultureInfo.InvariantCulture` and constrained to
   `0..1`. An entry whose `q` is malformed or out of range is dropped, not defaulted to 1.
3. Drop entries with `q = 0` (RFC 9110: "not acceptable"). A missing `q` means `1.0`. Compared with
   a plain "first header wins" read, this is the only correct treatment of `cs;q=0`.
4. Order the remaining entries by descending `q` with a **stable** sort, so equal qualities keep
   their header order.
5. Reduce each range to its primary subtag: lower-case invariant, everything from the first `-`
   onward discarded. `en`, `en-GB`, `en-US` all become `en`; `cs`, `cs-CZ`, `cs-SK` all become
   `cs`. This is a language mapping, not a region negotiation.
6. `cs` → `cs-CZ`; `en` → `en-GB`. `*` (wildcard) and every other primary subtag (`sk`, `de`, `fr`,
   …) are skipped — never guessed, never mapped to Czech or English.
7. Return the first match as `ProviderCultureResult("cs-CZ", "cs-CZ")` (culture and UI culture
   identical), so the middleware's exact match succeeds. When nothing matches, return `null`;
   `UseRequestLocalization` then applies `DefaultRequestCulture = en-GB`, which is step 4 of §3.

The provider must not mutate `CultureInfo.DefaultThreadCurrentCulture`, must not throw on a
malformed header (drop the entry), and must not persist anything. It reads the header per request
only. A unit test drives it directly with `DefaultHttpContext` and the options from §3.1; no
browser test is needed to cover the parse.

The middleware must set both `CurrentCulture` and `CurrentUICulture`. `App.razor` renders
`lang="@CultureInfo.CurrentUICulture.Name"` and `data-language="@LanguageCodes.FromCulture(...)"`
instead of the current hardcoded `lang="en"`. The cookie is written by a new plain browser helper in
`src/AgentAtrium.Web/wwwroot/js/language.js`, which defines the global
`window.atriumSetLanguageCookie(code)`; `LanguageToggle.razor` calls it with
`JS.InvokeVoidAsync("atriumSetLanguageCookie", code)`. Load it from `App.razor` with
`<script src="@Assets["js/language.js"]"></script>` directly after the existing
`<script src="@Assets["js/theme.js"]"></script>` line, so the helper exists before the first
interactive render. Keep the file a classic global script (not an ES module), exactly like
`theme.js`; it must not be lazy-imported, because the cookie write happens inside the click
handler's awaited call. The cookie is **not** `HttpOnly` (the helper writes it from JavaScript), so
the server sees the choice before the first render; it contains no secret and its value is
validated on read. Do **not** copy the theme mechanism: `theme.js` stores the theme in
`localStorage` because the theme is applied client-side before first paint and is never read by the
server. A `localStorage` language value would never reach the resolver and would break step 1. A
failed settings read must be logged and treated as absent so a database hiccup cannot break page
rendering.

Do not call `CultureInfo.DefaultThreadCurrentCulture` or `DefaultThreadCurrentUICulture`: they are
process-wide and would leak one request's language into another. Do not store the selected
language in a singleton mutable service.

## 4. Switcher: placement, markup and interaction

### 4.1 Placement

`AppHeader.razor` remains the single 64 px header for Board, Office, Runs and the run detail. It
already renders `AppNavigation`; it needs no new markup and must not gain a second language control
in its right-hand cluster. The control lives inside `AppNavigation.razor`'s
`<nav data-testid="app-nav">`, immediately after `<ThemeToggle />`:

```text
<nav app-nav>
  Board | Office | Runs | Projects | Settings | Workers | [ThemeToggle] [LanguageToggle]
</nav>
```

This resolves placement on every surface that renders the shared navigation:

- Board and Office (`Home.razor`, both views; the header is the same),
- Runs (`RunHistory.razor`),
- run detail (`RunDetailPage.razor`),
- `/office-preview` (it uses `AppHeader` too),
- and, because they render the same `AppNavigation`, `/settings/{id}` and `/workers`.

The control is never page-specific and never moves when the category changes. The existing
`overflow-x-auto` wrapper in `AppHeader` keeps the nav scrollable on narrow screens; the switcher
must not wrap to a second row or change the 64 px header height.

### 4.2 Markup and accessible name

Create `src/AgentAtrium.Web/Components/Layout/LanguageToggle.razor` and render it as the last child
of `AppNavigation`'s `<nav>`, after `ThemeToggle`. Use a native labelled control:

```razor
<label for="atrium-language" class="...">@L["Header.Language"]</label>
<select id="atrium-language"
        data-testid="language-toggle"
        aria-label="@L["Header.Language"]"
        @bind="_language"
        @bind:after="ChangeAsync">
    <option value="en">EN</option>
    <option value="cs">CS</option>
</select>
```

Contract:

- The visible label is `Language` in English and `Jazyk` in Czech. The accessible name is the same
  text, so screen readers hear a labelled control, not a bare select.
- The options are exactly `EN` and `CS` in both modes. Do not use flags, country names,
  `English`/`Čeština` or translated option text: the two short codes are the stable product labels.
- Keep the native `<select>` (keyboard, touch and screen-reader behaviour come for free). Do not
  build a custom JavaScript menu.
- Style it like `ThemeToggle`: same 11 px text, same border, radius and hover treatment, so it sits
  in the cluster without becoming a primary action. It is not a link and does not navigate.
- `data-testid="language-toggle"` is the switcher's test hook; `language-error` is the failure
  banner's hook. Neither is renamed or localized. The selected value can also be asserted through
  `<html data-language="en|cs">`.
- While the change is being persisted, disable the select and show no optimistic "saved" claim.
  On success the page reloads; on failure the control reverts to the previous value and the page
  shows the error described below.

### 4.3 Interaction and persistence sequence

The switch is a deliberate, global change, not a cosmetic toggle. The exact sequence is:

1. Read the new value (`en` or `cs`) from the select. Ignore a value equal to the current one.
2. Call the app-level `ILanguageSettingsStore.SetAsync(newLanguage, updatedBy: "human",
   cancellationToken: CancellationToken.None)` and await it. The token is optional in §5.1; a
   component has no request token, so pass `CancellationToken.None` explicitly rather than relying
   on the default. This writes or updates the single `LanguageSettings` row with `UpdatedAt` and
   `UpdatedBy`.
3. On success, set the `atrium-language` cookie via the helper from
   `src/AgentAtrium.Web/wwwroot/js/language.js` (`atriumSetLanguageCookie(code)`): one year,
   `Path=/`, `SameSite=Lax`, and `Secure` when the page is HTTPS. Normalize the value to lower
   case. If this browser write fails after the row was saved, still continue to step 4; the saved
   row is the same language and step 2 of the resolver will apply it. Do not roll back a successful
   row write.
4. Call `NavigationManager.Refresh(forceReload: true)`. The full request re-runs the resolver in §3,
   sets the culture, and renders `<html lang>` and all copy in the new language. A full reload is
   intentional: it guarantees the server-rendered and interactive trees agree and it avoids
   process-wide culture mutation. It also discards unsaved form edits on the current page; this is
   a documented consequence of a rare, deliberate global action, not a reason to add a second
   language renderer.
5. On a database or network failure, do not write the cookie and do not reload. Revert the select,
   keep the previous page language, and show a `role="alert"` banner with
   `data-testid="language-error"` at the top of the content column, using the existing live-error
   banner language. The message is translated in the current language, for example
   `Language could not be saved. The previous language is still active.` /
   `Jazyk se nepodařilo uložit. Zůstává předchozí jazyk.` It must not claim the change succeeded.

The DB write comes before the cookie so the supervisor can never read a language the user saw but
the app did not save. The cookie is a fast per-browser override; the row is the durable truth for
agents. Do not add a new `/api/language` endpoint for this: the interactive component calls the
singleton store from §5.1 directly and the JS helper writes the cookie.

### 4.4 Multiple browsers

The setting is app-wide. If browser A selects Czech, the row becomes `cs`, and the supervisor and
new agents use Czech. Browser A's cookie keeps it on Czech. Browser B without a cookie also gets
Czech from the row. If browser B then selects English, the row becomes `en`; browser A still has
its own explicit `cs` cookie and therefore still shows Czech. This is intended: the cookie is the
browser's explicit choice, the row is the last app-wide choice used for new agent output. Do not add
per-user accounts or per-project language columns in this change.

## 5. Durable application setting

### 5.1 Model and store

Add one entity in `src/AgentAtrium.Core/Domain/LanguageSettings.cs`:

```csharp
public sealed class LanguageSettings
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;
    public AppLanguage Language { get; set; } = AppLanguage.En;
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "human";
}
```

This is the singleton settings pattern requested by the task, quoted from a file that **is no longer
on this branch**: commit `e228901` ("derive supervisor capacity from the roster and add hiring")
deleted `src/AgentAtrium.Core/Domain/SupervisorSettings.cs` together with
`src/AgentAtrium.Supervisor/SupervisorSettingsStore.cs` and
`tests/AgentAtrium.Tests/Supervisor/SupervisorSettingsStoreTests.cs`, replacing the global
concurrency row with per-role roster capacity. Do not resurrect any of them, do not re-add
`MaxConcurrentRuns`, and do not put the language row in that shape's old home. The shape to copy,
from `e228901^`, is:

```csharp
public sealed class SupervisorSettings
{
    public int Id { get; set; } = SupervisorConcurrencyLimits.SingletonId;
    public int MaxConcurrentRuns { get; set; } = SupervisorConcurrencyLimits.Default;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string UpdatedBy { get; set; } = ProjectLoopActors.Migration;
}
```

One row with a fixed id, `UpdatedAt`, `UpdatedBy`, read on every supervisor wake, written only by a
human action. The new table is `LanguageSettings` only; roster capacity stays the concurrency
mechanism and no supervisor settings row returns.

The `ILanguageSettingsStore` interface lives in Core
(`src/AgentAtrium.Core/Localization/ILanguageSettingsStore.cs`) because the selected language is a
Core-level domain concern: `AppLanguage`, the `LanguageSettings` entity and the prompt renderers that
consume the language all live in Core, and Web and Supervisor resolve the same abstraction. Core is
the right home on its merits, not as a compile-time workaround: `AgentAtrium.Supervisor` already
references `AgentAtrium.Infrastructure` (for `IDbContextFactory<AtriumDbContext>` and the store
implementations). Keeping the contract beside the domain type also keeps `AgentAtrium.Core` free of
infrastructure types, so no consumer depends on the concrete store class.
`src/AgentAtrium.Infrastructure/Data/LanguageSettingsStore.cs` implements it and provides:

- `Task<AppLanguage?> GetAsync(CancellationToken cancellationToken = default)`: reads row `Id = 1`;
  returns `null` when no row exists. The check constraints make an invalid stored value impossible,
  so no invalid-state branch is required; a defensive read outside EF that meets one treats it as
  `null`.
- `Task SetAsync(AppLanguage language, string updatedBy, CancellationToken cancellationToken = default)`:
  inserts or updates row `Id = 1` in one
  transaction, sets `UpdatedAt` from the injected `TimeProvider` and normalizes `UpdatedBy` to a
  non-empty actor (max 64 characters). The optional token means the call site in §4.3 can pass
  `CancellationToken.None` explicitly and any future background caller can pass a real token; do not
  add a second overload.
- `Task<AppLanguage> GetOrDefaultAsync(CancellationToken cancellationToken = default)`: the
  supervisor-facing helper, `En` when unset.

**Registration and lifetime.** `LanguageSettingsStore` is registered exactly once, as a singleton,
in `src/AgentAtrium.Infrastructure/DependencyInjection.cs` (`AddAtriumInfrastructure`) next to the
existing `services.AddSingleton<MaintenanceDrainStore>();` line:
`services.AddSingleton<ILanguageSettingsStore, LanguageSettingsStore>();`. It holds only the
injected `IDbContextFactory<AtriumDbContext>` and `TimeProvider`, opens a context per call and caches
no language value, so the singleton is safe for both hosts and still reads the row on every call. A
test that needs a stub registers its own `ILanguageSettingsStore` after `AddAtriumInfrastructure`
(the later registration wins in the single-service resolution the supervisor uses); it does not
re-register the concrete store.
No second registration is added: `src/AgentAtrium.Web/Program.cs` (line 20, `AddAtriumInfrastructure`)
resolves it for the request-culture provider in §3.1 and for `LanguageToggle`'s direct `SetAsync`
call, and `src/AgentAtrium.Supervisor/DependencyInjection.cs` (`AddAtriumSupervisor`, which already
imports `AgentAtrium.Infrastructure.Data` for `IDbContextFactory`) resolves the same singleton for
`SupervisorLoop`, `RunExecutor`, `ReviewGate` and `AutonomySessionRunner`. A host that builds the
supervisor without `AddAtriumInfrastructure` (a host-only test) must register the store explicitly
before `AddAtriumSupervisor`; nothing constructs it by hand or substitutes a cached value.

The EF model maps the enum with a value converter to the lower-case wire code (`En` ↔ `"en"`,
`Cs` ↔ `"cs"`), `HasMaxLength(2)`, `IsRequired()`, a check constraint `"Id" = 1` and a check
constraint that `"Language"` is `en` or `cs`; `UpdatedBy` is max 64 characters. Do not use bare
`HasConversion<string>()`: it would store `En`/`Cs` and contradict the cookie/wire value. Add a
migration `AddLanguageSettings`; no other table changes are needed. Do not seed a row: absence is
meaningful (it lets step 3 run on a fresh installation). The supervisor reads the row on every
wake, like the old settings pattern, so a change applies without a process restart. Do not cache
the value for the lifetime of a process, and do not rely on an in-memory invalidation signal
crossing from the web process to the supervisor process; read the row on every wake.

### 5.2 Actor and concurrency

The switcher writes `UpdatedBy = "human"`. The write is last-writer-wins and does not need a
concurrency token: selecting a language twice is idempotent, and a race between two humans simply
leaves the later click. Two first writes may race on the primary key; catch the unique violation,
re-read the row and update it, so the later click still wins. The supervisor only reads.

## 6. Formatting

### 6.1 The rule

Every human-readable date, time, duration, number, percentage, currency amount and timezone label
is formatted with the selected UI culture from `CultureInfo.CurrentCulture` (request-scoped, set by
§3.1). The display helpers are `UiFormat` (`src/AgentAtrium.Web/Models/UiFormat.cs`, new) for
dates, numbers, percentages, currency and the timezone label, `TaskTiming` for task timing and
`RunDisplay` for run timing. No human-facing `ToString` may pass `CultureInfo.InvariantCulture` or
a hardcoded pattern. Machine-readable output is the opposite: see §6.3.

### 6.2 Display contract

| Value | English (`en-GB`) | Czech (`cs-CZ`) |
|---|---|---|
| Date | `7 Dec 2026` | `7. 12. 2026` |
| Date and time | `7 Dec 2026 14:05` | `7. 12. 2026 14:05` |
| Time | `14:05` / `14:05:07` | `14:05` / `14:05:07` |
| Grouped number | `1,234` | `1 234` (non-breaking space) |
| Decimal | `1234.5` | `1234,5` |
| Percentage | `12.5%` | `12,5 %` |
| Duration, short | `45s`, `12m`, `1h 12m` | `45 s`, `12 min`, `1 h 12 min` |
| Duration, long | `1 hour 12 minutes` | `1 hodina 12 minut` / `5 minut` |
| Currency | `1,234.50 USD` | `1 234,50 USD` |
| Timezone | `Europe/Prague (Central European Time)` | `Europe/Prague (středoevropský čas)` |

- Times are 24-hour in both modes; do not introduce AM/PM in English. Seconds appear only where
  the current view already shows them (live indicator, run events), not in compact cards.
- Durations use `TaskTiming.Duration` / `TaskTiming.DurationLong`
  (`src/AgentAtrium.Web/Models/TaskTiming.cs`) and `RunDisplay.Duration`
  (`src/AgentAtrium.Web/Models/RunViews.cs`) as the single implementation points, extended with an
  explicit labels parameter. The shape is fixed so the implementer has one contract:

  ```csharp
  public sealed record PluralForms(string One, string Few, string Many, string Other);

  public sealed record DurationLabels(
      CultureInfo Culture,
      string ShortSecond, string ShortMinute, string ShortHour, string ShortMillisecond,
      PluralForms LongSecond, PluralForms LongMinute, PluralForms LongHour);

  // TaskTiming
  public static string Duration(TimeSpan span, DurationLabels labels);
  public static string DurationLong(TimeSpan span, DurationLabels labels);

  // RunDisplay
  public static string Duration(TimeSpan? value, DurationLabels labels);
  ```

  `DurationLabels` lives in the new `src/AgentAtrium.Web/Models/DurationLabels.cs`. The component
  builds it once per render from catalog keys (`Duration.Second.Short`, `Duration.Second.One`,
  `Duration.Second.Few`, …) and passes `CultureInfo.CurrentCulture` as `Culture`; the helpers never
  create a localizer and never read an ambient culture. The short form uses the `Short*` strings
  verbatim (`45s`/`12m`/`1h 12m` vs `45 s`/`12 min`/`1 h 12 min`). The long form picks a plural
  bucket from `labels.Culture`: Czech `One` = 1, `Few` = integer 2–4, `Many` = fractional (for
  example `1,5 hodiny`), `Other` = 0 and 5+; English `One` = 1 and `Other` = everything else, with
  `Few` and `Many` set equal to `Other` when the English record is built. Digits stay invariant;
  only the unit words come from the labels. The existing single-argument overloads are replaced,
  not kept alongside, so no call site can format a duration without labels.
- Currency stays USD in both modes; only the separators and the `USD` label position are
  culture-formatted. The stored amount and its precision do not change.
- The **office timezone label** names the clock's actual zone. Today the two clock paths do not use
  the same source, so the contract is explicit: the office clock (`PixelOfficeView.razor` and
  `DeskView.razor`, `LiveTime`) calls the static `OfficeDisplay.Timestamp`, which converts with
  `DateTimeOffset.ToLocalTime()` and therefore uses the **app server's OS zone**; it does not inject
  `TimeProvider`. The board task timing (`TaskTimingView.razor`) does pass the injected
  `Clock.LocalTimeZone` into `TaskTiming`; with the default `TimeProvider.System` that is the same
  app server's zone. Neither reads the browser's zone, so the zone label is the server zone in both
  cases. If the implementer wants one shared source rather than two, pass
  `TimeProvider.LocalTimeZone` into `OfficeDisplay.Timestamp`/`LiveTime`; that is a formatting
  refactor, not a change to the label's meaning. Render the zone name through one
  `UiFormat.ZoneLabel` helper. The catalog carries the zones the product offers in the autonomy
  picker (`Europe/Prague`, `UTC`, `Europe/London`, `Europe/Berlin`, `America/New_York`,
  `America/Los_Angeles`, `Asia/Tokyo`, `Australia/Sydney`); any other zone uses the platform's
  `TimeZoneInfo.DisplayName`, then the raw id. Caption it `Server time` / `Čas serveru` when a
  caption is needed; never label it `Local time` / `Místní čas`, because that would claim the
  viewer's zone. A real browser-zone display needs a new client-side mechanism and is out of scope
  (§12).
- The **autonomy schedule label** (`AutonomySessionBanner.razor` and `AutonomySessionPage.razor`)
  formats the persisted instants in `session.TimeZoneId` and appends the same
  `UiFormat.ZoneLabel(session.TimeZoneId)` result. It never substitutes the server zone or the
  browser zone.
- In both cases the persisted IANA id (`Europe/Prague`, `UTC`) is never translated and stays
  verbatim in `data-timezone`, in the schedule label and in the database. If the platform has no
  localized display name, show the raw id; never invent a zone. The §6.2 table's zone names are
  the catalog values; tests pin `UiFormat.ZoneLabel` rather than an OS-specific `DisplayName`.
- A user-entered date/time in the autonomy form keeps its machine value format
  (`yyyy-MM-ddTHH:mm`); only the label and surrounding copy are localized.
- Sorting, grouping and comparisons are unchanged. Never compare localized strings; compare the
  underlying ids, enum values or timestamps with `StringComparison.Ordinal` where applicable.

### 6.3 Invariant machine format

The following always use `CultureInfo.InvariantCulture` and the existing canonical spelling:

- API and JSON property names, request/query parameter names, enum names and enum values;
- `data-*` attribute values and `datetime` attributes (`ToString("O")`, UTC);
- task/run/agent/project ids, commit SHAs, branch and worktree paths, file paths, commands,
  environment variable names and test IDs;
- run-event type names, stop-reason codes, failure codes, dispositions (`work`, `already_done`,
  `duplicate`, `blocked`), verdicts (`approve`, `reject`), severities (`blocker`, `major`, `minor`,
  `nit`) and role identifiers (`Orchestrator`, `Programmer`, `Designer`, `QA`, `Reviewer`);
- log lines, metric names, CSV/JSON exports, evidence file names and manifest `file` values;
- the fenced JSON schema keys and example values in prompts.

Localized display text may sit next to these values in the UI, but it never replaces them. For
example, the board may render `Běží` while `data-status="Running"`, and a Czech task may have
`role=Programmer` in the database and `Programátor` in the role chip.

## 7. Agent output language

### 7.1 Source of truth and scope

The supervisor resolves the language from `LanguageSettings` (`En` when unset) at the start of a
run and passes `AppLanguage` into every renderer. It does not use the browser cookie and does not
use the current thread culture. Pass it explicitly; the renderers must not read an ambient
`CultureInfo`. The three supervisor call sites that must be updated are
`src/AgentAtrium.Supervisor/RunExecutor.cs` (task and orchestrator prompts),
`src/AgentAtrium.Supervisor/ReviewGate.cs` (review prompt) and
`src/AgentAtrium.Supervisor/AutonomySessionRunner.cs` (autonomy goal/title). The selected language
applies to **generated human-readable prose** only:

- new task titles, descriptions and acceptance criteria produced by the orchestrator;
- new review summaries, finding messages and feedback produced by the reviewer;
- new run summaries produced by the builder (including the visible summary on Runs and the review
  input) and the evidence manifest `title`/`caption` values;
- new autonomy proposal titles, generated goal-wrapper prose and acceptance criteria, and report
  prose. The human-typed autonomy objective itself is stored verbatim.

The language setting is **not** an input translator. Text typed by a human (new request, edited
project/task fields, autonomy objective) is stored exactly as typed and is never machine-translated
or rewritten. Code, commands, paths, identifiers and the JSON contract are never translated.
Repository artifacts written by an agent — code, comments, documentation, test names and
conventional commit messages — stay in the repository's existing English convention; this policy
covers task, review, run and autonomy metadata, not the source tree.

### 7.2 Prompt directive

All four prompt sources append one `## Output language` section in the selected language. It must
carry the same rules in both modes:

- English directive:

```text
## Output language

Write every human-readable task title, description and acceptance criterion, run summary, review
summary, finding and feedback in English (en-GB). Keep every fenced JSON key,
disposition/verdict/severity value, role name, status or failure code, file path, command, commit
SHA, test name and identifier exactly as written. Do not translate code, paths or identifiers.
```

- Czech directive: the same instruction in Czech (`cs-CZ`), using the same list of things that must
  stay verbatim:

```text
## Output language

Piš všechny lidsky čitelné názvy úkolů, popisy, kritéria přijetí, souhrny běhů, souhrny revizí,
nálezy a zpětnou vazbu v češtině (cs-CZ). Všechny klíče v JSON bloku, hodnoty
disposition/verdict/severity, názvy rolí, kódy stavů a selhání, cesty k souborům, příkazy,
commit SHA, názvy testů a identifikátory zachovej přesně tak, jak jsou zapsané. Nepřekládej kód,
cesty ani identifikátory.
```

Placement and file ownership:

| File | Renderer | Directive placement | Language-aware output |
|---|---|---|---|
| `src/AgentAtrium.Core/Prompts/TaskPromptRenderer.cs` | builder | before `## Hard constraints` | run summary, evidence captions |
| `src/AgentAtrium.Core/Reviews/ReviewPromptRenderer.cs` | reviewer | before `## Verdict` | `summary`, finding `message`, `feedback` |
| `src/AgentAtrium.Core/Prompts/OrchestratorPromptRenderer.cs` | orchestrator | before `## Output contract` | `summary`, child `title`, `description`, `acceptanceCriteria` |
| `src/AgentAtrium.Core/Prompts/AutonomyPrompt.cs` | autonomy | in `RenderGoalDescription`, plus localized `BuildTitle` prefix and `AcceptanceCriteria` | proposal title, wrapper prose, acceptance criteria |

Renderer API, so the implementation has one shape:

- add `public AppLanguage Language { get; init; } = AppLanguage.En;` to `TaskPromptInput`,
  `OrchestratorPromptInput` and `ReviewPromptInput`; the existing `Render(input)` signature stays
  and reads `input.Language`, so old fixtures keep compiling and default to English;
- `AutonomyPrompt` takes explicit parameters: `RenderGoalDescription(string objective,
  AppLanguage language)`, `BuildTitle(string objective, AppLanguage language)`,
  `AcceptanceCriteria(AppLanguage language)` (replace the `const`) and
  `ReviewModeAutonomousMessage(AppLanguage language)` (replace the `const` for new rows);
  `Rules` stays a `const string`;
- every supervisor call site sets the resolved language explicitly; do not leave the default as a
  hidden fallback in production code.

The prompt skeleton, headings and safety policy stay in English; the directive controls the
**model's output**, not the prompt's own language. `AutonomyPrompt.Rules` is canonical English
policy appended to the prompt and stays English; it must not be weakened by translation.
`AutonomyPrompt.ReviewModeAutonomousMessage` is human-facing refusal text, not a prompt directive:
new occurrences use the selected language, while already persisted rows are not rewritten.
`BuildTitle` uses `Autonomie: ` for Czech and `Autonomy: ` for English; an existing persisted title
is never rewritten.

### 7.3 Unchanged machine contract

Even when the prose is Czech:

- the orchestrator returns the same fenced JSON keys: `disposition`, `summary`, `evidence`, `tasks`,
  `role`, `title`, `description`, `acceptanceCriteria`, `priority`, `maxAttempts`;
- `disposition` remains one of `work`, `already_done`, `duplicate`, `blocked`;
- the role identifiers stay spelled `Programmer`, `Designer`, `QA` and `Reviewer` wherever the
  contract names them. `Reviewer` is the automatic review lane and is never emitted as a planned
  child task; the orchestrator must not emit `Orchestrator` as a task either;
- the reviewer returns `verdict`, `summary`, `findings`, `feedback`, with `verdict` `approve` or
  `reject` and `severity` `blocker`, `major`, `minor` or `nit`;
- statuses, failure reasons, stop reasons, event types and loop actors keep their English
  identifiers; `data-*` attributes keep their invariant values;
- prompt output remains deterministic for identical input and is independent of the process's
  current culture.

`evidence` and `findings` may contain Czech prose, but file paths, test names, commit SHAs and
commands inside them stay verbatim. The parser, state machines and API must never parse or compare
localized prose.

### 7.4 Role labels in the UI

The database, prompts, API and JSON always use the identifiers `Orchestrator`, `Programmer`,
`Designer`, `QA` and `Reviewer`. The UI may render Czech labels from the catalog:

| Identifier | English label | Czech label |
|---|---|---|
| `Orchestrator` | Orchestrator | Orchestrátor |
| `Programmer` | Programmer | Programátor |
| `Designer` | Designer | Designér |
| `QA` | QA | QA |
| `Reviewer` | Reviewer | Recenzent |

The translation is presentation-only: selecting Czech must not change `Roles.Name`, the value in
`data-role`, the orchestrator role option, or the JSON `role` value. `QA` stays `QA`; it is already
the Czech technical abbreviation and is not expanded in the title chip.

## 8. What is not translated

The following are stable identifiers and must remain byte-identical in both modes:

1. **`data-testid` names and `data-*` values.** The project-lifecycle names (`project-card`,
   `project-archive-dialog`, `danger-delete-project`, …) are listed in
   `docs/PROJECT_LIFECYCLE.md` §10.3. The shared chrome IDs are owned by the components, not by
   `docs/UI_POLISH.md` (which governs the 64 px header geometry, navigation placement and
   responsive rules): `app-nav`, `nav-board`, `nav-office`, `nav-runs`,
   `nav-settings` and `nav-workers` in `AppNavigation.razor`; the project switcher names
   `project-switcher`, `project-switcher-option`, `project-switcher-search` and
   `project-switcher-new` in `ProjectSwitcher.razor`; `theme-toggle` in
   `ThemeToggle.razor`; `task-run-evidence` in `TaskCardView.razor` and `TaskRowView.razor`. This
   feature adds exactly two new names, `language-toggle` and `language-error`; neither is
   translated. A translated `data-testid` breaks every automation and is a defect. Add both new
   names to the `docs/TESTING.md` inventory, not to the project-lifecycle table.
2. **API routes, JSON field names, query parameters, enum names and enum values.** This includes
   `status`, `disposition`, `verdict`, `severity`, `stopReason`, `failureReason`, event types,
   loop actors and the `/api/*` payloads. API `message` text is not translated per request; it is
   whatever the persisted or generated record contains, while the machine `code` always stays
   English.
3. **Status and failure code identifiers** (`Ready`, `Running`, `Review`, `Blocked`, `Done`,
   `Cancelled`, `Succeeded`, `Failed`, `TimedOut`, and every `RunFailureReason`/stop-reason code).
   The board may show `Připraveno` or `Selhalo` in the pill, but `data-status`, API values and
   persisted columns keep the English code.
4. **Role identifiers** `Programmer`, `Designer`, `QA`, `Reviewer` and `Orchestrator` required by
   `OrchestratorPromptRenderer` and stored in `Roles.Name`. Only the visible label may be Czech.
5. **Code and machine text:** CSS classes, component names, file paths, branch/worktree names,
   commands, environment variables, test names, commit SHAs, GUIDs, agent names, project names,
   product name `AgentAtrium`, and the fenced JSON keys in prompts.
6. **Evidence file names** in `.agentatrium/evidence`, including `manifest.json` and the `file`
   values. The manifest `title` and `caption` are human copy and are localized.
7. **Canvas decoration labels** that are part of the office art/spec (for example
   `MEETING · DECORATION`). They are decoration, not state, and remain as specified in
   `docs/OFFICE_LAYOUT.md`; the office sidebar, toolbar, agent states and time labels are localized.
8. **Historical English records.** Existing task titles, descriptions, acceptance criteria, run
   summaries, review summaries/findings and autonomy objectives are not rewritten. See §9.

`aria-label`, `title`, `alt`, `placeholder`, `PageTitle`, the document `<title>` and visible helper
text are **not** identifiers: they are human copy and must be translated.

## 9. Historical data and the fix boundary

Persisted English task titles (and descriptions, acceptance criteria, run/review summaries) are
**not rewritten** when the language changes. They stay in the language in which they were created;
the UI chrome around them changes. This is deliberate: rewriting human or agent-authored text would
destroy review evidence and produce a misleading history.

The fix applies to **new orchestrator and agent output**: a task generated by the orchestrator
after the switch to Czech is written in Czech; a task created before it stays English, and a task
whose title a human typed stays in the language the human typed. A run already in flight keeps the
language of the prompt it started with; the new setting applies to prompts rendered after the
change. Switching back to English does not translate Czech records. There is no backfill migration,
no background translation job and no read-time machine translation. `docs/TESTING.md` must record
this boundary so a future test does not assume otherwise.

## 10. Copy rules and Czech glossary

### 10.1 Catalog

#### Shipped catalog (normative)

The shipped implementation is the type-safe catalog in `src/AgentAtrium.Web/Localization`:
`AtriumText` (abstract base), `EnglishText` (every key with its English value), `CzechText` (derives
from `EnglishText` and overrides every key) and the static `UiText` accessor that resolves
`AtriumText.For(CultureInfo.CurrentUICulture)`. Each area is a group class (`CommonText`,
`BoardText`, `TeamText`, …) with one `virtual` string property per key; the Czech subclass
overrides every member. The parity gate is `LocalizationCatalogTests` (§11.1). New strings are added
as a property in the English group and its Czech override in the same change. The shipped code has
**no** `.resx` file, **no** `IStringLocalizer` wiring and **no** `Resources` folder.

The `.resx` layout described in the rest of §10.1 is the original design record and is **not** the
implementation. It applies only if the project ever migrates to `.resx`; until then, do not add a
`Resources` folder, a marker type or `AddLocalization` for this catalog. `docs/TEAMS.md` §10 follows
the shipped catalog, and the two documents agree on that point.

#### Original `.resx` design record (not implemented)

The repository has **no** `Resources` folder, no `.resx` files and no `IStringLocalizer` wiring
today; the files and registrations described here are the historical plan, like `UiFormat.cs` in
§6, and are kept only so a future migration has a reference. They must not be added while the
shipped catalog is in use.

The layout only works if the resource base name matches the embedded resource name. The rule:
ASP.NET Core's `ResourceManagerStringLocalizerFactory` composes the base name as
`ResourcesPath + '.' + (type full name minus the assembly root namespace)`, and the SDK names the
embedded resource after the project-relative file path with `/` replaced by `.` and the root
namespace prepended. With root namespace `AgentAtrium.Web`, `ResourcesPath = "Resources"` and the
marker type `AgentAtrium.Web.UiStrings`, the base name is `AgentAtrium.Web.Resources.UiStrings`,
which is exactly the embedded name of `Resources/UiStrings.resx`. A marker type left in
`namespace AgentAtrium.Web.Resources;` at the same path would demand
`AgentAtrium.Web.Resources.Resources.UiStrings`, match nothing and render raw keys. Do not rename
the folder to `Resources/Resources/`; keep the marker in the root namespace.

- English source strings (new): `src/AgentAtrium.Web/Resources/UiStrings.resx`, the neutral resource,
  named exactly that.
- Czech satellite strings (new): `src/AgentAtrium.Web/Resources/UiStrings.cs.resx`. The SDK builds it
  into a Czech satellite assembly automatically; do not set custom logical names and do not add
  manual `<EmbeddedResource>` items.
- Marker type (new): `src/AgentAtrium.Web/Resources/UiStrings.cs` with `namespace AgentAtrium.Web;`
  and an empty `public sealed class UiStrings;`. The C# namespace must be the assembly root
  namespace, not the folder name, for the base name above to resolve. It only anchors
  `IStringLocalizer<UiStrings>`; it holds no members and no copy.
- Accessor wiring:
  - `Program.cs` adds `builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");`
    next to the existing service registrations, and `app.UseRequestLocalization()` after the
    culture provider setup from §3.1 and before routing/endpoints. No new NuGet package:
    `Microsoft.Extensions.Localization` and `Microsoft.AspNetCore.Localization` ship with the web
    framework.
  - `src/AgentAtrium.Web/Components/_Imports.razor` adds
    `@using Microsoft.Extensions.Localization` and `@inject IStringLocalizer<UiStrings> L`; the
    marker resolves through the file's existing `@using AgentAtrium.Web`, so no additional using is
    needed. Every component can then render `@L["Header.Language"]` without per-component injection.
  - Static display helpers (`TaskTiming`, `RunDisplay`, `OfficeDisplay`, `UiFormat`) do not create a
    localizer and do not read `CultureInfo.CurrentCulture` to choose strings. They stay
    culture-parameterized: `TaskTiming` and `RunDisplay` take the `DurationLabels` record from §6.2,
    and the component passes the localized labels or the injected `L` in.
- Keys are stable, descriptive and area-prefixed: `Nav.Board`, `Nav.Office`, `Header.Language`,
  `Board.QueuedTab`, `Board.ProgressTab`, `Board.FailedTab`, `Board.DoneTab`,
  `Board.ProgressHint`, `Board.FailedHint`, `Board.EmptyFailed`, `Board.SearchTitle`,
  `Board.NewTask`, `Board.RunEvidence`, `Common.Retry`, `Runs.Empty`,
  `Search.Title`, `Search.Placeholder`, `Search.SuggestionsAria`, `Search.EmptyHint`,
  `Search.NoResultsQuery`, `Errors.LanguageSaveFailed`, and the duration keys `Duration.Second.Short`,
  `Duration.Second.One`/`Few`/`Many`/`Other` (same for `Minute`, `Hour`, `Millisecond`). Do not use
  English sentences as keys.
- The neutral resource is English. A missing Czech key falls back to English at runtime, so a
  parity test (not the fallback) is the gate: missing or extra keys fail the test run, and every
  placeholder (`{0}`, `{1}`, `{count}`) must match exactly. The parity test reads both `.resx`
  files as XML (`name`/`value` pairs); it must not resolve through `IStringLocalizer`, which would
  hide a missing Czech entry behind the English fallback.
- Prompt directives are not UI resources; they live in Core and are selected by `AppLanguage`.
- Never concatenate translated fragments. Use one key with placeholders and a culture-aware
  formatter. Never call `string.Replace` to localize.
- Use `{count}` plus a plural helper for counts: `one`/`few`/`many`/`other` for Czech, `one`/`other`
  for English.

### 10.2 Style

- English: sentence case, active voice, no exclamation marks, no trailing period on buttons and
  labels, periods on full sentences.
- Czech: infinitive for actions (`Uložit`, `Zrušit`, `Vytvořit`, `Zkusit znovu`), nouns for labels,
  impersonal or second-person plural for messages; no `prosím` padding. Use Czech quotation marks
  `„…“` and a non-breaking space before a unit where the culture formatter does not supply it.
- Keep the product name, agent names (`Aria`, `Milo`, `Nova`, `Iris`, `Lina`), project names,
  branch names and commands unchanged.
- Do not translate dates, numbers or durations by hand; route every one through the formatter from
  §6.
- Czech is a complete mode apart from the decorative canvas label in §8.7: do not leave an English
  heading next to Czech body copy on a translated page. If a string has no key yet, add the key in
  both resources in the same change.

### 10.3 Glossary

The English column is the current board/office/runs vocabulary; the Czech column is the agreed
translation. Use these nouns consistently in headings, tabs, empty states, aria-labels and prompt
summaries.

| English | Czech | Notes |
|---|---|---|
| task | úkol | `Úkoly`; `Nový úkol`; `Task` in code/IDs stays English |
| goal | cíl | top-level request and parent of child tasks; `Cíl` / `Cíle` |
| run | běh | `Běhy`, `Historie běhů`, `Spustit běh`; run id stays a GUID |
| agent | agent | `Agenti`; agent names are proper nouns |
| loop | smyčka | `Smyčka supervisora`; loop state labels are translated, state codes are not |
| review | revize | the gate/status; `Recenzent` is the role, see §7.4 |
| verify | ověření | noun; `Ověřit` is the verb; `Ověření selhalo` |
| worker | pracovní uzel | a worker node, not an agent; nav label `Pracovní uzly` |
| project | projekt | `Projekty`; project names are proper nouns |

Supporting chrome, for consistency:

| English | Czech |
|---|---|
| Board | Nástěnka |
| Office | Kancelář |
| Runs | Běhy |
| Projects | Projekty |
| Settings | Nastavení |
| Workers | Pracovní uzly |
| Done | Hotovo |
| Active | Aktivní |
| Blocked | Zablokováno |
| Needs attention | Vyžaduje pozornost |
| New request | Nový požadavek |
| New task | Nový úkol |
| Run evidence | Evidence běhu |
| No run yet | Zatím žádný běh |
| Retry | Zkusit znovu |
| Search | Hledat |
| Theme | Motiv |
| Language | Jazyk |

## 11. Test checklist

All tests below are required before this feature is merged. Add a row for each to the inventory in
`docs/TESTING.md`; a test that only checks "the handler ran" is not coverage.

### 11.1 Catalog parity

The shipped parity gate is `LocalizationCatalogTests` in `tests/AgentAtrium.Tests/Web/`:

- Every public group property on `EnglishText` is overridden by a distinct Czech group type, and
  every string property in each group is overridden with a non-empty Czech value; a missing or
  extra member fails the theory.
- Placeholder parity (`{0}`, `{1}`, `{count}`) is asserted per key; count methods are pinned for
  0, 1, 2 and 5 in both languages.
- `UiText` resolves `EnglishText`/`CzechText` from `CultureInfo.CurrentUICulture` and falls back to
  English for an unknown culture.

The `.resx` checks below are conditional and apply only if the project migrates off the shipped
catalog; they are not a second gate today.

- `UiStrings.resx` and `UiStrings.cs.resx` have exactly the same key set; no missing key, no extra
  key, no empty value. The parity test parses both files as XML; resolving through
  `IStringLocalizer` would pass on the English fallback and is not acceptable.
- The localization wiring is exercised by a component test: `@L["Header.Language"]` resolves to
  `Language`/`Jazyk` with `ResourcesPath = "Resources"` and the marker `AgentAtrium.Web.UiStrings`,
  and the test asserts the composed base name `AgentAtrium.Web.Resources.UiStrings` equals the
  embedded name of `Resources/UiStrings.resx`. A missing `AddLocalization`, a marker moved back into
  `namespace AgentAtrium.Web.Resources;`, or a missing `_Imports.razor` registration must fail the
  test instead of rendering the raw key in production.
- Every placeholder in a key appears with the same name and count in both languages; formatting
  placeholders keep their type.
- A key used in Razor is present in both resources; an orphan resource key is reported.
- The formatting helpers produce the §6 table for `en-GB` and `cs-CZ`, including `1 234,5`,
  `7. 12. 2026` and the Czech plural forms for 0, 1, 2, 5 and 1.5. Durations are covered through
  `TaskTiming.Duration`, `TaskTiming.DurationLong` and `RunDisplay.Duration` with a `DurationLabels`
  built for each culture (§6.2): assert both short forms (`45s` / `45 s`, `1h 12m` / `1 h 12 min`)
  and the long buckets (`1 hour 12 minutes` / `1 hodina 12 minut`, `5 minutes` / `5 minut`,
  `1,5 hodiny`). Dates, numbers, percentages, currency and the timezone label are covered through
  the new `UiFormat` helper (`src/AgentAtrium.Web/Models/UiFormat.cs`).
- No human-facing `ToString(CultureInfo.InvariantCulture)` remains in a Razor view or display
  helper; machine attributes still use it.

### 11.2 Default resolution and persistence

- Cookie `atrium-language=cs` wins over a saved `en` row and over `Accept-Language: en`.
- No cookie + saved row `cs` wins over `Accept-Language: en`.
- No cookie + no row + `Accept-Language: cs-CZ, en;q=0.8` resolves to Czech.
- No cookie + no row + neutral `Accept-Language: cs` resolves to Czech (`cs-CZ`); neutral
  `Accept-Language: en` resolves to English (`en-GB`). These are the cases the framework provider
  cannot handle, so they pin the custom provider.
- `Accept-Language: en;q=0.5, cs;q=0.9` resolves to Czech: quality outranks header order.
- `Accept-Language: de-DE, cs;q=0.8` resolves to Czech: an unsupported range is skipped, not fatal.
- `Accept-Language: cs;q=0` resolves to English, and `Accept-Language: cs;q=0, cs-CZ` resolves to
  Czech: a zero quality is rejected rather than treated as a preference.
- `Accept-Language: en-US` resolves to English (`en-GB`); `Accept-Language: cs-SK` resolves to Czech
  (`cs-CZ`): the mapping uses the primary subtag only.
- No cookie + no row + `Accept-Language: sk-SK` resolves to English (Slovak is not Czech).
- No cookie + no row + `Accept-Language: *` resolves to English; a malformed entry
  (`xx-YY, nonsense;q=abc`) is dropped without throwing and the next entry decides.
- No cookie + no row + no header resolves to English.
- The configured `RequestLocalizationOptions` contain exactly the cookie, settings and
  `AtriumAcceptLanguageProvider` providers in that order, with `DefaultRequestCulture = en-GB` and
  supported cultures exactly `en-GB`/`cs-CZ`; the framework query, cookie and Accept-Language
  providers are absent.
- Invalid cookie `cz` is ignored and falls through; a case variant `CS` is accepted and normalized.
- `LanguageSettingsStore` round-trips `en`/`cs`, enforces the singleton id, updates `UpdatedAt`/
  `UpdatedBy`, and leaves no row on a fresh database.
- Switcher success writes the row once, sets the cookie and reloads; switcher failure leaves the row
  and cookie unchanged and shows `language-error`.
- The supervisor reads the saved row (not a cookie, not `CurrentCulture`) and falls back to English
  when unset.

### 11.3 Rendered Board, Office, Runs and run detail

- At 1440 px and 390 px, `language-toggle` renders inside `app-nav` immediately after
  `theme-toggle` on Board, Office, Runs and run detail; it is visible, labelled and does not wrap
  the header.
- Both modes render the same `data-testid` set and the same `data-*` values; only text differs
  (snapshot the attributes, not just the text).
- Czech Board: nav, tabs, row labels, run-evidence labels, `No run yet`, priority/search/dialog
  copy and the supervisor panel are Czech. English Board keeps its current English copy and layout;
  its date, time, duration and cost values follow the §6.2 `en-GB` formats.
- Czech Office: sidebar counts, state labels, desk roster, transcript headings, toolbar and the
  office timezone label are Czech; the persisted `data-timezone` id and canvas decoration label are
  unchanged.
- Czech Runs and run detail: headings, empty state, review panel, verify/failure labels, timeline
  and the back link are Czech; status/failure codes and `data-*` values are unchanged.
- `<html lang="cs-CZ" data-language="cs">` in Czech and `en-GB`/`en` in English.
- The switcher selection survives a reload and returns on a second page; clearing the cookie but
  keeping the row still yields Czech; clearing both falls back to the browser header.
- A seeded English task stays English after switching to Czech; a new orchestrator task created
  after the switch is Czech. No backfill or read-time translation occurs.
- Role chips show `Programátor`/`Recenzent` in Czech while `data-role`, API JSON and `Roles.Name`
  remain `Programmer`/`Reviewer`.

### 11.4 Prompt directives

- `TaskPromptRenderer`, `ReviewPromptRenderer`, `OrchestratorPromptRenderer` and `AutonomyPrompt`
  each emit the English directive for `En` and the Czech directive for `Cs`.
- The directive is before the output contract/verdict/hard constraints as specified in §7.2 and
  appears exactly once.
- The orchestrator JSON schema keys, `disposition` values and role names are unchanged in Czech
  output; the reviewer `verdict`/`severity` values and JSON keys are unchanged.
- `AutonomyPrompt.BuildTitle` uses `Autonomie: ` in Czech and `Autonomy: ` in English;
  `AcceptanceCriteria` is localized; `Rules` stays the canonical English policy text; a new
  `ReviewModeAutonomousMessage` follows the selected language while an already persisted one is
  untouched.
- Identical input renders byte-identical prompts, and rendering is independent of the process's
  `CurrentCulture` (keep the existing determinism tests). Existing exact-prompt fixtures may be
  updated once for the new directive; do not delete those assertions.
- A Czech orchestrator plan can produce a task whose title/description/acceptance criteria are
  Czech while `role` is still `Programmer` and the parser accepts it unchanged.

## 12. Out of scope

- No third language, no RTL layout, no region-specific variants beyond the two cultures above.
- No per-user accounts, per-project language column or URL-prefixed locale routes (`/cs/...`).
- No translation of persisted historical text, API identifiers, logs or machine codes.
- No localization of `/api/*` response contracts; API consumers keep the invariant contract.
- No canvas repaint or translation of decorative art labels in this change.

## 13. References

- `docs/SPEC.md` §11 — the UI design system, shared header, Board/Office/Runs/Settings surfaces.
- `docs/TESTING.md` — policy, layers, fixture patterns and the feature → test inventory that this
  change must extend.
- `docs/PROJECT_LIFECYCLE.md` §10.3 — the authoritative project-lifecycle `data-testid` and required
  `data-*` contract.
- `docs/UI_POLISH.md` — the 64 px shared header, navigation placement, theme toggle and responsive
  rules.
- `src/AgentAtrium.Web/Components/Layout/AppHeader.razor`,
  `AppNavigation.razor`, `ThemeToggle.razor`, the new `LanguageToggle.razor`,
  `src/AgentAtrium.Web/Components/App.razor`, `_Imports.razor` and `Program.cs`.
- Request-localization files (shipped): `src/AgentAtrium.Web/Localization/AtriumRequestCultureProvider.cs`
  and `AtriumCulture.cs`, the custom `atrium-language` cookie and `LanguageSettings` providers
  (§3.1, §3.2). The `AtriumAcceptLanguageProvider.cs` name in the §3.2 design record is not a
  shipped file.
- Localization files (shipped): `src/AgentAtrium.Web/Localization/AtriumText.cs` (`AtriumText`,
  `UiText`, the English group classes), `EnglishText.cs` (the English values),
  `CzechText.cs` (the Czech overrides), `AtriumCulture.cs` and `AtriumRequestCultureProvider.cs`,
  plus `src/AgentAtrium.Web/wwwroot/js/language.js` (the `atriumSetLanguageCookie` helper loaded
  from `App.razor`). The `Resources/UiStrings*` files in the `.resx` design record (§10.1) are not
  shipped and must not be added while the type-safe catalog is the implementation.
- `src/AgentAtrium.Web/Models/TaskTiming.cs`, `RunViews.cs` (`RunDisplay`), the new `DurationLabels.cs`
  (§6.2) and the new `UiFormat.cs`;
  `src/AgentAtrium.Web/Components/Office/OfficeDisplay.cs`, `PixelOfficeView.razor`, `DeskView.razor`
  and `Components/Dashboard/AutonomySessionBanner.razor` for formatting call sites.
- `src/AgentAtrium.Core/Prompts/TaskPromptRenderer.cs`,
  `src/AgentAtrium.Core/Reviews/ReviewPromptRenderer.cs`,
  `src/AgentAtrium.Core/Prompts/OrchestratorPromptRenderer.cs`,
  `src/AgentAtrium.Core/Prompts/AutonomyPrompt.cs`.
- `src/AgentAtrium.Core/Domain/SupervisorSettings.cs` — **deleted by `e228901`**, along with
  `src/AgentAtrium.Supervisor/SupervisorSettingsStore.cs` and its tests; §5.1 quotes the former shape
  to copy (one fixed-id row with `UpdatedAt`/`UpdatedBy`) and forbids resurrecting it.
- `src/AgentAtrium.Infrastructure/DependencyInjection.cs` (`AddAtriumInfrastructure`, the single
  registration point) and `src/AgentAtrium.Supervisor/DependencyInjection.cs`
  (`AddAtriumSupervisor`, the supervisor consumer) — see §5.1.

## 14. Verification of this document

This change is documentation only: the commits for this task touch only `README.md` and
`docs/LOCALIZATION.md`, with no change under `src/`, `tests/`, `web/` or the migrations. Other
`src/`/`docs/` changes visible in `git diff dev...HEAD` are inherited from the branch base, not
part of this task, so the contract can be implemented on a green baseline. Run on the branch before
handoff:

| Command | Result |
|---|---|
| `dotnet build AgentAtrium.slnx` | exit 0 — 0 errors, 5 pre-existing warnings (1 × CS8604 in `ReviewGateTests.cs`, 4 × EF1002 in `ProjectLifecycleTests.cs`); none introduced by this change |
| `dotnet test AgentAtrium.slnx --no-build` | exit 0 — 1482 passed, 0 failed, 0 skipped |

The tests listed in §11 belong to the implementation and do not exist yet; they are the
implementer's deliverable, not part of this document.
