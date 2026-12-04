<p align="center">
  <img src="./docs/assets/banner.svg" alt="ChGhost v2.4.2 — ONNX Vision Chess Overlay Trainer" width="100%" />
</p>

# ChGhost v2.4.2

ChGhost is a click-through chess overlay for local position analysis on Windows x64 (.NET 10, WPF). It captures the board region, recognizes pieces with ONNX (or a template fallback), validates the position as FEN, and sends it to Stockfish over UCI.

<p align="center">
  <img src="https://img.shields.io/badge/.NET%2010-WPF%20x64-141A24?style=flat-square&labelColor=0B0E14&logo=dotnet&logoColor=F2F4F8" alt=".NET 10 WPF x64" />
  <img src="https://img.shields.io/badge/ONNX%20Runtime-64x64%20%2B%2048x48-141A24?style=flat-square&labelColor=0B0E14&logo=onnx&logoColor=F2F4F8" alt="ONNX Runtime" />
  <img src="https://img.shields.io/badge/Engine-Stockfish%20UCI-141A24?style=flat-square&labelColor=0B0E14" alt="Stockfish UCI" />
  <img src="https://img.shields.io/badge/xUnit-377%2F377%20Pass-141A24?style=flat-square&labelColor=0B0E14" alt="377/377 xUnit Pass" />
  <img src="https://img.shields.io/badge/Overlay%20UI-Russian%20Preserved-141A24?style=flat-square&labelColor=0B0E14" alt="Russian Overlay UI Preserved" />
</p>

> **Language note:** The overlay UI, status messages, and diagnostic prompts intentionally remain in Russian, while all documentation is in English.

<p align="center">
  <img src="./docs/assets/divider.svg" alt="" width="100%" />
</p>

## Runtime Workflow

```mermaid
flowchart LR
    CAP["Screen Capture (AutoBoardDetector · HWND / PrintWindow)"] --> REC["Dual ONNX Recognizer (64x64 Universal + 48x48 Tiny · Template fallback)"]
    REC --> TRACK["FEN Legality & Repetition Tracker (MeanConfidence >= 0.72)"]
    TRACK --> ENG["Stockfish UCI Engine + Blitz Anti-Draw (Job Object · Bounded stdout)"]
    ENG --> OVR["Transparent WPF Overlay (Click-through · WDA_EXCLUDEFROMCAPTURE)"]
```

- **Zero-copy fast paths:** Pixel-identical frames skip the `512x512` resize and ONNX inference completely; `[OCCLUSION]` backs off polling to `~400 ms`, and `EngineResultCache` avoids re-searching unchanged positions.
- **Model resolution:** Custom `OnnxModelPath` always wins if present; otherwise `models/pieces_64x64_universal.onnx` (`~3.9 MB`) is selected automatically with fallback to `models/pieces_48x48_tiny.onnx` (`~0.46 MB`).

<p align="center">
  <img src="./docs/assets/divider.svg" alt="" width="100%" />
</p>

## Hotkey Reference

All global hotkeys use `Alt` (`MOD_NOREPEAT`).

| Category | Hotkey | Action / Exact Behavior |
| :--- | :--- | :--- |
| **Board & Calibration** | `Alt + F` | Auto-detect board on screen (or save manual template patch at cursor in `Template` mode) |
| **Board & Calibration** | `Alt + 1` | Set upper-left board corner (`A8` anchor) at cursor |
| **Board & Calibration** | `Alt + 2` | Set lower-right board corner (`H1` anchor) at cursor |
| **Board & Calibration** | `Alt + 3` | Smart start / rescan: auto-detects board if missing/occluded, detects side & starts ONNX analysis, or calibrates `Template` mode |
| **Board & Calibration** | `Alt + 4` | Cycle piece class (`1/12–12/12`) for manual template fix (`Template` mode) |
| **Board & Calibration** | `Alt + 5` | Reset board corners and calibration for active profile |
| **Board & Calibration** | `Alt + P` | Cycle profile (`1 → 2 → 3`) with separate saved bounds/calibration |
| **Analysis & Engine** | `Alt + S` | Start or pause continuous board scanning and engine analysis |
| **Analysis & Engine** | `Alt + R` | Force immediate full rescan, cache bypass, and move calculation |
| **Analysis & Engine** | `Alt + C` | Flip board perspective (`White` / `Black`) |
| **Analysis & Engine** | `Alt + B` | Toggle `Blitz` / `Rapid` timing preset (`Blitz` enables anti-draw by default) |
| **Analysis & Engine** | `Alt + E` | Toggle `FullStrength` (`Skill Level = 20`) vs `TargetElo` strength limiting |
| **Analysis & Engine** | `Alt + H` | Toggle advisor mode (`StealthHumanize`, independent of `Alt + T`) |
| **Analysis & Engine** | `Alt + T` | Toggle pre-hint delay (`HumanPacingEnabled`) without turning off `Alt + H` |
| **Recognizer & Overlay** | `Alt + M` | Switch `Template → ONNX` (protects healthy `ONNX`; falls back to `Template` only if model missing) |
| **Recognizer & Overlay** | `Alt + D` | Toggle X-Ray piece labels overlay (off by default) |
| **Recognizer & Overlay** | `Alt + V` | Hide / show overlay graphics (falls back to `Alt + X` if `Alt + V` registration fails) |
| **Session** | `Alt + Q` | Quit cleanly (falls back to `Alt + F4` warning if hotkey registration fails) |

<p align="center">
  <img src="./docs/assets/divider.svg" alt="" width="100%" />
</p>

## Deep-Dives

<details>
<summary><strong>3 Usage Scenarios (First-Run ONNX, Blitz Anti-Draw &amp; Advisor, Multi-Board Tuning)</strong></summary>

1. **First-run local position analysis (ONNX auto-detect)**
   Place `stockfish.exe` beside `ChGhost.exe`, keep the chess board visible, and press `Alt + F` or `Alt + 3` to locate the board and detect White/Black perspective automatically. Use `Alt + S` to toggle continuous updates, `Alt + R` for immediate cache-bypassed recalculation after manual adjustments, and `Alt + V` (`Alt + X` fallback) or `Alt + Q` to hide or exit.

2. **Blitz training with anti-draw and advisor arrows (`Alt + B`, `Alt + H`, `Alt + T`)**
   Under the default `Blitz` preset (`Alt + B`), `AntiDrawMoveSelector` evaluates at least `AntiDrawMultiPv` (`3`) lines and avoids `0`-CP draws or immediate threefold repetitions whenever a legal alternative satisfies safety thresholds (`>= +60` CP in winning positions, `>= -35` CP in equal positions). Toggle candidate advisor arrows independently via `Alt + H` and pre-hint pacing delay via `Alt + T`.

3. **Multi-board profiles and manual corner/template tuning (`Alt + P`, `Alt + 1`/`Alt + 2`, `Alt + M`)**
   Cycle up to three independent board profiles (`1–3`) via `Alt + P` for distinct window sizes or sites. For stylized themes, anchor corners manually with `Alt + 1` and `Alt + 2` and verify labels with `Alt + D`; if ONNX is unavailable and `Alt + M` enters `Template` mode, calibrate with `Alt + 3` on the starting position or patch squares via `Alt + 4` + `Alt + F` (`Alt + 5` resets the active profile).

</details>

<details>
<summary><strong>Anti-Draw Heuristics, Precision vs Advisor Modes &amp; Vision Details</strong></summary>

- **Precision mode (`MultiPV = 1`):** Returns strict `PV #1` when advisor arrows, anti-draw, and humanization do not require extra lines.
- **Anti-draw heuristics (`AntiDrawMoveSelector`):** Active whenever `AntiDrawEnabled` is `true` and (`FullStrength` or `Blitz`). Requests `max(MultiPvCount, AntiDrawMultiPv)` lines; if `PV #1` scores `0` CP (non-mate) or triggers an immediate threefold repetition in `GameHistorySession`, selects the highest legal non-drawing alternative preserving `>= +60` CP (winning, `EffectiveCp >= 60`) or `>= -35` CP (equal, while never dipping below `-80` CP) and avoids positions already seen twice.
- **Advisor & pacing (`Alt + H` / `Alt + T`):** With `FullStrength = true` or `Alt + T` off, the primary arrow stays strict and non-random while secondary advisor arrows (`ShowAdvisorArrows`) render within `AdvisorMaxGapCp`. With `FullStrength = false` and both `Alt + H` + `Alt + T` active, `HumanMoveSelector` samples within `HumanMaxCpLoss` (`0–300`) and applies the pacing delay, pinning any anti-draw switch so randomization cannot revert into a draw.
- **Vision & window guards:** `Confidence Gate` skips frames with `MeanConfidence < 0.72` (emitting style warnings after 3 consecutive failures). `WindowBoardTracker` handles `Alt+Tab`, checks Z-order occlusion (`>15%` union threshold), guards `-32000` minimized coordinates, and supports `CaptureTargetWindowDirect` via `PrintWindow(PW_RENDERFULLCONTENT)`.
- **Engine isolation:** Stockfish runs in a Windows Job Object with bounded stdout reading (`4096` lines, `16 KB`/line ceiling), idle auto-unload (`90 s`), `UCI_LimitStrength = false` / `Skill Level = 20` / `Hash >= 256 MB` in `FullStrength`, and `EngineThreads` capped at `max(1, ProcessorCount / 2)`.

</details>

<details>
<summary><strong>Key <code>settings.json</code> Configuration Parameters</strong></summary>

| Parameter | Default | Description |
| :--- | :--- | :--- |
| `RecognizerMode` | `Auto` | `Auto`, `Onnx`, or `Template` (live toggle via `Alt + M`) |
| `OnnxModelPath` | `models/pieces_48x48_tiny.onnx` | Auto-prefers `models/pieces_64x64_universal.onnx` unless a custom existing file is set |
| `EngineExecutablePath` | `stockfish.exe` | Stockfish UCI binary path |
| `EngineThreads` / `EngineHashMb` | `4` / `64` | Threads (`0` = auto, capped at `max(1, ProcessorCount / 2)`); `FullStrength` enforces `>= 256` MB hash |
| `MoveOverheadMs` / `SyzygyPath` | `40` / `""` | UCI move overhead (`0–1000` ms) and optional existing Syzygy directory |
| `AntiDrawEnabled` / `AntiDrawMultiPv` | `true` / `3` | History-aware anti-draw evaluation and line count |
| `TargetElo` / `FullStrength` | `2600` / `true` | Strength limiting vs `Skill Level = 20` |
| `MoveTimeBlitzMs` / `MoveTimeRapidMs` | `180` / `550` | Base move times (`25%` single move, `50%` opening, `150%` critical in blitz up to `60s`) |
| `ScanIntervalBlitzMs` / `ScanIntervalRapidMs` | `120` / `450` | Continuous board scan interval per preset |
| `CommandTimeoutMs` / `EngineIdleUnloadSeconds` | `3500` / `90` | UCI timeout and idle process unload timer |
| `ExcludeFromCapture` / `CaptureTargetWindowDirect` | `true` / `false` | `WDA_EXCLUDEFROMCAPTURE` overlay hiding and `PrintWindow` capture behind occluding windows |
| `StealthHumanize` / `MultiPvCount` | `true` / `4` | Advisor mode toggle and MultiPV line budget |
| `HumanMaxCpLoss` / `HumanTemperature` | `45` / `32` | Humanized candidate tolerance (`0–300` CP) and softmax temperature |
| `ShowAdvisorArrows` / `AdvisorMaxGapCp` | `true` / `65` | Secondary advisor arrows and CP gap ceiling |
| `AdvisorArrowColor1` / `AdvisorArrowColor2` / `Opacity` | `#00E5FF` / `#E040FB` / `0.82` | Runtime overlay arrow colors and opacity |
| `HumanPacingEnabled` / `HumanDelay*Ms` | `true` / `120–950`, `400–2600` | Pre-hint pacing delay bounds for blitz and rapid |

</details>

<details>
<summary><strong>Troubleshooting Notes &amp; ML Training Pipeline (<code>ml/</code>)</strong></summary>

- **Board not detected (`Alt + F` / `Alt + 3`):** Ensure the board is visible without active occlusion (`>15%` covered triggers `[OCCLUSION]` backoff), or enable `CaptureTargetWindowDirect` if covered by another window; fall back to manual `Alt + 1` / `Alt + 2` corners for stylized themes.
- **Global hotkey fallback:** If another app claims `Alt + V` or `Alt + Q`, ChGhost falls back to `Alt + X` (overlay visibility) or warns to use `Alt + F4` (quit).
- **Low-confidence style warnings:** Triggered only after 3 consecutive scans below `0.72` mean confidence; inspect per-square predictions with `Alt + D` or switch models/template calibration via `Alt + M`.
- **ML pipeline (`ml/`):** Self-contained PyTorch/ONNX training and export scripts for `pieces_64x64_universal.onnx` — see [`ml/README.md`](ml/README.md):

```bash
python generate_dataset.py --tile-size 48
python train_onnx.py --arch tiny --tile-size 48
```

</details>

<p align="center">
  <img src="./docs/assets/divider.svg" alt="" width="100%" />
</p>

## Quick Start (Build & Test)

```powershell
dotnet test --verbosity minimal
dotnet publish .\ChGhost.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:SatelliteResourceLanguages=ru -o .\Release_Build
```

Local Debug run (.NET SDK 10.0.404): 377 passed, 0 failed, 0 skipped. The test runner reported 2 s, excluding restore and build.

Both `models\pieces_48x48_tiny.onnx` and `models\pieces_64x64_universal.onnx` are tracked and copied automatically; keep `stockfish.exe` beside `ChGhost.exe`. Author: **Radim** ([`@fawk-qp`](https://github.com/fawk-qp)).
