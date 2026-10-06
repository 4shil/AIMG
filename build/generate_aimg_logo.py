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

    for y, width, color in ((58, 112, bar_a), (90, 84, bar_b), (122, 56, bar_c)):
        draw.rounded_rectangle(box(44, y, width, 14), radius=7 * scale, fill=color)

    draw.polygon(
        [
            (118 * scale, 168 * scale),
            (168 * scale, 78 * scale),
            (186 * scale, 78 * scale),
            (136 * scale, 168 * scale),
        ],
        fill=accent,
    )
    draw.polygon(
        [
            (150 * scale, 168 * scale),
            (200 * scale, 78 * scale),
            (218 * scale, 78 * scale),
            (168 * scale, 168 * scale),
        ],
        fill=peak,
    )

    cx, cy, half = 177 * scale, 125 * scale, 11 * scale
    draw.polygon(
        [(cx, cy - half), (cx + half, cy), (cx, cy + half), (cx - half, cy)],
        fill=accent,
    )
    return image


def save_png(image: Image.Image, path: Path) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    image.save(path, format="PNG")


def main() -> None:
    dark_256 = draw_mark(256, light=False)
    light_256 = draw_mark(256, light=True)
    dark_512 = draw_mark(512, light=False)
    light_512 = draw_mark(512, light=True)

    save_png(dark_512, LOGO_DIR / "logo.png")
    save_png(light_512, LOGO_DIR / "logo-light.png")
    save_png(dark_512, LOGO_DIR / "rounded-logo.png")
    save_png(light_512, LOGO_DIR / "rounded-logo-light.png")
    save_png(dark_256, LOGO_DIR / "aimg-logo-256.png")
    save_png(light_256, LOGO_DIR / "aimg-logo-light-256.png")

    save_png(dark_512, CONTROL_DIR / "logo.png")
    save_png(light_512, CONTROL_DIR / "logo-light.png")

    ico_sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
    dark_256.save(LOGO_DIR / "logo.ico", format="ICO", sizes=ico_sizes)
    light_256.save(LOGO_DIR / "logo-light.ico", format="ICO", sizes=ico_sizes)
    dark_256.save(CONTROL_DIR / "logo.ico", format="ICO", sizes=ico_sizes)
    light_256.save(CONTROL_DIR / "logo-light.ico", format="ICO", sizes=ico_sizes)
    print("Wrote AIMG logo assets")


if __name__ == "__main__":
    main()
