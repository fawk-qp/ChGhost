"""Slice labeled real chess screenshots exactly like ChGhost's ONNX runtime."""

from __future__ import annotations

import argparse
import json
import os
import re
from pathlib import Path
from typing import Any

from PIL import Image, ImageDraw, ImageFont

from chess import BOARD_SIZE, CLASS_FOLDERS, CLASS_TO_INDEX, TILE_SIZE, parse_fen_board, slice_board

ML_ROOT = Path(__file__).resolve().parent
SAFE_NAME = re.compile(r"[^A-Za-z0-9_.-]+")


def load_manifest(path: Path) -> list[dict[str, Any]]:
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    entries = data.get("boards") if isinstance(data, dict) else data
    if not isinstance(entries, list):
        raise ValueError("Manifest must be a JSON list or an object with a 'boards' list")
    validated: list[dict[str, Any]] = []
    for index, entry in enumerate(entries):
        if not isinstance(entry, dict) or not entry.get("image") or not entry.get("fen"):
            raise ValueError(f"Manifest entry {index} requires image and fen")
        parse_fen_board(str(entry["fen"]))
        bbox = entry.get("bbox")
        if bbox is not None:
            if not isinstance(bbox, list) or len(bbox) != 4 or not all(isinstance(v, (int, float)) for v in bbox):
                raise ValueError(f"Manifest entry {index}: bbox must contain four numbers")
            x1, y1, x2, y2 = bbox
            if x1 < 0 or y1 < 0 or x2 <= x1 or y2 <= y1:
                raise ValueError(f"Manifest entry {index}: invalid bbox {bbox}")
        flipped = entry.get("flipped", False)
        if type(flipped) is not bool:
            raise ValueError(f"Manifest entry {index}: flipped must be a JSON boolean")
        if not isinstance(entry.get("source", "real"), str):
            raise ValueError(f"Manifest entry {index}: source must be a string")
        item = dict(entry)
        item["flipped"] = flipped
        validated.append(item)
    return validated


def _font(size: int) -> ImageFont.ImageFont:
    font_dir = Path(os.environ.get("CHGHOST_FONT_DIR", Path(os.environ.get("WINDIR", ML_ROOT)) / "Fonts"))
    for name in ("segoeuib.ttf", "arialbd.ttf"):
        candidate = font_dir / name
        if candidate.exists():
            try:
                return ImageFont.truetype(str(candidate), size)
            except OSError:
                pass
    return ImageFont.load_default(size=size)


def make_preview(tiles: list[Image.Image], grid: list[list[str]], flipped: bool, output: Path) -> None:
    preview = Image.new("RGB", (BOARD_SIZE, BOARD_SIZE), "black")
    for index, tile in enumerate(tiles):
        preview.paste(tile, ((index % 8) * TILE_SIZE, (index // 8) * TILE_SIZE))
    draw = ImageDraw.Draw(preview, "RGBA")
    font = _font(12)
    for screen_row in range(8):
        for screen_col in range(8):
            board_row = 7 - screen_row if flipped else screen_row
            board_col = 7 - screen_col if flipped else screen_col
            piece = grid[board_row][board_col]
            x, y = screen_col * TILE_SIZE, screen_row * TILE_SIZE
            label = f"{piece} {chr(97 + board_col)}{8 - board_row}"
            box = draw.textbbox((x + 2, y + 2), label, font=font, stroke_width=1)
            draw.rectangle((box[0] - 2, box[1] - 1, box[2] + 2, box[3] + 1), fill=(0, 0, 0, 145))
            draw.text((x + 2, y + 2), label, font=font, fill=(255, 255, 255, 255), stroke_width=1, stroke_fill=(0, 0, 0, 220))
            draw.rectangle((x, y, x + TILE_SIZE - 1, y + TILE_SIZE - 1), outline=(255, 50, 50, 190), width=1)
    output.parent.mkdir(parents=True, exist_ok=True)
    preview.save(output)


def extract_entry(entry: dict[str, Any], manifest_dir: Path, out_dir: Path, preview_dir: Path) -> int:
    image_path = Path(entry["image"])
    if not image_path.is_absolute():
        image_path = manifest_dir / image_path
    grid = parse_fen_board(str(entry["fen"]))
    flipped = bool(entry.get("flipped", False))
    with Image.open(image_path) as source:
        tiles = slice_board(source, entry.get("bbox"))
    prefix = SAFE_NAME.sub("_", image_path.stem).strip("_") or "board"
    source_name = SAFE_NAME.sub("_", str(entry.get("source", "real")))
    prefix = f"{source_name}_{prefix}" if entry.get("include_source_in_name") else prefix

    for screen_row in range(8):
        for screen_col in range(8):
            board_row = 7 - screen_row if flipped else screen_row
            board_col = 7 - screen_col if flipped else screen_col
            piece = grid[board_row][board_col]
            folder = CLASS_FOLDERS[CLASS_TO_INDEX[piece]]
            target = out_dir / folder
            target.mkdir(parents=True, exist_ok=True)
            tiles[screen_row * 8 + screen_col].save(target / f"{prefix}_r{board_row}c{board_col}.png")
    make_preview(tiles, grid, flipped, preview_dir / f"preview_{prefix}.png")
    return 64


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, default=ML_ROOT / "real_boards" / "manifest.json")
    parser.add_argument("--out-dir", type=Path, default=ML_ROOT / "data" / "real_tiles")
    parser.add_argument("--preview-dir", type=Path, default=ML_ROOT / "data" / "real_previews")
    args = parser.parse_args()
    entries = load_manifest(args.manifest)
    total = 0
    for index, entry in enumerate(entries):
        total += extract_entry(entry, args.manifest.parent, args.out_dir, args.preview_dir)
        print(f"[OK] {entry['image']} ({entry.get('source', 'real')}): 64 tiles")
    print(f"Extracted {total} tiles from {len(entries)} boards. Check {args.preview_dir}")


if __name__ == "__main__":
    main()
