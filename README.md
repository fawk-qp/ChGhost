<p align="center">
  <img src="./docs/assets/banner.svg" alt="ChGhost v2.4.2 — ONNX Vision Chess Overlay Trainer" width="100%" />
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET%2010-WPF%20x64-090B10?style=flat-square&labelColor=C026D3&logo=dotnet&logoColor=FFFFFF" alt=".NET 10 WPF x64" />
  <img src="https://img.shields.io/badge/ONNX%20Runtime-64x64%20%2B%2048x48-090B10?style=flat-square&labelColor=FF2A85&logo=onnx&logoColor=FFFFFF" alt="ONNX Runtime" />
  <img src="https://img.shields.io/badge/Engine-Stockfish%20UCI-090B10?style=flat-square&labelColor=00F0FF" alt="Stockfish UCI" />
  <img src="https://img.shields.io/badge/xUnit-377%2F377%20Pass-090B10?style=flat-square&labelColor=34D399" alt="377/377 xUnit Pass" />
  <img src="https://img.shields.io/badge/Overlay%20UI-Russian%20Preserved-090B10?style=flat-square&labelColor=8B5CF6" alt="Russian Overlay UI Preserved" />
</p>

<p align="center">
  <strong>ChGhost v2.4.2</strong> is a Windows x64 WPF educational chess overlay trainer for local desktop position analysis — capturing the board region, recognizing pieces with ONNX computer vision (or template matching), validating the resulting FEN, and querying Stockfish over UCI.
</p>

> **Language note:** The overlay UI, status messages, and diagnostic prompts intentionally remain in Russian, while this documentation is in English.

<p align="center">
  <img src="./docs/assets/divider.svg" alt="" width="100%" />
</p>

## Features

- **ONNX vision**: `TinyChessPieceNet` 48x48 (~0.46 MB) with dirty-square gating, cached unchanged-frame results (max tile size `256`), and a byte-compare fast path that skips the 512×512 resize and inference entirely when the raw source frame is pixel-identical. The universal `pieces_64x64_universal.onnx` (~3.9 MB) is bundled with the repository and the publish output. Model resolution is automatic: an existing custom `OnnxModelPath` always wins; otherwise `models\pieces_64x64_universal.onnx` is preferred when present, falling back to `models\pieces_48x48_tiny.onnx` (legacy `pieces_64x64.onnx` supported). The loaded model file and its `tileSize` are logged at startup and on `Alt+M` switches, and the recognizer reloads live if the resolved model changes (the previous recognizer is retired and disposed only after in-flight scans/calibrations finish).
- **Confidence Gate**: frames with `MeanConfidence < 0.72` are skipped; the style warning appears only after 3 consecutive low-confidence frames.
- **Board detection**: `BoardPresenceChecker` occlusion guard, `AutoBoardDetector`, and `playAsBlack` auto-detection with cache reprojection. Window tracking is resilient to `Alt+Tab`: the bound target `HWND` is followed via `WindowBoardTracker` (Z-order occlusion check with a strict `>15%` union threshold, minimized/`-32000` coordinate guard, `HWND` loss detection), and `CaptureTargetWindowDirect` can capture the target window via `PrintWindow` even while covered. During `[OCCLUSION]` the scan interval backs off to ~400 ms, status updates fire only on state transitions, and frozen brushes/reused buffers keep the tick loop allocation-light.
- **Engine**: asynchronous Stockfish UCI in a Job Object, FEN boundary validation, and idle auto-unload. Reliable synchronized games send `position startpos moves ...` or `position fen <root> moves ...`; any ambiguous transition safely falls back to bare current FEN. Local legal-move tracking normalizes repetition keys, including en passant only when a legal capture exists. In `FullStrength` mode (`true` by default), startup sets `UCI_LimitStrength = false`, `Skill Level = 20`, and `Hash >= 256` MB. Configured `EngineThreads` is respected in both modes and capped at `max(1, ProcessorCount / 2)`. A lightweight last-result cache keyed by `fullFen` + position/repetition history + all influencing search/mode parameters avoids re-running Stockfish for unchanged positions after `[OCCLUSION]` or recovery; `Alt+R` and any settings/profile/mode change bypass or invalidate it. Engine stdout is read through a bounded channel (4096 lines, 16 KB per line) with automatic termination of a flooding process.
- **Overlay**: `PerMonitorV2` DPI, click-through layered window, `WDA_EXCLUDEFROMCAPTURE`, `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`, hidden from the taskbar; single closed `StreamGeometry` `Path` arrows mapped center-to-center via `OverlayCanvas.PointFromScreen` without vertical offset.
- **Analysis modes**:
  - **Precision mode** (`MultiPV = 1`, returning `PV #1`): active when advisor arrows, anti-draw, and humanized candidate selection do not require additional lines. With anti-draw enabled (the default), full-strength and blitz searches request at least `AntiDrawMultiPv` lines; the primary remains strict PV1 unless a conservative non-drawing alternative qualifies.
  - **Advisor mode (`Alt+H`)**: works independently of the pre-hint delay (`Alt+T`). With `FullStrength = true` or `Alt+T` off, the primary arrow is strict and non-random; anti-draw may replace a 0-CP or immediate-threefold PV1 only with a legal alternative that preserves the configured safety threshold. Alternative advisor arrows (`ShowAdvisorArrows`) continue to be displayed. With `FullStrength = false` and both `Alt+H` and `Alt+T` on, `HumanMoveSelector` selects within `HumanMaxCpLoss` (`0–300`) and applies the configured pre-hint delay; an actual anti-draw switch is pinned so randomization cannot override it.

<p align="center">
  <img src="./docs/assets/divider.svg" alt="" width="100%" />
</p>

## Hotkey reference

All hotkeys use `Alt` (`MOD_NOREPEAT` for global registration).

| Category | Hotkey | Action / exact behavior |
| --- | --- | --- |
| **Board & Calibration** | `Alt + F` | Auto-detect board on screen (or save manual template patch at cursor in `Template` mode) |
| **Board & Calibration** | `Alt + 1` | Set upper-left board corner (`A8` anchor) at cursor |
| **Board & Calibration** | `Alt + 2` | Set lower-right board corner (`H1` anchor) at cursor |
| **Board & Calibration** | `Alt + 3` | Smart start / rescan: auto-detects board if missing/occluded, auto-detects side & starts ONNX analysis, or calibrates `Template` mode |
| **Board & Calibration** | `Alt + 4` | Cycle piece class (`1/12`–`12/12`) for manual template fix (`Template` mode) |
| **Board & Calibration** | `Alt + 5` | Reset board corners and calibration for active profile |
| **Board & Calibration** | `Alt + P` | Cycle profile (`1` → `2` → `3`) with separate saved bounds/calibration |
| **Analysis & Engine** | `Alt + S` | Start or pause continuous board scanning and engine analysis |
| **Analysis & Engine** | `Alt + R` | Force immediate full rescan, cache bypass, and move calculation |
| **Analysis & Engine** | `Alt + C` | Flip board perspective (`White` / `Black`) |
| **Analysis & Engine** | `Alt + B` | Toggle `Blitz` / `Rapid` timing preset (`Blitz` enables anti-draw by default) |
| **Analysis & Engine** | `Alt + E` | Toggle `FullStrength` (Skill Level 20) vs `TargetElo` strength limiting |
| **Analysis & Engine** | `Alt + H` | Toggle advisor mode (`StealthHumanize`, independent of `Alt + T`) |
| **Analysis & Engine** | `Alt + T` | Toggle pre-hint delay (`HumanPacingEnabled`) without turning off `Alt + H` |
| **Recognizer & Overlay** | `Alt + M` | Switch `Template` → `ONNX` (keeps healthy `ONNX` protected; falls back to `Template` only if ONNX model is unavailable) |
| **Recognizer & Overlay** | `Alt + D` | Toggle X-Ray piece labels overlay (off by default) |
| **Recognizer & Overlay** | `Alt + V` | Hide / show overlay graphics (falls back to `Alt + X` if `Alt + V` registration fails) |
| **Session** | `Alt + Q` | Quit cleanly (warns to use `Alt + F4` if global hotkey registration fails) |

## Usage scenarios

1. **First-run local position analysis (ONNX auto-detect)**
   Start `ChGhost.exe` next to `stockfish.exe` with the chess board visible, then press `Alt + F` (or `Alt + 3`) to locate the board and detect White/Black orientation automatically. Press `Alt + S` to toggle continuous updates, `Alt + R` for an immediate cache-bypassed recalculation after manual board adjustments, and `Alt + V` (`Alt + X` fallback) or `Alt + Q` to hide or exit.

2. **Blitz training with anti-draw and advisor arrows (`Alt + B`, `Alt + H`, `Alt + T`)**
   Keep the default `Blitz` preset (`Alt + B`) so `AntiDrawMoveSelector` evaluates at least `AntiDrawMultiPv` (`3`) lines and avoids `0`-CP draws or immediate threefold repetitions whenever a legal alternative holds `>= +60` CP in winning positions (`>= -35` CP in equal positions). Toggle secondary candidate arrows with `Alt + H`, and toggle pre-hint pacing delay independently with `Alt + T`.

3. **Multi-board setups and manual corner/template tuning (`Alt + P`, `Alt + 1`/`Alt + 2`, `Alt + M`)**
   Use `Alt + P` to keep up to three independent board profiles (`1–3`) for different window sizes or sites. If auto-detection misses a stylized board, mark corners with `Alt + 1` and `Alt + 2` and inspect piece labels with `Alt + D`; if ONNX is unavailable and `Alt + M` enters `Template` mode, run `Alt + 3` on the starting position or patch individual squares with `Alt + 4` + `Alt + F` (`Alt + 5` resets the active profile).

<p align="center">
  <img src="./docs/assets/divider.svg" alt="" width="100%" />
</p>

## Key `settings.json` parameters

| Parameter | Default | Description |
| --- | --- | --- |
| `RecognizerMode` | `Auto` | `Auto`, `Onnx`, or `Template` (also toggled live via `Alt + M`) |
| `OnnxModelPath` | `models/pieces_48x48_tiny.onnx` | ONNX piece model path; auto-upgrades to `models/pieces_64x64_universal.onnx` when present unless a custom existing path is set |
| `EngineExecutablePath` | `stockfish.exe` | Stockfish UCI executable |
| `EngineThreads` | `4` | Stockfish threads in both strength modes; `0` enables auto-sizing, and the effective value is capped at `max(1, ProcessorCount / 2)` |
| `EngineHashMb` | `64` | Stockfish hash size in MB for Elo mode (`FullStrength` enforces `>= 256`) |
| `MoveOverheadMs` | `40` | UCI `Move Overhead` value, normalized to `0–1000` ms |
| `SyzygyPath` | `""` | Optional Syzygy tablebase directory; emitted only when the configured directory exists |
| `AntiDrawEnabled` / `AntiDrawMultiPv` | `true` / `3` | History-aware anti-draw selection in full-strength or blitz; equal positions require `>= -35` CP and winning positions preserve `>= +60` CP |
| `TargetElo` / `FullStrength` | `2600` / `true` | Engine strength limiting (`FullStrength` uses non-random selection, `UCI_LimitStrength=false`, `Skill Level=20`) |
| `MoveTimeBlitzMs` / `MoveTimeRapidMs` | `180` / `550` | Base engine move time per preset; blitz uses 25% for one legal move, 50% in the reliable opening, and 150% for critical positions within a 60-second ceiling |
| `ScanIntervalBlitzMs` / `ScanIntervalRapidMs` | `120` / `450` | Board scan interval per preset |
| `CommandTimeoutMs` | `3500` | UCI command timeout |
| `ExcludeFromCapture` | `true` | Exclude overlay from screen capture |
| `CaptureTargetWindowDirect` | `false` | Capture bound target `HWND` via `PrintWindow(PW_RENDERFULLCONTENT)` even if covered by other windows (falls back to screen capture on failure) |
| `StealthHumanize` | `true` | Enable advisor mode (`MultiPV` candidate selection) |
| `MultiPvCount` | `4` | MultiPV lines collected in advisor mode |
| `HumanMaxCpLoss` / `HumanTemperature` | `45` / `32` | Max CP loss (`0–300`) / selection temperature |
| `ShowAdvisorArrows` / `AdvisorMaxGapCp` | `true` / `65` | Alternative advisor arrows and max CP gap |
| `AdvisorArrowColor1` / `AdvisorArrowColor2` | `#00E5FF` / `#E040FB` | Advisor arrow colors |
| `AdvisorArrowOpacity` | `0.82` | Advisor arrow opacity |
| `HumanPacingEnabled` / `HumanDelay*Ms` | `true` / `120-950` blitz, `400-2600` rapid | Pre-hint delay before displaying hint arrows |
| `EngineIdleUnloadSeconds` | `90` | Unload Stockfish after idle timeout |

<p align="center">
  <img src="./docs/assets/divider.svg" alt="" width="100%" />
</p>

## Build and test

```powershell
dotnet test -c Release
dotnet publish .\ChGhost.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:SatelliteResourceLanguages=ru -o .\Release_Build
```

`models\pieces_48x48_tiny.onnx` and `models\pieces_64x64_universal.onnx` are tracked in the repository and copied to the output/publish directory by the project; a custom `OnnxModelPath` still wins when the file exists. Keep `stockfish.exe` next to `ChGhost.exe` or configure `EngineExecutablePath`. `Release_Build/` is gitignored.

## ML pipeline

The `ml/` folder contains a self-contained PyTorch/ONNX training pipeline for the universal 64x64 piece model — see [`ml/README.md`](ml/README.md) for dataset generation, training, export (`pieces_64x64_universal.onnx`), and self-test instructions. Training is intended for Google Colab GPU:

```bash
python generate_dataset.py --tile-size 48
python train_onnx.py --arch tiny --tile-size 48
```
