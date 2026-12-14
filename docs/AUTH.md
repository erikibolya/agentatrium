# Authentication, accounts and the administrator bootstrap

AgentAtrium now has first-party human accounts. This document is the operational contract for the
account model, the session cookie, the anonymous boundary, the first administrator and recovery.

## 1. What is protected

Anonymous requests may reach only:

- `GET /login` and `GET /register` (the auth pages themselves);
- `POST /auth/login`, `POST /auth/register` and `POST /auth/logout`;
- `GET /api/health`;
- `GET`/`HEAD` requests for static **files** with a static asset extension (`.css`, `.js`, `.json`,
  images, fonts, …), for example `/js/theme.js`, `/office/*.png` and
  `/office/office-assets.json`.

Two more kinds of entries are allowlisted by path prefix rather than by extension:

- framework paths `/_blazor`, `/_framework` and `/_content`. `/_framework` and `/_content` serve
  static files; the `/_blazor` SignalR hub endpoint itself still requires the cookie (the fallback
  `[Authorize]` policy applies), so an anonymous tab cannot open a circuit;
- the machine surfaces `/api/maintenance` and `/api/worker`, which validate their own key/token and
  return `401` without it.

The read-only MCP endpoint (default `/mcp`, `Atrium:Mcp:Path`) is **not** in this list. Its
bearer-token/loopback guard runs before the cookie gate and, on success, gives the caller an
authenticated machine principal, so the same gate and endpoint `[Authorize]` fallback admit it
without a browser cookie. Without a valid token it returns JSON `401`, never a login redirect.
`AtriumMcpOptions.Validate` refuses an MCP path that overlaps an app or framework route, because a
machine credential must never stand in for the cookie on a human surface. See `docs/MCP.md`.

There is deliberately **no anonymous directory-prefix rule**. `/office/` is not a blanket entry:
Blazor ignores a trailing slash, so `GET /office/` also matches the protected `/office` page. The
office art in that folder stays anonymous only because each request names a file with a static
asset extension (`.png` or the `.json` manifest). Never add a page route (or a prefix that contains
one) to the allowlist.

The extension rule is method-aware: only a read (GET/HEAD) can use it, so a state-changing request
to a path that merely ends in `.json` or `.css` still needs the cookie. `AtriumAuthPaths.AllowsAnonymous`
takes the method as a **required** argument (there is no implicit GET default), and a missing/null
method fails closed. Every other page redirects to `/login?returnUrl=…`; every other API returns
`401`.

Authorization is enforced in two layers:

1. `AtriumAuthPaths` in `src/AgentAtrium.Web/Infrastructure/AtriumAuthPaths.cs` is the HTTP gate
   applied before endpoint routing. It is the complete anonymous allowlist; keep it small and review
   every addition.
2. `MapRazorComponents<App>()` is **not** marked `AllowAnonymous`. Every routable page carries the
   `[Authorize]` attribute from `_Imports.razor`, which becomes endpoint metadata, so static SSR of
   an app page is denied even if the path gate is widened. `/login` and `/register` are the only
   pages that opt out with `[AllowAnonymous]`.
   `AuthWebTests.EveryPageEndpoint_RequiresAuthorizationExceptTheTwoAuthPages` walks the endpoint
   table and fails if any other page gains anonymous metadata.

## 2. Accounts

An account has a display name, an email address, a normalized lookup email, a password hash, a
security stamp, a role (`User` or `Admin`), a lockout window and timestamps. Only the hash is
stored. The hasher is ASP.NET Core Identity's PBKDF2 `PasswordHasher<Account>` from
`Microsoft.Extensions.Identity.Core`; the plaintext password is never written to the database, a
log, a test or an evidence file.

`LastLoginAt` is recorded on every successful sign-in, including the one open registration performs
right after creating the account, so `/account` shows a real "Last sign-in" instead of the
"first sign-in" placeholder for a session that is already established. The bootstrap/recovery start
does not count as a sign-in, so a freshly bootstrapped administrator still reads "This is the first
sign-in" until someone signs in.

Open registration always creates `User`. The registration form has no role field and the server
does not read one. The only ways to get an `Admin` are the environment-gated bootstrap below, the
break-glass recovery path, or an existing administrator promoting the account on `/admin/users`.
Both bootstrap paths require server/secret access; the admin surface requires the acting admin role
on every server-side check.

An administrator can deactivate an account instead of deleting it. Deactivation sets
`DeactivatedAt`, keeps the account, projects, tasks, runs and memberships, and rotates the security
stamp so every cookie stops validating. Sign-in responds with the generic invalid-credentials
result, so the public form does not disclose whether the address exists or why it cannot sign in.
Reactivating clears the marker and issues a fresh stamp. The last active administrator cannot be
demoted or deactivated.

### Password policy

`AtriumPasswordPolicy` in `src/AgentAtrium.Core/Security/AtriumPasswordPolicy.cs` is the single
rule set used by registration, password change and bootstrap:

- at least 12 characters;
- at most 256 characters;
- at least one uppercase letter, one lowercase letter, one digit and one symbol.

The registration page and the account page show this text. The server validates it again; browser
`required` attributes are not the authority.

### Normalization and duplicate email

Emails are trimmed and must be a plain address (no `Display Name <address>` form). The original
casing is kept for display; `NormalizedEmail` is the lower-invariant value used for lookup and the
unique index. A duplicate registration returns the same generic validation answer as any other
rejected form ("we couldn't create an account with those details"), not a distinct duplicate code or
an account-existence confirmation. The unique index is the final guard against a registration race.

Open registration cannot be made perfectly non-enumerating without email verification: the
submitted address either creates an account or it does not, and that is visible to the caller. The
server does not add a second signal on top of that inherent one — login, lockout and the response
text/code never confirm whether an address exists. Deployments that need strict address privacy
must add email-verified registration as a later feature rather than relying on the open form.

### Lockout and rate limiting

Five consecutive failures lock the account for 15 minutes. The counter and lockout are persisted on
the account. The sign-in form always says "email or password is incorrect" for an invalid address,
a wrong password and a locked account, so the public page does not enumerate accounts.

The auth form endpoints have a fixed-window rate limit of 20 requests per minute per remote IP. The
rate limiter returns `429` and never bypasses the account lockout. The status-code re-execution
page is deliberately skipped for `/api`, `/auth` and `/_blazor`, so the throttle reaches the
browser as a real `429` instead of being re-executed as the session-protected `/not-found` page
(which would redirect an anonymous caller to login and hide the limit).

## 3. Session cookie

- Name: `atrium.auth` (`AgentAtrium:Security:CookieName`).
- `HttpOnly`, `SameSite=Lax`, `Path=/`, `IsEssential`.
- `Secure` in production (`RequireSecureCookie=true`); development and test hosts use
  `SameAsRequest` so a plain HTTP loopback still works.
- 8-hour sliding session by default (`SessionHours`).
- "Remember me" is a persistent cookie for 30 days (`RememberMeDays`).
- The cookie carries `NameIdentifier`, display name, email, role and a security stamp.
- On every request the cookie handler re-reads the account and rejects the cookie when the account
  is gone, is deactivated, or the stamp no longer matches.

The security stamp is rotated by a password change, "sign out everywhere", an administrative role
change and a deactivation. That invalidates every existing cookie on its next request, including
the browser that performed the change. The current browser is signed out explicitly and sent back
to `/login` with a clear message.

### Key ring persistence

Cookies and antiforgery tokens are protected by the ASP.NET DataProtection key ring. The preview
stack bind-mounts `/mnt/user/appdata/agentatrium/dataprotection` at
`/home/ubuntu/.aspnet/DataProtection-Keys`; the host directory must be owned by uid/gid 1000 and
mode 0700, because the container runs as `ubuntu`. Without that mount every container restart
invalidates all sessions and any form opened before the restart fails with a 400 antiforgery error.
A fresh named volume is root-owned and the `ubuntu` user cannot create the key, so do not replace
this with an uninitialised named volume. The key ring is not a secret store, but losing it signs
every user out.

### Blazor circuit revocation

A cookie is not the only copy of the session: an interactive Blazor Server circuit caches its
`AuthenticationState` for the lifetime of the tab. The HTTP cookie handler alone would let an
already-open circuit keep its old claims after a password change or "sign out everywhere".

`AtriumRevalidatingAuthenticationStateProvider` (registered as the scoped
`AuthenticationStateProvider`) closes that gap in two ways:

- it derives from `RevalidatingServerAuthenticationStateProvider` and re-checks the account,
  security stamp and role every 2 minutes;
- the password-change and sign-out-everywhere endpoints publish the account id through
  `AtriumCircuitAuthSignal`, so every live circuit for that account revalidates immediately.

When the check fails the circuit is switched to an anonymous principal. `AuthorizeRouteView`
unmounts the protected page and `RedirectToLogin` performs a full navigation to
`/login?returnUrl=…&expired=1`, so the stale circuit cannot keep invoking `LoopControlService`,
`ReviewDecisionService` or any other application service and the operator sees the same expired
session message as a rejected cookie. The periodic check is the safety net for a stamp change that
did not come through an auth endpoint (for example the recovery/bootstrapping service).

Expired or rejected cookies redirect to `/login?returnUrl=…&expired=1`; the page shows
"Your session expired. Sign in again."

## 4. Return URLs and antiforgery

The login and registration forms carry a `returnUrl`. Only local absolute paths are accepted;
absolute URLs, protocol-relative URLs (`//host`), backslash tricks and the auth pages themselves
fall back to `/`. The same normalizer is used by the cookie challenge.

Every auth form renders `<AntiforgeryToken />` and posts to a real endpoint. The endpoint calls
`IAntiforgery.ValidateRequestAsync` before reading the form; a missing or stale token fails the
request without creating an account or signing anyone in. The antiforgery cookie is
`atrium.antiforgery`, `HttpOnly`, `SameSite=Strict` and `Secure` in production.

The auth pages are plain HTML form posts, not a SignalR-only handler, so the cookie and the
antiforgery token travel in the same HTTP request and can be tested through the real UI path.

### State-changing API requests

The same cookie protects the JSON API. `SameSite=Lax` already prevents an ordinary cross-site
top-level POST from carrying the cookie. As a second fence, `AtriumApiCsrfGuard` refuses an unsafe
(non-GET/HEAD/OPTIONS) `/api` request when its browser provenance headers name another origin: a
present `Origin` must match the request scheme, host and port exactly, and a present
`Sec-Fetch-Site` must be `same-origin`. The guard runs after the cookie gate, so an anonymous
request still gets 401, and it returns `403 {"error":"cross_origin"}` before the handler without
echoing the supplied origin. Requests with neither header are non-browser first-party callers
(tests, CLI, the Blazor circuit) and are not required to carry a browser CSRF token. The machine
surfaces `/api/maintenance` and `/api/worker` are exempt and keep their deployment-key or
worker-token boundary.

## 5. First administrator: bootstrap

Open registration cannot create an administrator. On an installation where the account table is
empty, set the bootstrap values from the environment (or a secret store) for **one start**:

```bash
export AgentAtrium__Security__BootstrapAdmin__Enabled=true
export AgentAtrium__Security__BootstrapAdmin__Email=admin@example.local
export AgentAtrium__Security__BootstrapAdmin__DisplayName="Administrator"
export AgentAtrium__Security__BootstrapAdmin__Password='use-a-strong-unique-password'
dotnet run --project src/AgentAtrium.Web
```

The startup order is: EF migrations, the normal project/role seed, then
`AdminBootstrapService`. The service creates the Admin only while `Accounts` is empty. It hashes the
password, sets `IsBootstrapAdmin`, and assigns every existing project and task whose owner is still
null to that account. Existing rows are never deleted or recreated. A second start with a different
bootstrap email does not create a second admin.

If bootstrap or recovery is enabled and the database is **unavailable at startup**, the service logs
a critical error and fails the host instead of coming up without its account table. This is
deliberate: a silent boot would let open registration create the first (User) account and the
one-time bootstrap would then skip forever, leaving the installation with no administrator. Fix or
restore the database and start again; the bootstrap runs exactly once, when it actually succeeds.
The same fail-fast applies to a missing, malformed or weak bootstrap password.

After the first successful start:

1. remove `AgentAtrium__Security__BootstrapAdmin__Password` and set
   `AgentAtrium__Security__BootstrapAdmin__Enabled=false`;
2. sign in, change the bootstrap password from `/account` (this signs every device out), or keep
   using the configured password and rotate it like any other secret;
3. keep the email/display name only if you want recovery to target that account.

Never commit the password. The committed `appsettings.json` contains only the disabled flag and the
non-secret lifetimes. `.env.example` shows the variable names with a placeholder.

### Recovery / break glass

If the only administrator account still exists but its password is lost, use the recovery mode for
one deliberate start:

```bash
export AgentAtrium__Security__BootstrapAdmin__RecoveryEnabled=true
export AgentAtrium__Security__BootstrapAdmin__Email=admin@example.local
export AgentAtrium__Security__BootstrapAdmin__Password='a-new-strong-password'
dotnet run --project src/AgentAtrium.Web
```

Recovery **never creates an account**. It finds the configured existing email, promotes it to
`Admin`, marks it as the bootstrap admin and rotates the password and security stamp. Existing
projects and tasks without an owner are assigned to it. If no account matches, it logs a warning and
does nothing. Remove the recovery variables and set `RecoveryEnabled=false` immediately after the
start.

If no account exists at all, use normal bootstrap (`Enabled=true`) instead; it is the only path that
creates the first admin. If the account table is non-empty and no admin can be recovered, the
operator must use database access and the documented account model; do not add a web endpoint for
this.

## 6. Maintenance and worker credentials

`/api/maintenance/*` is a deployment surface, not a human one. It requires a key that matches
`Maintenance:ApiKey` in the `X-Atrium-Maintenance-Key` header. With no configured key every request
is `401`. The Holly deploy gate is the deployer today: set `ATRIUM_MAINTENANCE_KEY` in its
environment file (`/etc/agentatrium/deploy-gate.env`) and the same value in the app environment as
`Maintenance__ApiKey`. The manual `trigger-auto-update.sh` path and the preview compose file read
the same variable.

Because the gate fails closed, set **both** sides (app env and the gate environment) before the
first publish of the image that requires the key. `atrium-maintenance.sh` stops immediately with an
explicit error when the URL is set but the key is missing, instead of waiting for a `401` from the
app; no image is drained or deployed until the two values match. See
[`../deploy/komodo/holly-deploy-gate.md`](../deploy/komodo/holly-deploy-gate.md).

`/api/worker/*` keeps its per-worker bearer token; the registry endpoints under `/api/workers` are
human-facing and follow the cookie gate. Worker tokens are stored only as hashes.

## 7. Migration and existing data

The `AddAccountsAndOwnership` migration adds `Accounts`, nullable `Projects.OwnerAccountId` and
`TaskItems.OwnerAccountId`, their indexes and `ON DELETE SET NULL` foreign keys. It does not rewrite
or drop existing project/task rows. Ownership is filled by the bootstrap run after the migration.

The later `AddProjectMemberships` migration adds the unique `(ProjectId, AccountId)` membership
relation, `CanReview` and the created/updated audit columns. The bootstrap/recovery run inserts a
`CanReview=true` membership for the bootstrap admin for every existing project. See
[`PROJECT_ACCESS.md`](PROJECT_ACCESS.md) for the role/membership model, the share/revoke runbook and
the endpoint table.
The migration is additive and sits in the normal chain: migrations added later on the integration
branch (for example the worker-hardware and remediation-chat tables) apply after it against the same
merged snapshot. The migration test applies `Initial`, inserts an old-shaped project and task,
applies all migrations, runs the bootstrap and asserts both rows survive with the new owner; a
second test asserts the EF model still matches the latest merged snapshot, so the chain and the
snapshot cannot drift apart silently.

## 8. Local quick start

```bash
docker compose up -d --wait db
export AgentAtrium__Security__BootstrapAdmin__Enabled=true
export AgentAtrium__Security__BootstrapAdmin__Email=admin@example.local
export AgentAtrium__Security__BootstrapAdmin__DisplayName="Administrator"
export AgentAtrium__Security__BootstrapAdmin__Password='use-a-strong-unique-password'
dotnet run --project src/AgentAtrium.Web
```

Open `http://localhost:5051`, sign in, then open `/account` to change the password and sign out other
sessions. After the first start, unset the bootstrap password and disable the flag so a restart
cannot reuse it.

## 9. Tests

The auth acceptance tests are in:

- `tests/AgentAtrium.Tests/Web/AuthWebTests.cs` — real forms, cookies, redirects, 401, duplicate
  email, weak password, remember-me, safe return URL, antiforgery, the 20-request form rate limit,
  password-change logout, the
  anonymous boundary for every page route (including `/office/` and trailing-slash variants), the
  anonymous office/framework assets, the API endpoint fence (only the auth forms, health and the
  two machine surfaces may be anonymous), the checkout API's 401 and the endpoint-level
  `[Authorize]` check.
- `tests/AgentAtrium.Tests/Web/AtriumAuthPathsTests.cs` — the allowlist unit cases: `/office/` and
  other page paths are denied, only real asset files are anonymous.
- `tests/AgentAtrium.Tests/Web/CircuitAuthTests.cs` — an open circuit is terminated when the
  security stamp rotates, both through the provider directly and through the real
  `/auth/sign-out-everywhere` form.
- `tests/AgentAtrium.Tests/Database/AccountManagerTests.cs` — hash, duplicate, lockout, password
  change stamp and security-stamp rotation.
- `tests/AgentAtrium.Tests/Database/AdminBootstrapTests.cs` — first admin, one-time bootstrap,
  normal registration, recovery, work ownership and the startup failure when the database is
  unavailable.
- `tests/AgentAtrium.Tests/Database/AccountMigrationTests.cs` — migration preserves old rows,
  bootstrap assigns them, and the EF model still matches the latest migration snapshot after the
  auth, localization, worker-hardware, remediation-chat and project-membership changes.
- `tests/AgentAtrium.Tests/Web/ProjectAuthorizationTests.cs` — admin bypass, member-only project
  reads, forged project/run ids, `CanReview` on review decisions, and administrator-only sharing.

See `docs/TESTING.md` for the full inventory.

The last verification of this work ran on the merged tree (integration branch `dev` at `380d320`,
whose worker-hardware and remediation-chat migrations are included): `dotnet build
AgentAtrium.slnx` succeeded and `dotnet test AgentAtrium.slnx` passed 1992/1992 tests (exit 0).
