# Instant Bullet & Blitz Pipeline Design

Date: 2026-12-04

## Intent

Minimize end-to-end latency in ChGhost from the moment the opponent's move appears on the board until the move arrow renders, while preserving or improving tactical depth in bullet and blitz. No UI layout redesign or new NuGet dependencies are introduced.

## Bottlenecks Addressed

1. **Polling & Debounce Latency**: `ScanIntervalBlitzMs` defaulted to 120 ms (clamped at 50 ms minimum), `OnnxBoardRecognizer` ran full 64-tile refreshes every 24 ticks even on static boards, `TemplateRecognizer` had no frame diffing, `IsBitmapLikelyBlankBlack` used 64 `GetPixel` calls, and `GameStateTracker` enforced a 220 ms `DefaultMinTransitionDwell` on top of 3 stable frames (~300 ms average detection latency).
2. **All-or-Nothing Search Rendering**: No preliminary arrow was emitted before Stockfish finished its full `movetime`, even though depth 10+ is typically reached in 10–40 ms.
3. **Wasted Opponent Think Time**: `bestmove ... ponder <move>` was ignored while Stockfish sat idle during the opponent's clock.
4. **Always-On MultiPV**: `AntiDrawEnabled` forced `MultiPV >= AntiDrawMultiPv` on every move of every blitz/full-strength game, throttling PV1 depth even when no draw or repetition risk existed.

## Design

### 1. Fast Board Change Detection & Blitz Debounce

- Add `BoardFrameChangeDetector` (`Core/Vision/BoardFrameChangeDetector.cs`) before recognizer execution:
  - Samples a compact interior 4×4 RGB grid across all 64 squares (1,024 points) via `LockBits` (`Stride`-aware for `Format24bppRgb` and `Format32bpp*`), avoiding full-frame copies, GDI resize, `BoardPresenceChecker`, and ONNX inference when the board is static.
  - Compares against a confirmed baseline sample **only** when that baseline was confirmed with `LastBoardVisible == true` and sufficient confidence (`>= ScanStabilityGuard.DefaultMinConfidenceThreshold`), ensuring gradual drift is still caught and occluded/blurry boards are never skipped.
  - Supports reusing a high-confidence pending frame's `BoardRecognitionResult` across identical debounce frames when `GameStateTracker` is settling.
- Replace the 64 `Bitmap.GetPixel` calls in `MainWindow.IsBitmapLikelyBlankBlack` with a single `LockBits` read.
- Lower `AppSettings.ScanIntervalBlitzMs` default from `120` to `35` ms (clamp `20..10_000` ms).
- Add `GameStateTracker.BlitzMinTransitionDwell` = `65` ms alongside `DefaultMinTransitionDwell` = `220` ms (preserving rapid mode and existing test defaults). At 35 ms ticks and `RequiredStableFrames = 3`, three identical frames arrive at `0, 35, 70` ms and confirm directly on frame 3 without an artificial 4th tick, while 1–2 intermediate animation frames are still filtered.

### 2. Generation-Safe Streaming PV

- New `AppSettings` options: `StreamingPvEnabled` (default `true`), `StreamingMinDepth` (default `10`, clamp `1..40`), `StreamingUiThrottleMs` (default `40`, clamp `0..1000`).
- Extend `CandidateMove` with optional `string? PonderUci = null` parsed from `pv[1]`, and parse `bestmove <move> ponder <ponderMove>` into `EngineSearchResult`.
- `StockfishEngine` emits `info` PV updates non-blockingly during `WaitForLineAsync` so the bounded stdout channel (`4096` lines) is never stalled.
- Add `StreamingArrowGate` (`Core/Engine/StreamingArrowGate.cs`):
  - Protected by monotonic `generationId` and `CancellationToken`; UI dispatch re-validates `generationId`, `_activeFen`, and non-committed state.
  - Respects `HumanPacingEnabled` when `useMultiPv && !forceCalculate`.
  - Requires `MultiPvIndex == 1` and `Depth >= StreamingMinDepth`.
  - Uses an immutable repetition snapshot (`TwiceSeenRepetitionKeys`) + `ChessRules.TryApplyMove` to suppress immediate threefold repetitions when `AntiDrawEnabled` is active and `EffectiveCp >= 0`.
  - Draws immediately on the first valid candidate and throttles subsequent best-move switches by `StreamingUiThrottleMs` (skipping redundant redraws when the best move has not changed).

### 3. Speculative Ponder & Atomic Handover

- New `AppSettings` option: `PonderEnabled` (default `true`).
- Add `PonderMoveResolver` (`Core/Engine/PonderMoveResolver.cs`):
  - If the chosen move matches Stockfish's authoritative `bestmove`, uses `ponderMove` from `bestmove ... ponder <p1>` (falling back to PV1's `pv[1]`).
  - If `AntiDrawMoveSelector` or `HumanMoveSelector` switched to another candidate (e.g., `PV2`), uses that chosen candidate's `pv[1]` validated as legal by `ChessRules.TryApplyMove`, or skips ponder if none exists.
- When entering `IsWaitingForOpponent == true` and the actual board matches the expected post-move position, launch a bounded background ponder (`go movetime <ponderBudgetMs>`, `clamp(max(predictedMoveTimeMs, 600), 200, clamp(max(2000, predictedMoveTimeMs), 200, 5000))`) without holding `_isScanning = true`, so 35 ms scanning stays uninterrupted.
- `StockfishEngine` synchronization protocol:
  - Explicit `SearchLifecycleState` (`Idle`, `Preparing`, `Searching`, `Stopping`) guarded by `_stdinLock`.
  - Cancelling `CancellationToken` during `Preparing` (before `go` is flushed) cleanly drains any pending `readyok` if needed, returns to `Idle`, and releases `_commandLock` without sending `stop` or killing the process.
  - `go` transition to `Searching` and cancellation registration prevent `stop` before `go`.
  - Active `Searching` cancellations send `stop` idempotently once and drain `bestmove` before releasing `_commandLock` (killing only if drain exceeds 500 ms).
  - Atomic handover between `ExecutePonderSessionAsync`, `SpeculativePonderCache`, and `SearchOrAdoptPonderAsync`:
    - On **cache hit** (ponder already finished): 0 ms engine latency, then runs `RecordRawPv1Evaluation`, `LazyAntiDraw`, `AntiDrawMoveSelector`, and `HumanMoveSelector`.
    - On **ponder adopt** (ponder in flight with matching `PositionCommand` & `MultiPV`): immediately feeds `LatestPv1` (if `>= StreamingMinDepth`) through `StreamingArrowGate`, sends immediate `stop` if `elapsed >= neededMoveTimeMs` (or schedules `StopSearchCts` at `remainingMs`), awaits `bestmove`, then runs the full post-search pipeline.
    - On **ponder miss**: cancels `AbortCts` -> immediate `stop` + drain -> foreground runs cleanly with warm TT.
  - `UnloadIfIdleAsync` skips unloading while ponder is actively searching and works normally once the bounded ponder finishes and idle time reaches `EngineIdleUnloadSeconds`.

### 4. Lazy MultiPV Anti-Draw

- New `AppSettings` option: `LazyAntiDrawMultiPv` (default `true`).
- Keep `AntiDrawMoveSelector.GetRequestedMultiPv` and `GetEffectiveMultiPv` contracts intact; add `GetInitialMultiPv` and `ShouldExpandAntiDrawMultiPv`:
  - Base search runs in `MultiPV = 1` whenever `humanizerActive == false` (or `MultiPvCount` when `humanizerActive == true`).
  - Re-search with `MultiPV = AntiDrawMultiPv` (budget `clamp(moveTimeMs / 2, 50, 250)` ms over warm TT) triggers only when `EffectiveCp >= 0` and either `WouldCauseThreefold`, `GetOccurrenceCount(position) >= 2`, `ScoreCp == 0`, or (`ScoreCp <= 10 && GetOccurrenceCount(position) >= 1`).

## Testing & Verification

Add unit tests covering `BoardFrameChangeDetector`, `GameStateTracker` 65 ms blitz dwell, `StreamingArrowGate` (depth, throttle, generation safety, threefold filtering), `StockfishEngine` `Preparing` cancellation / `bestmove ponder` parsing / `PonderAdopt` / `Stop` synchronization, `PonderMoveResolver` for `PV2` switching, `SpeculativePonderCache`, `AntiDrawMoveSelector` lazy expansion, and updated `SettingsStore` / `EngineResultCache` tests. Verify with `dotnet test -c Release --nologo` and `git diff --check`.
