"""Train UniversalChessPieceNet with CUDA AMP and honest domain validation."""

from __future__ import annotations

import argparse
import json
import os
import time
from pathlib import Path
from typing import Any

import numpy as np
import torch
import torch.nn as nn
from torch.utils.data import DataLoader, Dataset

from chess import CLASSES
from dataset import DEFAULT_UNSEEN_THEMES, build_datasets
from model import UniversalChessPieceNet

ML_ROOT = Path(__file__).resolve().parent


@torch.no_grad()
def evaluate(model: nn.Module, loader: DataLoader, device: torch.device) -> dict[str, Any]:
    model.eval()
    confusion = np.zeros((13, 13), dtype=np.int64)
    confidence_sum = 0.0
    min_confidence = 1.0
    count = 0
    for images, labels in loader:
        images = images.to(device, non_blocking=True)
        logits = model(images)
        probabilities = torch.softmax(logits.float(), dim=1)
        confidence, predictions = probabilities.max(dim=1)
        targets = labels.numpy()
        predicted = predictions.cpu().numpy()
        for target, prediction in zip(targets, predicted):
            confusion[target, prediction] += 1
        confidence_sum += float(confidence.sum().item())
        min_confidence = min(min_confidence, float(confidence.min().item()))
        count += len(labels)
    return {
        "acc": float(np.trace(confusion) / count) if count else 0.0,
        "mean_confidence": confidence_sum / count if count else 0.0,
        "min_confidence": min_confidence if count else 0.0,
        "confusion": confusion,
    }


def train_one_epoch(
    model: nn.Module,
    loader: DataLoader,
    optimizer: torch.optim.Optimizer,
    scaler: torch.amp.GradScaler,
    device: torch.device,
) -> float:
    model.train()
    criterion = nn.CrossEntropyLoss(label_smoothing=0.02)
    loss_sum = 0.0
    count = 0
    for images, labels in loader:
        images = images.to(device, non_blocking=True)
        labels = labels.to(device, non_blocking=True)
        optimizer.zero_grad(set_to_none=True)
        with torch.amp.autocast(device_type=device.type, enabled=device.type == "cuda"):
            logits = model(images)
            loss = criterion(logits, labels)
        scaler.scale(loss).backward()
        scaler.step(optimizer)
        scaler.update()
        loss_sum += float(loss.item()) * len(labels)
        count += len(labels)
    return loss_sum / max(1, count)


def save_checkpoint(
    path: Path,
    model: nn.Module,
    optimizer: torch.optim.Optimizer,
    scheduler: torch.optim.lr_scheduler.LRScheduler,
    scaler: torch.amp.GradScaler,
    epoch: int,
    best_metric: float,
    config: dict[str, Any],
) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    payload = {
        "model": model.state_dict(),
        "optimizer": optimizer.state_dict(),
        "scheduler": scheduler.state_dict(),
        "scaler": scaler.state_dict(),
        "epoch": int(epoch),
        "best_metric": float(best_metric),
        "config": config,
        "classes": CLASSES,
    }
    temporary = path.with_suffix(path.suffix + ".tmp")
    torch.save(payload, temporary)
    temporary.replace(path)


def load_checkpoint(
    path: Path,
    model: nn.Module,
    optimizer: torch.optim.Optimizer,
    scheduler: torch.optim.lr_scheduler.LRScheduler,
    scaler: torch.amp.GradScaler,
    mode: str,
    device: torch.device,
    *,
    total_epochs: int | None = None,
    unseen_themes: tuple[str, ...] | None = None,
) -> dict[str, Any]:
    if mode not in {"resume", "finetune"}:
        raise ValueError("mode must be resume or finetune")
    checkpoint = torch.load(path, map_location=device, weights_only=False)
    if tuple(checkpoint.get("classes", ())) != CLASSES:
        raise ValueError("Checkpoint classes do not match ChGhost's canonical 13-class order")
    if unseen_themes is not None:
        recorded = checkpoint.get("config", {}).get("unseen_themes")
        if not isinstance(recorded, (list, tuple)) or tuple(recorded) != tuple(unseen_themes):
            raise ValueError(f"Checkpoint unseen holdout {recorded!r} does not match requested {unseen_themes!r}")
    model.load_state_dict(checkpoint["model"])
    if mode == "resume":
        optimizer.load_state_dict(checkpoint["optimizer"])
        scheduler.load_state_dict(checkpoint["scheduler"])
        scaler.load_state_dict(checkpoint.get("scaler", {}))
        if total_epochs is not None:
            if not isinstance(scheduler, torch.optim.lr_scheduler.CosineAnnealingLR):
                raise TypeError("total_epochs override requires CosineAnnealingLR")
            if int(checkpoint["epoch"]) > total_epochs:
                raise ValueError("Checkpoint epoch exceeds the requested total_epochs")
            scheduler.T_max = total_epochs
        return {"epoch": int(checkpoint["epoch"]), "best_metric": float(checkpoint["best_metric"])}
    return {"epoch": 0, "best_metric": float(checkpoint["best_metric"])}


def _loader(dataset: Dataset, batch_size: int, workers: int, shuffle: bool, cuda: bool) -> DataLoader:
    options: dict[str, Any] = {
        "dataset": dataset,
        "batch_size": batch_size,
        "shuffle": shuffle,
        "num_workers": workers,
        "pin_memory": cuda,
        # Fresh workers inherit set_epoch(); persistent copies would freeze augmentation.
        "persistent_workers": False,
    }
    if workers > 0:
        options["prefetch_factor"] = 2
    return DataLoader(**options)


def _flat_metrics(prefix: str, metrics: dict[str, Any]) -> dict[str, float]:
    return {
        f"{prefix}_acc": metrics["acc"],
        f"{prefix}_mean_confidence": metrics["mean_confidence"],
        f"{prefix}_min_confidence": metrics["min_confidence"],
    }


def _save_confusion(run_dir: Path, epoch: int, metrics: dict[str, Any]) -> None:
    confusion = metrics["confusion"]
    np.savetxt(run_dir / f"confusion_unseen_epoch_{epoch:03d}.csv", confusion, fmt="%d", delimiter=",")
    classes = []
    for index, name in enumerate(CLASSES):
        support = int(confusion[index].sum())
        accuracy = float(confusion[index, index] / support) if support else 0.0
        mistakes = []
        for predicted in np.argsort(confusion[index])[::-1]:
            if predicted != index and confusion[index, predicted] > 0:
                mistakes.append({"true": name, "predicted": CLASSES[int(predicted)], "count": int(confusion[index, predicted])})
        classes.append({"class": name, "support": support, "acc": accuracy, "mistakes": mistakes[:3]})
    classes.sort(key=lambda item: item["acc"])
    (run_dir / "worst_classes.json").write_text(json.dumps(classes[:5], indent=2), encoding="utf-8")


def _checkpoint_path(value: Path, run_dir: Path) -> Path:
    return value if value.is_absolute() or value.exists() else run_dir / value


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data-dir", type=Path, default=ML_ROOT / "data")
    parser.add_argument("--run-dir", type=Path, default=ML_ROOT / "runs")
    parser.add_argument("--epochs", type=int, default=30)
    parser.add_argument("--batch-size", type=int, default=256)
    parser.add_argument("--lr", type=float, default=1.5e-3)
    parser.add_argument("--weight-decay", type=float, default=2e-4)
    parser.add_argument("--train-samples", type=int, default=49_152)
    parser.add_argument("--val-samples", type=int, default=4_096)
    parser.add_argument("--real-fraction", type=float, default=0.25)
    parser.add_argument("--workers", type=int, default=min(8, os.cpu_count() or 1))
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--unseen-themes", nargs="*", default=list(DEFAULT_UNSEEN_THEMES))
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--resume", nargs="?", type=Path, const=Path("last.pt"), help="Restore full state (default: runs/last.pt)")
    modes.add_argument("--finetune", nargs="?", type=Path, const=Path("best.pt"), help="Load weights only (default: runs/best.pt)")
    args = parser.parse_args()
    if args.epochs <= 0 or args.batch_size <= 0:
        raise SystemExit("epochs and batch-size must be positive")

    torch.manual_seed(args.seed)
    np.random.seed(args.seed)
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    if device.type == "cuda":
        torch.set_float32_matmul_precision("high")
        print(f"Device: CUDA — {torch.cuda.get_device_name(0)}; AMP enabled")
    else:
        print("Device: CPU fallback; AMP disabled")
    args.run_dir.mkdir(parents=True, exist_ok=True)

    datasets = build_datasets(
        args.data_dir, args.train_samples, args.val_samples,
        args.real_fraction, args.seed, tuple(args.unseen_themes),
    )
    repository = datasets["repository"]
    print(f"Themes: {len(repository.train)} train / {len(repository.unseen)} unseen: {', '.join(repository.unseen)}")
    real_train_count = len(datasets["train"].real) if datasets["train"].real is not None else 0
    print(f"Real tiles: {real_train_count} train / {len(datasets['val_real']) if datasets['val_real'] is not None else 0} val")

    train_loader = _loader(datasets["train"], args.batch_size, args.workers, True, device.type == "cuda")
    seen_loader = _loader(datasets["val_seen"], args.batch_size * 2, args.workers, False, device.type == "cuda")
    unseen_loader = _loader(datasets["val_unseen"], args.batch_size * 2, args.workers, False, device.type == "cuda")
    real_loader = _loader(datasets["val_real"], args.batch_size * 2, args.workers, False, device.type == "cuda") if datasets["val_real"] is not None else None

    model = UniversalChessPieceNet().to(device)
    print(f"UniversalChessPieceNet parameters: {sum(p.numel() for p in model.parameters()):,}")
    optimizer = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=args.weight_decay)
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=args.epochs, eta_min=1e-5)
    scaler = torch.amp.GradScaler("cuda", enabled=device.type == "cuda")
    start_epoch, best_metric = 1, float("-inf")
    if args.resume is not None:
        state = load_checkpoint(
            _checkpoint_path(args.resume, args.run_dir), model, optimizer, scheduler, scaler,
            "resume", device, total_epochs=args.epochs, unseen_themes=tuple(args.unseen_themes),
        )
        start_epoch, best_metric = state["epoch"] + 1, state["best_metric"]
        print(f"Resumed epoch {state['epoch']}; next={start_epoch}; best={best_metric:.5f}")
    elif args.finetune is not None:
        state = load_checkpoint(
            _checkpoint_path(args.finetune, args.run_dir), model, optimizer, scheduler, scaler,
            "finetune", device, unseen_themes=tuple(args.unseen_themes),
        )
        best_metric = state["best_metric"]
        print("Fine-tune: loaded weights and baseline score; optimizer, scheduler, AMP and epoch are fresh")

    log_path = args.run_dir / "metrics.jsonl"
    for epoch in range(start_epoch, args.epochs + 1):
        started = time.perf_counter()
        datasets["train"].set_epoch(epoch)
        train_loss = train_one_epoch(model, train_loader, optimizer, scaler, device)
        scheduler.step()
        seen = evaluate(model, seen_loader, device)
        unseen = evaluate(model, unseen_loader, device)
        real = evaluate(model, real_loader, device) if real_loader is not None else None
        record = {
            "epoch": epoch,
            "train_loss": train_loss,
            "lr": optimizer.param_groups[0]["lr"],
            "seconds": time.perf_counter() - started,
            **_flat_metrics("val_seen", seen),
            **_flat_metrics("val_unseen_themes", unseen),
            "val_real_acc": real["acc"] if real is not None else None,
            "val_real_mean_confidence": real["mean_confidence"] if real is not None else None,
            "val_real_min_confidence": real["min_confidence"] if real is not None else None,
        }
        with log_path.open("a", encoding="utf-8") as log:
            log.write(json.dumps(record) + "\n")
        _save_confusion(args.run_dir, epoch, unseen)
        config = {key: str(value) if isinstance(value, Path) else value for key, value in vars(args).items()}
        if unseen["acc"] > best_metric:
            best_metric = unseen["acc"]
            save_checkpoint(args.run_dir / "best.pt", model, optimizer, scheduler, scaler, epoch, best_metric, config)
            np.savetxt(args.run_dir / "confusion_unseen_best.csv", unseen["confusion"], fmt="%d", delimiter=",")
        save_checkpoint(args.run_dir / "last.pt", model, optimizer, scheduler, scaler, epoch, best_metric, config)
        real_text = f" | val_real_acc={real['acc']:.4f}" if real is not None else ""
        print(
            f"epoch={epoch:03d} train_loss={train_loss:.5f} "
            f"val_seen_acc={seen['acc']:.4f} val_unseen_themes_acc={unseen['acc']:.4f}{real_text} "
            f"mean_conf={unseen['mean_confidence']:.4f} min_conf={unseen['min_confidence']:.4f} "
            f"time={record['seconds']:.1f}s",
            flush=True,
        )
    print(f"Done. Best unseen-theme accuracy: {best_metric:.5f}. Checkpoint: {args.run_dir / 'best.pt'}")


if __name__ == "__main__":
    main()
