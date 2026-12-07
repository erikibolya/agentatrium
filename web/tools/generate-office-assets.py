#!/usr/bin/env python3
"""Generate the original AgentAtrium office pixel-art sheet and v1 fallback art.

Every sprite in this script is authored for AgentAtrium and is released under the
repository's MIT licence. The script is deterministic: running it again produces the
same files and the same sha256 manifest. No third-party sprite, font or image is read.

The v2 scene uses the purchased Coppercrumb pack for furniture; only `characters.png`
from this script is part of that scene. Regenerate it through the characters-only path:

    python web/tools/generate-office-assets.py --characters-only

Running the script without a flag still regenerates the legacy v1 sprite set and rewrites
the v1 manifest. Do not run that against the v2 scene assets: it would overwrite the
pack-composed files. The default pack loader is `web/tools/import-coppercrumb-assets.py`.

Usage:
    python web/tools/generate-office-assets.py --characters-only
"""

from __future__ import annotations

import hashlib
import json
from pathlib import Path

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "src" / "AgentAtrium.Web" / "wwwroot" / "office"

# ---------------------------------------------------------------------------
# Palette (shared by every sprite so the pack reads as one coherent scene)
# ---------------------------------------------------------------------------
INK = (40, 35, 31, 255)
INK_SOFT = (84, 72, 61, 255)
WALL = (247, 238, 222, 255)
WALL_SHADE = (234, 217, 190, 255)
WALL_DARK = (208, 186, 154, 255)
TRIM = (185, 164, 131, 255)
FLOOR_A = (236, 222, 197, 255)
FLOOR_B = (226, 208, 178, 255)
FLOOR_LINE = (206, 186, 155, 255)
WOOD = (181, 121, 70, 255)
WOOD_LIGHT = (212, 156, 102, 255)
WOOD_DARK = (124, 79, 44, 255)
METAL = (141, 154, 164, 255)
METAL_DARK = (91, 104, 113, 255)
WHITE = (253, 249, 238, 255)
CREAM = (246, 237, 217, 255)
PAPER = (255, 253, 244, 255)
RED = (201, 115, 95, 255)
RED_DARK = (167, 90, 75, 255)
TEAL = (95, 140, 140, 255)
TEAL_DARK = (72, 113, 113, 255)
BLUE = (134, 205, 242, 255)
BLUE_DEEP = (95, 180, 224, 255)
BLUE_LIGHT = (217, 241, 255, 255)
LEAF = (92, 156, 92, 255)
LEAF_DARK = (63, 122, 72, 255)
LEAF_LIGHT = (131, 185, 108, 255)
POT = (180, 108, 76, 255)
AMBER = (251, 191, 36, 255)
LIME = (184, 243, 107, 255)
VIOLET = (167, 139, 250, 255)
DONE = (52, 211, 153, 255)
SKIN = [(242, 196, 155, 255), (217, 159, 116, 255), (185, 122, 82, 255)]
HAIR = [(59, 45, 41, 255), (107, 74, 52, 255), (168, 116, 53, 255)]
SHIRT = [(111, 143, 163, 255), (92, 140, 140, 255), (176, 108, 94, 255)]


def canvas(width: int, height: int) -> Image.Image:
    return Image.new("RGBA", (width, height), (0, 0, 0, 0))


def box(draw: ImageDraw.ImageDraw, x: int, y: int, w: int, h: int, color) -> None:
    if w <= 0 or h <= 0:
        return
    draw.rectangle([x, y, x + w - 1, y + h - 1], fill=color)


def outline(draw: ImageDraw.ImageDraw, x: int, y: int, w: int, h: int, color=INK) -> None:
    draw.rectangle([x, y, x + w - 1, y + h - 1], outline=color)


# ---------------------------------------------------------------------------
# Room shell: wall, floor tiles, rugs and a walkway. Furniture is separate so the
# canvas can sort characters and props.
# ---------------------------------------------------------------------------
def build_shell() -> Image.Image:
    image = canvas(1440, 810)
    draw = ImageDraw.Draw(image)

    box(draw, 0, 0, 1440, 128, WALL)
    box(draw, 0, 0, 1440, 8, WALL_SHADE)
    box(draw, 0, 112, 1440, 16, TRIM)
    box(draw, 0, 124, 1440, 4, WALL_DARK)

    for x in range(0, 1440, 64):
        box(draw, x + 28, 10, 8, 4, WALL_SHADE)

    # Main floor.
    tile = 48
    for row in range(0, (810 - 128) // tile + 1):
        for column in range(0, 1440 // tile + 1):
            x = column * tile
            y = 128 + row * tile
            tone = FLOOR_A if (row + column) % 2 == 0 else FLOOR_B
            box(draw, x, y, tile, tile, tone)
            box(draw, x, y, tile, 1, FLOOR_LINE)
            box(draw, x, y, 1, tile, FLOOR_LINE)

    # Room rugs and floor zones on top of the tiles.
    def rug(x: int, y: int, w: int, h: int, base, accent, step: int) -> None:
        box(draw, x, y, w, h, base)
        box(draw, x + 6, y + 6, w - 12, 6, accent)
        box(draw, x + 6, y + h - 12, w - 12, 6, accent)
        box(draw, x + 6, y + 6, 6, h - 12, accent)
        box(draw, x + w - 12, y + 6, 6, h - 12, accent)
        for offset in range(x + 22, x + w - 22, step):
            box(draw, offset, y + 22, 8, 8, accent)
            box(draw, offset, y + h - 30, 8, 8, accent)

    rug(32, 140, 352, 260, RED, CREAM, 48)
    rug(848, 140, 240, 260, TEAL, CREAM, 44)
    rug(1104, 140, 312, 260, RED, CREAM, 44)

    # Kitchen floor: pale checker, distinct from the carpet.
    box(draw, 404, 140, 420, 260, CREAM)
    for row in range(0, 7):
        for column in range(0, 11):
            if (row + column) % 2 == 0:
                box(draw, 408 + column * 38, 144 + row * 36, 34, 32, WALL_SHADE)
    box(draw, 404, 140, 420, 4, TRIM)
    box(draw, 404, 396, 420, 4, TRIM)

    # Walkway in front of the desks.
    box(draw, 0, 744, 1440, 12, FLOOR_LINE)
    box(draw, 0, 756, 1440, 54, (231, 216, 192, 255))
    for x in range(0, 1440, 96):
        box(draw, x + 16, 776, 48, 4, FLOOR_LINE)

    # Room thresholds.
    box(draw, 390, 140, 6, 260, WALL_DARK)
    box(draw, 832, 140, 6, 260, WALL_DARK)
    box(draw, 1092, 140, 6, 260, WALL_DARK)
    return image


# ---------------------------------------------------------------------------
# Furniture sprites
# ---------------------------------------------------------------------------
def build_desk() -> Image.Image:
    image = canvas(150, 54)
    d = ImageDraw.Draw(image)
    box(d, 4, 4, 146, 46, (0, 0, 0, 35))
    # Top surface.
    box(d, 0, 16, 150, 12, WOOD_LIGHT)
    box(d, 0, 16, 150, 3, WHITE)
    # Front cabinet.
    box(d, 2, 28, 146, 24, WOOD)
    box(d, 2, 28, 146, 3, WOOD_DARK)
    box(d, 2, 48, 146, 4, WOOD_DARK)
    box(d, 8, 33, 62, 12, WOOD_LIGHT)
    box(d, 78, 33, 62, 12, WOOD_LIGHT)
    box(d, 30, 36, 8, 4, METAL_DARK)
    box(d, 100, 36, 8, 4, METAL_DARK)
    # Monitor and keyboard.
    box(d, 92, 0, 46, 18, INK)
    box(d, 95, 3, 40, 11, (35, 48, 58, 255))
    box(d, 98, 6, 30, 2, (124, 217, 192, 255))
    box(d, 98, 10, 20, 2, (124, 217, 192, 140))
    box(d, 112, 18, 6, 4, METAL_DARK)
    box(d, 104, 22, 22, 2, INK)
    box(d, 32, 19, 46, 4, INK)
    for key in range(0, 6):
        box(d, 35 + key * 7, 20, 4, 2, METAL)
    # Mug.
    box(d, 14, 11, 8, 7, WHITE)
    box(d, 22, 12, 3, 4, WHITE)
    box(d, 16, 13, 4, 3, WOOD_DARK)
    return image


def build_chair() -> Image.Image:
    image = canvas(36, 42)
    d = ImageDraw.Draw(image)
    box(d, 4, 0, 28, 26, INK)
    box(d, 6, 2, 24, 22, (79, 109, 128, 255))
    box(d, 8, 4, 20, 4, (157, 185, 202, 255))
    box(d, 3, 22, 30, 8, METAL_DARK)
    box(d, 16, 30, 4, 10, INK)
    box(d, 8, 38, 20, 3, INK)
    return image


def build_sofa() -> Image.Image:
    image = canvas(110, 52)
    d = ImageDraw.Draw(image)
    box(d, 0, 6, 110, 22, (79, 109, 128, 255))
    box(d, 4, 2, 16, 24, (79, 109, 128, 255))
    box(d, 90, 2, 16, 24, (79, 109, 128, 255))
    box(d, 0, 24, 110, 20, (111, 143, 163, 255))
    box(d, 8, 26, 44, 14, (157, 185, 202, 255))
    box(d, 58, 26, 44, 14, (157, 185, 202, 255))
    box(d, 0, 42, 110, 6, (79, 109, 128, 255))
    box(d, 8, 46, 8, 5, WOOD_DARK)
    box(d, 94, 46, 8, 5, WOOD_DARK)
    box(d, 4, 8, 102, 3, (157, 185, 202, 255))
    return image


def build_bookshelf() -> Image.Image:
    image = canvas(56, 76)
    d = ImageDraw.Draw(image)
    box(d, 0, 0, 56, 76, WOOD_DARK)
    box(d, 3, 3, 50, 70, WOOD)
    colors = [RED, BLUE_DEEP, VIOLET, AMBER, LEAF_LIGHT, TEAL]
    for shelf in range(0, 3):
        y = 8 + shelf * 22
        box(d, 5, y + 17, 46, 3, WOOD_DARK)
        for book in range(0, 6):
            height = 11 + ((book + shelf) % 3) * 3
            box(d, 7 + book * 7, y + 17 - height, 5, height, colors[(book + shelf) % len(colors)])
    return image


def build_plant() -> Image.Image:
    image = canvas(30, 52)
    d = ImageDraw.Draw(image)
    box(d, 8, 40, 14, 11, POT)
    box(d, 6, 37, 18, 4, WOOD_DARK)
    box(d, 14, 20, 2, 20, LEAF_DARK)
    leaves = [(2, 16, 9, 10), (14, 10, 10, 12), (18, 22, 9, 10), (5, 26, 10, 9), (11, 4, 9, 8)]
    for index, (x, y, w, h) in enumerate(leaves):
        box(d, x, y, w, h, LEAF if index % 2 == 0 else LEAF_DARK)
        box(d, x + 2, y + 2, 3, 3, LEAF_LIGHT)
    return image


def build_coffee_table() -> Image.Image:
    image = canvas(50, 24)
    d = ImageDraw.Draw(image)
    box(d, 0, 4, 50, 8, WOOD_LIGHT)
    box(d, 0, 12, 50, 3, WOOD_DARK)
    box(d, 4, 15, 5, 9, WOOD_DARK)
    box(d, 41, 15, 5, 9, WOOD_DARK)
    box(d, 18, 0, 7, 5, WHITE)
    box(d, 25, 1, 2, 3, WHITE)
    return image


def build_coffee_machine() -> Image.Image:
    image = canvas(34, 44)
    d = ImageDraw.Draw(image)
    box(d, 0, 0, 34, 44, INK)
    box(d, 3, 3, 28, 12, METAL_DARK)
    box(d, 6, 6, 22, 6, (124, 217, 192, 255))
    box(d, 5, 19, 24, 10, METAL)
    box(d, 10, 21, 14, 6, CREAM)
    box(d, 8, 32, 18, 3, METAL_DARK)
    box(d, 5, 37, 24, 4, WOOD_DARK)
    return image


def build_counter() -> Image.Image:
    image = canvas(120, 46)
    d = ImageDraw.Draw(image)
    box(d, 0, 0, 120, 46, WOOD)
    box(d, 0, 0, 120, 5, WHITE)
    box(d, 0, 5, 120, 3, METAL)
    for x in range(6, 112, 26):
        box(d, x, 12, 22, 24, WOOD_LIGHT)
        box(d, x + 18, 22, 3, 6, METAL_DARK)
    box(d, 38, 4, 30, 8, METAL)
    box(d, 41, 6, 24, 4, METAL_DARK)
    box(d, 52, -10, 3, 14, METAL)
    box(d, 49, -13, 9, 3, METAL)
    box(d, 80, 0, 9, 6, RED)
    box(d, 91, 1, 3, 3, RED)
    return image


def build_fridge() -> Image.Image:
    image = canvas(36, 68)
    d = ImageDraw.Draw(image)
    box(d, 0, 0, 36, 68, METAL)
    box(d, 3, 3, 30, 26, WHITE)
    box(d, 3, 32, 30, 33, WHITE)
    box(d, 0, 30, 36, 3, METAL_DARK)
    box(d, 27, 8, 3, 14, METAL_DARK)
    box(d, 27, 37, 3, 14, METAL_DARK)
    box(d, 3, 65, 30, 3, METAL_DARK)
    box(d, 6, 6, 18, 2, BLUE_LIGHT)
    return image


def build_vending() -> Image.Image:
    image = canvas(36, 68)
    d = ImageDraw.Draw(image)
    box(d, 0, 0, 36, 68, RED_DARK)
    box(d, 3, 3, 30, 40, (47, 60, 68, 255))
    box(d, 6, 6, 24, 32, (143, 215, 232, 255))
    colors = [AMBER, RED, LIME, WHITE, VIOLET]
    for row in range(0, 3):
        for column in range(0, 4):
            box(d, 9 + column * 5, 10 + row * 9, 3, 5, colors[(row + column) % len(colors)])
        box(d, 6, 16 + row * 9, 24, 1, INK)
    box(d, 6, 47, 24, 5, INK)
    box(d, 9, 55, 18, 6, METAL_DARK)
    box(d, 3, 65, 30, 3, WOOD_DARK)
    return image


def build_water_cooler() -> Image.Image:
    image = canvas(22, 48)
    d = ImageDraw.Draw(image)
    box(d, 3, 0, 16, 14, BLUE_LIGHT)
    box(d, 5, 2, 12, 10, BLUE)
    box(d, 8, 14, 6, 3, METAL)
    box(d, 2, 17, 18, 28, WHITE)
    box(d, 5, 22, 5, 4, METAL_DARK)
    box(d, 13, 22, 5, 4, METAL_DARK)
    box(d, 7, 30, 8, 5, METAL)
    box(d, 2, 44, 18, 4, METAL_DARK)
    return image


def build_whiteboard() -> Image.Image:
    image = canvas(90, 56)
    d = ImageDraw.Draw(image)
    box(d, 0, 0, 90, 56, WOOD_DARK)
    box(d, 3, 3, 84, 46, WHITE)
    box(d, 8, 9, 40, 3, INK_SOFT)
    box(d, 8, 16, 56, 3, INK_SOFT)
    box(d, 8, 23, 34, 3, INK_SOFT)
    box(d, 58, 9, 20, 14, (134, 205, 242, 160))
    box(d, 8, 40, 4, 14, METAL_DARK)
    box(d, 78, 40, 4, 14, METAL_DARK)
    return image


def build_meeting_table() -> Image.Image:
    image = canvas(120, 52)
    d = ImageDraw.Draw(image)
    box(d, 0, 2, 120, 12, WOOD_LIGHT)
    box(d, 0, 14, 120, 8, WOOD)
    box(d, 8, 22, 8, 28, WOOD_DARK)
    box(d, 104, 22, 8, 28, WOOD_DARK)
    box(d, 44, 6, 20, 8, PAPER)
    box(d, 74, 4, 12, 10, RED)
    box(d, 92, 8, 14, 5, PAPER)
    return image


def build_table_tennis() -> Image.Image:
    image = canvas(110, 76)
    d = ImageDraw.Draw(image)
    box(d, 4, 0, 102, 44, TEAL_DARK)
    box(d, 8, 4, 94, 36, (95, 170, 166, 255))
    box(d, 8, 4, 94, 3, WHITE)
    box(d, 8, 37, 94, 3, WHITE)
    box(d, 8, 4, 3, 36, WHITE)
    box(d, 99, 4, 3, 36, WHITE)
    box(d, 50, 0, 4, 44, WHITE)
    box(d, 8, 44, 6, 28, METAL_DARK)
    box(d, 96, 44, 6, 28, METAL_DARK)
    box(d, 10, 70, 90, 4, METAL_DARK)
    return image


def build_window() -> Image.Image:
    image = canvas(100, 50)
    d = ImageDraw.Draw(image)
    box(d, 0, 0, 100, 50, WHITE)
    box(d, 3, 3, 94, 44, BLUE_DEEP)
    box(d, 6, 6, 88, 38, BLUE)
    box(d, 10, 10, 30, 5, BLUE_LIGHT)
    box(d, 44, 18, 14, 4, BLUE_LIGHT)
    box(d, 48, 3, 4, 44, WHITE)
    box(d, 3, 23, 94, 4, WHITE)
    box(d, 0, 47, 100, 3, WALL_DARK)
    return image


def build_clock() -> Image.Image:
    image = canvas(28, 28)
    d = ImageDraw.Draw(image)
    box(d, 0, 0, 28, 28, WOOD_DARK)
    box(d, 2, 2, 24, 24, CREAM)
    box(d, 4, 4, 20, 20, WHITE)
    box(d, 13, 6, 2, 8, INK)
    box(d, 15, 13, 7, 2, INK)
    box(d, 13, 13, 2, 2, RED)
    return image


# ---------------------------------------------------------------------------
# Character sheet: 17 poses across, 3 appearance variants down.
# ---------------------------------------------------------------------------
CELL_W = 32
CELL_H = 48
POSES = [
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


def draw_character(d: ImageDraw.ImageDraw, ox: int, oy: int, variant: int, pose: str) -> None:
    skin = SKIN[variant]
    hair = HAIR[variant]
    shirt = SHIRT[variant]

    def b(x: int, y: int, w: int, h: int, color) -> None:
        box(d, ox + x, oy + y, w, h, color)

    # Chair/legs.
    b(10, 37, 5, 9, INK)
    b(17, 37, 5, 9, INK)
    b(8, 44, 7, 4, INK)
    b(17, 44, 7, 4, INK)

    # Body.
    b(8, 20, 16, 18, shirt)
    b(8, 20, 16, 3, WHITE)
    b(12, 23, 8, 12, (0, 0, 0, 28))
    b(15, 24, 2, 10, (255, 255, 255, 80))

    # Arms (default at the sides).
    b(5, 22, 4, 12, shirt)
    b(23, 22, 4, 12, shirt)
    b(5, 33, 4, 4, skin)
    b(23, 33, 4, 4, skin)

    # Head.
    b(10, 6, 12, 14, skin)
    b(11, 5, 10, 3, hair)
    b(9, 7, 3, 9, hair)
    b(20, 7, 3, 9, hair)
    b(12, 11, 2, 2, INK)
    b(18, 11, 2, 2, INK)
    b(14, 16, 4, 1, INK_SOFT)

    if pose == "working-a":
        b(21, 28, 6, 4, skin)
        b(5, 30, 6, 4, skin)
        b(21, 27, 6, 2, WHITE)
        b(5, 29, 6, 2, WHITE)
    elif pose == "working-b":
        b(21, 31, 6, 4, skin)
        b(5, 27, 6, 4, skin)
        b(21, 30, 6, 2, WHITE)
        b(5, 26, 6, 2, WHITE)
    elif pose == "thinking":
        b(20, 18, 4, 10, shirt)
        b(20, 14, 5, 5, skin)
        b(22, 12, 2, 2, INK)
        b(6, 22, 4, 12, shirt)
    elif pose == "waiting":
        b(22, 8, 4, 20, shirt)
        b(22, 4, 5, 5, skin)
        b(23, 2, 3, 2, skin)
        b(5, 22, 4, 12, shirt)
    elif pose == "done":
        b(21, 14, 4, 14, shirt)
        b(21, 10, 5, 5, skin)
        b(4, 24, 4, 10, shirt)
        b(4, 21, 5, 5, skin)
        b(3, 17, 7, 4, DONE)
        b(4, 21, 4, 2, DONE)
    elif pose == "coffee":
        b(21, 26, 7, 5, skin)
        b(25, 24, 6, 6, WHITE)
        b(26, 26, 4, 3, WOOD_DARK)
        b(31, 25, 2, 3, WHITE)
        b(5, 22, 4, 12, shirt)
    elif pose in ("newspaper-a", "newspaper-b"):
        lift = 0 if pose == "newspaper-a" else 2
        b(4, 24 + lift, 18, 12, PAPER)
        b(6, 26 + lift, 6, 2, INK_SOFT)
        b(6, 29 + lift, 13, 2, INK_SOFT)
        b(6, 32 + lift, 9, 2, INK_SOFT)
        b(23, 24, 4, 12, shirt)
        b(23, 33, 4, 4, skin)
    elif pose == "table-tennis":
        b(22, 20, 5, 12, shirt)
        b(23, 17, 5, 5, skin)
        b(26, 10, 6, 8, RED)
        b(28, 12, 3, 4, RED_DARK)
        b(28, 8, 2, 12, WOOD_DARK)
        b(4, 24, 5, 10, shirt)
        b(4, 32, 5, 5, skin)
    elif pose == "fridge":
        b(21, 22, 5, 10, shirt)
        b(22, 19, 5, 5, skin)
        b(4, 24, 5, 10, shirt)
        b(4, 32, 5, 5, skin)
        b(25, 28, 3, 6, METAL)
    elif pose == "water-cooler":
        b(21, 20, 5, 12, shirt)
        b(22, 18, 5, 5, skin)
        b(24, 14, 5, 5, WHITE)
        b(25, 16, 3, 2, BLUE)
        b(4, 24, 4, 10, shirt)
        b(4, 32, 4, 4, skin)
    elif pose == "window-gaze":
        b(5, 22, 4, 12, shirt)
        b(23, 22, 4, 12, shirt)
        b(5, 33, 4, 4, skin)
        b(23, 33, 4, 4, skin)
        b(12, 4, 2, 2, hair)
    elif pose == "walk-a":
        b(8, 20, 16, 15, shirt)
        b(5, 20, 4, 10, shirt)
        b(23, 24, 4, 10, shirt)
        b(5, 29, 4, 4, skin)
        b(23, 33, 4, 4, skin)
        b(9, 35, 5, 10, INK)
        b(18, 35, 5, 7, INK)
        b(7, 44, 8, 4, INK)
        b(18, 41, 8, 4, INK)
    elif pose == "walk-b":
        b(8, 20, 16, 15, shirt)
        b(5, 24, 4, 10, shirt)
        b(23, 20, 4, 10, shirt)
        b(5, 33, 4, 4, skin)
        b(23, 29, 4, 4, skin)
        b(9, 35, 5, 7, INK)
        b(18, 35, 5, 10, INK)
        b(7, 41, 8, 4, INK)
        b(18, 44, 8, 4, INK)
    elif pose == "offline":
        # Slumped shoulders, closed eyes and a grey Zzz. Distinct from every other pose.
        b(9, 20, 14, 3, (120, 132, 146, 255))
        b(12, 11, 2, 2, skin)
        b(18, 11, 2, 2, skin)
        b(12, 12, 2, 1, INK)
        b(18, 12, 2, 1, INK)
        b(14, 16, 4, 1, (120, 132, 146, 255))
        # Z z z, ascending to the upper right.
        b(23, 3, 5, 1, (148, 163, 184, 255))
        b(26, 4, 1, 1, (148, 163, 184, 255))
        b(25, 5, 1, 1, (148, 163, 184, 255))
        b(24, 6, 1, 1, (148, 163, 184, 255))
        b(23, 7, 5, 1, (148, 163, 184, 255))
        b(27, 9, 4, 1, (148, 163, 184, 255))
        b(29, 10, 1, 1, (148, 163, 184, 255))
        b(28, 11, 1, 1, (148, 163, 184, 255))
        b(27, 12, 4, 1, (148, 163, 184, 255))
        b(23, 13, 3, 1, (148, 163, 184, 255))
        b(24, 14, 1, 1, (148, 163, 184, 255))
        b(23, 15, 3, 1, (148, 163, 184, 255))
    elif pose == "error":
        # Hands on the head and a red alert mark. Distinct from the waiting hand.
        b(4, 12, 4, 12, shirt)
        b(4, 8, 4, 4, skin)
        b(24, 12, 4, 12, shirt)
        b(24, 8, 4, 4, skin)
        b(12, 11, 2, 2, skin)
        b(18, 11, 2, 2, skin)
        b(12, 11, 2, 1, RED)
        b(18, 11, 2, 1, RED)
        b(14, 0, 2, 4, RED)
        b(14, 5, 2, 2, RED)


def build_characters() -> Image.Image:
    image = canvas(CELL_W * len(POSES), CELL_H * 3)
    d = ImageDraw.Draw(image)
    for variant in range(0, 3):
        for index, pose in enumerate(POSES):
            draw_character(d, index * CELL_W, variant * CELL_H, variant, pose)
    return image


# ---------------------------------------------------------------------------
# Save + manifest
# ---------------------------------------------------------------------------
def save(name: str, image: Image.Image, files: list[dict]) -> None:
    path = OUT / name
    image.save(path, "PNG", optimize=True)
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    files.append(
        {
            "file": name,
            "width": image.width,
            "height": image.height,
            "sha256": digest,
        }
    )


def main() -> None:
    import argparse

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--characters-only",
        action="store_true",
        help="Write only characters.png; never touch the v2 pack-composed scene files.",
    )
    args = parser.parse_args()

    OUT.mkdir(parents=True, exist_ok=True)
    if args.characters_only:
        path = OUT / "characters.png"
        build_characters().save(path, "PNG", optimize=True)
        print(f"Wrote {path} (characters-only)")
        print(f"  sha256: {hashlib.sha256(path.read_bytes()).hexdigest()}")
        return

    files: list[dict] = []

    save("room-shell.png", build_shell(), files)
    save("characters.png", build_characters(), files)
    save("desk.png", build_desk(), files)
    save("chair.png", build_chair(), files)
    save("sofa.png", build_sofa(), files)
    save("bookshelf.png", build_bookshelf(), files)
    save("plant.png", build_plant(), files)
    save("coffee-table.png", build_coffee_table(), files)
    save("coffee-machine.png", build_coffee_machine(), files)
    save("counter.png", build_counter(), files)
    save("fridge.png", build_fridge(), files)
    save("vending-machine.png", build_vending(), files)
    save("water-cooler.png", build_water_cooler(), files)
    save("whiteboard.png", build_whiteboard(), files)
    save("meeting-table.png", build_meeting_table(), files)
    save("table-tennis.png", build_table_tennis(), files)
    save("window.png", build_window(), files)
    save("clock.png", build_clock(), files)

    manifest = {
        "pack": "AgentAtrium Office Pack",
        "version": "1.0.0",
        "author": "AgentAtrium contributors (Erik Ibolya)",
        "licence": "MIT",
        "source": "web/tools/generate-office-assets.py",
        "characterCell": {"width": CELL_W, "height": CELL_H, "poses": POSES},
        "files": files,
    }
    (OUT / "office-assets.json").write_text(
        json.dumps(manifest, indent=2) + "\n", encoding="utf-8"
    )
    print(f"Wrote {len(files)} sprites to {OUT}")


if __name__ == "__main__":
    main()
