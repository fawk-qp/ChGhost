from pathlib import Path
import json
import sys

import pytest
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from chess import CLASS_FOLDERS  # noqa: E402
from extract_real_boards import extract_entry, load_manifest  # noqa: E402
from fetch_themes import LICHESS_THEMES, render_svg  # noqa: E402


def test_svg_renderer_returns_128_rgba_with_real_transparency():
    svg = b'''<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32">
      <circle cx="16" cy="16" r="12" fill="#d02020"/>
    </svg>'''
    image = render_svg(svg, 128)
    assert image.size == (128, 128)
    assert image.mode == "RGBA"
    lo, hi = image.getchannel("A").getextrema()
    assert lo == 0 and hi == 255


def test_svg_renderer_normalizes_physical_dimensions():
    svg = b'''<svg xmlns="http://www.w3.org/2000/svg" width="50mm" height="50mm" viewBox="0 0 50 50">
      <rect x="5" y="5" width="40" height="40" fill="#fff"/>
    </svg>'''
    image = render_svg(svg, 128)
    assert image.size == (128, 128)
    assert image.getchannel("A").getextrema() == (0, 255)


def test_svg_without_viewbox_scales_instead_of_cropping():
    svg = b'''<svg xmlns="http://www.w3.org/2000/svg" width="368" height="368">
      <rect x="180" y="180" width="150" height="150" fill="#fff"/>
    </svg>'''
    image = render_svg(svg, 128)
    assert image.getchannel("A").getextrema() == (0, 255)
    assert image.getpixel((100, 100))[3] == 255


def test_theme_catalog_has_at_least_thirty_unique_sets():
    assert len(LICHESS_THEMES) >= 30
    assert len(set(LICHESS_THEMES)) == len(LICHESS_THEMES)
    assert {"cburnett", "merida", "pixel", "monarchy"} <= set(LICHESS_THEMES)


def test_remote_piece_names_include_lichess_color_prefix():
    from fetch_themes import remote_piece_code
    assert remote_piece_code("P") == "wP"
    assert remote_piece_code("k") == "bK"


def test_flipped_manifest_extracts_correct_fen_tile_and_preview(tmp_path):
    image_path = tmp_path / "discord.png"
    board = Image.new("RGB", (256, 256))
    for y in range(8):
        for x in range(8):
            tile = Image.new("RGB", (32, 32), (20 + x * 20, 20 + y * 20, 40))
            board.paste(tile, (x * 32, y * 32))
    board.save(image_path)
    manifest_path = tmp_path / "manifest.json"
    manifest_path.write_text(json.dumps([{
        "image": "discord.png",
        "fen": "8/8/8/8/8/8/P7/8 w - - 0 1",
        "flipped": True,
        "source": "discord",
    }]), encoding="utf-8")
    entries = load_manifest(manifest_path)
    out_dir = tmp_path / "tiles"
    preview_dir = tmp_path / "previews"
    assert extract_entry(entries[0], tmp_path, out_dir, preview_dir) == 64
    pawn = out_dir / CLASS_FOLDERS[1] / "discord_r6c0.png"
    assert pawn.exists()
    with Image.open(pawn) as tile:
        assert tile.size == (64, 64)
        # a2 maps to screen rank 1, file 7 when Black is at the bottom.
        assert tile.getpixel((32, 32)) == (160, 40, 40)
    with Image.open(preview_dir / "preview_discord.png") as preview:
        assert preview.size[0] >= 512 and preview.size[1] >= 512


def test_manifest_rejects_string_flipped_flag(tmp_path):
    path = tmp_path / "manifest.json"
    path.write_text(json.dumps([{
        "image": "x.png", "fen": "8/8/8/8/8/8/8/8", "flipped": "false",
    }]), encoding="utf-8")
    with pytest.raises(ValueError, match="flipped"):
        load_manifest(path)


def test_manifest_rejects_invalid_bbox(tmp_path):
    path = tmp_path / "manifest.json"
    path.write_text(json.dumps([{"image": "x.png", "fen": "8/8/8/8/8/8/8/8", "bbox": [4, 4, 2, 8]}]), encoding="utf-8")
    with pytest.raises(ValueError, match="bbox"):
        load_manifest(path)
