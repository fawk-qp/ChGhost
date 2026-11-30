# ChGhost v2.4.2

ChGhost is a Windows x64 WPF educational chess overlay trainer for position analysis. It captures the board region, recognizes pieces with ONNX computer vision, validates the resulting FEN, and queries Stockfish over UCI. The application UI (overlay, statuses, and messages) is in Russian; this documentation is in English.

## Features

- **ONNX vision**: `TinyChessPieceNet` 48x48 (~0.46 MB) with dirty-square gating, cached unchanged-frame results (max tile size `256`), and a byte-compare fast path that skips the 512×512 resize and inference entirely when the raw source frame is pixel-identical. The universal `pieces_64x64_universal.onnx` (~3.9 MB) is bundled with the repository and the publish output. Model resolution is automatic: an existing custom `OnnxModelPath` always wins; otherwise `models\pieces_64x64_universal.onnx` is preferred when present, falling back to `models\pieces_48x48_tiny.onnx` (legacy `pieces_64x64.onnx` supported). The loaded model file and its `tileSize` are logged at startup and on `Alt+M` switches, and the recognizer reloads live if the resolved model changes (the previous recognizer is retired and disposed only after in-flight scans/calibrations finish).
- **Confidence Gate**: frames with `MeanConfidence < 0.72` are skipped; the style warning appears only after 3 consecutive low-confidence frames.
- **Board detection**: `BoardPresenceChecker` occlusion guard, `AutoBoardDetector`, and `playAsBlack` auto-detection with cache reprojection. Window tracking is resilient to `Alt+Tab`: the bound target `HWND` is followed via `WindowBoardTracker` (Z-order occlusion check with a strict `>15%` union threshold, minimized/`-32000` coordinate guard, `HWND` loss detection), and `CaptureTargetWindowDirect` can capture the target window via `PrintWindow` even while covered. During `[OCCLUSION]` the scan interval backs off to ~400 ms, status updates fire only on state transitions, and frozen brushes/reused buffers keep the tick loop allocation-light.
- **Engine**: asynchronous Stockfish UCI in a Job Object, FEN boundary validation, and idle auto-unload. Reliable synchronized games send `position startpos moves ...` or `position fen <root> moves ...`; any ambiguous transition safely falls back to bare current FEN. Local legal-move tracking normalizes repetition keys, including en passant only when a legal capture exists. In `FullStrength` mode (`true` by default), startup sets `UCI_LimitStrength = false`, `Skill Level = 20`, and `Hash >= 256` MB. Configured `EngineThreads` is respected in both modes and capped at `max(1, ProcessorCount / 2)`. A lightweight last-result cache keyed by `fullFen` + position/repetition history + all influencing search/mode parameters avoids re-running Stockfish for unchanged positions after `[OCCLUSION]` or recovery; `Alt+R` and any settings/profile/mode change bypass or invalidate it. Engine stdout is read through a bounded channel (4096 lines, 16 KB per line) with automatic termination of a flooding process.
- **Overlay**: `PerMonitorV2` DPI, click-through layered window, `WDA_EXCLUDEFROMCAPTURE`, `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`, hidden from the taskbar; single closed `StreamGeometry` `Path` arrows mapped center-to-center via `OverlayCanvas.PointFromScreen` without vertical offset.
- **Analysis modes**:
  - **Precision mode** (`MultiPV = 1`, returning `PV #1`): active when advisor arrows, anti-draw, and humanized candidate selection do not require additional lines. With anti-draw enabled (the default), full-strength and blitz searches request at least `AntiDrawMultiPv` lines; the primary remains strict PV1 unless a conservative non-drawing alternative qualifies.
  - **Advisor mode (`Alt+H`)**: works independently of the pre-hint delay (`Alt+T`). With `FullStrength = true` or `Alt+T` off, the primary arrow is strict and non-random; anti-draw may replace a 0-CP or immediate-threefold PV1 only with a legal alternative that preserves the configured safety threshold. Alternative advisor arrows (`ShowAdvisorArrows`) continue to be displayed. With `FullStrength = false` and both `Alt+H` and `Alt+T` on, `HumanMoveSelector` selects within `HumanMaxCpLoss` (`0–300`) and applies the configured pre-hint delay; an actual anti-draw switch is pinned so randomization cannot override it.

## Hotkeys

| Hotkey | Action |
| --- | --- |
| `Alt + F` | Auto-detect board on screen (or save template patch in `Template` mode) |
| `Alt + 1` | Set upper-left board corner |
| `Alt + 2` | Set lower-right board corner |
| `Alt + 3` | Async smart start / full position rescan |
| `Alt + S` | Start / pause continuous analysis |
| `Alt + R` | Force immediate rescan and move calculation |
| `Alt + H` | Toggle advisor mode (`StealthHumanize`, independent of `Alt + T`) |
| `Alt + T` | Toggle pre-hint delay (`HumanPacingEnabled`) |
| `Alt + D` | Toggle X-Ray piece labels overlay (off by default) |
| `Alt + M` | Toggle piece recognizer (`ONNX` ↔ `Template`) live |
| `Alt + C` | Toggle side (White / Black) |
| `Alt + B` | Toggle Blitz / Rapid timing preset |
| `Alt + E` | Toggle full strength / `TargetElo` |
| `Alt + P` | Switch profile (1–3) |
| `Alt + V` | Hide / show overlay graphics (falls back to `Alt + X` if registration fails) |
| `Alt + 4` | Select piece class for manual template fix (`Template` mode) |
| `Alt + 5` | Reset calibration for active profile |
| `Alt + Q` | Quit (uses `MOD_NOREPEAT`; falls back to `Alt + F4` notice if registration fails) |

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
