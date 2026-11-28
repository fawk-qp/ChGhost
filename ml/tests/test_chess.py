from pathlib import Path
import sys

import pytest
import torch
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from chess import (  # noqa: E402
    CLASSES,
    CLASS_TO_INDEX,
    grid_to_fen,
    image_to_tensor,
    parse_fen_board,
    slice_board,
)


def test_class_order_matches_runtime():
    assert CLASSES == ("1", "P", "N", "B", "R", "Q", "K", "p", "n", "b", "r", "q", "k")
    assert CLASS_TO_INDEX["1"] == 0
    assert CLASS_TO_INDEX["K"] == 6
    assert CLASS_TO_INDEX["k"] == 12


def test_parse_full_and_placement_only_fen_roundtrip():
    placement = "r1bqkbnr/pppp1ppp/2n5/4p3/2B1P3/5N2/PPPP1PPP/RNBQK2R"
    grid = parse_fen_board(placement + " w KQkq - 0 4")
    assert len(grid) == 8 and all(len(rank) == 8 for rank in grid)
    assert grid[0][0] == "r" and grid[7][4] == "K" and grid[3][4] == "p"
    assert grid_to_fen(grid) == placement


@pytest.mark.parametrize("fen", ["8/8/8", "9/8/8/8/8/8/8/8", "8/8/8/8/8/8/8/7x"])
def test_invalid_fen_is_rejected(fen):
    with pytest.raises(ValueError):
        parse_fen_board(fen)


def test_slice_board_resizes_whole_image_then_cuts_row_major_tiles():
    board = Image.new("RGB", (16, 16))
    for y in range(8):
        for x in range(8):
            color = (x * 30, y * 30, (x + y) * 15)
            for py in range(y * 2, y * 2 + 2):
                for px in range(x * 2, x * 2 + 2):
                    board.putpixel((px, py), color)
    tiles = slice_board(board)
    assert len(tiles) == 64
    assert all(tile.size == (64, 64) for tile in tiles)
    assert tiles[0].getpixel((32, 32)) == (0, 0, 0)
    assert tiles[1].getpixel((32, 32)) == (30, 0, 15)
    assert tiles[8].getpixel((32, 32)) == (0, 30, 15)
    assert tiles[63].getpixel((32, 32)) == (210, 210, 210)


def test_image_to_tensor_is_rgb_nchw_and_exactly_normalized():
    image = Image.new("RGB", (64, 64), (0, 127, 255))
    tensor = image_to_tensor(image)
    assert tensor.shape == (3, 64, 64)
    assert tensor.dtype == torch.float32
    assert tensor[0, 0, 0].item() == -1.0
    assert tensor[1, 0, 0].item() == pytest.approx((127 - 127.5) / 127.5)
    assert tensor[2, 0, 0].item() == 1.0
