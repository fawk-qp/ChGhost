from pathlib import Path
import sys

import numpy as np
import pytest
import torch
from PIL import Image, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from chess import CLASSES, CLASS_FOLDERS  # noqa: E402
from dataset import (  # noqa: E402
    DEFAULT_UNSEEN_THEMES,
    MixedDataset,
    RealTileDataset,
    SyntheticTileDataset,
    ThemeRepository,
    build_datasets,
)


def make_theme(root: Path, name: str, color: tuple[int, int, int]) -> None:
    target = root / name
    target.mkdir(parents=True)
    for index, code in enumerate(CLASSES[1:]):
        image = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
        draw = ImageDraw.Draw(image)
        draw.ellipse((15 + index, 12, 110, 118), fill=color + (255,))
        filename = ("w" if code.isupper() else "b") + code + ".png"
        image.save(target / filename)


def test_repository_excludes_unseen_themes_from_train(tmp_path):
    for i, name in enumerate(["cburnett", "merida", *DEFAULT_UNSEEN_THEMES]):
        make_theme(tmp_path / "themes", name, (40 + i * 10, 80, 120))
    repo = ThemeRepository(tmp_path)
    assert len(repo.all) == 2 + len(DEFAULT_UNSEEN_THEMES)
    assert set(repo.train) == {"cburnett", "merida"}
    assert set(repo.unseen) == set(DEFAULT_UNSEEN_THEMES)
    assert set(repo.train).isdisjoint(repo.unseen)
    # Case-insensitive Windows must not collapse white and black pieces.
    assert repo.train["cburnett"]["P"].tobytes() != repo.train["cburnett"]["p"].tobytes()


def test_custom_unseen_basename_is_excluded_case_insensitively(tmp_path):
    make_theme(tmp_path / "themes", "cburnett", (40, 80, 120))
    make_theme(tmp_path / "custom_sprites", "PiXeL", (200, 30, 40))
    repo = ThemeRepository(tmp_path)
    assert set(repo.train) == {"cburnett"}
    assert set(repo.unseen) == {"custom/PiXeL"}


def test_build_datasets_rejects_missing_requested_unseen_theme(tmp_path):
    make_theme(tmp_path / "themes", "cburnett", (40, 80, 120))
    make_theme(tmp_path / "themes", "pixel", (200, 30, 40))
    with pytest.raises(RuntimeError, match="monarchy"):
        build_datasets(tmp_path, train_samples=13, val_samples=13, unseen_themes=("pixel", "monarchy"))


def test_synthetic_batch_is_normalized_deterministic_for_validation(tmp_path):
    make_theme(tmp_path / "themes", "pixel", (220, 30, 40))
    repo = ThemeRepository(tmp_path)
    dataset = SyntheticTileDataset(repo.unseen, samples=26, seed=123, training=False)
    x0, y0 = dataset[0]
    x0_again, _ = dataset[0]
    x1, y1 = dataset[1]
    assert x0.shape == (3, 64, 64) and x0.dtype == torch.float32
    assert torch.equal(x0, x0_again)
    assert float(x0.min()) >= -1.0 and float(x0.max()) <= 1.0
    assert [y0, y1] == [0, 1]
    assert not torch.equal(x0, x1)


def test_forced_empty_effects_and_neighbor_bleed_keep_empty_label(tmp_path):
    make_theme(tmp_path / "themes", "cburnett", (230, 230, 230))
    repo = ThemeRepository(tmp_path)
    dataset = SyntheticTileDataset(repo.train, samples=4, seed=9, training=True)
    for index in range(4):
        tensor, label = dataset.render(0, index, force_effects=True, force_neighbors=True)
        assert label == 0
        assert tensor.shape == (3, 64, 64)
        assert torch.isfinite(tensor).all()


def test_real_tile_loading_and_mixed_fraction(tmp_path):
    for class_index, folder in enumerate(CLASS_FOLDERS):
        target = tmp_path / folder
        target.mkdir(parents=True)
        for item in range(4):
            Image.new("RGB", (64, 64), (class_index * 15, item * 20, 90)).save(
                target / f"board{item}_r0c0.png"
            )
    real = RealTileDataset.from_root(tmp_path)
    assert len(real) == 52
    make_theme(tmp_path / "themes", "cburnett", (180, 40, 60))
    repo = ThemeRepository(tmp_path)
    synthetic = SyntheticTileDataset(repo.train, samples=1000, seed=7, training=True)
    mixed = MixedDataset(synthetic, real, real_fraction=0.25, seed=5)
    sources = [mixed.source_for_index(i) for i in range(1000)]
    assert 200 <= sources.count("real") <= 300
    x, y = mixed[0]
    assert x.shape == (3, 64, 64) and 0 <= y < 13
