from pathlib import Path
import sys

import pytest
import torch
from PIL import Image, ImageDraw
from torch.utils.data import DataLoader, TensorDataset

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from model import UniversalChessPieceNet  # noqa: E402
from train import _loader, evaluate, load_checkpoint, main as train_main, save_checkpoint, train_one_epoch  # noqa: E402


def test_evaluate_returns_accuracy_confidence_and_confusion():
    torch.manual_seed(4)
    model = torch.nn.Sequential(torch.nn.Flatten(), torch.nn.Linear(3 * 64 * 64, 13)).eval()
    images = torch.rand(4, 3, 64, 64) * 2 - 1
    labels = torch.tensor([0, 1, 2, 12])
    result = evaluate(model, DataLoader(TensorDataset(images, labels), batch_size=2), torch.device("cpu"))
    assert 0.0 <= result["acc"] <= 1.0
    assert 0.0 <= result["min_confidence"] <= result["mean_confidence"] <= 1.0
    assert result["confusion"].shape == (13, 13)
    assert int(result["confusion"].sum()) == 4


def test_resume_and_finetune_checkpoint_modes(tmp_path):
    model = UniversalChessPieceNet()
    optimizer = torch.optim.AdamW(model.parameters(), lr=1e-3)
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=3)
    scaler = torch.amp.GradScaler("cuda", enabled=False)
    loss = torch.nn.CrossEntropyLoss()(model(torch.rand(2, 3, 64, 64)), torch.tensor([0, 1]))
    loss.backward()
    optimizer.step()
    scheduler.step()
    saved_weight = model.classifier.weight.detach().clone()
    path = tmp_path / "checkpoint.pt"
    save_checkpoint(path, model, optimizer, scheduler, scaler, epoch=2, best_metric=0.75, config={"epochs": 3})

    resumed = load_checkpoint(path, model, optimizer, scheduler, scaler, mode="resume", device=torch.device("cpu"))
    assert resumed["epoch"] == 2 and resumed["best_metric"] == 0.75
    assert len(optimizer.state_dict()["state"]) > 0
    assert torch.equal(model.classifier.weight, saved_weight)

    for group in optimizer.param_groups:
        group["lr"] = 0.0
    fresh_optimizer = torch.optim.AdamW(model.parameters(), lr=2e-4)
    fresh_scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(fresh_optimizer, T_max=1)
    fresh_scaler = torch.amp.GradScaler("cuda", enabled=False)
    tuned = load_checkpoint(path, model, fresh_optimizer, fresh_scheduler, fresh_scaler, mode="finetune", device=torch.device("cpu"))
    assert tuned["epoch"] == 0
    assert tuned["best_metric"] == 0.75
    assert fresh_optimizer.state_dict()["state"] == {}
    assert fresh_optimizer.param_groups[0]["lr"] == 2e-4


def test_train_one_epoch_runs_with_cpu_fallback():
    model = torch.nn.Sequential(torch.nn.Flatten(), torch.nn.Linear(3 * 64 * 64, 13))
    optimizer = torch.optim.AdamW(model.parameters(), lr=1e-3)
    scaler = torch.amp.GradScaler("cuda", enabled=False)
    images = torch.rand(4, 3, 64, 64) * 2 - 1
    labels = torch.tensor([0, 1, 2, 3])
    loader = DataLoader(TensorDataset(images, labels), batch_size=2)
    loss = train_one_epoch(model, loader, optimizer, scaler, torch.device("cpu"))
    assert loss > 0 and torch.isfinite(torch.tensor(loss))


def test_last_checkpoint_preserves_best_unseen_metric(tmp_path, monkeypatch):
    from chess import CLASSES, sprite_filename

    for theme in ("cburnett", "pixel"):
        directory = tmp_path / "data" / "themes" / theme
        directory.mkdir(parents=True)
        for index, code in enumerate(CLASSES[1:]):
            image = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
            ImageDraw.Draw(image).ellipse((8 + index, 8, 110, 116), fill=(220, 40, 80, 255))
            image.save(directory / sprite_filename(code))
    run_dir = tmp_path / "runs"
    monkeypatch.setattr(sys, "argv", [
        "train.py", "--data-dir", str(tmp_path / "data"), "--run-dir", str(run_dir),
        "--epochs", "1", "--train-samples", "13", "--val-samples", "13",
        "--batch-size", "13", "--workers", "0", "--unseen-themes", "pixel",
    ])
    train_main()
    best = torch.load(run_dir / "best.pt", map_location="cpu", weights_only=False)
    last = torch.load(run_dir / "last.pt", map_location="cpu", weights_only=False)
    assert last["best_metric"] == best["best_metric"]


def test_loader_recreates_workers_so_epoch_seed_reaches_them():
    dataset = TensorDataset(torch.zeros(1, 3, 64, 64), torch.zeros(1, dtype=torch.long))
    loader = _loader(dataset, batch_size=1, workers=1, shuffle=False, cuda=False)
    assert loader.persistent_workers is False


def test_resume_can_extend_cosine_schedule_budget(tmp_path):
    model = UniversalChessPieceNet()
    optimizer = torch.optim.AdamW(model.parameters())
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=30)
    for _ in range(30):
        optimizer.step()
        scheduler.step()
    scaler = torch.amp.GradScaler("cuda", enabled=False)
    path = tmp_path / "last.pt"
    save_checkpoint(path, model, optimizer, scheduler, scaler, 30, 0.8, {"unseen_themes": ["pixel"]})
    load_checkpoint(
        path, model, optimizer, scheduler, scaler, "resume", torch.device("cpu"),
        total_epochs=40, unseen_themes=("pixel",),
    )
    assert scheduler.T_max == 40
    scheduler.step()
    assert optimizer.param_groups[0]["lr"] <= 1e-3


def test_checkpoint_rejects_changed_unseen_holdout(tmp_path):
    model = UniversalChessPieceNet()
    optimizer = torch.optim.AdamW(model.parameters())
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=3)
    scaler = torch.amp.GradScaler("cuda", enabled=False)
    path = tmp_path / "best.pt"
    save_checkpoint(path, model, optimizer, scheduler, scaler, 2, 0.8, {"unseen_themes": ["pixel"]})
    with pytest.raises(ValueError, match="unseen"):
        load_checkpoint(
            path, model, optimizer, scheduler, scaler, "finetune", torch.device("cpu"),
            unseen_themes=("letter",),
        )


def test_checkpoint_rejects_changed_class_order(tmp_path):
    model = UniversalChessPieceNet()
    optimizer = torch.optim.AdamW(model.parameters())
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=3)
    scaler = torch.amp.GradScaler("cuda", enabled=False)
    path = tmp_path / "best.pt"
    save_checkpoint(path, model, optimizer, scheduler, scaler, 2, 0.8, {})
    checkpoint = torch.load(path, map_location="cpu", weights_only=False)
    checkpoint["classes"] = tuple(reversed(checkpoint["classes"]))
    torch.save(checkpoint, path)
    with pytest.raises(ValueError, match="classes"):
        load_checkpoint(path, model, optimizer, scheduler, scaler, "finetune", torch.device("cpu"))
