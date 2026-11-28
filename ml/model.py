"""Compact ONNX-friendly inverted-bottleneck CNN with squeeze-and-excitation."""

from __future__ import annotations

import torch
import torch.nn as nn
import torch.nn.functional as F


class SEBlock(nn.Module):
    def __init__(self, channels: int, reduction: int = 4):
        super().__init__()
        hidden = max(8, channels // reduction)
        self.reduce = nn.Conv2d(channels, hidden, kernel_size=1, bias=True)
        self.expand = nn.Conv2d(hidden, channels, kernel_size=1, bias=True)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        weights = F.adaptive_avg_pool2d(x, 1)
        weights = F.silu(self.reduce(weights))
        weights = torch.sigmoid(self.expand(weights))
        return x * weights


class InvertedResidualSE(nn.Module):
    def __init__(self, in_channels: int, out_channels: int, stride: int = 1, expansion: int = 2):
        super().__init__()
        hidden = in_channels * expansion
        self.expand = nn.Sequential(
            nn.Conv2d(in_channels, hidden, 1, bias=False),
            nn.BatchNorm2d(hidden),
            nn.SiLU(inplace=True),
        )
        self.depthwise = nn.Sequential(
            nn.Conv2d(hidden, hidden, 3, stride=stride, padding=1, groups=hidden, bias=False),
            nn.BatchNorm2d(hidden),
            nn.SiLU(inplace=True),
        )
        self.se = SEBlock(hidden)
        self.project = nn.Sequential(
            nn.Conv2d(hidden, out_channels, 1, bias=False),
            nn.BatchNorm2d(out_channels),
        )
        self.use_residual = stride == 1 and in_channels == out_channels

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        out = self.expand(x)
        out = self.depthwise(out)
        out = self.se(out)
        out = self.project(out)
        return F.silu(out + x) if self.use_residual else out


class UniversalChessPieceNet(nn.Module):
    """~1M parameters, low-FLOP classifier; forward returns raw 13-class logits."""

    def __init__(self, num_classes: int = 13):
        super().__init__()
        if num_classes != 13:
            raise ValueError("ChGhost requires exactly 13 classes")
        self.stem = nn.Sequential(
            nn.Conv2d(3, 24, 3, stride=2, padding=1, bias=False),
            nn.BatchNorm2d(24),
            nn.SiLU(inplace=True),
        )
        self.stage1 = InvertedResidualSE(24, 40, stride=2)
        self.stage2 = nn.Sequential(
            InvertedResidualSE(40, 64, stride=2),
            InvertedResidualSE(64, 64),
        )
        self.stage3 = nn.Sequential(
            InvertedResidualSE(64, 96, stride=2),
            InvertedResidualSE(96, 96),
        )
        self.stage4 = nn.Sequential(
            InvertedResidualSE(96, 128, stride=2),
            InvertedResidualSE(128, 160),
            InvertedResidualSE(160, 192),
        )
        self.stage5 = nn.Sequential(
            InvertedResidualSE(192, 224),
            InvertedResidualSE(224, 224),
        )
        self.pool = nn.AdaptiveAvgPool2d(1)
        self.classifier = nn.Linear(224, num_classes)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        x = self.stem(x)
        x = self.stage1(x)
        x = self.stage2(x)
        x = self.stage3(x)
        x = self.stage4(x)
        x = self.stage5(x)
        x = self.pool(x)
        x = torch.flatten(x, 1)
        return self.classifier(x)
