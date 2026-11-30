# Blitz Anti-Draw and Repetition Awareness Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** Add safe move-history UCI searches, exact repetition awareness, conservative anti-draw MultiPV selection, and adaptive blitz timing without new dependencies or changes to recognition safeguards.

**Architecture:** A dependency-free chess model/rules module feeds a synchronized history session and pure policy helpers. `MainWindow` supplies stable validated FENs to history, passes an exact position command and history signature to the engine/cache, and pins an anti-draw primary only when the conservative selector switches PV1.

**Tech Stack:** C# / .NET 10, WPF, Stockfish UCI, xUnit, no new packages.

**Spec:** `docs/superpowers/specs/2026-11-30-blitz-anti-draw-design.md`

## Global Constraints

- Product code, comments, tests, and documentation are English; existing Russian UI strings remain Russian.
- Do not add NuGet dependencies.
- Do not change quick-capture filters, same-color lock, stable-grid repair, or existing log deduplication behavior.
- Any history mismatch falls back to `position fen <current_fen>` without escaping into the scan loop.
- Anti-draw never selects an alternative below the configured conservative thresholds.
- Do not run git mutations or create commits.

## Review Focus

- A pinned en-passant capture must not make en passant significant for repetition; pin this in Task 1 tests.
- A skipped pair of plies must reset history rather than synthesize moves; pin this in Task 2 tests.
- Identical FENs from different history generations must not share cached selected moves; pin this in Task 4 tests.
- Black-to-move evaluations must be sign-normalized before measuring a swing; pin this in Task 5 tests.
- Mid-game roots with frozen legacy clocks must not receive the opening discount or fail replay due to counter mismatch; pin this in Tasks 2 and 5 tests.

---

### Task 1: Chess Position, Legal Rules, and Repetition Keys

**Files:**
- Create: `Core/Chess/ChessPosition.cs`
- Create: `Core/Chess/ChessRules.cs`
- Test: `ChGhost.Tests/ChessRulesTests.cs`

**Interfaces:**
- Produces: `ChessPosition` with `Grid`, `WhiteToMove`, `CastlingRights`, `EnPassantTarget`, `HalfmoveClock`, `FullmoveNumber`, `PieceCount`, `StandardStartFen`, `TryParse(string, out ChessPosition?)`, and `ToFen()`.
- Produces: `ChessRules.GetLegalMoves(ChessPosition): IReadOnlyList<string>`, `TryApplyMove(ChessPosition, string, out ChessPosition?): bool`, `GetRepetitionKey(ChessPosition): string`, and `HasSamePosition(ChessPosition, ChessPosition): bool` using normalized repetition identity.

- [x] **Step 1: Write failing FEN and basic movement tests**
  Cover standard-start roundtrip, 20 initial legal moves, malformed FEN rejection, side-to-move updates, and illegal UCI rejection.

- [x] **Step 2: Write failing special-rule tests**
  Cover legal/illegal castling through check, `q/r/b/n` promotion, en-passant pawn removal, and legal move counts in check and pin positions, including a position with exactly one legal move.

- [x] **Step 3: Write failing castling-rights and repetition-key tests**
  Parameterize rook captures on a1/h1/a8/h8, king/rook moves, clocks excluded from repetition identity, side/castling included, irrelevant en passant normalized to `-`, legal en passant retained, and pinned en passant normalized away.

- [x] **Step 4: Run the new tests and verify failure**
  Run: `dotnet test -c Release --nologo --filter ChessRulesTests`
  Expected: compilation failure because the new types do not exist.

- [x] **Step 5: Implement the minimal chess model and rules**
  Parse and emit six-field FEN, generate pseudo-legal moves, then filter by own-king safety using `FenLegalityValidator.IsSquareAttacked`. Handle castling transit squares explicitly and update counters/rights in one apply path. Normalize en passant by checking for a fully legal en-passant move.

- [x] **Step 6: Run Task 1 tests and then the full suite**
  Run: `dotnet test -c Release --nologo --filter ChessRulesTests`
  Expected: all Task 1 tests pass.
  Run: `dotnet test -c Release --nologo`
  Expected: existing 267 tests plus Task 1 tests pass.

### Task 2: Synchronized History and UCI Position Commands

**Files:**
- Create: `Core/Tracking/GameHistorySession.cs`
- Create: `Core/Engine/UciPositionCommandBuilder.cs`
- Modify: `Core/Contracts/IChessEngine.cs`
- Modify: `Core/Engine/StockfishEngine.cs`
- Test: `ChGhost.Tests/GameHistorySessionTests.cs`
- Test: `ChGhost.Tests/StockfishEngineTests.cs`

**Interfaces:**
- Consumes: Task 1 `ChessPosition` and `ChessRules`.
- Produces: `GameHistorySession.Update(string): void`, `Reset(): void`, `Current`, `Initial`, `Moves`, `Generation`, `IsRootedAtStandardStart`, `GetOccurrenceCount(ChessPosition): int`, `WouldCauseThreefold(ChessPosition, string): bool`, `BuildPositionCommand(string): string`, and `CacheSignature: string`.
- Produces: `UciPositionCommandBuilder.Build(string currentFen, ChessPosition? initial, IReadOnlyList<string>? moves): string` with replay verification and bare-FEN fallback.
- Extends engine calls with optional `string? positionCommand = null` after the existing cancellation-token parameter; old callers remain valid.

- [x] **Step 1: Write failing history tests**
  Cover knight-return repetitions, occurrence counts 1/2/3, unchanged-frame deduplication, standard and mid-game roots, safe reset after ambiguous two-ply changes, explicit reset, and no exception for malformed history updates.

- [x] **Step 2: Write failing position-command tests**
  Assert exact `position startpos moves ...`, `position fen <root> moves ...`, root-only commands, current-FEN fallback for invalid moves/replay mismatch, and mid-game replay success despite frozen halfmove/fullmove clocks.

- [x] **Step 3: Run Task 2 tests and verify failure**
  Run: `dotnet test -c Release --nologo --filter "GameHistorySessionTests|StockfishEngineTests"`
  Expected: failure because history and command-builder types are absent.

- [x] **Step 4: Implement history and command building**
  On update, accept an identical normalized position, otherwise find exactly one legal transition whose normalized result matches. On any ambiguity/mismatch, increment `Generation`, anchor at current FEN, clear moves, and reset occurrence counts to 1. Build cache signatures from generation, initial FEN, ordered moves, and current occurrence state. Validate optional engine position commands against control characters and use bare FEN when absent/invalid.

- [x] **Step 5: Run Task 2 and regression tests**
  Run: `dotnet test -c Release --nologo --filter "GameHistorySessionTests|StockfishEngineTests"`
  Expected: all targeted tests pass, including existing FEN rejection and integration tests.

### Task 3: Configurable Engine Resources and Startup Options

**Files:**
- Modify: `Core/Models/AppSettings.cs`
- Modify: `Core/Engine/StockfishEngine.cs`
- Test: `ChGhost.Tests/SettingsStoreTests.cs`
- Test: `ChGhost.Tests/StockfishEngineTests.cs`

**Interfaces:**
- Produces settings: `AntiDrawEnabled = true`, `AntiDrawMultiPv = 3`, `MoveOverheadMs = 40`, `SyzygyPath = ""`; existing `EngineThreads = 4` remains authoritative in both strength modes.

- [x] **Step 1: Write failing settings tests**
  Assert defaults, JSON roundtrip, `AntiDrawMultiPv` clamped to 1–6, `MoveOverheadMs` clamped to 0–1000, and blank/control-character Syzygy paths normalized to empty.

- [x] **Step 2: Write failing startup-option tests**
  Assert full-strength uses configured threads, all modes cap at `max(1, processorCount / 2)`, zero remains auto before that cap, overhead 40 is emitted, and Syzygy is emitted only for an existing directory.

- [x] **Step 3: Run Task 3 tests and verify failure**
  Run: `dotnet test -c Release --nologo --filter "SettingsStoreTests|StockfishEngineTests"`
  Expected: new assertions fail; existing full-strength thread expectations are updated to the approved configured/capped contract rather than preserving the old auto-scaling behavior.

- [x] **Step 4: Implement normalization and startup options**
  Add defaults to both initializers, normalize values, cap effective threads using the supplied processor count, and emit `Move Overhead` plus conditional `SyzygyPath` without creating directories.

- [x] **Step 5: Run Task 3 tests**
  Run: `dotnet test -c Release --nologo --filter "SettingsStoreTests|StockfishEngineTests"`
  Expected: all targeted tests pass.

### Task 4: Conservative Anti-Draw Selection and Cache Context

**Files:**
- Create: `Core/Engine/AntiDrawMoveSelector.cs`
- Modify: `Core/Engine/EngineResultCache.cs`
- Test: `ChGhost.Tests/AntiDrawMoveSelectorTests.cs`
- Test: `ChGhost.Tests/EngineResultCacheTests.cs`

**Interfaces:**
- Consumes: Task 1 positions/rules and Task 2 history.
- Produces: `AntiDrawDecision` with `Candidates`, `Switched`, `OriginalUci`, and `SelectedUci`.
- Produces: `AntiDrawMoveSelector.Select(IReadOnlyList<CandidateMove>, ChessPosition, GameHistorySession): AntiDrawDecision`.
- Extends cache keys with `PositionCommand` and `HistorySignature` while keeping the existing `BuildKey` parameters valid through optional trailing arguments.

- [x] **Step 1: Write failing anti-draw tests**
  Cover PV2 instead of immediate threefold, PV2 instead of 0-CP PV1, -35 CP equal-position boundary, +60 CP winning-position requirement, hard rejection below -80 CP, drawish/repeating alternatives skipped, losing PV1 untouched, illegal candidates ignored, and original order retained when no switch qualifies.

- [x] **Step 2: Write failing cache tests**
  Assert position-command or history-signature changes invalidate a cached result while identical context hits.

- [x] **Step 3: Run Task 4 tests and verify failure**
  Run: `dotnet test -c Release --nologo --filter "AntiDrawMoveSelectorTests|EngineResultCacheTests"`
  Expected: failure because anti-draw and new cache context do not exist.

- [x] **Step 4: Implement the selector and cache fields**
  Inspect candidates in authoritative order. Only switch from a non-losing drawish PV1; require a legal non-repeating, nonzero-CP alternative at the specified threshold. Put the selected candidate first and reindex only when switched, preserving every candidate for advisor handling. Add exact command/history context to cache equality.

- [x] **Step 5: Run Task 4 and cache regression tests**
  Run: `dotnet test -c Release --nologo --filter "AntiDrawMoveSelectorTests|EngineResultCacheTests|HumanMoveSelectorTests"`
  Expected: all targeted tests pass.

### Task 5: Blitz Movetime Calculator

**Files:**
- Create: `Core/Engine/BlitzMoveTimeCalculator.cs`
- Test: `ChGhost.Tests/BlitzMoveTimeCalculatorTests.cs`

**Interfaces:**
- Produces: `BlitzMoveTimeCalculator.Calculate(AppSettings, bool isBlitz, ChessPosition, int legalMoveCount, int? reliableFullmoveNumber, int? lastEvaluationSwingCp): int`.
- Produces: `BlitzMoveTimeCalculator.ToWhitePerspective(CandidateMove, bool whiteToMove): int` using `EffectiveCp` and side-to-move sign.

- [x] **Step 1: Write failing calculator tests**
  Assert rapid is unchanged, blitz base with no signals, one legal move gives 25%, standard-root opening through move 6 gives 50%, mid-game root (`null` fullmove) gets no opening discount, critical complex middlegame/endgame/observed swing gives 150%, critical overrides opening, and bounds are 10 ms through 60 seconds.

- [x] **Step 2: Write failing evaluation-perspective tests**
  Assert equal white-perspective scores produce no swing across opposite sides to move and mate scores use `EffectiveCp`.

- [x] **Step 3: Run Task 5 tests and verify failure**
  Run: `dotnet test -c Release --nologo --filter BlitzMoveTimeCalculatorTests`
  Expected: compilation failure because the calculator is absent.

- [x] **Step 4: Implement the pure calculator**
  Apply the exact spec percentages and thresholds with integer arithmetic, critical-over-opening precedence, and final clamping. Unknown fullmove still permits material/legal-move complexity and endgame signals.

- [x] **Step 5: Run Task 5 tests**
  Run: `dotnet test -c Release --nologo --filter BlitzMoveTimeCalculatorTests`
  Expected: all calculator tests pass.

### Task 6: Stable-Board Wiring, Documentation, and Full Verification

**Files:**
- Modify: `MainWindow.xaml.cs`
- Modify: `README.md`
- Modify: `docs/superpowers/specs/2026-11-30-blitz-anti-draw-design.md` only if implementation clarifies a contract
- Test: `ChGhost.Tests/HotkeyAndRecognizerModeTests.cs` or a focused new policy test only if wiring extracts a pure decision

**Interfaces:**
- Consumes all prior task interfaces without changing `BuildFullFen`, `HumanMoveSelector`, recognition filters, or UI strings.

- [x] **Step 1: Add a failing integration-policy test where practical**
  Pin effective MultiPV = max(existing request, AntiDrawMultiPv) only when anti-draw is active and full-strength/blitz applies, plus pinning only after an actual anti-draw switch. Extract a tiny pure helper only if this avoids untested branching; do not instantiate WPF windows in tests.

- [x] **Step 2: Wire history after final stable-position validation**
  Update history only after `ValidateTrackingBeforeCommit` succeeds and before opponent-wait returns. Reset history, prior evaluations, and anti-draw log keys in `ResetBoardTracking`. If `Generation` changes, clear evaluation-swing state. Leave early recognition/quick-capture/same-color paths untouched.

- [x] **Step 3: Wire timing, engine commands, anti-draw, and cache**
  Calculate legal count and reliable fullmove from the session, use the last observed white-perspective swing, and pass the position command/history signature into engine and cache. Anti-draw always uses candidates when active. Store raw authoritative PV1 evaluation after fresh searches only. Pin humanized selection only when the selector switched; otherwise preserve existing behavior. Deduplicate anti-draw logs by history signature/original/selected move.

- [x] **Step 4: Update English documentation**
  Document the four new settings, configured/capped thread semantics, history fallback, anti-draw thresholds, and adaptive blitz timing in `README.md`.

- [x] **Step 5: Run the entire suite**
  Run: `dotnet test -c Release --nologo`
  Expected: all original and new tests pass with zero skipped/failures; record the exact total.

- [x] **Step 6: Inspect the final diff**
  Run: `git status --short` and `git diff --check`
  Expected: only intended files changed and no whitespace errors. Report changed files, new setting defaults, and exact test results. Do not commit.
