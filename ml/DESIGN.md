# Universal Chess ONNX Pipeline — Design

## Intent

Build an autonomous Windows 11 training pipeline for ChGhost that learns one 64×64 chess-square classifier across many piece themes and real capture conditions. The resulting single ONNX file must load in `Core/Vision/OnnxBoardRecognizer.cs` without C# changes.

## Goals

- Download and rasterize at least 30 open Lichess SVG piece themes; accept custom RGBA sprites.
- Generate randomized synthetic tiles on the fly and optionally mix in labeled real tiles.
- Reproduce ChGhost preprocessing exactly: whole board → 512×512 bilinear → 64 non-overlapping 64×64 tiles; RGB NCHW; `(pixel - 127.5) / 127.5`.
- Train with honest seen-theme, leave-themes-out, and real-tile validation.
- Export and verify one opset-17 ONNX model with dynamic batch and raw 13-class logits.
- Provide a fast dry-run covering data generation, model forward, export, metadata, parity, and latency.

## Non-goals and anti-goals

- No modifications to C#, `.csproj`, `Release_Build/`, or the legacy `ml_pipeline/`.
- No pretrained backbone, Softmax output, external ONNX data file, or system Cairo/GTK dependency.
- No claim of production accuracy without running full training and real-board evaluation.
- Unseen validation themes must never be selected by the training generator.

## Constraints

- All new files stay under `ml/`; the only other edit is `.gitignore` (requested outputs plus test caches and private real-board inputs).
- Windows 11, CUDA when available, CPU fallback everywhere.
- Class order is exactly `1 P N B R Q K p n b r q k` (indices 0–12).
- Input `input`: float32 `[batch,3,64,64]`; output `logits`: float32 `[batch,13]`; dynamic batch; opset 17; one `.onnx` file.
- Label smoothing is exactly 0.02. Export parity tolerance is `< 1e-4`; latency uses median of 50 timed runs after warmup.

## Approaches

1. **Chosen: new modular on-the-fly pipeline.** A 3×3 synthetic neighborhood supplies natural neighbor bleed before the center crop. Theme-split synthetic datasets and real-tile datasets feed a compact Residual+SE network. This gives unlimited augmentation variety and explicit domain separation.
2. Rejected: offline `.npy` generation. Easier to inspect, but fixes the augmentation distribution and consumes substantial disk space.
3. Rejected: extending `ml_pipeline/`. It contains useful augmentation ideas but couples generation, training, and export and does not enforce the new unseen-theme contract.

## Components

- `chess.py`: canonical classes, strict FEN placement parsing/serialization, board slicing, image-to-tensor normalization.
- `fetch_themes.py`: concurrent Lichess downloads, `resvg-py` rendering to 128×128 RGBA, alpha self-check, custom sprite discovery.
- `extract_real_boards.py`: manifest validation, optional bbox and flipped orientation, real tile output, labeled 8×8 previews.
- `dataset.py`: theme repository, synthetic neighborhood renderer, domain/UI/capture randomization, train/seen/unseen datasets, real-tile mixing.
- `model.py`: `UniversalChessPieceNet`, approximately 0.8–1.5M parameters, standard ONNX-friendly layers only.
- `train.py`: AdamW, cosine LR, CUDA AMP, epoch metrics/confusion matrices, best checkpoint, resume and fine-tune modes.
- `export_and_verify.py`: reusable strict exporter/verifier plus CLI and optional real-board smoke test.
- `selftest.py`: dependency-light dry-run and unit/integration checks; `tests/` contains focused regression tests.
- `README.md`, `requirements.txt`: reproducible Windows setup and commands.

## Builder decisions

- Use Python 3.11 for broad PyTorch/resvg/onnxruntime Windows wheel support.
- Default validation themes are fixed by name and filtered against available themes; training fails if unseen themes leak into its repository.
- Synthetic validation is deterministic by seed; real tiles are never augmented for validation.
- Training uses real tiles only for the configured fraction of training samples; unseen-theme accuracy selects the best checkpoint, with real accuracy reported separately.
- Full training is not run during the dry-run; an untrained model is sufficient to verify mechanics, not recognition quality.
