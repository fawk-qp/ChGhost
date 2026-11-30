# Blitz Anti-Draw and Repetition Awareness Design

Date: 2026-11-30

## Intent

Reduce avoidable blitz draws against strong bots by giving Stockfish the real move history when it is reliably known, detecting immediate threefold repetitions locally, and selecting a safe non-drawing MultiPV alternative when doing so cannot materially damage the position. Improve blitz time usage without changing the board-recognition and quick-capture architecture.

## Current State

- Every search sends only `position fen <current-six-field-fen>`.
- `ChessHistoryTracker` derives counters and castling state from stable grids but does not retain UCI moves or repetition keys.
- Full-strength startup ignores the configured `EngineThreads` and scales to `ProcessorCount - 1`, capped at 12. `Move Overhead` is fixed at 15 ms. No Syzygy option is emitted.
- Blitz searches use fixed `MoveTimeBlitzMs`; rapid searches use fixed `MoveTimeRapidMs`.
- MultiPV parsing and candidate selection already exist, but candidates do not undergo repetition-aware selection.
- The result cache does not include move-history or repetition context.

## Goals

1. Add a dependency-free chess-rules component that can parse positions, generate legal moves, apply legal UCI moves, and create repetition keys.
2. Maintain a synchronized game-history session from stable, validated board updates.
3. Send `position startpos moves ...` or `position fen <initial-fen> moves ...` only for an intact chain; otherwise send bare current FEN.
4. Detect an immediate third occurrence before choosing a move.
5. Add opt-out anti-draw MultiPV selection for full-strength and blitz play with conservative evaluation thresholds.
6. Add bounded position-based blitz movetime adaptation and configurable engine overhead/thread/Syzygy options.
7. Preserve all existing candidate-selection behavior when history is unknown or anti-draw is disabled. History-aware UCI positioning is an independent feature and remains active whenever a reliable chain exists.

## Non-Goals and Anti-Goals

- No external chess or NuGet dependency.
- No game-clock integration or claim of guaranteed wins against Stockfish.
- No speculative penalty for every exchange or simplification; this change targets repetitions and zero-CP forced draws only.
- No weakening of quick-capture filtering, same-color lock, legality validation, stable-frame requirements, or log deduplication.
- No use of reconstructed history after a skipped or ambiguous board transition.
- No anti-draw choice that accepts a losing alternative merely to avoid a draw.
- No UI changes.

## Constraints

- Product code, comments, tests, and documentation are English. Existing Russian UI strings remain Russian.
- Existing tests must remain green, with new tests for all added behavior.
- The recognized current board remains authoritative. A local history mismatch must never throw into the analysis loop or block future searches.
- Changes should remain small, deterministic, and testable without a running Stockfish process.

## Approaches Considered

### 1. Local chess-rules module plus pure policy helpers — selected

Add legal move generation/application and repetition normalization in `Core/Chess`, keep synchronized history at the tracking boundary, and implement anti-draw and movetime as pure helpers. This avoids a new dependency, supports pinned en-passant correctness and legal-move counting, and allows fast unit tests. The cost is a carefully tested implementation of chess movement rules.

### 2. External chess library

This would reduce rules code but add a runtime dependency and require adapting its board model to the existing grids and FEN flow. Rejected by the explicit no-new-NuGet requirement.

### 3. Stockfish-only history and perft probes

Stockfish already understands chess rules, but it cannot provide the application with reliable repetition keys or select alternatives without local history. Extra `perft` searches would add latency and protocol state complexity in blitz. Rejected.

## Design

### Chess Rules and Repetition Keys

Add an immutable `ChessPosition` model containing the 8x8 grid, side to move, castling rights, en-passant target, halfmove clock, and fullmove number. Add FEN parsing/formatting and the standard initial position.

Add `ChessRules` with these operations:

- Enumerate legal moves, including castling, en passant, and `q/r/b/n` promotions.
- Apply a legal UCI move and return the resulting position; invalid or illegal input returns failure rather than throwing.
- Count legal moves after filtering moves that leave the moving side's king attacked.
- Produce a repetition key from placement, side, effective castling rights, and normalized en passant.
- Include an en-passant field in the repetition key only when at least one fully legal en-passant capture exists. A pseudo-legal capture exposed by a pin does not count.
- Update castling rights on king moves, rook moves, and captures of rooks on a1/h1/a8/h8.
- Remove the captured pawn for en passant and update all counters and promotion pieces correctly.

Reuse the existing attack detection where practical rather than creating conflicting attack semantics. Legal move generation must handle check evasions and pinned pieces by applying each candidate and validating the resulting king safety.

### Synchronized Game History

Add a `GameHistorySession` owned at the stable tracking boundary. It stores:

- The initial reliable position.
- The ordered UCI move chain.
- The current position.
- A map from normalized repetition key to occurrence count.
- A monotonically increasing reset/generation identifier for cache correctness.

The first stable validated position is a reliable root even when the app joins a game mid-board. `HistoryConfidence.Tracked` is not required. If the legacy tracker does not know the side to move, the existing `BuildFullFen` fallback (`!playAsBlack`) supplies it. This is a conservative local root: any later disagreement resets the chain.

For each stable validated full FEN:

1. An identical current position is a no-op.
2. If exactly one legal move transforms the stored current position into the recognized position, append that move and update repetition counts.
3. Otherwise reset the session to the recognized current position with occurrence count 1 and mark the UCI move chain empty. This includes skipped plies, impossible transitions, externally changed games, and any parse/rules mismatch.
4. Explicit board/game reset clears the session without affecting existing same-color or quick-capture state machines.

The position-command builder emits:

- `position startpos moves ...` when the reliable initial position is standard start and moves exist;
- `position startpos` for standard start without moves;
- `position fen <initial-six-field-fen> moves ...` for a reliable non-standard initial position with moves;
- `position fen <initial-six-field-fen>` for a reliable non-standard position without moves;
- `position fen <current-six-field-fen>` for a reset/desynchronized session or invalid history input.

The current full FEN is always supplied separately and validated. Replay synchronization compares placement, side to move, effective castling rights, and normalized legal en-passant availability. Halfmove/fullmove clocks are deliberately excluded because the legacy tracker freezes them for a mid-game root; raw non-capturable en-passant fields are also excluded because they do not affect repetition identity. Any positional disagreement causes bare-FEN fallback. UCI tokens and FEN fields are validated to prevent malformed commands. Engine calls remain bounded by the existing command locks, cancellation, and timeouts.

### Anti-Draw MultiPV Selection

Add settings:

- `AntiDrawEnabled = true`.
- `AntiDrawMultiPv = 3`, normalized to 1–6.

The feature is active only when `AntiDrawEnabled` and either `FullStrength` or blitz mode is active. Request at least `AntiDrawMultiPv` candidates, while preserving any larger advisor MultiPV request.

After Stockfish returns ordered candidates, a pure `AntiDrawMoveSelector` evaluates PV1 first:

- PV1 is drawish when its non-mate score is exactly 0 CP, or when applying its UCI move to the current position produces a key already seen twice.
- Repetition avoidance is considered only when PV1 is not losing (`EffectiveCp >= 0`) and the candidate move can be applied legally. Invalid candidates are ignored safely.
- For an equal-ish primary (below +60 CP), an alternative must not cause immediate threefold, must not itself be a 0-CP draw, and must have `EffectiveCp >= -35`.
- For a winning primary (`EffectiveCp >= +60`), an alternative must preserve at least +60 CP.
- Any alternative below -80 CP is always rejected. The stricter range-specific threshold still applies.
- Alternatives are considered in authoritative MultiPV order. If none qualifies, PV1 remains unchanged.

The chosen move becomes the primary recommendation before existing advisor/humanizer handling. Strict mode remains deterministic: it selects the anti-draw-adjusted primary, not a random alternative. When anti-draw changes PV1 in non-strict humanized blitz, that recommendation is pinned for the existing selector so the humanizer cannot re-sort or randomly override it; configured pacing and advisor-gap filtering still apply. If anti-draw keeps PV1, the existing strict/non-strict behavior is unchanged.

Log an anti-draw switch at most once for a unique position/history/chosen-move key. Do not change existing invalid-FEN or occlusion log deduplication.

### Blitz Movetime

Add a pure `BlitzMoveTimeCalculator`. Rapid timing remains unchanged.

For blitz, start from normalized `MoveTimeBlitzMs` and apply:

- Single legal move: use 25% of base, bounded to 10 ms through base.
- Opening through fullmove 6: use 50% of base, bounded to 10 ms through base, unless a critical extension applies. Opening/middlegame move numbers are used only for a chain rooted at standard start; a mid-game root with unknown move number receives no opening discount and no fullmove-based classification.
- Critical position: use 150% of base. Critical means a sharp white-perspective evaluation swing of at least 120 CP since the previous reliable search, a tactically rich middlegame (known fullmove 7–35, at least 20 pieces, and at least 25 legal moves), equivalent material/legal-move complexity when the move number is unknown, or a near endgame with at most 10 pieces.
- Critical extension overrides opening reduction. The result never exceeds the 150% base ceiling or 60 seconds and never falls below 10 ms.

Evaluation history stores the authoritative raw PV1 score before anti-draw or humanized selection. It is updated only after a fresh successful engine search, not on cache hits or positions skipped while waiting for the opponent, and is reset with the game/history session. Scores are normalized to white's perspective before calculating swings; mate scores use the existing effective-CP normalization. Because the current search score is unknown when its budget is selected, the calculator uses the most recent observed swing between the previous two fresh PV1 evaluations as the tactical signal for the next search; it does not run a second search merely to measure a swing. Missing previous evaluations or swings do not trigger an extension. Legal-move count comes from the new local rules module; if the current FEN cannot be parsed, use base time.

### Engine Options

- Respect configured `EngineThreads` in both strength modes. Default remains 4. Zero keeps auto behavior. Effective threads are additionally capped at `max(1, Environment.ProcessorCount / 2)` and existing configured bounds.
- Add `MoveOverheadMs = 40`, normalized to 0–1000, and emit `setoption name Move Overhead value <value>`.
- Add `SyzygyPath = ""`. Trim and reject NUL/newline-containing values during normalization. Emit `setoption name SyzygyPath value <path>` only when nonblank and `Directory.Exists` returns true. No directory is created.

### Cache and Integration

Extend the cache key with the exact position command and a history/repetition signature. The signature includes the history generation and occurrence state so identical current FENs from different or reset histories cannot reuse an anti-draw-selected result incorrectly. Computed movetime and effective MultiPV remain part of the key.

Keep `TrackingUpdate` and the six-field FEN contract unchanged. The history session consumes the validated full FEN at the `MainWindow` commit boundary. Keep all current capture gates, same-color lock ordering, king repair, quick-capture logic, human delays, and advisor-arrow behavior intact. Blitz may fetch a one-line candidate list solely to retain raw PV1 evaluation for the next timing decision; when advisor/anti-draw selection is inactive, the primary and pacing path remain the existing precision behavior.

## Testing

Add focused unit tests for:

1. Legal move application and generation: king/rook moves, rook capture on each original corner, castling legality, checks, pins, single legal move, en passant including pinned illegal capture, all promotion pieces, and illegal UCI rejection.
2. Repetition keys: clocks ignored, side/castling included, irrelevant en passant normalized away, and legal en passant retained.
3. History: repeated positions counted, identical frames deduplicated, legal UCI chain built, non-standard initial FEN supported, and ambiguous/desynchronized transitions reset safely.
4. Position commands: standard and FEN-based history, exact move ordering, and bare-FEN fallback.
5. Anti-draw: PV2 selected over an immediate third repetition or 0-CP PV1; winning advantage preserved; PV2 rejected below thresholds; losing or illegal alternatives never selected.
6. Movetime: only legal move, opening reduction, middlegame/evaluation/endgame extension, perspective conversion, bounds, and unchanged rapid behavior.
7. Startup options: configured threads capped by half the processors, overhead emitted, and valid/missing Syzygy paths handled.
8. Cache invalidation on position-history or repetition-context changes.
9. Full existing suite and available Stockfish integration smoke test.

## Rollout and Verification

Implement test-first in small slices: rules/repetition, history/UCI command, anti-draw/cache, timing/options, then UI-boundary wiring. Run targeted tests after each slice and finish with `dotnet test -c Release --nologo`. Report changed files, settings defaults, and exact test totals. No git commit is included.
