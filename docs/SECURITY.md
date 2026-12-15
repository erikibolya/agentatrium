# Security model: accounts, roles and project access

This is the short operational summary of the human authentication and authorization boundary.
The detailed account/session contract is in [`AUTH.md`](AUTH.md); the role, membership and review
permission contract is in [`PROJECT_ACCESS.md`](PROJECT_ACCESS.md). Where this document and those
contracts differ, the detailed documents win.

## 1. Bootstrap and the first administrator

- Open registration can only create a normal `User`. The first `Admin` is created exclusively by
  the environment-gated `AdminBootstrapService` on a start where the `Accounts` table is empty.
- Set `AgentAtrium__Security__BootstrapAdmin__Enabled=true`, `Email`, `DisplayName` and `Password`
  from the environment or a secret store for **one start**, then remove the password and set
  `Enabled=false`. The committed `appsettings.json` contains only the disabled default and
  non-secret lifetimes; `.env.example` shows placeholder variable names only.
- Bootstrap fails startup when the configured password is missing/weak or when the database is
  unavailable. It must never boot an empty account table where open registration could create the
  first account and permanently skip the one-time bootstrap.
- The bootstrap admin gets `Role=Admin`, `IsBootstrapAdmin=true`, hashed password only, ownership
  of pre-auth projects/tasks and an explicit `CanReview=true` membership for every existing
  project.

## 2. Open registration and sign-in

- `POST /auth/register` creates a `User`; a submitted `role` field is ignored. Registration signs
  the new account in and stamps `LastLoginAt`.
- Passwords are validated by `AtriumPasswordPolicy` (at least 12 characters with upper, lower,
  digit and symbol; at most 256) and stored only as ASP.NET Core Identity PBKDF2 hashes. Plaintext,
  hashes and security stamps never appear in HTML, JSON API responses or logs.
- Five consecutive failures lock the account for 15 minutes; invalid email, wrong password and a
  locked/deactivated account share one public answer. Auth form endpoints are rate-limited to 20
  requests per minute per IP.
- The session cookie `atrium.auth` is `HttpOnly`, `SameSite=Lax`, `Path=/`, `Secure` in production,
  sliding for 8 hours by default and persistent for 30 days with "remember me". Every request
  re-reads the account/stamp; password change, sign-out-everywhere, role change and deactivation
  rotate the stamp and revoke existing cookies and live Blazor circuits.

## 3. Roles

| Role | Scope |
|---|---|
| `Admin` | Every project; creates projects, edits project settings, manages the worker registry, hiring thresholds and accounts; may decide any review. |
| `User` | Only projects with an explicit `ProjectMemberships` row; may read and submit tasks, and may decide reviews only when `CanReview=true`. |

- `/admin/users` and `/api/admin/users/*` are administrator-only. Promotion/demotion/deactivation
  are audited and rotate the target's security stamp.
- The last active administrator cannot be demoted or deactivated. The guard locks the active
  administrator rows in a transaction before counting.
- Deactivation keeps the account, projects, tasks, runs and memberships, revokes sign-in and is
  indistinguishable from invalid credentials on the public login form.

## 4. Project sharing and capability checks

- `ProjectMembership` is one unique `(ProjectId, AccountId)` row carrying `CanReview` and the
  created/updated timestamps and acting administrator ids.
- Only an administrator can share, change or revoke access: the `/settings/{projectId}` **People
  with access** panel and the `/api/projects/{projectId}/members*` / `/api/accounts` endpoints all
  re-check the `Admin` role server-side.
- `ProjectApiAuthorization` and `IProjectAccess` enforce the same capabilities at the HTTP guard,
  service and Blazor page layers. There is no UI-only security:
  - a non-member or unknown project id returns **404**, never a project-existence confirmation;
  - a member missing a capability (for example editing settings, managing the loop or hiring)
    returns **403**;
  - a member without `CanReview` gets **403** for every review decision, and the rendered review
    panel hides the Approve/Request changes/Reject controls.
- The read-only MCP machine principal is never an administrator or reviewer: it may read, but its
  project decisions carry `IsAdmin=false`, `CanReview=false` and all write capabilities are denied.

## 5. Review permission

- A human review decision requires `CanReview` on the run's project (or the `Admin` role), plus a
  latest succeeded run whose task is still in `Review`, a reviewer verdict of `Approve` and no
  existing decision.
- Approve merges the run branch into the project default branch and moves the task to `Done`;
  request-changes and reject require feedback and return the task to `Ready` (or `Blocked` at the
  attempt budget). The actor is resolved from the authenticated account, never from a request body.

## 6. Recovery and break glass

- `AgentAtrium__Security__BootstrapAdmin__RecoveryEnabled=true` resets an **existing** account
  matching the configured email: promotes it to `Admin`, marks it as the bootstrap admin, hashes a
  new password and rotates the security stamp/ownership. It never creates an account; a missing
  email logs a warning and does nothing.
- Remove the recovery variables and set `RecoveryEnabled=false` immediately after that one start.
- If no account exists, use normal one-time bootstrap. If the account table is non-empty and no
  administrator can be recovered, use database access with the documented account model; there is
  no web endpoint or form for bootstrap or recovery.

## 7. Navigation and the worker/hiring admin boundary

- The primary navigation has no **Projects** tab, no **Workers** entry and no **Settings** entry.
  The header project switcher lists only the signed-in account's permitted projects, highlights
  the current one and changes project in place (preserving the current page, route parameters and
  query string) instead of navigating away.
- **New project** and project settings are visible only to an `Admin`; the server re-checks the
  role on project creation and every project-settings write. A `User` cannot open the dialog or
  call the write path.
- Instance-wide **Workers** and hiring settings live only under the account menu's **Administration**
  entry (`/admin/settings`; `/workers` and `/administration` remain admin-only aliases). The server
  `InstanceAdmin` policy protects the page and the `/api/workers` API; a `User` requesting those
  URLs directly receives a redirect/forbidden response with no instance data.
- The top-right account menu contains the signed-in identity, **Profile** (`/account`), **Sign
  out** (`/auth/logout` with antiforgery) and, for an `Admin`, **Administration**. It is the single
  entry point to those surfaces.

## 8. Request integrity and machine surfaces

- Anonymous requests reach only `/login`, `/register`, the auth form POSTs, `/api/health` and
  read-only static assets (GET/HEAD). Every other page redirects to `/login`; every other API
  returns `401`; the Blazor hub is not anonymous.
- Auth forms validate an antiforgery token. Cookie-authenticated unsafe `/api` requests carrying a
  foreign `Origin` or a non-`same-origin` `Sec-Fetch-Site` are refused with `403 cross_origin`
  before the handler (`AtriumApiCsrfGuard`).
- `/api/maintenance/*` requires `Maintenance:ApiKey` in `X-Atrium-Maintenance-Key`;
  `/api/worker/*` requires the per-worker bearer token (stored hashed). `/mcp` is read-only and
  checks `Atrium:Mcp:Token` for remote callers or loopback when no token is configured.
- Do not add an anonymous endpoint, broaden `AtriumAuthPaths`, or relax a server role/capability
  check for a UI convenience or test.

## 9. Preview bootstrap

The preview deployment under `deploy/preview/` uses the same first-party account boundary and is
LAN/VPN-only. Its compose template maps the one-time bootstrap settings from the deployment secret
store/environment (`ATRIUM_BOOTSTRAP_ENABLED`, `ATRIUM_BOOTSTRAP_EMAIL`,
`ATRIUM_BOOTSTRAP_DISPLAY_NAME`, `ATRIUM_BOOTSTRAP_PASSWORD` in
`deploy/preview/compose.yaml`); set them for the first start, then unset the password and disable
the flag as described in [`AUTH.md`](AUTH.md) and the preview runbook
[`../deploy/preview/komodo.md`](../deploy/preview/komodo.md). The Traefik IP allowlist is defense
in depth, not authentication; never expose the preview publicly or commit its password.

## 10. Verification

The end-to-end two-role, navigation and server-security fences are in
`tests/AgentAtrium.Tests/Web/TwoRoleExperienceTests.cs` and `docs/TESTING.md` §7. They run the real
HTTP cookie host with real PostgreSQL rows: bootstrap Admin, form registration, Admin project
creation and sharing, member project switching in place, task submission, permitted review
decision, denied non-member/no-`CanReview` paths, the navigation/admin boundary, last-admin
protection, CSRF refusal, and the absence of secrets from HTML/JSON/log output.
