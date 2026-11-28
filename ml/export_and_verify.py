"""Export one ChGhost-compatible ONNX file and verify metadata, parity, and speed."""

from __future__ import annotations

import argparse
import json
import os
import statistics
import time
from pathlib import Path
from typing import Any

import numpy as np
import onnx
import onnxruntime as ort
import torch
from PIL import Image

from chess import CLASSES, grid_to_fen, image_to_tensor, parse_fen_board, slice_board
from extract_real_boards import load_manifest
from model import UniversalChessPieceNet

ML_ROOT = Path(__file__).resolve().parent


def _dimension(dim: onnx.TensorShapeProto.Dimension) -> str | int:
    return dim.dim_param if dim.HasField("dim_param") else dim.dim_value


def _session(path: Path) -> ort.InferenceSession:
    options = ort.SessionOptions()
    options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    options.intra_op_num_threads = max(1, min(4, (os.cpu_count() or 2) // 2))
    options.inter_op_num_threads = 1
    return ort.InferenceSession(str(path), sess_options=options, providers=["CPUExecutionProvider"])


def verify_onnx_contract(path: Path) -> onnx.ModelProto:
    if not path.exists():
        raise FileNotFoundError(path)
    if Path(str(path) + ".data").exists():
        raise RuntimeError("External .onnx.data file is forbidden")
    model = onnx.load(str(path))
    onnx.checker.check_model(model)
    opsets = [entry.version for entry in model.opset_import if entry.domain in {"", "ai.onnx"}]
    if opsets != [17]:
        raise RuntimeError(f"Expected ai.onnx opset 17, got {opsets}")
    if len(model.graph.input) != 1 or len(model.graph.output) != 1:
        raise RuntimeError("Expected exactly one input and one output")
    graph_input, graph_output = model.graph.input[0], model.graph.output[0]
    if graph_input.name != "input" or graph_output.name != "logits":
        raise RuntimeError(f"Expected input/logits, got {graph_input.name}/{graph_output.name}")
    if graph_input.type.tensor_type.elem_type != onnx.TensorProto.FLOAT or graph_output.type.tensor_type.elem_type != onnx.TensorProto.FLOAT:
        raise RuntimeError("ONNX input and output must both be float32")
    input_shape = [_dimension(dim) for dim in graph_input.type.tensor_type.shape.dim]
    output_shape = [_dimension(dim) for dim in graph_output.type.tensor_type.shape.dim]
    if input_shape != ["batch", 3, 64, 64] or output_shape != ["batch", 13]:
        raise RuntimeError(f"Wrong ONNX contract: input={input_shape}, output={output_shape}")
    if any(node.op_type == "Softmax" for node in model.graph.node):
        raise RuntimeError("Model must output raw logits without Softmax")
    if any(initializer.external_data for initializer in model.graph.initializer):
        raise RuntimeError("External initializer data is forbidden")
    return model


def _latency_ms(session: ort.InferenceSession, batch: int, runs: int) -> float:
    rng = np.random.default_rng(100 + batch)
    sample = rng.uniform(-1.0, 1.0, (batch, 3, 64, 64)).astype(np.float32)
    for _ in range(5):
        session.run(["logits"], {"input": sample})
    timings = []
    for _ in range(runs):
        started = time.perf_counter()
        session.run(["logits"], {"input": sample})
        timings.append((time.perf_counter() - started) * 1000.0)
    return float(statistics.median(timings))


def export_and_verify(model: torch.nn.Module, output: Path, latency_runs: int = 50) -> dict[str, Any]:
    if latency_runs <= 0:
        raise ValueError("latency_runs must be positive")
    output = Path(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    model_cpu = model.to("cpu").eval()
    dummy = torch.zeros(1, 3, 64, 64, dtype=torch.float32)
    torch.onnx.export(
        model_cpu,
        dummy,
        str(output),
        export_params=True,
        opset_version=17,
        do_constant_folding=True,
        input_names=["input"],
        output_names=["logits"],
        dynamic_axes={"input": {0: "batch"}, "logits": {0: "batch"}},
        dynamo=False,
    )
    verify_onnx_contract(output)
    session = _session(output)
    generator = torch.Generator().manual_seed(2026)
    max_abs_diff = 0.0
    for batch in (1, 4, 64):
        sample = (torch.rand(batch, 3, 64, 64, generator=generator) * 2 - 1).to(torch.float32)
        with torch.no_grad():
            expected = model_cpu(sample).numpy()
        actual = session.run(["logits"], {"input": sample.numpy()})[0]
        difference = float(np.max(np.abs(expected - actual)))
        max_abs_diff = max(max_abs_diff, difference)
    if max_abs_diff >= 1e-4:
        raise RuntimeError(f"PyTorch/ONNX parity failed: max abs diff {max_abs_diff:.8g} >= 1e-4")
    latency = {batch: _latency_ms(session, batch, latency_runs) for batch in (1, 4, 64)}
    return {
        "path": str(output),
        "parameters": sum(parameter.numel() for parameter in model_cpu.parameters()),
        "size_bytes": output.stat().st_size,
        "size_mib": output.stat().st_size / (1024 * 1024),
        "max_abs_diff": max_abs_diff,
        "latency_ms": latency,
        "latency_runs": latency_runs,
    }


def smoke_test_real_boards(onnx_path: Path, manifest_path: Path) -> list[dict[str, Any]]:
    session = _session(onnx_path)
    results: list[dict[str, Any]] = []
    for entry in load_manifest(manifest_path):
        image_path = Path(entry["image"])
        if not image_path.is_absolute():
            image_path = manifest_path.parent / image_path
        with Image.open(image_path) as image:
            tiles = slice_board(image, entry.get("bbox"))
        batch = torch.stack([image_to_tensor(tile) for tile in tiles]).numpy()
        logits = session.run(["logits"], {"input": batch})[0]
        logits = logits - logits.max(axis=1, keepdims=True)
        probabilities = np.exp(logits)
        probabilities /= probabilities.sum(axis=1, keepdims=True)
        confidence = probabilities.max(axis=1)
        predictions = probabilities.argmax(axis=1)
        expected = parse_fen_board(str(entry["fen"]))
        predicted_grid = [["1"] * 8 for _ in range(8)]
        correct = 0
        flipped = bool(entry.get("flipped", False))
        for screen_row in range(8):
            for screen_col in range(8):
                board_row = 7 - screen_row if flipped else screen_row
                board_col = 7 - screen_col if flipped else screen_col
                piece = CLASSES[int(predictions[screen_row * 8 + screen_col])]
                predicted_grid[board_row][board_col] = piece
                correct += int(piece == expected[board_row][board_col])
        result = {
            "image": entry["image"],
            "source": entry.get("source", "real"),
            "predicted_fen": grid_to_fen(predicted_grid),
            "expected_fen": grid_to_fen(expected),
            "meanConfidence": float(confidence.mean()),
            "minConfidence": float(confidence.min()),
            "square_accuracy": correct / 64.0,
        }
        results.append(result)
        print(json.dumps(result, ensure_ascii=False))
    return results


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--checkpoint", type=Path, default=ML_ROOT / "runs" / "best.pt")
    parser.add_argument("--output", type=Path, default=ML_ROOT / "runs" / "pieces_64x64_universal.onnx")
    parser.add_argument("--latency-runs", type=int, default=50)
    parser.add_argument("--real-manifest", type=Path, default=None)
    args = parser.parse_args()
    if not args.checkpoint.exists():
        raise SystemExit(f"Checkpoint not found: {args.checkpoint}; run train.py first")
    checkpoint = torch.load(args.checkpoint, map_location="cpu", weights_only=False)
    model = UniversalChessPieceNet()
    model.load_state_dict(checkpoint["model"])
    report = export_and_verify(model, args.output, args.latency_runs)
    print(json.dumps(report, indent=2))
    (args.run_dir if hasattr(args, "run_dir") else args.output.parent).mkdir(parents=True, exist_ok=True)
    (args.output.parent / "export_report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    if args.real_manifest is not None:
        smoke_test_real_boards(args.output, args.real_manifest)


if __name__ == "__main__":
    main()
