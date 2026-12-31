#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Makes every size and format of BitBook's icon from one picture (TODO 5.22).

source.png is the owner's picture. The icon is its rounded square, without the empty margin around it. From 48 px up it's
the whole picture; at 16 to 32 px, where that turns to mush, the book is brought closer. macOS gets Apple's margin.

Usage: packaging/icons/make-icons.py      (needs Pillow; writes beside itself and into src/BitBook.App/Assets/)
"""
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

HERE = Path(__file__).resolve().parent
ASSETS = HERE.parents[1] / "src" / "BitBook.App" / "Assets"
SQUARE = (146, 146, 878, 878)  # the rounded square in source.png
BOOK = (222, 262, 806, 846)  # the book, for the small sizes
NAVY = (22, 45, 72, 255)  # the square's own colour, behind the closer book
SMALL = (16, 24, 32)
LARGE = (48, 64, 128, 256, 512)


def rounded_mask(size: int, radius: int) -> Image.Image:
    mask = Image.new("L", (size * 4, size * 4), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, size * 4 - 1, size * 4 - 1), radius * 4, fill=255)
    return mask.resize((size, size), Image.LANCZOS)


def main() -> None:
    source = Image.open(HERE / "source.png").convert("RGBA")
    full = source.crop(SQUARE).resize((1024, 1024), Image.LANCZOS)
    # Faint leftovers outside the square are cleared, their hidden colour included.
    full.putalpha(full.getchannel("A").point(lambda a: 0 if a < 24 else a))
    clean = Image.new("RGBA", full.size, (0, 0, 0, 0))
    clean.paste(full, (0, 0), full.getchannel("A"))
    clean.putalpha(full.getchannel("A"))
    full = clean

    close = Image.new("RGBA", (1024, 1024), NAVY)
    close.alpha_composite(source.crop(BOOK).resize((1024, 1024), Image.LANCZOS))
    close.putalpha(rounded_mask(1024, 200))

    sizes = {s: close.resize((s, s), Image.LANCZOS).filter(ImageFilter.UnsharpMask(0.6, 80, 0)) for s in SMALL}
    sizes |= {s: full.resize((s, s), Image.LANCZOS) for s in LARGE}
    for size, image in sizes.items():
        image.save(HERE / f"bitbook-{size}.png", optimize=True)

    # Windows: one .ico with every size it asks for.
    sizes[256].save(HERE / "bitbook.ico", sizes=[(s, s) for s in (16, 24, 32, 48, 64, 128, 256)],
                    append_images=[sizes[s] for s in (16, 24, 32, 48, 64, 128)])

    # macOS: the square at 824 of 1024 px, Apple's icon grid.
    mac = Image.new("RGBA", (1024, 1024), (0, 0, 0, 0))
    mac.alpha_composite(full.resize((824, 824), Image.LANCZOS), (100, 100))
    mac.save(HERE / "bitbook.icns")

    # The app: its window, tray and welcome screen.
    ASSETS.mkdir(exist_ok=True)
    sizes[256].save(ASSETS / "bitbook.png", optimize=True)
    sizes[32].save(ASSETS / "bitbook-small.png", optimize=True)
    full.resize((120, 120), Image.LANCZOS).save(ASSETS / "bitbook-logo.png", optimize=True)  # the sidebar's, 40 px at 3x


if __name__ == "__main__":
    main()
