# Plan: Target HFR early stop, step refinement, backlash-safe final approach

Implements `docs/target-hfr-early-stop-design.md` (read it first; section numbers below refer to it).
Per `CLAUDE.md`: clear context before executing, run `dotnet test Joko.NINA.Plugins/Joko.NINA.Plugins.sln -c Debug --nologo`
after every phase, never skip or weaken a test, feature branch `ghilios/target-hfr-early-stop`, PR to `develop`.

Every phase leaves the feature **off by default** (`TargetHfr = 0`) and the existing suite green. With the feature
off, move history and results must stay byte-identical to today; that is the standing regression guard.

All paths are under `Joko.NINA.Plugins/Joko.NINA.Plugins.HocusFocus/` unless noted.

## Phase 0: Audit (no code)

Resolve the one open implementation risk from §3 before writing engine code.

1. List every consumer of `AutoFocusRegionState.Fittings` / `FinalFocusPoint` on the completion path and decide
   what each does when there is no usable fit: `OnCompleted`, `AutoFocusResult` construction in `RunImpl`,
   `HocusFocusVM` (`AutoFocusEngine_Completed`, `firstRegion.Fittings`, `e.Fittings.*`, ~`:1150`, `:1200`,
   `:1291`), `HocusFocusReport` (~`:130`, already null-tolerant: `hyperbolicFitting?.…`), the chart controls, and
   the sequence instruction in `SequenceItems/`.
2. Define the early-stop result shape. Decided: live fits stay as today (the chart keeps building the curve), but
   **no final fit runs** after a stop. `Fittings` then hold the last live fits, possibly empty with fewer than 3
   points, and are not the source of the result. Set `FinalFocusPoint = (position, HFR)` explicitly, and add
   `StopReason` (`Fitted` | `TargetReached`) to the Completed event args and to `AutoFocusResult`. For each
   consumer in step 1, state how it behaves with empty fittings, and whether it assumes the fit minimum equals
   the final position (it must not, for a `TargetReached` run).
3. Write the findings as a short addendum at the bottom of the design doc.

**Exit:** each consumer has a stated behavior; nothing is left as "probably fine".

## Phase 1: Options plumbing and UI (four options, no behavior)

Follow `.claude/docs/options-system.md` and `plans/af-reverse-initial-direction-plan.md` exactly.

| Option | Type | Default | Validation |
|---|---|---|---|
| `TargetHfr` | double | 0 | finite, `>= 0` |
| `TargetHfrTolerancePercent` | double | 3.0 | finite, 0.5 – 50 |
| `TargetHfrRefineZonePercent` | double | 10.0 | finite, 0 – 100 |
| `TargetHfrRefineStepFactor` | double | 0.5 | finite, 0.1 – 1.0 |

Setters **throw** on out-of-range (like `OutlierRejectionConfidence`), they do not clamp.

1. `Interfaces/IAutoFocusOptions.cs`: four properties.
2. `AutoFocus/AutoFocusOptions.cs`: backing fields, `GetValueDouble(nameof(...), default)` in `InitializeOptions`,
   properties with `SetValueDouble` + `RaisePropertyChanged`, resets in `ResetDefaults`.
3. `Interfaces/IAutoFocusEngine.cs`, `AutoFocusEngineOptions`: the same four properties, **default 0 / defaults above**.
   `GetOptions` (`AutoFocusEngine.cs:~3017`) must **not** copy them (opt-in per call site, §1).
4. `Tests/Inspection/FakeSensorModelOptions.cs`: add the four properties (it implements `IAutoFocusOptions`).
5. `Resources/OptionsDataTemplates.xaml`:
   - Four tooltip `TextBlock`s next to `ReverseInitialDirection_Tooltip` (~`:540`), keys
     `<PropertyName>_Tooltip`.
   - Four new rows after row 17 (the AutoFocus options grid, ~`:963`–`:979`): append four `RowDefinition`s, then a
     label + `ninactrl:UnitTextBox` per option with a `DoubleRangeRule` (min/max as in the table).
     Units: "HFR", "%", "%", "x". Group them visually under one small "Target HFR" caption.
   - Tooltip text: state what 0 means, what the tolerance is relative to, and that the step factor 1.0 disables refinement.
6. Not added to the replay snapshot (`AutoFocusOptionsSnapshot` / mapper); the per-run report already serializes
   `HocusFocusAutoFocusOptions`.

**Tests** (`Tests/AutoFocus/AutoFocusOptionsTests.cs`): defaults, round-trip through the accessor, each range
boundary accepted and just-outside rejected, NaN/Infinity rejected, `ResetDefaults`.
Add the UI guard if one exists for "every option has a control" (grep the existing options tests for it).

**Exit:** suite green; Options page shows the four controls; nothing else changes.

## Phase 2: Early stop in the blind walk (§3)

All in `AutoFocus/AutoFocusEngine.cs`. `AutoFocusState` gains `double? EffectiveTargetHfr` (run-local, mutable).

1. Pure helpers, `internal static`, unit-testable without a harness (mirrors `ShouldReverseDirection`):
   - `bool IsTargetReached(double measure, double targetHfr, double tolerancePercent)`:
     `targetHfr > 0 && measure > 0 && measure <= targetHfr * (1 + tol/100)`. `measure == 0` is never a hit.
   - `bool IsTargetModeActive(AutoFocusEngineOptions o)`: `TargetHfr > 0 && FocuserOffset == 0 && AutoFocusMethod == STARHFR`.
     Log a one-time warning when `TargetHfr > 0` but `FocuserOffset != 0`.
2. `InitializeState` / `RunAutoFocus`: seed `EffectiveTargetHfr = options.TargetHfr` when active.
3. **Initial-position shortcut.** In `StartBlindFocusPoints`, after the initial-HFR wait, if target mode is active and
   region 0's `InitialHFR` satisfies `IsTargetReached`, accept at the current position and return without moving.
   (Only when `ValidateHfrImprovement` is on, since that is what measures the initial frame.)
4. **Serialize analysis** when target mode is active: after each `StartAutoFocusPoint` in the seed loop, the walk
   steps and the two bracket fill-in loops, `await Task.WhenAll(state.AnalysisTasks)`, then read the pooled
   measurement for that position from `firstRegionState.MeasurementsByFocuserPoint` under `SubMeasurementsLock`.
   Mode off: no new awaits (byte-identical).
5. **Accept.** On a hit, record `AcceptedPosition` + `AcceptedMeasurement` on `AutoFocusState`, set the region-0
   `FinalFocusPoint` and `FinalHFR` (Phase 0 shape), and unwind the walk. Use a small private return type /
   flag rather than an exception, so the retry loop is untouched.
6. **No final fit on accept.** When accepted, `ValidateCalculatedFocusPosition` takes a dedicated early path that
   never calls `ApplyFinalSymmetricWindow`, `SelectBestHyperbolicModel`, `CalculateFinalFocusPoint`,
   `ComputeLeaveOneOutStability`, the R² / reduced-χ² gates or the out-of-bounds check. It skips the move and the
   extra validation exposure, but still runs `EvaluateHfrImprovement(Initial, Final)` and `OnCompleted` so failure
   handling (restore initial position) behaves exactly as today. Emit `StopReason = TargetReached`.
   The live per-point fits (`FocusPointMeasurementAction` -> `UpdateCurveFittings`) are left **unchanged**.
7. Logging: one `Logger.Info` line on accept with position, HFR, target, threshold, and frames used.

**Tests** (`AutoFocusEngineSweepBatteryTests.cs`, using `SweepHarness` + `MovingFocuserMediator.MoveHistory`):
feature off identical to a pre-change recording; initial already within threshold, zero moves; accept on a seed
point, a left-walk point, a right-fill point, and no moves after the hit; `Measure == 0` not a hit; tolerance edge
(exactly at threshold accepts, just above does not); `FocuserOffset != 0` falls back to the normal path;
`ValidateHfrImprovement` regression still fails an accepted-but-worse point; multi-region run (Inspector shape)
unaffected because the opt-in is not set. No-final-fit guarantees: an early stop invokes none of the window /
model-selection / final-focus-point / LOO / quality-gate paths (a counter or seam on the region state); the
final position and HFR equal the accepted measurement, not the live curve's minimum; live fits during a
target-mode walk match a target-mode-off run on the same points.

**Opt-in call site.** `AutoFocus/HocusFocusVM.cs:~1003`: after `GetOptions`, set the four target options from
`autoFocusOptions` (next to `ApplyFrameReviewOptions(options)`). No other caller changes. Add a test asserting
`GetOptions()` leaves `TargetHfr == 0` (regression guard for Inspector / Tilt / Optimizer / replay).

**Exit:** suite green; a harness run with a target above the curve minimum stops early with the expected move history.

## Phase 3: Step refinement (§3a)

1. Pure helper `internal static int ChooseStep(double? frontierHfr, double target, double zonePercent, double factor, int stepSize)`:
   `fineStep = max(1, round(stepSize * factor))` when `0 < frontierHfr <= target * (1 + zone/100)` and
   `factor < 1` and `zone > tolerance`; else `stepSize`. Log once if `zone <= tolerance`.
2. Replace the three `± stepSize` expressions in `StartBlindFocusPoints` (seed loop, left/right walk steps, the two
   fill-in loops) with `ChooseStep(...)`, reading the HFR of the frontier point (`leftMostPosition` /
   `rightMostPosition`) from `MeasurementsByFocuserPoint`. Only when target mode **and** refinement are active.
3. **Seed loop becomes position-driven** when refinement is on: step toward `initial ∓ step` until reached, each
   step chosen by `ChooseStep`. When refinement is off, keep the existing count-driven loop untouched.
4. **Trend completeness**: with refinement on, `leftTrendComplete` / `rightTrendComplete` also require the side's
   span `>= (offsetSteps - 1) * stepSize`. Uniform spacing makes this equal to today's rule.
5. Never reverse on a fine step (no new direction logic; assert in a test).
6. The symmetric window, overshoot distance and `ComputeSweepPositions` keep the nominal `stepSize`.

**Tests**: factor 1.0 and zone 0 give identical move history to Phase 2; step shrinks inside the zone and returns to
coarse outside it; a steep V whose accept window is narrower than one step is hit only with refinement on; no
fine step reverses direction; the span rule (many fine points do not complete a side early, and the final fit
still has arm points); seed loop reaches `initial ∓ step` with and without a zone entry; zone <= tolerance is inert
with one warning.

**Exit:** suite green; refinement scenario test passes and the off-path recordings are unchanged.

## Phase 4: Fallback approach, verification and the single repeat (§4)

0. No fit changes are needed here: live fits are unchanged, so the existing fit block, quality gates, window,
   model selection and final focus point run exactly as today before the new approach logic below.
1. Pure helper `internal static (int? Overshoot, int Final) PlanFinalApproach(int current, int fitted, int approachSign, int overshoot, int min, int max)`:
   returns a direct move when `current` is already on the far side of `fitted` by `>= overshoot` in the approach
   direction; otherwise an overshoot waypoint then `fitted`. Clamp to `[min, max]`; if the overshoot side is out
   of range, return direct and let the caller log it.
   `approachSign = ReverseInitialDirection ? +1 : -1`;
   `overshoot = max(stepSize, BacklashIn, BacklashOut)` from `profileService.ActiveProfile.FocuserSettings`.
2. In `ValidateCalculatedFocusPosition`, replace the single `MoveFocuser(moveTarget)` with the planned sequence
   **only when target mode is active**. Out-of-bounds clamping logic stays as is.
3. Always take the verification frame in target mode (even with `ValidateHfrImprovement` off). Keep the existing
   `StartAutoFocusPoint(..., FinalHFRMeasurementAction, true, ...)`.
4. Compute `Hmin = region0.FinalFocusPoint.Y` and `T' = Hmin`. If `FinalHFR > T' * (1 + tol/100)` and the retry is
   unused, set `LastFailureMode = AutoFocusFailureMode.TargetNotReached`, `LastCalculatedFocusPoint = calculated point`,
   `EffectiveTargetHfr = T'`, and return false.
5. `ShouldRetryFromCalculatedPoint`: add `TargetNotReached` to the retry-eligible modes. The existing
   `calculatedPointRetryUsed` flag keeps it single-shot, independent of `TotalNumberOfAttempts`.
6. If the retry pass still does not verify (retry already used): treat as success with a `Notification.ShowWarning`
   and `Logger.Warning` ("verified HFR X is Y% above the fitted minimum"), subject to the existing HFR-regression gate.
7. Notification and log when the original target was not reached: "Target HFR 1.80 not reached; best fitted HFR 2.40."
   Never write `T'` back to the user's option.
8. Add `TargetNotReached` to `FailureReasonText` (~`:2900`) and the replay metadata writer if it enumerates modes.

**Tests**: the fit-quality gate still fails a poor fit in the fallback path; `PlanFinalApproach` table (direct vs waypoint, both approach signs, clamping at either limit); full sweep
ends with overshoot-then-approach in the seed direction for default and `ReverseInitialDirection`; verification
pass ends the run; verification fail triggers exactly one re-centered repeat using `T'`; second miss ends as a
warning, not a failure; the original option value is unchanged after a run; `ValidateHfrImprovement = false` still
takes the verification frame in target mode; mode off keeps today's single direct move.

**Exit:** suite green.

## Phase 5: Report, UI surfacing, docs

1. `HocusFocusReport`: no schema change needed for the options (serialized already). Record `StopReason` if Phase 0
   added it to the report model; keep the field optional so old reports still load
   (`RealReportRoundTripTests`, `HocusFocusReportTests`). An early-stopped report carries the last live fits (or
   none); add tests that it builds, serializes and round-trips both with and without `Fittings`.
2. Chart / AF panel: keep drawing the live curve as today, and mark the accepted point as the final result
   (it need not coincide with the curve's minimum). Verify nothing on the chart or report derives the final
   position from the fit for a `TargetReached` run (per Phase 0).
3. `documentation/docs/overview/autofocus.md`: add the four options to the options table and a "Target HFR" section
   covering early stop, the refine zone, the overshoot-and-approach fallback, the single repeat, and the
   `FocuserOffset` interaction. Advice to include: set the target just above the best HFR you actually reach, and
   keep the tolerance above your HFR noise. Follow `.claude/docs/documentation-style.md`.
4. Reference docs under `.claude/docs/` only if a convention changes (it should not).

## Phase 6: Verification

- Full suite: `dotnet test Joko.NINA.Plugins/Joko.NINA.Plugins.sln -c Debug --nologo`.
- Run the existing AF bank / simulator harnesses if applicable (`running-af-bank-validation` skill covers fit
  regressions; the fit itself is untouched, so only replay parity matters).
- **Hardware check by the user** (cannot be done here): a real focuser with known backlash. Confirm (a) an
  early stop lands within tolerance, (b) the fallback's final two moves are overshoot then approach, (c) NINA's own
  backlash compensation stacks sensibly with the overshoot. Log lines in Phases 2 and 4 exist to make this checkable.
- Commit with the privacy email per `CLAUDE.md`; push the feature branch; open a PR to `develop`.

## Order and size

Phases 1 -> 2 -> 3 -> 4 are strictly ordered (each builds on the previous engine state). Phase 0 gates Phase 2.
Phase 5 can start once Phase 2 lands. Biggest risks: Phase 0/2 (no-fit result shape) and Phase 3 (seed loop and
trend-completeness changes inside the most delicate part of the walk).
