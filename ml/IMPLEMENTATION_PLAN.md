# Universal Chess ONNX Pipeline Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Deliver a tested Windows/CUDA/CPU pipeline that trains and exports a universal 64×64, 13-class chess-piece ONNX model for ChGhost.

**Architecture:** Small single-responsibility Python modules share canonical chess/preprocessing helpers. Synthetic samples are rendered from randomized 3×3 neighborhoods, while real and unseen-theme datasets remain isolated. A reusable exporter enforces the runtime contract and also powers the dry-run.

**Tech Stack:** Python 3.11, PyTorch, Pillow, NumPy, resvg-py, ONNX, ONNX Runtime, pytest.

**Spec:** `ml/DESIGN.md` and the user requirements in the approved design conversation.

## Global Constraints

- Modify only `ml/` and add `ml/.venv/`, `ml/data/`, `ml/runs/`, `ml/__pycache__/` to `.gitignore`.
- Input `input` is float32 `[dynamic,3,64,64]`; output `logits` is float32 `[dynamic,13]`, raw logits, opset 17, one ONNX file.
- Classes are exactly `1 P N B R Q K p n b r q k`; preprocessing is RGB NCHW and `(pixel - 127.5) / 127.5`.
- Real boards are optionally cropped, resized as a whole to 512×512 with bilinear interpolation, then cut into 64 tiles.
- No Cairo/GTK dependency; every downloaded sprite must pass a nonempty-alpha check.
- Leave-themes-out validation themes never enter training. Label smoothing is 0.02.
- Verify parity on batches 1, 4, 64 with max absolute difference `<1e-4`; report median CPU latency over 50 runs.

## Review Focus

- **Flipped boards:** screen row/column must map to rotated FEN coordinates; Task 2 tests a known asymmetric position and preview labels.
- **Theme leakage:** custom and downloaded themes with unseen names must be excluded everywhere in train; Task 3 tests disjoint theme names and deterministic validation.
- **Empty squares with UI/neighbor artifacts:** empty labels must survive highlights, arrows, dots, coordinates, and neighbor bleed; Task 3 tests class-0 generation with forced effects.
- **ONNX batch metadata:** dynamic dimensions must be symbolic, not fixed or merely runtime-flexible; Task 5 tests exact names, types, ranks, dimensions, opset, and absence of external data.
- **Resume versus fine-tune:** resume restores optimizer/scheduler/scaler/epoch; fine-tune loads weights only and preserves real tiles for training; Task 4 tests checkpoint mode behavior.

---

### Task 1: Project setup and canonical chess contract

**Files:**
- Create: `ml/requirements.txt`, `ml/chess.py`, `ml/tests/test_chess.py`, `.gitignore` entries.

**Interfaces:**
- Produces: `CLASSES`, `CLASS_TO_INDEX`, `parse_fen_board(str) -> list[list[str]]`, `grid_to_fen(...) -> str`, `slice_board(image, bbox=None) -> list[Image]`, `image_to_tensor(Image) -> torch.Tensor`.

- [ ] Write tests for all 13 indices, full/placement-only FEN, malformed ranks, exact 64 tile order, RGB channel order, and normalization extrema.
- [ ] Run `py -3.11 -m pytest ml/tests/test_chess.py -v`; confirm initial import failure.
- [ ] Implement the helpers and requested dependency/ignore files without touching legacy code.
- [ ] Re-run the tests and `py_compile`; require pass.

### Task 2: Theme acquisition and real-board extraction

**Files:**
- Create: `ml/fetch_themes.py`, `ml/extract_real_boards.py`, `ml/real_boards/manifest.example.json`, `ml/tests/test_real_boards.py`.

**Interfaces:**
- Consumes: Task 1 chess and slicing helpers.
- Produces: `render_svg(svg_bytes, size=128) -> Image`, complete theme directories, `extract_entry(...)`, and `load_real_tiles(root)`.

- [ ] Write tests using a tiny inline SVG and synthetic labeled board: RGBA 128×128 output, nonempty alpha, manifest bbox, flipped mapping, 64 files, and preview creation.
- [ ] Run focused tests and confirm failure before implementation.
- [ ] Implement concurrent downloads for 30+ named Lichess themes, resvg rendering, alpha validation, custom theme discovery, and labeled previews.
- [ ] Run tests and a one-theme network smoke test if network access is available; never require downloads in unit tests.

### Task 3: Domain-randomized datasets

**Files:**
- Create: `ml/dataset.py`, `ml/tests/test_dataset.py`.

**Interfaces:**
- Consumes: canonical tensors and complete theme directories.
- Produces: `ThemeRepository`, `SyntheticTileDataset`, `RealTileDataset`, `MixedDataset`, `build_datasets(args)`.

- [ ] Write tests for tensor shape/range/label balance, deterministic validation, unseen/train disjointness, real mixing bounds, horizontal flips, forced UI effects, and class-0 neighbor bleed.
- [ ] Run tests and confirm failure before implementation.
- [ ] Implement 3×3 neighborhood rendering, board palettes/textures, all requested UI effects, geometry/shadow/color augmentation, neighbor bleed, resize/compression/blur/sharpen, and deterministic splits.
- [ ] Run focused tests and save a small visual sample sheet for inspection.

### Task 4: Model and training loop

**Files:**
- Create: `ml/model.py`, `ml/train.py`, `ml/tests/test_model.py`, `ml/tests/test_train.py`.

**Interfaces:**
- Consumes: dataset builders.
- Produces: `UniversalChessPieceNet(num_classes=13)`, `evaluate(...)`, checkpoint save/load, and CLI `--resume` / `--finetune`.

- [ ] Test output shape, raw finite logits, parameter range 0.8–1.5M, one training step, metric keys, confidence stats, confusion matrices, and checkpoint modes.
- [ ] Run tests and confirm failure before implementation.
- [ ] Implement the Residual/SE CNN and AdamW/CosineAnnealingLR/CUDA-AMP loop with label smoothing 0.02, epoch JSONL logs, best `runs/best.pt`, and worst-class analytics.
- [ ] Run tests plus a tiny CPU train/validation cycle; require decreasing finite loss mechanics and restored checkpoints.

### Task 5: Strict export, smoke test, and documentation

**Files:**
- Create: `ml/export_and_verify.py`, `ml/selftest.py`, `ml/tests/test_export.py`, `ml/README.md`.

**Interfaces:**
- Consumes: model, checkpoint, chess helpers, real manifest.
- Produces: `export_and_verify(model, output, latency_runs=50)`, optional board FEN/confidence smoke test, and one-command dry-run.

- [ ] Write tests for exact ONNX contract, opset/single-file checks, batches 1/4/64 parity, synthetic smoke FEN/confidences, and explicit latency reporting.
- [ ] Run tests and confirm failure before implementation.
- [ ] Implement export/checker/metadata/parity/median-latency verification, real manifest inference, self-test orchestration, and Windows README commands.
- [ ] Run all tests, compile every Python file, and execute `ml/selftest.py` with 50-run latency reporting.

### Task 6: Final verification and delivery

**Files:**
- Verify only files under `ml/` and `.gitignore` changed.

- [ ] Inspect generated sample images and dry-run output; record parameter count, ONNX size, maximum parity difference, and batch 1/4/64 latency.
- [ ] Run `git diff --check`, `git status --short`, full tests, and self-test immediately before delivery.
- [ ] Commit the requested files with `feat(ml): add universal 64x64 ONNX training pipeline with multi-theme domain randomization` and push `main` to `origin/main`.
- [ ] Report created structure, dry-run measurements, exactly three full-training commands, and the available skill list.
