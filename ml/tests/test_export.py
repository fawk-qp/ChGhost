from pathlib import Path
import json
import sys

import onnx
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from export_and_verify import export_and_verify, smoke_test_real_boards  # noqa: E402
from model import UniversalChessPieceNet  # noqa: E402


def _dim(dim):
    return dim.dim_param if dim.HasField("dim_param") else dim.dim_value


def test_export_enforces_exact_runtime_contract_and_parity(tmp_path):
    output = tmp_path / "pieces_64x64_universal.onnx"
    report = export_and_verify(UniversalChessPieceNet(), output, latency_runs=2)
    assert output.exists() and not Path(str(output) + ".data").exists()
    assert 800_000 <= report["parameters"] <= 1_500_000
    assert report["max_abs_diff"] < 1e-4
    assert set(report["latency_ms"]) == {1, 4, 64}

    model = onnx.load(str(output))
    onnx.checker.check_model(model)
    assert model.opset_import[0].version == 17
    assert not any(node.op_type == "Softmax" for node in model.graph.node)
    assert len(model.graph.input) == len(model.graph.output) == 1
    graph_input, graph_output = model.graph.input[0], model.graph.output[0]
    assert graph_input.name == "input" and graph_output.name == "logits"
    assert graph_input.type.tensor_type.elem_type == onnx.TensorProto.FLOAT
    assert graph_output.type.tensor_type.elem_type == onnx.TensorProto.FLOAT
    assert [_dim(d) for d in graph_input.type.tensor_type.shape.dim] == ["batch", 3, 64, 64]
    assert [_dim(d) for d in graph_output.type.tensor_type.shape.dim] == ["batch", 13]
    for initializer in model.graph.initializer:
        assert not initializer.external_data


def test_real_board_smoke_outputs_fen_and_confidences(tmp_path):
    output = tmp_path / "model.onnx"
    export_and_verify(UniversalChessPieceNet(), output, latency_runs=1)
    Image.new("RGB", (256, 256), (118, 150, 86)).save(tmp_path / "board.png")
    manifest = tmp_path / "manifest.json"
    manifest.write_text(json.dumps([{
        "image": "board.png", "fen": "8/8/8/8/8/8/8/8", "source": "test", "flipped": False,
    }]), encoding="utf-8")
    results = smoke_test_real_boards(output, manifest)
    assert len(results) == 1
    assert len(results[0]["predicted_fen"].split("/")) == 8
    assert 0.0 <= results[0]["minConfidence"] <= results[0]["meanConfidence"] <= 1.0
    assert "square_accuracy" in results[0]
