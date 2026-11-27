"""Generate assets/upsguard.ico without any external artwork."""

from __future__ import annotations

from pathlib import Path

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "assets" / "upsguard.ico"

BOLT = [(36, 12), (20, 35), (30, 35), (26, 52), (44, 28), (33, 28)]


def draw(size: int = 256) -> Image.Image:
    image = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    painter = ImageDraw.Draw(image)
    margin = size * 0.04
    painter.ellipse(
        (margin, margin, size - margin, size - margin),
        fill=(46, 158, 79, 255),
        outline=(255, 255, 255, 255),
        width=max(3, size // 32),
    )
    scale = size / 64.0
    painter.polygon([(x * scale, y * scale) for x, y in BOLT], fill=(255, 255, 255, 255))
    return image


def main() -> None:
    OUT.parent.mkdir(parents=True, exist_ok=True)
    image = draw(256)
    image.save(
        OUT,
        sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)],
    )
    print(f"wrote {OUT}")


if __name__ == "__main__":
    main()
