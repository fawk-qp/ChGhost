"""Canonical ChGhost chess classes, FEN handling, and image preprocessing."""

from __future__ import annotations

from collections.abc import Sequence

import numpy as np
import torch
from PIL import Image

TILE_SIZE = 64
BOARD_SIZE = TILE_SIZE * 8
CLASSES = ("1", "P", "N", "B", "R", "Q", "K", "p", "n", "b", "r", "q", "k")
CLASS_TO_INDEX = {piece: index for index, piece in enumerate(CLASSES)}
CLASS_FOLDERS = (
    "00_empty",
    "01_wP", "02_wN", "03_wB", "04_wR", "05_wQ", "06_wK",
    "07_bP", "08_bN", "09_bB", "10_bR", "11_bQ", "12_bK",
)


def sprite_filename(code: str) -> str:
    """Windows-safe local name: P.png and p.png would be the same file."""
    if code not in CLASS_TO_INDEX or code == "1":
        raise ValueError(f"Not a piece code: {code!r}")
    return ("w" if code.isupper() else "b") + code + ".png"


def parse_fen_board(fen: str) -> list[list[str]]:
    """Parse either a placement field or a full FEN into rank-major cells."""
    placement = fen.strip().split()[0] if fen and fen.strip() else ""
    ranks = placement.split("/")
    if len(ranks) != 8:
        raise ValueError(f"Invalid FEN: expected 8 ranks, got {len(ranks)}")

    grid: list[list[str]] = []
    for rank in ranks:
        cells: list[str] = []
        for char in rank:
            if char in "12345678":
                cells.extend(["1"] * int(char))
            elif char in CLASS_TO_INDEX and char != "1":
                cells.append(char)
            else:
                raise ValueError(f"Invalid FEN symbol {char!r} in {fen!r}")
        if len(cells) != 8:
            raise ValueError(f"Invalid FEN rank length in {rank!r}: expected 8, got {len(cells)}")
        grid.append(cells)
    return grid


def grid_to_fen(grid: Sequence[Sequence[str]]) -> str:
    if len(grid) != 8 or any(len(rank) != 8 for rank in grid):
        raise ValueError("Board grid must have shape 8x8")
    ranks: list[str] = []
    for rank in grid:
        parts: list[str] = []
        empty = 0
        for piece in rank:
            if piece not in CLASS_TO_INDEX:
                raise ValueError(f"Unknown board symbol {piece!r}")
            if piece == "1":
                empty += 1
            else:
                if empty:
                    parts.append(str(empty))
                    empty = 0
                parts.append(piece)
        if empty:
            parts.append(str(empty))
        ranks.append("".join(parts))
    return "/".join(ranks)


def slice_board(
    image: Image.Image,
    bbox: Sequence[int] | None = None,
) -> list[Image.Image]:
    """Match ChGhost: crop once, bilinear-resize whole board, then cut 64 tiles."""
    board = image.convert("RGB")
    if bbox is not None:
        if len(bbox) != 4:
            raise ValueError("bbox must be [x1, y1, x2, y2]")
        x1, y1, x2, y2 = (int(value) for value in bbox)
        if x1 < 0 or y1 < 0 or x2 <= x1 or y2 <= y1 or x2 > board.width or y2 > board.height:
            raise ValueError(f"Invalid bbox {bbox} for image {board.size}")
        board = board.crop((x1, y1, x2, y2))
    board512 = board.resize((BOARD_SIZE, BOARD_SIZE), Image.Resampling.BILINEAR)
    return [
        board512.crop((col * TILE_SIZE, row * TILE_SIZE, (col + 1) * TILE_SIZE, (row + 1) * TILE_SIZE))
        for row in range(8)
        for col in range(8)
    ]


def image_to_tensor(image: Image.Image) -> torch.Tensor:
    """Convert a PIL image to ChGhost's normalized float32 RGB NCHW tile."""
    rgb = image.convert("RGB")
    if rgb.size != (TILE_SIZE, TILE_SIZE):
        rgb = rgb.resize((TILE_SIZE, TILE_SIZE), Image.Resampling.BILINEAR)
    array = np.asarray(rgb, dtype=np.uint8).copy()
    tensor = torch.from_numpy(array).permute(2, 0, 1).to(dtype=torch.float32)
    return (tensor - 127.5) / 127.5
