"""Download open Lichess piece themes and render them without system DLLs."""

from __future__ import annotations

import argparse
import io
import re
import urllib.request
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

import resvg_py
from PIL import Image

from chess import CLASSES, sprite_filename

ML_ROOT = Path(__file__).resolve().parent
PIECE_CODES = CLASSES[1:]
LICHESS_THEMES = (
    "cburnett", "merida", "alpha", "staunty", "cardinal", "maestro",
    "california", "companion", "dubrovny", "fantasy", "fresca", "gioco",
    "governor", "horsey", "icpieces", "kosal", "leipzig", "letter",
    "libra", "mpchess", "pirouetti", "pixel", "reillycraig", "riohacha",
    "shapes", "spatial", "tatiana", "anarcandy", "cooke", "monarchy",
    "caliente", "chess7", "chessnut",
)
THEME_REFS = {
    # These open themes were removed or converted to raster on current master.
    "libra": "49ecb812b111d24dca041e47c3ddc08a53a03449",
    "monarchy": "d66ebdbf7398bb05e64aab70933ebff8e3553574",
}
SVG_URL = "https://raw.githubusercontent.com/lichess-org/lila/{ref}/public/piece/{theme}/{code}.svg"


def remote_piece_code(code: str) -> str:
    return ("w" if code.isupper() else "b") + code.upper()


def validate_alpha(image: Image.Image, context: str = "sprite") -> None:
    if image.mode != "RGBA":
        raise ValueError(f"{context}: expected RGBA, got {image.mode}")
    low, high = image.getchannel("A").getextrema()
    if high == 0:
        raise ValueError(f"{context}: alpha channel is empty (fully transparent)")
    if low == 255:
        raise ValueError(f"{context}: alpha channel has no transparent background")


def render_svg(svg_bytes: bytes, size: int = 128) -> Image.Image:
    """Render SVG using the self-contained Rust resvg wheel and validate RGBA."""
    if not svg_bytes.strip():
        raise ValueError("Cannot render an empty SVG")
    svg_text = svg_bytes.decode("utf-8")
    root_match = re.search(r"<svg\b[^>]*>", svg_text, flags=re.DOTALL)
    if root_match is None:
        raise ValueError("SVG root element not found")
    root = root_match.group(0)
    if not re.search(r"\sviewBox=[\"']", root):
        dimensions = []
        for attribute in ("width", "height"):
            match = re.search(rf'\s{attribute}="([0-9]+(?:\.[0-9]+)?)"', root)
            if match is None:
                break
            dimensions.append(match.group(1))
        if len(dimensions) == 2:
            root = root[:-1] + f' viewBox="0 0 {dimensions[0]} {dimensions[1]}">'
    for attribute in ("width", "height"):
        if re.search(rf"\s{attribute}=[\"'][^\"']*[\"']", root):
            root = re.sub(rf"\s{attribute}=[\"'][^\"']*[\"']", f' {attribute}="{size}"', root, count=1)
        else:
            root = root[:-1] + f' {attribute}="{size}">'
    svg_text = svg_text[:root_match.start()] + root + svg_text[root_match.end():]
    png_bytes = resvg_py.svg_to_bytes(
        svg_string=svg_text,
        width=size,
        height=size,
        skip_system_fonts=True,
    )
    rendered = Image.open(io.BytesIO(png_bytes)).convert("RGBA")
    rendered.thumbnail((size, size), Image.Resampling.LANCZOS)
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    canvas.alpha_composite(rendered, ((size - rendered.width) // 2, (size - rendered.height) // 2))
    validate_alpha(canvas, "rendered SVG")
    return canvas


def fetch_theme(theme: str, out_root: Path, timeout: float = 30.0, force: bool = False) -> int:
    target = out_root / theme
    target.mkdir(parents=True, exist_ok=True)
    for code in PIECE_CODES:
        output = target / sprite_filename(code)
        if output.exists() and not force:
            with Image.open(output) as cached:
                validate_alpha(cached.convert("RGBA"), str(output))
            continue
        request = urllib.request.Request(
            SVG_URL.format(ref=THEME_REFS.get(theme, "master"), theme=theme, code=remote_piece_code(code)),
            headers={"User-Agent": "ChGhost-ML/1.0"},
        )
        with urllib.request.urlopen(request, timeout=timeout) as response:
            svg_bytes = response.read()
        render_svg(svg_bytes).save(output)
    return len(PIECE_CODES)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out-dir", type=Path, default=ML_ROOT / "data" / "themes")
    parser.add_argument("--custom-dir", type=Path, default=ML_ROOT / "data" / "custom_sprites")
    parser.add_argument("--themes", nargs="*", default=list(LICHESS_THEMES))
    parser.add_argument("--workers", type=int, default=6)
    parser.add_argument("--min-themes", type=int, default=30)
    parser.add_argument("--force", action="store_true")
    args = parser.parse_args()
    args.out_dir.mkdir(parents=True, exist_ok=True)
    args.custom_dir.mkdir(parents=True, exist_ok=True)

    complete: list[str] = []
    failures: dict[str, str] = {}
    with ThreadPoolExecutor(max_workers=max(1, args.workers)) as pool:
        futures = {pool.submit(fetch_theme, name, args.out_dir, force=args.force): name for name in args.themes}
        for future in as_completed(futures):
            name = futures[future]
            try:
                future.result()
                complete.append(name)
                print(f"[OK] {name}: 12 RGBA sprites")
            except Exception as exc:
                failures[name] = str(exc)
                print(f"[FAIL] {name}: {exc}")

    print(f"Complete themes: {len(complete)}/{len(args.themes)}")
    if len(complete) < min(args.min_themes, len(args.themes)):
        details = "; ".join(f"{name}: {error}" for name, error in failures.items())
        raise SystemExit(f"Only {len(complete)} complete themes; need {args.min_themes}. {details}")
    print(f"Sprites: {args.out_dir}\nCustom sprites can be placed in: {args.custom_dir}\\<theme>\\")


if __name__ == "__main__":
    main()
