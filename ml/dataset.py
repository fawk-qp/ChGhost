"""On-the-fly chess-square domain randomization and real-tile mixing."""

from __future__ import annotations

import hashlib
import io
import math
import os
import random
import re
from functools import lru_cache
from pathlib import Path

import numpy as np
import torch
from PIL import Image, ImageDraw, ImageEnhance, ImageFilter, ImageFont
from torch.utils.data import Dataset

from chess import CLASSES, CLASS_FOLDERS, image_to_tensor, sprite_filename

ML_ROOT = Path(__file__).resolve().parent
DEFAULT_UNSEEN_THEMES = ("pixel", "letter", "shapes", "spatial", "monarchy")
BOARD_THEMES = (
    ((238, 238, 210), (118, 150, 86)),
    ((240, 217, 181), (181, 136, 99)),
    ((222, 227, 230), (140, 162, 173)),
    ((234, 233, 210), (75, 115, 153)),
    ((235, 236, 208), (115, 149, 82)),
    ((255, 255, 221), (134, 166, 102)),
    ((240, 241, 240), (196, 216, 228)),
    ((217, 228, 232), (123, 157, 178)),
    ((232, 235, 239), (125, 135, 150)),
    ((245, 245, 245), (168, 168, 168)),
    ((227, 193, 111), (184, 139, 74)),
    ((240, 218, 181), (169, 122, 87)),
    ((230, 213, 184), (138, 95, 64)),
    ((180, 180, 180), (92, 92, 92)),
    ((120, 132, 148), (64, 73, 86)),
    ((224, 208, 232), (136, 104, 156)),
    ((72, 76, 84), (48, 51, 58)),       # Discord dark
    ((88, 101, 242), (45, 50, 145)),    # Discord blurple
    ((205, 205, 205), (192, 192, 192)), # low contrast
    ((255, 255, 255), (25, 25, 25)),    # high contrast
    ((38, 42, 48), (20, 22, 25)),
    ((235, 220, 190), (150, 105, 75)),
)
HIGHLIGHTS = (
    (246, 246, 105, 150), (205, 210, 106, 160), (186, 202, 43, 145),
    (155, 199, 0, 110), (96, 175, 255, 115), (255, 170, 50, 115),
)
IMAGE_SUFFIXES = {".png", ".jpg", ".jpeg", ".webp"}
BOARD_FILE = re.compile(r"^(.*)_r[0-7]c[0-7]$")


class ThemeRepository:
    """Load complete 12-sprite themes and rigidly isolate unseen themes."""

    def __init__(self, data_dir: Path, unseen_themes: tuple[str, ...] = DEFAULT_UNSEEN_THEMES):
        self.data_dir = Path(data_dir)
        self.unseen_themes = tuple(unseen_themes)
        self._unseen_keys = {name.casefold() for name in self.unseen_themes}
        self._all: dict[str, dict[str, Image.Image]] = {}
        self._load_root(self.data_dir / "themes", custom=False)
        self._load_root(self.data_dir / "custom_sprites", custom=True)
        if not self._all:
            raise RuntimeError(f"No complete themes in {self.data_dir}; run fetch_themes.py first")
        self.train = {
            name: pieces for name, pieces in self._all.items()
            if name.rsplit("/", 1)[-1].casefold() not in self._unseen_keys
        }
        self.unseen = {
            name: pieces for name, pieces in self._all.items()
            if name.rsplit("/", 1)[-1].casefold() in self._unseen_keys
        }
        if set(self.train) & set(self.unseen):
            raise AssertionError("Theme leakage detected")

    @property
    def all(self) -> dict[str, dict[str, Image.Image]]:
        return dict(self._all)

    def _load_root(self, root: Path, custom: bool) -> None:
        if not root.exists():
            return
        for directory in sorted(path for path in root.iterdir() if path.is_dir()):
            pieces: dict[str, Image.Image] = {}
            for code in CLASSES[1:]:
                path = directory / sprite_filename(code)
                if not path.exists():
                    break
                with Image.open(path) as source:
                    image = source.convert("RGBA")
                if image.size != (128, 128):
                    image = image.resize((128, 128), Image.Resampling.LANCZOS)
                if image.getchannel("A").getextrema()[1] == 0:
                    raise ValueError(f"Sprite has empty alpha: {path}")
                pieces[code] = image
            if len(pieces) == 12:
                name = f"custom/{directory.name}" if custom else directory.name
                self._all[name] = pieces


@lru_cache(maxsize=1)
def _fonts() -> tuple[ImageFont.ImageFont, ...]:
    fonts: list[ImageFont.ImageFont] = []
    font_dir = Path(os.environ.get("CHGHOST_FONT_DIR", Path(os.environ.get("WINDIR", ML_ROOT)) / "Fonts"))
    for name in ("segoeui.ttf", "segoeuib.ttf", "arial.ttf"):
        path = font_dir / name
        if path.is_file():
            for size in (12, 14, 16, 18):
                try:
                    fonts.append(ImageFont.truetype(path, size))
                except OSError:
                    pass
    return tuple(fonts) if fonts else (ImageFont.load_default(size=14),)


def _jitter(color: tuple[int, int, int], rng: random.Random, amount: int = 14) -> tuple[int, int, int]:
    return tuple(max(0, min(255, channel + rng.randint(-amount, amount))) for channel in color)


def _overlay_rect(board: Image.Image, box: tuple[int, int, int, int], color: tuple[int, int, int, int]) -> None:
    overlay = Image.new("RGBA", board.size, (0, 0, 0, 0))
    ImageDraw.Draw(overlay).rectangle(box, fill=color)
    board.alpha_composite(overlay)


def _check_glow(board: Image.Image, x: int, y: int, size: int) -> None:
    yy, xx = np.mgrid[0:size, 0:size]
    distance = np.sqrt((xx - size / 2) ** 2 + (yy - size / 2) ** 2) / (size * 0.56)
    alpha = np.clip((1.0 - distance) * 215, 0, 215).astype(np.uint8)
    pixels = np.zeros((size, size, 4), dtype=np.uint8)
    pixels[..., 0], pixels[..., 1], pixels[..., 2], pixels[..., 3] = 235, 25, 35, alpha
    board.alpha_composite(Image.fromarray(pixels, "RGBA"), (x, y))


def _piece_color_jitter(piece: Image.Image, rng: random.Random) -> Image.Image:
    alpha = piece.getchannel("A")
    rgb = piece.convert("RGB")
    rgb = ImageEnhance.Brightness(rgb).enhance(rng.uniform(0.82, 1.18))
    rgb = ImageEnhance.Contrast(rgb).enhance(rng.uniform(0.82, 1.18))
    rgb = ImageEnhance.Color(rgb).enhance(rng.uniform(0.72, 1.28))
    if rng.random() < 0.25:
        hsv = np.asarray(rgb.convert("HSV"), dtype=np.uint8).copy()
        hsv[..., 0] = (hsv[..., 0].astype(np.int16) + rng.randint(-10, 10)) % 256
        rgb = Image.fromarray(hsv, "HSV").convert("RGB")
    return Image.merge("RGBA", (*rgb.split(), alpha))


def _paste_with_shadow(board: Image.Image, piece: Image.Image, xy: tuple[int, int], rng: random.Random) -> None:
    if rng.random() < 0.55:
        shadow_alpha = piece.getchannel("A").point(lambda value: int(value * rng.uniform(0.20, 0.42)))
        shadow = Image.new("RGBA", piece.size, (0, 0, 0, 0))
        shadow.putalpha(shadow_alpha)
        shadow = shadow.filter(ImageFilter.GaussianBlur(rng.uniform(1.5, 3.5)))
        board.alpha_composite(shadow, (xy[0] + rng.randint(2, 5), xy[1] + rng.randint(3, 7)))
    board.alpha_composite(piece, xy)


class SyntheticTileDataset(Dataset):
    """Generate balanced classes; every item is a fresh randomized center square."""

    def __init__(self, themes: dict[str, dict[str, Image.Image]], samples: int, seed: int, training: bool):
        if not themes:
            raise ValueError("SyntheticTileDataset requires at least one complete theme")
        if samples <= 0:
            raise ValueError("samples must be positive")
        self.themes = tuple((name, themes[name]) for name in sorted(themes))
        self.theme_names = tuple(name for name, _ in self.themes)
        self.samples = int(samples)
        self.seed = int(seed)
        self.training = bool(training)
        self.epoch = 0

    def __len__(self) -> int:
        return self.samples

    def set_epoch(self, epoch: int) -> None:
        self.epoch = int(epoch)

    def __getitem__(self, index: int) -> tuple[torch.Tensor, int]:
        class_index = index % len(CLASSES)
        return self.render(class_index, index)

    def render(
        self,
        class_index: int,
        index: int,
        force_effects: bool = False,
        force_neighbors: bool = False,
    ) -> tuple[torch.Tensor, int]:
        if not 0 <= class_index < 13:
            raise ValueError("class_index must be in [0, 12]")
        seed = self.seed + self.epoch * 1_000_003 + index * 7_919 + class_index * 104_729
        rng = random.Random(seed)
        np_rng = np.random.default_rng(seed & 0xFFFFFFFF)
        cell = 96
        side = cell * 3
        center = cell

        if rng.random() < 0.15:
            light = tuple(rng.randint(35, 245) for _ in range(3))
            dark = tuple(rng.randint(25, 230) for _ in range(3))
        else:
            light, dark = rng.choice(BOARD_THEMES)
        light, dark = _jitter(light, rng, 12), _jitter(dark, rng, 12)
        parity = rng.randint(0, 1)
        board = Image.new("RGBA", (side, side), (0, 0, 0, 255))
        draw = ImageDraw.Draw(board)
        for gy in range(3):
            for gx in range(3):
                color = light if (gx + gy + parity) % 2 == 0 else dark
                draw.rectangle((gx * cell, gy * cell, (gx + 1) * cell - 1, (gy + 1) * cell - 1), fill=color + (255,))

        pixels = np.asarray(board, dtype=np.float32).copy()
        yy, xx = np.mgrid[0:side, 0:side]
        if rng.random() < 0.25:
            direction = rng.uniform(0, math.tau)
            gradient = (xx * math.cos(direction) + yy * math.sin(direction)) / side
            pixels[..., :3] += (gradient[..., None] - 0.5) * rng.uniform(12, 45)
        if rng.random() < 0.28:
            phase, frequency = rng.uniform(0, 20), rng.uniform(0.06, 0.22)
            grain = np.sin((xx + phase + np.sin(yy * 0.035) * 5) * frequency)
            pixels[..., :3] += grain[..., None] * rng.uniform(3, 13)
        if rng.random() < 0.40:
            pixels[..., :3] += np_rng.normal(0, rng.uniform(1.5, 7.0), (side, side, 1))
        board = Image.fromarray(np.clip(pixels, 0, 255).astype(np.uint8), "RGBA")

        if force_effects or rng.random() < 0.34:
            _overlay_rect(board, (center, center, center + cell - 1, center + cell - 1), rng.choice(HIGHLIGHTS))
        if rng.random() < 0.22:
            gx, gy = rng.choice(((0, 1), (2, 1), (1, 0), (1, 2)))
            _overlay_rect(board, (gx * cell, gy * cell, (gx + 1) * cell - 1, (gy + 1) * cell - 1), rng.choice(HIGHLIGHTS))
        is_king = class_index in (6, 12)
        if force_effects or rng.random() < (0.24 if is_king else 0.025):
            _check_glow(board, center, center, cell)

        _, theme = rng.choice(self.themes)
        neighbors = ((0, 1), (2, 1), (1, 0), (1, 2))
        if force_neighbors:
            chosen_neighbors = neighbors
        else:
            chosen_neighbors = tuple(pos for pos in neighbors if rng.random() < 0.38)
        for gx, gy in chosen_neighbors:
            code = rng.choice(CLASSES[1:])
            scale = rng.uniform(1.10, 1.22) if force_neighbors else rng.uniform(0.84, 1.20)
            piece = theme[code].resize((int(cell * scale), int(cell * scale * rng.uniform(0.90, 1.05))), Image.Resampling.BILINEAR)
            toward_x, toward_y = 1 - gx, 1 - gy
            bleed = rng.uniform(0.22, 0.32) if force_neighbors else rng.uniform(0.0, 0.24)
            px = int(gx * cell + (cell - piece.width) / 2 + toward_x * cell * bleed + rng.randint(-3, 3))
            py = int(gy * cell + (cell - piece.height) / 2 + toward_y * cell * bleed + rng.randint(-3, 3))
            _paste_with_shadow(board, piece, (px, py), rng)

        # Legal-move dots and capture rings also appear on otherwise empty squares.
        if class_index == 0 and (force_effects or rng.random() < 0.32):
            overlay = Image.new("RGBA", board.size, (0, 0, 0, 0))
            d = ImageDraw.Draw(overlay)
            radius = rng.randint(10, 17)
            mx, my = center + cell // 2, center + cell // 2
            d.ellipse((mx - radius, my - radius, mx + radius, my + radius), fill=rng.choice(((0, 0, 0, 65), (20, 85, 30, 105), (60, 60, 60, 80))))
            board.alpha_composite(overlay)
        if force_effects or (class_index > 0 and rng.random() < 0.22):
            overlay = Image.new("RGBA", board.size, (0, 0, 0, 0))
            d = ImageDraw.Draw(overlay)
            pad = rng.randint(3, 8)
            color = rng.choice(((0, 0, 0, 75), (20, 85, 30, 110), (240, 240, 240, 70)))
            d.ellipse((center + pad, center + pad, center + cell - pad, center + cell - pad), outline=color, width=rng.randint(4, 8))
            if class_index > 0 and rng.random() < 0.6:
                length = rng.randint(15, 25)
                for sx, sy in ((1, 1), (-1, 1), (1, -1), (-1, -1)):
                    cx = center if sx == 1 else center + cell - 1
                    cy = center if sy == 1 else center + cell - 1
                    d.line((cx, cy, cx + sx * length, cy), fill=color, width=5)
                    d.line((cx, cy, cx, cy + sy * length), fill=color, width=5)
            board.alpha_composite(overlay)

        if class_index > 0:
            code = CLASSES[class_index]
            scale = rng.uniform(0.72, 0.98)
            width = max(20, int(cell * scale))
            height = max(20, int(cell * scale * rng.uniform(0.88, 1.04)))
            piece = theme[code].resize((width, height), Image.Resampling.LANCZOS)
            if rng.random() < 0.5:
                piece = piece.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
            piece = piece.rotate(rng.uniform(-3.0, 3.0), resample=Image.Resampling.BICUBIC, expand=True)
            piece = _piece_color_jitter(piece, rng)
            px = center + (cell - piece.width) // 2 + rng.randint(-4, 4)
            py = center + (cell - piece.height) // 2 + rng.randint(-3, 4)
            _paste_with_shadow(board, piece, (px, py), rng)

        if force_effects or rng.random() < 0.32:
            d = ImageDraw.Draw(board)
            coordinate_color = dark if (parity % 2 == 0) else light
            font = rng.choice(_fonts())
            if rng.random() < 0.5:
                char, pos = rng.choice("12345678"), (center + rng.randint(3, 7), center + rng.randint(2, 6))
            else:
                char = rng.choice("abcdefgh")
                pos = (center + cell - rng.randint(16, 23), center + cell - rng.randint(19, 26))
            d.text(pos, char, fill=coordinate_color + (225,), font=font)

        if force_effects or rng.random() < 0.14:
            overlay = Image.new("RGBA", board.size, (0, 0, 0, 0))
            d = ImageDraw.Draw(overlay)
            p1 = (center + rng.randint(-25, cell + 25), center + rng.randint(-25, cell + 25))
            p2 = (center + rng.randint(-25, cell + 25), center + rng.randint(-25, cell + 25))
            color = rng.choice(((255, 170, 0, 120), (0, 180, 90, 110), (220, 60, 60, 110), (80, 130, 250, 105)))
            width = rng.randint(7, 14)
            d.line((p1, p2), fill=color, width=width)
            angle = math.atan2(p2[1] - p1[1], p2[0] - p1[0])
            head = width * 1.8
            left = (p2[0] - head * math.cos(angle - 0.55), p2[1] - head * math.sin(angle - 0.55))
            right = (p2[0] - head * math.cos(angle + 0.55), p2[1] - head * math.sin(angle + 0.55))
            d.polygon((p2, left, right), fill=color)
            board.alpha_composite(overlay)

        # Match runtime-like center extraction with ±4 output pixels of board drift.
        crop_span = cell * rng.uniform(0.94, 1.06)
        jitter = 6.0  # 6 px at 96 -> 4 px at 64
        cx = center + cell / 2 + rng.uniform(-jitter, jitter)
        cy = center + cell / 2 + rng.uniform(-jitter, jitter)
        crop_box = (cx - crop_span / 2, cy - crop_span / 2, cx + crop_span / 2, cy + crop_span / 2)
        crop = board.convert("RGB").crop(crop_box)
        if rng.random() < 0.80:
            intermediate = rng.randint(36, 160)
            crop = crop.resize((intermediate, intermediate), Image.Resampling.BILINEAR)
        crop = crop.resize((64, 64), Image.Resampling.BILINEAR)
        if rng.random() < 0.5:
            crop = crop.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
        crop = ImageEnhance.Brightness(crop).enhance(rng.uniform(0.86, 1.14))
        crop = ImageEnhance.Contrast(crop).enhance(rng.uniform(0.86, 1.16))
        crop = ImageEnhance.Color(crop).enhance(rng.uniform(0.82, 1.20))
        if rng.random() < 0.20:
            crop = crop.filter(ImageFilter.GaussianBlur(rng.uniform(0.20, 0.70)))
        if rng.random() < 0.12:
            crop = crop.filter(ImageFilter.UnsharpMask(radius=1.2, percent=rng.randint(60, 150), threshold=2))
        if rng.random() < 0.32:
            buffer = io.BytesIO()
            image_format = "WEBP" if rng.random() < 0.35 else "JPEG"
            crop.save(buffer, format=image_format, quality=rng.randint(55, 95))
            buffer.seek(0)
            with Image.open(buffer) as compressed:
                crop = compressed.convert("RGB")
        return image_to_tensor(crop), class_index


class RealTileDataset(Dataset):
    def __init__(self, records: list[tuple[Path, int]]):
        self.records = records

    def __len__(self) -> int:
        return len(self.records)

    def __getitem__(self, index: int) -> tuple[torch.Tensor, int]:
        path, label = self.records[index]
        with Image.open(path) as image:
            tensor = image_to_tensor(image)
        return tensor, label

    @classmethod
    def from_root(cls, root: Path, split: str = "all") -> "RealTileDataset":
        if split not in {"all", "train", "val"}:
            raise ValueError("split must be all, train, or val")
        records: list[tuple[Path, int]] = []
        for class_index, folder in enumerate(CLASS_FOLDERS):
            for path in sorted((root / folder).glob("*")) if (root / folder).exists() else []:
                if path.suffix.lower() not in IMAGE_SUFFIXES:
                    continue
                match = BOARD_FILE.match(path.stem)
                group = match.group(1) if match else path.stem
                bucket = hashlib.sha256(group.encode("utf-8")).digest()[0] % 5
                if split == "train" and bucket == 0:
                    continue
                if split == "val" and bucket != 0:
                    continue
                records.append((path, class_index))
        return cls(records)


class MixedDataset(Dataset):
    """Replace a deterministic fraction of synthetic indices with real samples."""

    def __init__(self, synthetic: Dataset, real: Dataset | None, real_fraction: float = 0.25, seed: int = 42):
        if not 0.0 <= real_fraction <= 1.0:
            raise ValueError("real_fraction must be in [0, 1]")
        self.synthetic = synthetic
        self.real = real if real is not None and len(real) else None
        self.real_fraction = real_fraction if self.real is not None else 0.0
        self.seed = seed
        self.epoch = 0

    def __len__(self) -> int:
        return len(self.synthetic)

    def set_epoch(self, epoch: int) -> None:
        self.epoch = epoch
        if hasattr(self.synthetic, "set_epoch"):
            self.synthetic.set_epoch(epoch)

    def _rng(self, index: int) -> random.Random:
        return random.Random(self.seed + self.epoch * 1_000_003 + index * 65_537)

    def source_for_index(self, index: int) -> str:
        return "real" if self.real is not None and self._rng(index).random() < self.real_fraction else "synthetic"

    def __getitem__(self, index: int) -> tuple[torch.Tensor, int]:
        if self.source_for_index(index) == "real":
            assert self.real is not None
            return self.real[self._rng(index).randrange(len(self.real))]
        return self.synthetic[index]


def build_datasets(
    data_dir: Path,
    train_samples: int = 49_152,
    val_samples: int = 4_096,
    real_fraction: float = 0.25,
    seed: int = 42,
    unseen_themes: tuple[str, ...] = DEFAULT_UNSEEN_THEMES,
) -> dict[str, object]:
    repository = ThemeRepository(data_dir, unseen_themes)
    available_unseen = {name.rsplit("/", 1)[-1].casefold() for name in repository.all}
    missing = [name for name in unseen_themes if name.casefold() not in available_unseen]
    if missing:
        raise RuntimeError(f"Requested unseen themes are missing: {', '.join(missing)}")
    if not repository.train:
        raise RuntimeError("No training themes remain after leave-themes-out split")
    if not repository.unseen:
        raise RuntimeError(f"No unseen themes found. Expected at least one of: {', '.join(unseen_themes)}")
    synthetic_train = SyntheticTileDataset(repository.train, train_samples, seed, training=True)
    real_train = RealTileDataset.from_root(data_dir / "real_tiles", split="train")
    real_val = RealTileDataset.from_root(data_dir / "real_tiles", split="val")
    if len(real_train) == 0 and len(real_val) > 0:
        # A single board cannot honestly provide both sides; use it for fine-tuning only.
        real_train = RealTileDataset.from_root(data_dir / "real_tiles", split="all")
        real_val = RealTileDataset([])
    return {
        "train": MixedDataset(synthetic_train, real_train, real_fraction, seed + 11),
        "val_seen": SyntheticTileDataset(repository.train, val_samples, seed + 1000, training=False),
        "val_unseen": SyntheticTileDataset(repository.unseen, val_samples, seed + 2000, training=False),
        "val_real": real_val if len(real_val) else None,
        "repository": repository,
    }
