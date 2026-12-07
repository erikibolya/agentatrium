# Office asset pack

The office scene uses **AgentAtrium Office Pack v2.1**. The room layout, desks, plaques,
state chrome, clock and characters are original AgentAtrium work under the repository's MIT
licence. Walls, floors, rugs, windows, doors, furniture, machines and desk props are composed from
the purchased **Cozy Office & Workplace** pack by **Coppercrumb**, used under its licence and
credited below.

## Provenance

| Field | Value |
|---|---|
| Pack name | AgentAtrium Office Pack |
| Version | 2.1.0 |
| Scene source | `web/tools/import-coppercrumb-assets.py` |
| Character source | `web/tools/generate-office-assets.py --characters-only` |
| Third-party pack | Cozy Office & Workplace — 16px Top-Down Asset Pack |
| Third-party author | Coppercrumb |
| Third-party URL | https://coppercrumb.itch.io/cozy-office-workplace |
| Licence | Code and original AgentAtrium art: MIT. Coppercrumb art: purchased licence; use and modification in commercial projects, distribution only as part of the project, not as loose asset files or an asset pack. |
| Attribution | “Furniture, floors and props: Cozy Office & Workplace by Coppercrumb (https://coppercrumb.itch.io/cozy-office-workplace), used under the purchased licence. Re-composed for AgentAtrium.” |
| Purchase record | Kept outside the repository; the pack was purchased on 2026-12-05. |
| Runtime manifest | `src/AgentAtrium.Web/wwwroot/office/office-assets.json` |

The scene generator uses Pillow to compose the purchased pack's sprites. It does not read, trace
or recolour any other third-party sprite. The raw pack is not redistributed and stays outside the
repository; only the composed scene assets and this provenance record are committed. There is no
`docs/OFFICE_ART_COMPLETION.md`: the decisions for this completion pass live in this file.

## Completion decisions

- **Walls.** The 128 px top wall is built from the pack's `wall_cap_cream`,
  `wall_paint_cream` and `wall_base_cream` tiles at 2× (32 px per tile). AgentAtrium trim lines
  separate the cap from the plaster and the plaster from the base so the wall keeps the same
  silhouette as v2. The wall is baked into `room-shell.png`, not committed as loose tiles.
- **Doors.** The pack `door_office` sprite is composed as `door.png` and drawn at 2×. One door is
  the corridor entrance in the top wall (`x = 1176`); three more sit at the lounge, kitchen and
  recreation thresholds. Doors are decorative only and carry no state.
- **Machines.** The pack `copier` and `server_rack` sprites are composed as `copier.png` and
  `server-rack.png` and drawn in the kitchen/recreation area. Their strips run as low-rate
  continuous ambience.
- **Desk props.** Every desk gets a `monitor.png` or `monitor-dual.png`, `keyboard.png`,
  `mouse-pad.png`, `mug.png`, `pen-cup.png`, `phone.png` and `papers.png`. The monitor variant is
  chosen stably from the agent id, so a desk keeps its layout across updates. Large props are
  drawn at 2×; 16 px props stay at 1× so a mug reads smaller than a monitor.
- **Animations.** The six pack strips are committed as whole horizontal sheets with frame
  metadata in the manifest. The canvas slices them, steps at 4–8 fps and freezes on the first
  frame under `prefers-reduced-motion`.
- **Characters.** `characters.png` is generated only by the characters-only path. It is a
  17-column × 3-row sheet at 32 × 48 per cell. The 15 v2 poses are unchanged, and the two new
  columns are `offline` (slumped shoulders, closed eyes, grey `Zzz`) and `error` (hands on the
  head, red eyes, red alert mark). Offline and Error are therefore distinct from each other and
  from the `waiting` raised hand. All six idle activities keep their frames:
  `coffee`, `newspaper-a`/`newspaper-b`, `table-tennis`, `fridge`, `water-cooler` and
  `window-gaze`.
- **Legacy generator.** `web/tools/generate-office-assets.py` without `--characters-only` is the v1
  procedural generator and would overwrite the pack-composed scene. Do not run it against
  `wwwroot/office`.

## Source map

Every runtime file is traceable to one source. `3×` means the tile is baked into the shell at
48 px per tile; `2×` means the sprite stays on the pack's 16 px grid and the canvas draws it at
2×; `1×` means the sprite is drawn at native size.

| Category | Pack source | Runtime file | Scale |
|---|---|---|---|
| Walls | `wall_cap_cream`, `wall_paint_cream`, `wall_base_cream` | `room-shell.png` | 2× baked |
| Floors | `floor_wood_oak_a`, `floor_carpet_teal_a`, `floor_tile_warm`, `floor_terrazzo`, `floor_carpet_taupe_a` | `room-shell.png` | 3× baked |
| Rugs | `rug_persian`, `rug_stripe`, `rug_warm_round` | `room-shell.png` | 3× baked |
| Windows | `window_city` | `window.png` | 2× |
| Doors | `door_office` | `door.png` | 2× |
| Furniture | `desk_wood`, `chair_office_back`, `sofa_lounge`, `shelf_books`, `plant_ficus`, `table_coffee`, `counter_break`, `fridge_office`, `vending_machine`, `whiteboard`, `table_meeting`, `ping_pong` | `desk.png`, `chair.png`, `sofa.png`, `bookshelf.png`, `plant.png`, `coffee-table.png`, `counter.png`, `fridge.png`, `vending-machine.png`, `whiteboard.png`, `meeting-table.png`, `table-tennis.png` | 2× |
| Machines | `coffee_machine`, `water_cooler`, `copier`, `server_rack` | `coffee-machine.png`, `water-cooler.png`, `copier.png`, `server-rack.png` | 2× |
| Desk props | `monitor`, `monitor_dual`, `keyboard`, `mouse_pad`, `mug_desk`, `pen_cup`, `phone_desk`, `desk_papers` | `monitor.png`, `monitor-dual.png`, `keyboard.png`, `mouse-pad.png`, `mug.png`, `pen-cup.png`, `phone.png`, `papers.png` | 2× / 1× |
| Animation strips | `monitor_typing`, `monitor_dual_work`, `coffee_machine_brew`, `water_cooler_bubbles`, `copier_print`, `server_rack_blink` | `monitor-typing.png`, `monitor-dual-work.png`, `coffee-brew.png`, `water-bubbles.png`, `copier-print.png`, `server-blink.png` | 1× sheet, drawn 2× |
| Clock | original AgentAtrium | `clock.png` | 2× |
| Characters | original AgentAtrium | `characters.png` | 2× |

## Licence rules

- Do not commit the raw Coppercrumb pack or a folder of loose pack sprites. The repository contains
  only the composed scene assets that the application loads.
- Do not redistribute the pack as an asset pack or inside one.
- Keep the credit in `THIRD_PARTY_NOTICES.md`, `docs/ASSET_LICENCES.md` and the runtime manifest.
- Do not add an asset that cannot be used and distributed as part of this project. Record every new
  third-party asset in `docs/ASSET_LICENCES.md` before committing it.
- AGPL, GPL, non-commercial, no-derivatives and share-alike art remain prohibited.

## Animation frame metadata

The runtime manifest carries the same records. Frame zero is the first pixel column of each strip.

| Id | File | Frame | Frames | FPS | Trigger |
|---|---|---|---|---|---|
| `monitor-typing` | `monitor-typing.png` | 32 × 16 | 4 | 6 | Working agent with a single monitor |
| `monitor-dual-work` | `monitor-dual-work.png` | 48 × 16 | 4 | 6 | Working agent with a dual monitor |
| `coffee-brew` | `coffee-brew.png` | 16 × 32 | 4 | 5 | A visible idle activity is at the coffee machine |
| `water-bubbles` | `water-bubbles.png` | 16 × 48 | 4 | 4 | A visible idle activity is at the water cooler |
| `copier-print` | `copier-print.png` | 32 × 48 | 4 | 4 | Continuous low-rate ambience |
| `server-blink` | `server-blink.png` | 32 × 48 | 4 | 4 | Continuous low-rate ambience |

Under `prefers-reduced-motion: reduce` every strip stays on frame 0, idle agents stay at a still
pose and the scene keeps its state colours.

## Files and hashes

Every committed scene PNG is listed below. The SHA-256 values match
`wwwroot/office/office-assets.json` and prove the files were produced by the committed generators.

| File | Size | SHA-256 |
|---|---|---|
| `room-shell.png` | 1440 × 810 | `73730ccca24e00796fe99e28b56ae6329d5b4e750fec73d94492f91a7c772fa2` |
| `characters.png` | 544 × 144 | `e3c4d2790bf869448767071d15ee6e3a45f19c75d589313fb28284880e6f0dc7` |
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
| `door.png` | 32 × 48 | `2010e92bb9188015145e21976a391435ddd8967660e8deeac7907fae32c0d794` |
| `copier.png` | 32 × 48 | `390df663a9082f665f0d0bed4a8c7097de8e23530664663248693d7d343e5df3` |
| `server-rack.png` | 32 × 48 | `3721d4a36f45ac9fc6cccfdbe738be1259b13e40c714abc7c750fd4944107907` |
| `monitor.png` | 32 × 16 | `f78404f0954a28a41d03b5b38745ace2cf8ae258e895b116d140f52454e9d671` |
| `monitor-dual.png` | 48 × 16 | `5d15dfd112e1d8b16447dd3fc452712466f15ceff303c22a74da91be0c50d84d` |
| `keyboard.png` | 16 × 16 | `d71bc825c43afc0502faeb1518f7f1db0a4e29f1590daaa59607e884c161bf48` |
| `mouse-pad.png` | 16 × 16 | `f735e4d9db2fddb05626777f64680d09c6ddb824799fbda4b7590913d1c42cee` |
| `mug.png` | 16 × 16 | `076b985c1ee2cc14604d51777145a9eb2ae986a9f81cca822df3b987e8ebad7b` |
| `pen-cup.png` | 16 × 16 | `d2400a39fa8ce0bfacf7200ee65106ecc43e2673b47fa73c0803524971955c7c` |
| `phone.png` | 16 × 16 | `6028cba9df4817eb244e714e5cb983e37aa2e82a30459b00c9d56094b112a138` |
| `papers.png` | 32 × 16 | `6dd9b8572542b25a3c8976a0393f23bccc82d168b3162f6385e36f91201f4752` |
| `monitor-typing.png` | 128 × 16 | `c76188ee649d9f0aaae5e2459bb209480608b79f9745bf8bcc6547e93423a522` |
| `monitor-dual-work.png` | 192 × 16 | `3d07b79277970d6c8e069e971a95d773ac675461ea30890ae27cc6d47b6e2af4` |
| `coffee-brew.png` | 64 × 32 | `761bf37fb639780ae687eea2014a42ff383f239488717c22fd1058acc59ba0e4` |
| `water-bubbles.png` | 64 × 48 | `89f836843707fa25607f47b110540d6d3bcbcd959e30f4aa1027760e5bbdeaa3` |
| `copier-print.png` | 128 × 48 | `59101a53c42bc28d5ce54255f8d4196ec21ed1ef8c441fdf41277f2022bc965a` |
| `server-blink.png` | 128 × 48 | `e96f1c5ad6dd7eb201d309e355a6ea1dc215b72d0ce12deff112ae877defcc77` |
| `clock.png` | 28 × 28 | `7765e4e303e6e76d67d4227461d2eb3c7d3282f7482cdd4a9844edeafd9a73de` |

## Character sheet

`characters.png` is a 17-column × 3-row sheet. Each cell is 32 × 48 pixels. The three rows are
appearance variants (skin/hair/shirt) selected stably from the agent id. The columns are:

`idle`, `working-a`, `working-b`, `thinking`, `waiting`, `done`, `coffee`, `newspaper-a`,
`newspaper-b`, `table-tennis`, `fridge`, `water-cooler`, `window-gaze`, `walk-a`, `walk-b`,
`offline`, `error`.

The office draws the working pair as a typing loop, WaitingForApproval as a raised hand, Error as
the hands-on-head red-alert pose, the done frame with a persisted Done state, and the idle activities
only for agents whose persisted state is `Idle`. Offline uses the slumped `Zzz` pose. The desk,
state chip and accessible roster still show the agent name and role when an idle agent is away from
the desk.

## Regenerating

The committed PNGs are the canonical output. The purchased pack is needed only to regenerate them:

```bash
# 1. Characters only. Never run the legacy v1 generator over the v2 scene.
python web/tools/generate-office-assets.py --characters-only

# 2. Compose walls, floors, furniture, machines, props and animation strips.
AGENTATRIUM_COPPERCRUMB="D:/dev/agentatrium-assets/coppercrumb" \
  python web/tools/import-coppercrumb-assets.py

npm run build --prefix web
dotnet test AgentAtrium.slnx --filter FullyQualifiedName~OfficeAssetManifestTests
npm test --prefix web
```

The default pack path is the local development copy. A fresh clone without the pack can still build
and run the project from the committed assets; it only cannot regenerate them.

`web/tools/generate-office-assets.py` without `--characters-only` still produces the legacy v1
sprite set and the v1 manifest, and running it over the v2 assets would revert the pack
composition. Do not run it against `wwwroot/office`.
