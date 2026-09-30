"""Generate AIMG logo PNG and ICO assets from the geometric mark."""

from __future__ import annotations

from pathlib import Path

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[1]
LOGO_DIR = ROOT / "assets" / "logos"
CONTROL_DIR = ROOT / "src" / "Beutl.Controls" / "Assets"


def draw_mark(size: int, *, light: bool) -> Image.Image:
    scale = size / 256
    image = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    draw = ImageDraw.Draw(image)

    def box(x: float, y: float, w: float, h: float) -> tuple[float, float, float, float]:
        return (x * scale, y * scale, (x + w) * scale, (y + h) * scale)

    bg = (244, 247, 250, 255) if light else (18, 21, 26, 255)
    bar_a = (28, 36, 46, 255) if light else (232, 238, 244, 255)
    bar_b = (90, 112, 132, 255) if light else (138, 160, 181, 255)
    bar_c = (130, 150, 168, 255) if light else (92, 115, 136, 255)
    accent = (14, 132, 156, 255) if light else (62, 198, 224, 255)
    peak = (28, 36, 46, 255) if light else (232, 238, 244, 255)

    radius = 48 * scale
    draw.rounded_rectangle((0, 0, size - 1, size - 1), radius=radius, fill=bg)
