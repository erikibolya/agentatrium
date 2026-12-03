# Office v2 — visual acceptance evidence

Captured from the worktree implementation on 2026-12-03, at a 1440 x 900 CSS viewport in
Chrome through the browser automation relay. The images are real screenshots of the running
application; nothing was drawn, edited or recreated by hand.

## How the evidence was captured

The worktree was built with the exact repository commands, then the web app was served against
the local Postgres dev database:

```bash
npm ci --prefix web
npm run build --prefix web
dotnet build AgentAtrium.slnx
dotnet test AgentAtrium.slnx

# The local `agentatrium-db` container was already healthy on port 5433.
docker ps --filter name=agentatrium-db
dotnet run --project src/AgentAtrium.Web --no-build
# The launch profile served http://localhost:5051
curl -fsS http://localhost:5051/api/health
# {"status":"ok","service":"agentatrium"}
```

The browser opened `http://localhost:5051/office` and was resized to 1440 x 900. The office
overview and idle-action images are viewport screenshots. The meeting label image is a crop of
the same viewport around the MEETING room and its legend. The working-desk image was taken after
clicking Aria's row in the real office sidebar, which uses the same `SelectAgentFromOffice` path
as a canvas click on a Working agent.

`OpenCode` was intentionally not running for this capture. The desk image therefore shows the
honest `OpenCode offline` state rather than a fabricated transcript. The transcript content,
persisted session id and thinking/tool/message/image projection are covered by deterministic
tests instead:

- `tests/AgentAtrium.Tests/Web/OfficeV2AcceptanceTests.cs`
- `tests/AgentAtrium.Tests/Web/DeskViewRenderingTests.cs`
- `tests/AgentAtrium.Tests/Database/DeskTranscriptServiceTests.cs`

## Seed data

The screenshots show the seeded development roster from
`src/AgentAtrium.Infrastructure/Data/AtriumSeeder.cs`:

| Desk | Agent | Role | Persisted state |
|---|---|---|---|
| 1 | Aria | Orchestrator | Working — "Plan the supervisor loop" |
| 2 | Milo | Programmer | Working |
| 3 | Nova | Designer | Error |
| 4 | Iris | Reviewer | Idle |
| 5 | Sol | Programmer | Idle |
| 6 | Lina | QA | Idle |

The idle plans are derived only from each agent's persisted id, state and `StateChangedAt`.
In the idle-action image, Iris is at the lounge, and Sol and Lina are paired at the table-tennis
table; the sidebar still reports all three as `Idle`.

## Files

| File | What it shows |
|---|---|
| `office-overview-1440.png` | Office overview: six desks for six agents, each with a name, role and state chip; idle agents away from their desks; the decoration legend. |
| `office-idle-action-1440.png` | Idle life: seeded, presentation-only actions (newspaper in the lounge and paired table tennis) while the roster stays idle. |
| `office-working-desk-1440.png` | The live desk opened by a Working-agent click, with the agent header, project context, monitor and the honest offline transcript state. |
| `office-meeting-label-1440.png` | The MEETING room and the `MEETING ROOM · DECORATION` legend, cropped from the same 1440 px viewport. |

## Verification run

The images above were captured from the same tree, and the acceptance suite was re-run
independently on 2026-12-03:

| Command | Result |
|---|---|
| `npm ci --prefix web && npm run build --prefix web` | 0 vulnerabilities; `build:css` and `build:js` completed (`office-pixel.js`, 617.4 kb) |
| `dotnet build AgentAtrium.slnx` | 0 warnings, 0 errors |
| `dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~OfficeV2"` | 22 passed, 0 failed |
| `dotnet test AgentAtrium.slnx --no-build` | 837 passed, 0 failed, 0 skipped |

`npm run build` regenerates the tracked Tailwind bundle
`src/AgentAtrium.Web/wwwroot/app.css`; the committed bundle is that build output, not a
hand edit.

## Known limitation of this capture

The development database on this machine did not have a live OpenCode server, so the working
desk could not show a real transcript in the browser. That is a real environment state, not a
missing feature; the desk tells the truth about it. The transcript path is verified by the
automated tests above, which use a persisted run/session and a recording OpenCode adapter.
