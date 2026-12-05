# Office asset pack

The office scene uses **AgentAtrium Office Pack v2**. The room layout, desks, plaques, state
chrome, characters and clock are original AgentAtrium work under the repository's MIT licence. The
floors, rugs, furniture and windows are composed from the purchased **Cozy Office & Workplace**
pack by **Coppercrumb**, used under its licence and credited below.

## Provenance

| Field | Value |
|---|---|
| Pack name | AgentAtrium Office Pack |
| Version | 2.0.0 |
| Scene source | `web/tools/import-coppercrumb-assets.py` |
| Third-party pack | Cozy Office & Workplace — 16px Top-Down Asset Pack |
| Third-party author | Coppercrumb |
| Third-party URL | https://coppercrumb.itch.io/cozy-office-workplace |
| Licence | Code and original AgentAtrium art: MIT. Coppercrumb art: purchased licence; use and modification in commercial projects, distribution only as part of the project, not as loose asset files or an asset pack. |
| Attribution | “Furniture, floors and props: Cozy Office & Workplace by Coppercrumb (https://coppercrumb.itch.io/cozy-office-workplace), used under the purchased licence. Re-composed for AgentAtrium.” |
| Purchase record | Kept outside the repository; the pack was purchased on 2026-12-05. |
| Modifications | Floor and rug tiles are composed into the room shell at 3×; furniture and window sprites stay on the 16 px grid and are drawn at 2×; the room layout, desks, plaques, state chrome, characters and clock are AgentAtrium work. |
| Runtime manifest | `src/AgentAtrium.Web/wwwroot/office/office-assets.json` |

The generator uses Pillow to compose the purchased pack's sprites into the scene assets. It does not
read, trace or recolour any other third-party sprite. The raw pack is not redistributed and stays
outside the repository; only the composed scene assets and this provenance record are committed.

## Licence rules

- Do not commit the raw Coppercrumb pack or a folder of loose pack sprites. The repository contains
  only the composed scene assets that the application loads.
- Do not redistribute the pack as an asset pack or inside one.
- Keep the credit in `THIRD_PARTY_NOTICES.md`, `docs/ASSET_LICENCES.md` and the runtime manifest.
- Do not add an asset that cannot be used and distributed as part of this project. Record every new
  third-party asset in `docs/ASSET_LICENCES.md` before committing it.
- AGPL, GPL, non-commercial, no-derivatives and share-alike art remain prohibited.

## Files and hashes

Every committed scene sprite is listed below. The SHA-256 values match
`wwwroot/office/office-assets.json` and prove the files were produced by the committed generator.

| File | Size | SHA-256 |
|---|---|---|
| `room-shell.png` | 1440 × 810 | `dc719825327219ee911000a153400f2f201bdd6229efb2cedc1c378b99d626ff` |
| `characters.png` | 480 × 144 | `8d2e2e95020a67f4f6287fc0efa32c63a717dbe0f88ea2e50525d206602cf346` |
| `desk.png` | 48 × 32 | `7d0b46624bb140a971361d7a2d5908e8d0c20d215b77dee5046c22145f20e3ea` |
| `chair.png` | 16 × 32 | `c919fdf22b64f018602b22235c6d767ba8673911493815e641842506b5e56344` |
| `sofa.png` | 64 × 32 | `b0c0946edf85a524fe7e171d9a02b95b9e457505b0e09a994c5b7c9e9c929e55` |
| `bookshelf.png` | 32 × 48 | `673ee0fb2355c98dc30a1b1e3c91b1f09309c2a5c0ee760d00a4bc7e3d2e60b6` |
| `plant.png` | 32 × 48 | `4b2e0d3a143c5744fddf455bada421d3b707234867a42562b4eb9acddaaafa22` |
| `coffee-table.png` | 32 × 32 | `60ca4a760824b3084f4695ef38fbc7bc45864679581cd99320cab6e20e29d957` |
| `coffee-machine.png` | 16 × 32 | `e4143d0f7c65caf3dedaff7123d8cbb967f183fd707369c0f963f8de6f142611` |
| `counter.png` | 48 × 32 | `564cee128621d5f6c939ded188a776b8fa2a0318650b988a2a0aa463ac75bc0b` |
| `fridge.png` | 32 × 48 | `0cb9a3428ba59cb5d050a76a7ccbbc06666cda6218b4aeae9067ab6459ad9706` |
| `vending-machine.png` | 32 × 48 | `8e5e224d6bbc971e15e9d8c9b220f73913dae6f8ee6b9d9b3686806cfe191150` |
| `water-cooler.png` | 16 × 48 | `36c1a1390de0c6a30ac9511119eb03d1b8db9929860fee9c8f2c51ce0d07c8bf` |
| `whiteboard.png` | 64 × 32 | `66821952b1e717a46adc521dcb983a7446fc9ca9261f8baeacd3c8e13f1e0888` |
| `meeting-table.png` | 96 × 48 | `2b8c8c8211dd9cb6086a61b18ab53b3bca26b336f965a81fc34f5980e3887ca9` |
| `table-tennis.png` | 64 × 48 | `13fd1b35489e412ece1df62191dc9e52c9c1cd2255b8b7fe56f9663726b88b86` |
| `window.png` | 48 × 32 | `b129d19bfe5a59122b352b5135b52e39764ad863881768cdac90ee122da125f6` |
| `clock.png` | 28 × 28 | `7765e4e303e6e76d67d4227461d2eb3c7d3282f7482cdd4a9844edeafd9a73de` |

## Character sheet

`characters.png` is a 15-column × 3-row sheet. Each cell is 32 × 48 pixels. The three rows are
appearance variants (skin/hair/shirt) selected stably from the agent id. The columns are:

`idle`, `working-a`, `working-b`, `thinking`, `waiting`, `done`, `coffee`, `newspaper-a`,
`newspaper-b`, `table-tennis`, `fridge`, `water-cooler`, `window-gaze`, `walk-a`, `walk-b`.

The office draws the working pair as a typing loop, the waiting/error pair as a raised hand, the
done frame with a persisted Done state, and the idle activities only for agents whose persisted
state is `Idle`. The desk, state chip and accessible roster still show the agent name and role when
an idle agent is away from the desk.

## Regenerating

The committed PNGs are the canonical output. The purchased pack is needed only to regenerate them:

```bash
AGENTATRIUM_COPPERCRUMB="D:/dev/agentatrium-assets/coppercrumb" \
  python web/tools/import-coppercrumb-assets.py
npm run build --prefix web
dotnet test AgentAtrium.slnx --filter FullyQualifiedName~OfficeAssetManifestTests
```

The default pack path is the local development copy. A fresh clone without the pack can still build
and run the project from the committed assets; it only cannot regenerate them.

`web/tools/generate-office-assets.py` is the legacy v1 procedural generator. It still produces the
character sheet and the fallback art, and running it over the v2 assets would revert the pack
composition. Do not run it against `wwwroot/office` unless you intend to go back to v1.
