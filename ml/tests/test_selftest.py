from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from selftest import run_selftest  # noqa: E402


def test_end_to_end_dry_run(tmp_path):
    report = run_selftest(tmp_path, latency_runs=1)
    assert report["batch_shape"] == [4, 3, 64, 64]
    assert report["logits_shape"] == [4, 13]
    assert report["export"]["max_abs_diff"] < 1e-4
    assert (tmp_path / "sample_batch.png").exists()
    assert (tmp_path / "pieces_64x64_universal.onnx").exists()
