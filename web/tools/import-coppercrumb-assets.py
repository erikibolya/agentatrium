#!/usr/bin/env python3
"""Compose the AgentAtrium office scene from the purchased Cozy Office & Workplace pack.

The pack is not redistributed as an asset pack. This script reads the locally purchased
pack, extracts the sprites used by the office, scales them with nearest-neighbour (2x for
wall tiles, 3x for the 16 px floor tiles; furniture and props stay on the 16 px grid) and
writes the composed scene assets plus the runtime manifest. Animated strips are copied
whole and get frame metadata in the manifest; the canvas slices them. The committed PNGs
are the canonical output; run this script only when the scene art changes.

`characters.png` is not written here. Regenerate it with the characters-only path before
running this script so the manifest hash is taken from the new sheet:

    python web/tools/generate-office-assets.py --characters-only
    python web/tools/import-coppercrumb-assets.py

Usage:
    AGENTATRIUM_COPPERCRUMB="D:/dev/agentatrium-assets/coppercrumb" \\
        python web/tools/import-coppercrumb-assets.py

The default pack path is the local development copy. A fresh clone without the pack can
still build and run the project from the committed assets; it only cannot regenerate them.
"""

from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "src" / "AgentAtrium.Web" / "wwwroot" / "office"
DEFAULT_PACK = Path("D:/dev/agentatrium-assets/coppercrumb")
PACK = Path(os.environ.get("AGENTATRIUM_COPPERCRUMB", DEFAULT_PACK))

# AgentAtrium wall palette: shadows and trim drawn over the pack wall tiles.
WALL_DARK = (208, 186, 154, 255)
TRIM = (185, 164, 131, 255)

# Runtime names -> pack sprite name. Sprites stay at the pack's 16 px grid; the canvas
# draws them at 2x. Floor tiles are baked into the shell at 3x (48 px per tile); wall
# tiles are baked at 2x (32 px per tile).
FURNITURE = {
    "desk": "desk_wood",
    "chair": "chair_office_back",
    "sofa": "sofa_lounge",
    "bookshelf": "shelf_books",
    "plant": "plant_ficus",
    "coffee-table": "table_coffee",
    "coffee-machine": "coffee_machine",
    "counter": "counter_break",
    "fridge": "fridge_office",
    "vending-machine": "vending_machine",
    "water-cooler": "water_cooler",
    "whiteboard": "whiteboard",
    "meeting-table": "table_meeting",
    "table-tennis": "ping_pong",
    "window": "window_city",
    "door": "door_office",
    "copier": "copier",
    "server-rack": "server_rack",
    "monitor": "monitor",
    "monitor-dual": "monitor_dual",
    "keyboard": "keyboard",
    "mouse-pad": "mouse_pad",
    "mug": "mug_desk",
    "pen-cup": "pen_cup",
    "phone": "phone_desk",
    "papers": "desk_papers",
}

# Animated strips stay on the pack's 16 px grid. Each strip is a horizontal sheet of
# equal frames; the canvas slices it with the metadata below and steps at 4-8 fps.
ANIMATIONS = {
    "monitor-typing": {
        "source": "monitor_typing",
        "frame_width": 32,
        "frame_height": 16,
        "frame_count": 4,
        "fps": 6,
    },
    "monitor-dual-work": {
        "source": "monitor_dual_work",
        "frame_width": 48,
        "frame_height": 16,
        "frame_count": 4,
        "fps": 6,
    },
    "coffee-brew": {
        "source": "coffee_machine_brew",
        "frame_width": 16,
        "frame_height": 32,
        "frame_count": 4,
        "fps": 5,
    },
    "water-bubbles": {
        "source": "water_cooler_bubbles",
        "frame_width": 16,
        "frame_height": 48,
        "frame_count": 4,
        "fps": 4,
    },
    "copier-print": {
        "source": "copier_print",
        "frame_width": 32,
        "frame_height": 48,
        "frame_count": 4,
        "fps": 4,
    },
    "server-blink": {
        "source": "server_rack_blink",
        "frame_width": 32,
        "frame_height": 48,
        "frame_count": 4,
        "fps": 4,
    },
}

FILE_ORDER = [
    "room-shell",
    "characters",
    "desk",
    "chair",
    "sofa",
    "bookshelf",
    "plant",
    "coffee-table",
    "coffee-machine",  # static frame for the brew strip
    "counter",
    "fridge",
    "vending-machine",
    "water-cooler",  # static frame for the bubbles strip
    "whiteboard",
    "meeting-table",
    "table-tennis",
    "window",
    "door",
    "copier",
    "server-rack",
    "monitor",
    "monitor-dual",
    "keyboard",
    "mouse-pad",
    "mug",
    "pen-cup",
    "phone",
    "papers",
    "monitor-typing",
    "monitor-dual-work",
    "coffee-brew",
    "water-bubbles",
    "copier-print",
    "server-blink",
    "clock",
]

CHARACTER_POSES = [
    "idle",
    "working-a",
    "working-b",
    "thinking",
    "waiting",
    "done",
    "coffee",
    "newspaper-a",
    "newspaper-b",
    "table-tennis",
    "fridge",
    "water-cooler",
    "window-gaze",
    "walk-a",
    "walk-b",
    "offline",
    "error",
]


def load_sprite(name: str, scale: int = 2) -> Image.Image:
    path = PACK / "sprites" / f"{name}.png"
    if not path.exists():
        raise FileNotFoundError(f"Pack sprite not found: {path}")
    image = Image.open(path).convert("RGBA")
    if scale != 1:
        image = image.resize((image.width * scale, image.height * scale), Image.Resampling.NEAREST)
    return image


def load_animation(name: str) -> Image.Image:
    path = PACK / "animations" / f"{name}.png"
    if not path.exists():
        raise FileNotFoundError(f"Pack animation not found: {path}")
    return Image.open(path).convert("RGBA")


def fill_tiles(
    image: Image.Image,
    name: str,
    box: tuple[int, int, int, int],
    scale: int = 3,
) -> None:
    x0, y0, x1, y1 = box
    tile = load_sprite(name, scale)
    for y in range(y0, y1, tile.height):
        for x in range(x0, x1, tile.width):
            image.alpha_composite(tile, (x, y))


def build_shell() -> Image.Image:
    image = Image.new("RGBA", (1440, 810), (0, 0, 0, 255))
    draw = ImageDraw.Draw(image)

    # Wall: pack cap, plaster and base tiles at 2x (32 px per tile), then AgentAtrium
    # trim lines so the wall still reads as the same room as the v2 floor.
    fill_tiles(image, "wall_cap_cream", (0, 0, 1440, 32), 2)
    fill_tiles(image, "wall_paint_cream", (0, 32, 1440, 96), 2)
    fill_tiles(image, "wall_base_cream", (0, 96, 1440, 128), 2)
    draw.rectangle([0, 94, 1440, 96], fill=TRIM)
    draw.rectangle([0, 124, 1440, 128], fill=WALL_DARK)

    # Main oak floor.
    fill_tiles(image, "floor_wood_oak_a", (0, 128, 1440, 810))

    # Social-room zones.
    fill_tiles(image, "floor_carpet_teal_a", (32, 140, 384, 430))
    fill_tiles(image, "floor_tile_warm", (404, 140, 824, 400))
    fill_tiles(image, "floor_terrazzo", (848, 140, 1088, 400))
    fill_tiles(image, "floor_terrazzo", (1104, 140, 1416, 430))

    # Rugs, cropped to the room zones so the composition stays inside the shell.
    image.alpha_composite(load_sprite("rug_persian", 3).crop((0, 0, 352, 240)), (32, 160))
    image.alpha_composite(load_sprite("rug_stripe", 3), (848, 150))
    image.alpha_composite(load_sprite("rug_warm_round", 3), (1140, 250))

    # Walkway in front of the desks.
    fill_tiles(image, "floor_carpet_taupe_a", (0, 744, 1440, 810))
    draw.rectangle([0, 744, 1440, 748], fill=TRIM)
    draw.rectangle([0, 806, 1440, 810], fill=WALL_DARK)

    # Room thresholds.
    for x in (390, 832, 1092):
        draw.rectangle([x, 140, x + 6, 430], fill=WALL_DARK)

    return image


def write_furniture() -> dict[str, tuple[int, int]]:
    sizes: dict[str, tuple[int, int]] = {}
    for runtime_name, pack_name in FURNITURE.items():
        image = load_sprite(pack_name, 1)
        image.save(OUT / f"{runtime_name}.png")
        sizes[runtime_name] = image.size
    return sizes


def write_animations() -> None:
    for runtime_name, spec in ANIMATIONS.items():
        image = load_animation(spec["source"])
        expected_width = spec["frame_width"] * spec["frame_count"]
        expected_height = spec["frame_height"]
        if image.size != (expected_width, expected_height):
            raise ValueError(
                f"{runtime_name}: pack strip is {image.width}x{image.height}, "
                f"expected {expected_width}x{expected_height}"
            )
        image.save(OUT / f"{runtime_name}.png")


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(65536), b""):
            digest.update(chunk)
    return digest.hexdigest()


def main() -> None:
    if not PACK.exists():
        raise SystemExit(
            f"Pack not found at {PACK}. Set AGENTATRIUM_COPPERCRUMB to the unpacked pack folder."
        )

    OUT.mkdir(parents=True, exist_ok=True)

    shell = build_shell()
    shell.save(OUT / "room-shell.png")
    furniture_sizes = write_furniture()
    write_animations()

    character_cell = {
        "width": 32,
        "height": 48,
        "poses": CHARACTER_POSES,
    }

    files = []
    for name in FILE_ORDER:
        path = OUT / f"{name}.png"
        if not path.exists():
            raise FileNotFoundError(f"Expected committed sprite is missing: {path}")
        with Image.open(path) as image:
            width, height = image.size
        files.append(
            {
                "file": f"{name}.png",
                "width": width,
                "height": height,
                "sha256": sha256(path),
            }
        )

    animations = [
        {
            "id": name,
            "file": f"{name}.png",
            "frameWidth": spec["frame_width"],
            "frameHeight": spec["frame_height"],
            "frameCount": spec["frame_count"],
            "fps": spec["fps"],
            "source": f"animations/{spec['source']}.png",
        }
        for name, spec in ANIMATIONS.items()
    ]

    manifest = {
        "pack": "AgentAtrium Office Pack",
        "version": "2.1.0",
        "author": "AgentAtrium contributors; furniture, floors and props by Coppercrumb",
        "licence": "MIT for the code and original AgentAtrium art; Coppercrumb art used under the purchased licence",
        "credit": (
            "Furniture, floors and props: Cozy Office & Workplace by Coppercrumb "
            "(https://coppercrumb.itch.io/cozy-office-workplace), used under the purchased "
            "licence. Re-composed for AgentAtrium."
        ),
        "source": "web/tools/import-coppercrumb-assets.py",
        "characterSource": "web/tools/generate-office-assets.py --characters-only",
        "characterCell": character_cell,
        "animations": animations,
        "files": files,
    }
    (OUT / "office-assets.json").write_text(
        json.dumps(manifest, indent=2) + "\n", encoding="utf-8"
    )

    print(f"pack: {PACK}")
    print(f"wrote {len(files)} files to {OUT}")
    for name, size in sorted(furniture_sizes.items()):
        print(f"  {name}: {size[0]}x{size[1]}")


if __name__ == "__main__":
    main()
