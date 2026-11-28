from pathlib import Path
import sys

import torch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from model import UniversalChessPieceNet  # noqa: E402


def test_model_has_target_size_and_raw_logit_shape():
    model = UniversalChessPieceNet().eval()
    parameters = sum(p.numel() for p in model.parameters())
    assert 800_000 <= parameters <= 1_500_000
    x = torch.rand(4, 3, 64, 64) * 2 - 1
    with torch.no_grad():
        logits = model(x)
    assert logits.shape == (4, 13)
    assert torch.isfinite(logits).all()
    probabilities = torch.softmax(logits, dim=1)
    assert not torch.allclose(logits, probabilities)


def test_model_stays_within_cpu_compute_budget():
    model = UniversalChessPieceNet().eval()
    with torch.profiler.profile(activities=[torch.profiler.ProfilerActivity.CPU], with_flops=True) as profile:
        with torch.no_grad():
            model(torch.zeros(1, 3, 64, 64))
    flops = sum(event.flops for event in profile.key_averages())
    assert 0 < flops < 50_000_000


def test_model_supports_one_training_step():
    model = UniversalChessPieceNet()
    x = torch.rand(2, 3, 64, 64) * 2 - 1
    y = torch.tensor([0, 12])
    loss = torch.nn.CrossEntropyLoss(label_smoothing=0.02)(model(x), y)
    loss.backward()
    assert torch.isfinite(loss)
    assert model.classifier.weight.grad is not None
