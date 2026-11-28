"""Fast autonomous dry-run: data batch → forward pass → strict ONNX verification."""

from __future__ import annotations

import argparse
import json
from pathlib import Path

import torch
from PIL import Image, ImageDraw
from torch.utils.data import DataLoader

from chess import CLASSES, sprite_filename
from dataset import SyntheticTileDataset, ThemeRepository
from export_and_verify import export_and_verify
from model import UniversalChessPieceNet

ML_ROOT = Path(__file__).resolve().parent


def _create_fixture_theme(root: Path) -> None:
    target = root / "themes" / "cburnett"
    target.mkdir(parents=True, exist_ok=True)
    for index, code in enumerate(CLASSES[1:]):
        image = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
        draw = ImageDraw.Draw(image)
        color = (235, 220, 195, 255) if code.isupper() else (45, 50, 60, 255)
        inset = 8 + index * 2
        draw.ellipse((inset, 12, 116 - inset // 2, 112), fill=color, outline=(200, 60, 50, 255), width=3)
        draw.rectangle((25, 100, 103, 116), fill=color)
        image.save(target / sprite_filename(code))


def run_selftest(output_dir: Path, latency_runs: int = 50) -> dict[str, object]:
    output_dir = Path(output_dir)
    output_dir.mkdir(parents=True, exist_ok=True)
    data_dir = output_dir / "data"
    _create_fixture_theme(data_dir)
    repository = ThemeRepository(data_dir)
    dataset = SyntheticTileDataset(repository.train, samples=4, seed=123, training=True)
    loader = DataLoader(dataset, batch_size=4, shuffle=False, num_workers=0)
    images, labels = next(iter(loader))
    assert images.shape == (4, 3, 64, 64) and images.dtype == torch.float32
    assert float(images.min()) >= -1.0 and float(images.max()) <= 1.0

    sheet = Image.new("RGB", (4 * 64, 78), (25, 25, 25))
    draw = ImageDraw.Draw(sheet)
    for index in range(4):
        pixels = ((images[index].permute(1, 2, 0) + 1) * 127.5).clamp(0, 255).byte().numpy()
        sheet.paste(Image.fromarray(pixels, "RGB"), (index * 64, 0))
        draw.text((index * 64 + 4, 65), f"class={labels[index].item()}", fill="white")
    sheet.save(output_dir / "sample_batch.png")

    model = UniversalChessPieceNet().eval()
    with torch.no_grad():
        logits = model(images)
    assert logits.shape == (4, 13) and torch.isfinite(logits).all()
    report = export_and_verify(model, output_dir / "pieces_64x64_universal.onnx", latency_runs=latency_runs)
    result: dict[str, object] = {
        "status": "ok",
        "device": "cuda" if torch.cuda.is_available() else "cpu",
        "batch_shape": list(images.shape),
        "logits_shape": list(logits.shape),
        "export": report,
    }
    (output_dir / "selftest_report.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    return result


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out-dir", type=Path, default=ML_ROOT / "runs" / "selftest")
    parser.add_argument("--latency-runs", type=int, default=50)
    args = parser.parse_args()
    report = run_selftest(args.out_dir, args.latency_runs)
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
