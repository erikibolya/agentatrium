# Office asset pack

The office is drawn from **AgentAtrium Office Pack v1**, an original pixel-art pack authored for
this repository. It is not a third-party pack, so there is no external asset to attribute; the
pack and every sprite are released under the repository's MIT licence.

## Provenance

| Field | Value |
|---|---|
| Pack name | AgentAtrium Office Pack |
| Version | 1.0.0 |
| Source URL | https://github.com/erikibolya/agentatrium (in-repo generator: `web/tools/generate-office-assets.py`) |
| Author | AgentAtrium contributors (Erik Ibolya) |
| Licence | MIT, the licence in the repository root `LICENSE` |
| Attribution | "AgentAtrium Office Pack, © AgentAtrium contributors, MIT" |
| Modifications | Original sprites generated deterministically by the script above. Later edits must update the generator, regenerate the PNGs and refresh the hashes below. |
| Runtime manifest | `src/AgentAtrium.Web/wwwroot/office/office-assets.json` |

The generator uses only Python's standard library and Pillow to draw rectangles and pixels. It
does not read, trace, recolour or embed any image, font or sprite sheet from another project.

## Prohibited assets

This pack deliberately contains **no** My Virtual Office assets and **no** AGPL, GPL,
non-commercial, "no derivatives" or otherwise restricted art. It also contains no third-party
font, icon set or texture. The design takes only high-level layout inspiration from common
office-dashboard conventions; all visible pixels are authored in this repository.

Do not add an asset that cannot be redistributed under MIT or a compatible commercial-use
licence. If an external CC0 pack is ever added, record its pack name, source URL, author,
licence, attribution and every modification here before committing it.

## Files and hashes

Every committed sprite is listed below. The SHA-256 values match
`wwwroot/office/office-assets.json` and prove the files were produced by the committed generator.

| File | Size | SHA-256 |
|---|---|---|
| `room-shell.png` | 1440 × 810 | `46bea93bed610c7cacef25105fde1e26ea93076ed2fd765376b85088b43443af` |
| `characters.png` | 480 × 144 | `8d2e2e95020a67f4f6287fc0efa32c63a717dbe0f88ea2e50525d206602cf346` |
| `desk.png` | 150 × 54 | `1f0782854f58bfe9005f652eb538bc019718b93377cdac9de4f9de8bd31a826d` |
| `chair.png` | 36 × 42 | `f292c7155fd25a42be0843bc533e20caf874cf6e6bac61cbd8692974edb1ef11` |
| `sofa.png` | 110 × 52 | `e4e44b7dfe5b7d92e7361174835299f1600a29cc5aafd8fb21b7ef6fa9dbf2a9` |
| `bookshelf.png` | 56 × 76 | `40185d374b3ad9bcd64405852fe41dab093fe8f06a4889f0825db3b516788f7d` |
| `plant.png` | 30 × 52 | `b7c85358305602074fa174bf4d8b9f8693de33145d15188bb0be0f8ae0e542fe` |
| `coffee-table.png` | 50 × 24 | `beb5b6d75261659b2e3a006b45026df5f7948e12925330ac340c552567fc7a95` |
| `coffee-machine.png` | 34 × 44 | `520f4dffecf9a72000bfef225eefdd128f392c5d6f87391f622c497604db3e00` |
| `counter.png` | 120 × 46 | `6c687ce2a0d87598e972fdcdd04f0a0d83ce518d99d2d635a5a0a41a5668625f` |
| `fridge.png` | 36 × 68 | `f706ff5ea1164c4d0e3a6210cff46bfeb45b25199236269f5b75a2eabba8d0a3` |
| `vending-machine.png` | 36 × 68 | `5fa95e5a13273ddbdecce31cb11238255d04cd650244fb755b280c5e5e71c03d` |
| `water-cooler.png` | 22 × 48 | `878cef5090fb4a7e649b2244fb8a395ec4f324d581f1937c607cc758b746390a` |
| `whiteboard.png` | 90 × 56 | `b2fb294cd967731cd337748e870605aec9d1c461b778d9317e11e47216538d34` |
| `meeting-table.png` | 120 × 52 | `377fb4bec4f7f71589251d9e7bf974ed211072b9ea89f8adccc64ac92de540f1` |
| `table-tennis.png` | 110 × 76 | `a9662f5f43cbf2ae7017950a6e4d103be2e3373b03ea419e514e11e8550ccac8` |
| `window.png` | 100 × 50 | `493914a88dfdc9d95bb858585726cd7b0e583ebb2e05fa8821b95dce4d665c01` |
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

```bash
python web/tools/generate-office-assets.py
npm run build --prefix web
dotnet test AgentAtrium.slnx --filter FullyQualifiedName~PixelOfficeViewRenderingTests
```

Regeneration is deterministic. If a hash changes, update this table and the manifest in the same
commit.
