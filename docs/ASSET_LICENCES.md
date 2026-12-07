# Asset licences

This is the registry required by `docs/OFFICE_V2_SPEC.md` section 3.3. It is the source of truth
for every non-code asset in the repository.

| id | file | source | author | licence | licence_url | retrieved | attribution | sha256 | notes |
|---|---|---|---|---|---|---|---|---|---|
| `office-original` | `src/AgentAtrium.Web/wwwroot/office/characters.png`, `clock.png`, `web/src/office-pixel.ts` | original | AgentAtrium contributors | MIT | `LICENSE` | 2026-12-05 | none required | per-file hashes in `docs/OFFICE_ASSETS.md` | Characters (including the distinct Offline and Error poses), clock, plaques, state chrome and the scene composition are original AgentAtrium work. `characters.png` is written only by `web/tools/generate-office-assets.py --characters-only`. |
| `coppercrumb-office` | `src/AgentAtrium.Web/wwwroot/office/*.png` (walls, floors, rugs, windows, doors, furniture, machines, desk props and animation strips composed into the scene) | https://coppercrumb.itch.io/cozy-office-workplace | Coppercrumb | `LicenseRef-Coppercrumb-Purchased` | https://coppercrumb.itch.io/cozy-office-workplace (bundled `LICENSE.txt` in the purchased pack) | 2026-12-05 | “Furniture, floors and props: Cozy Office & Workplace by Coppercrumb (https://coppercrumb.itch.io/cozy-office-workplace), used under the purchased licence. Re-composed for AgentAtrium.” | per-file hashes in `docs/OFFICE_ASSETS.md` | Purchased 2026-12-05. The licence allows use and modification in commercial projects and distribution as part of the project, not as loose asset files or an asset pack. The raw pack is not redistributed. The author additionally permitted modification, derivative works and public distribution; attribution is not required once the tileset is sufficiently changed, but the project credits Coppercrumb here and in `THIRD_PARTY_NOTICES.md`. The six animation strips are committed as whole sheets with frame metadata in the runtime manifest. |
| `app-ui` | `src/AgentAtrium.Web/**`, `web/src/app.css` | original | AgentAtrium contributors | MIT | `LICENSE` | 2026-12-05 | none required | n/a | Application UI, components and CSS. |

## Rules

- Do not add an asset without a row here and a matching entry in `THIRD_PARTY_NOTICES.md` when
  attribution is required.
- Do not commit the raw Coppercrumb pack or a folder of loose pack sprites. Only the composed scene
  assets that the application loads belong in the repository.
- Keep the per-file hashes in `docs/OFFICE_ASSETS.md` current; they are the integrity record for
  the composed scene.
