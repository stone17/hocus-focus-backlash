# Target HFR early stop + backlash-safe final approach

**Status:** implemented on `ghilios/target-hfr-early-stop` (plan phases 0 to 5); hardware verification (plan phase 6) is still open. See §11 for where the implementation differs from this text.
Decisions already made by the user: the fallback shape (§4), a single global target (§2), and step
refinement within 10 % of the target (§3a, added in a second review round).

## Problem

AutoFocus measures a V-curve, fits it, then makes **one direct move** to the fitted minimum
(`ValidateCalculatedFocusPosition`, `MoveFocuser(moveTarget)`). That move comes from wherever the sweep
happened to end, in whatever direction that was. With focuser backlash (or backlash compensation that is
missing or mis-tuned) the focuser lands off the true minimum, and which side it lands on depends on the
direction of that last move. The fit was right; the final position is not.

Two facts shape the fix:

- A focuser position that has been **measured in place** has no backlash error. The frame was taken where the
  focuser actually is. If we stop there, nothing is lost.
- A move that goes a consistent direction for longer than the backlash lands on a consistent side. A
  consistent approach direction is what we want for any move we make *after* measuring.

## Summary of the behavior

1. New option **Target HFR** (0 = off, today's behavior) and **Target HFR Tolerance %** (default 3).
2. While the blind sweep is running, the moment a completed focus point has
   `0 < HFR ≤ TargetHfr × (1 + tolerance)`, stop. The focuser is already there. No fit, no move.
3. If the sweep finishes without ever getting that low, fit the curve as today, then **overshoot past the
   fitted point and approach it from the sweep's own direction**, and measure there.
4. The fitted minimum HFR becomes the **run-local new target**. If the verification frame is within
   `fittedMin × (1 + tolerance)`, done. If not, re-run the sweep **once** centered on the fitted point, with the
   new target. Worst case: one repeat.
5. **Step refinement:** once a measured point is within 10 % of the target, the sweep takes smaller steps, so a
   narrow accept window cannot be stepped over (§3a).

## 1. Where it lives

All changes are in the live blind walk and the final-validation step of `AutoFocus/AutoFocusEngine.cs`.
Out of scope, and unchanged: `Rerun`/`RerunWithRegions` (saved frames, never walks the focuser) and
`RunFixedSweep` (the optimizer's non-convergent capture).

**Opt-in per call site.** `AutoFocusEngineOptions.TargetHfr` defaults to 0. `GetOptions` does **not** copy the
user option into it. Only the user-facing live run (`HocusFocusVM.cs:~1003`, which the sequence instruction
also goes through) sets it. The Inspector (`RunWithRegions`, multi-region), the Tilt Adapter Wizard and the
Optimizer all need a **full curve for every region**, so an early stop would break them. Making early stop an
explicit opt-in keeps them byte-identical.

## 2. Options

| Option | Type | Default | Range | Notes |
|---|---|---|---|---|
| `TargetHfr` | double | 0 | 0 or > 0 | 0 disables the whole feature. One global value (decided). |
| `TargetHfrTolerancePercent` | double | 3.0 | 0.5 – 50 | Setter throws on out-of-range, like the other numeric options. |
| `TargetHfrRefineZonePercent` | double | 10.0 | 0 – 100 | A point with `HFR ≤ TargetHfr × (1 + zone)` puts the sweep in the refine zone. 0 disables refinement. Measured from the target, not from the accept threshold. Only effective when larger than the tolerance (logged once otherwise). |
| `TargetHfrRefineStepFactor` | double | 0.5 | 0.1 – 1.0 | Step size multiplier inside the refine zone. 1.0 disables refinement. |

Plumbing follows `ReverseInitialDirection` / `MaxBlindStepsPerDirection` exactly (see
`plans/af-reverse-initial-direction-plan.md`): `IAutoFocusOptions`, `AutoFocusOptions` (field, `InitializeOptions`,
property, `ResetDefaults`), `AutoFocusEngineOptions`, the `FakeSensorModelOptions` test fake. The UI invariant
applies: a `UnitTextBox` + `DoubleRangeRule` for each, plus `<PropertyName>_Tooltip` resources, in
`Resources/OptionsDataTemplates.xaml`. Not added to the replay snapshot (it does not affect detection or
fitting of captured frames); the per-run `HocusFocusReport` already serializes the options object.

Per-filter targets are a natural follow-up and are deliberately not in this change.

## 3. Early stop

**Check.** After each focus point completes (pooled over `FramesPerPoint`), on **region 0 only** (the same
gate the HFR-validation code uses), accept when `Measure > 0.0 && Measure <= TargetHfr × (1 + tol)`.
`Measure == 0.0` means "no stars detected" in this engine and must never count as a hit.

**Initial position.** When `ValidateHfrImprovement` is on, the initial frame is already measured before the
sweep. If it is within threshold, stop immediately: the sweep is skipped entirely and the focuser never moves.

**Serialization cost.** Today the seed points are queued without waiting for their analysis; the walk only
awaits after each trend step. To stop on the *first* qualifying point instead of ten points later, target-HFR
mode awaits each point's analysis before the next move. This costs one detection pass of latency per point
and removes the exposure/analysis overlap. It only matters when the feature is on, and the point is to
save far more time than that by stopping early.

**What "accepted" means for the rest of the engine.**

- The accepted point's frame **is** the final-validation frame. No move, no second exposure.
- `FinalFocusPoint = (accepted position, accepted HFR)`, `FinalHFR = accepted measurement`. The existing
  `EvaluateHfrImprovement` check (initial vs final) still runs, so an accepted point can still fail validation.
- Behavior B state, trend completion and the symmetric window do not run: there is no fit to protect.
- Cancellation, timeout and `PerformPostAutoFocusActions` are unchanged. Failure still restores the initial position.

**Disabled when `FocuserOffset != 0`.** The offset is a deliberate bias *from* the best-HFR position, so
"stay where we measured the target" contradicts it. Log a warning once and run the normal path.

**No final fit on an early stop (decided).** Once a point is accepted, nothing fits after it. These never
execute: `ApplyFinalSymmetricWindow`, `SelectBestHyperbolicModel`, `CalculateFinalFocusPoint`,
`ComputeLeaveOneOutStability`, the R² / reduced-χ² gates, and the out-of-bounds check.
`FinalFocusPoint` is set directly to `(accepted position, accepted HFR)`; the position comes from a
measurement, never from a curve.

**Live fits are unchanged (decided).** The curve still builds on the chart point by point, exactly as today
(trendline always, hyperbolic / parabolic fit from 3 points, outlier rejection). The cost is negligible and
seeing the curve is useful. So on an early stop the chart keeps whatever live curve the points so far produced;
the accepted point is marked separately as the result, and it need not coincide with the live curve's minimum.
The fallback path therefore needs no extra fit-ordering logic: the live hyperbolic fit exists when the R² gate
reads it, as today.

**Result shape.** `Fittings` hold the last live fits (possibly empty when fewer than 3 points were measured),
but they are **not** the source of the result. This is the largest implementation risk: `OnCompleted`,
`AutoFocusResult`, `HocusFocusVM` (`firstRegion.Fittings`, `e.Fittings.*`), `HocusFocusReport` and the chart all
read fittings and some may assume the fit minimum equals the final position. The plan must audit each
consumer. Behavior: the report records `TargetHfr`, tolerance and `StopReason = TargetReached` so a reader
knows the final position is a measured point, not a fit result; consumers must tolerate empty fittings.

## 3a. Step refinement near the target

**Why.** HFR near focus is steep, so the focuser-position width of the accept window
(`T × (1 ± tol)`) can be smaller than one `AutoFocusStepSize`. A coarse step can then go from
`1.12 × T` on one side of focus to `1.12 × T` on the other without ever sampling inside the window.

**Rule.** The step used to extend a side of the sweep is
`fineStep = max(1, round(stepSize × TargetHfrRefineStepFactor))` when the HFR at the **frontier point being
extended** is `> 0` and `≤ T × (1 + zone)`; otherwise `stepSize`. It is evaluated per step and holds no state,
so if the next point lands outside the zone the next step is coarse again. The same rule applies to the seed
walk and to the right/left bracket fill-in.

**Direction.** Refinement only shortens steps in the direction the walk is already going. It never adds a
reversal: a fine reversing step shorter than the backlash is the worst case for the problem this feature
exists to solve.

**How it fits the engine.**

- Positions are no longer on a uniform grid from the start position. The curve fits, the trendlines and
  `MeasurementsByFocuserPoint` all key on the actual position, so they accept this. The symmetric window
  (`ApplyFinalSymmetricWindow`) and the overshoot distance keep using the **nominal** `stepSize`.
- The seed loop is count-driven today (`offsetSteps` points ending at `initial ∓ step`). With refinement on it
  becomes position-driven: keep stepping toward `initial ∓ step`, with the rule above choosing each step.
  With refinement off the loop is unchanged.
- **Trend completeness must not be fooled.** Today a side is "complete" at `offsetSteps` points. Fine points sit
  close to the vertex, so they would satisfy the count while giving the fallback fit almost no lever arm. With
  refinement on, a side is complete only when it has `offsetSteps` points **and** spans at least
  `(offsetSteps − 1) × stepSize` from the minimum. With uniform spacing that equals today's condition.
- Early stop still wins: the accept check runs before any step is chosen.
- In the repeat sweep (§4) the zone is relative to the run-local target `T'`.

**Considered and not chosen:** interpolating the next step from the HFR slope between the last two points
(step to where the V is predicted to reach `T`). It would converge in fewer frames, but it is more code, depends
on two clean points, and breaks down on a noisy or defocused arm. A fixed factor is easy to reason about and
test. It can be a follow-up if the fixed factor costs too many frames.

## 4. Fallback: finish, fit, overshoot, approach, verify

Runs only when the sweep completed without reaching the target.

1. Fit exactly as today. This yields the fitted point `F` and fitted minimum HFR `Hmin`.
2. **Approach direction** = the direction of the seed moves (decreasing by default, increasing with
   `ReverseInitialDirection`). It is the direction the user has already declared backlash-clean, and the one
   every seed point was reached in. No new setting.
3. **Overshoot distance** `D = max(AutoFocusStepSize, BacklashIn, BacklashOut)`, using NINA's
   `FocuserSettings.BacklashIn/Out` (already read in `HocusFocusReport.cs`). Clamp to the focuser's range.
4. **Move.** If the current position is already on the far side of `F` by at least `D`, a direct move to `F`
   already travels in the approach direction for more than the backlash, so go direct. Otherwise move to
   `F` displaced `D` against the approach direction, then to `F`.
5. Take the verification frame at `F` (the existing final-validation step). **In this mode the frame is always
   taken**, even if `ValidateHfrImprovement` is off, because the repeat decision needs it.
6. **New target** (run-local, never written to the user's option): `T' = Hmin`. Pass when
   `HFR(F) ≤ T' × (1 + tol)`.
7. On fail, retry **once**, reusing the existing single-shot mechanism: a new retry-eligible
   `AutoFocusFailureMode.TargetNotReached` handled by `ShouldRetryFromCalculatedPoint`, which re-centers the
   next sweep on `F` (`sweepCenter = LastCalculatedFocusPoint`) and is already capped by
   `calculatedPointRetryUsed` independent of `TotalNumberOfAttempts`. The second sweep runs with `T'` as its
   early-stop target, so it should stop within a step or two of `F`.
8. If the second pass also does not verify, it is **not** a failure. Accept the best result, show a warning
   ("verified HFR X is Y% above the fitted minimum"), and finish. The final HFR is still subject to the
   existing HFR-regression gate.

Tell the user, via notification and log, when the original target was not reachable:
"Target HFR 1.80 not reached; best fitted HFR 2.40." That is the signal to adjust the option.

## 5. Risks and mitigations

| Risk | Mitigation |
|---|---|
| A lucky low frame passes the threshold (noise), so the stop is premature. | Gate on the pooled `FramesPerPoint` measurement, not a single sub-frame. Document that the tolerance should exceed the HFR noise. |
| Target set too generous: stops on a mediocre point. | By design (the user picks the target). Docs: set it just above the best HFR you actually achieve. |
| Tolerance tighter than HFR noise causes the verification to fail and trigger the repeat on every run. | Minimum tolerance 0.5 %; docs recommend ≥ 3 %. The repeat is capped at one. |
| A consumer of `Fittings` assumes the fit minimum equals the final position, or breaks on empty fittings. | Audit and test every consumer (§3). Do not ship until the Completed → report → chart path is covered by a test. |
| Fine steps near the vertex let a side look complete with no lever arm, degrading the fallback fit. | The span condition in §3a. Covered by a test that forces many fine points and checks the fit still gets arm points. |
| Refinement costs extra frames when the target is unreachable (the zone is entered but never accepted). | Bounded: fine steps only occur while inside the zone, and the factor is 0.5 by default. Setting the factor to 1.0 turns it off. |
| The overshoot hits a focuser limit. | Clamp to the focuser range; if the overshoot side is out of range, fall back to a direct move and log it. |
| Backlash compensation in NINA's `MoveFocuser` interacts with our overshoot. | Our move sequence is just two `MoveFocuser` calls in the right order; NINA's compensation stacks on top, which is what the user already has. Worth confirming on real hardware. |

## 6. Tests (outline for the plan)

Use `SweepHarness` + `MovingFocuserMediator.MoveHistory` (`AutoFocusEngineSweepBatteryTests.cs`).

- Feature off (`TargetHfr = 0`): move history and result byte-identical to today.
- Initial HFR already within threshold: zero moves, success.
- Early stop on a seed point, on a left-walk point, and on a right-fill point; no further moves after the hit.
- `Measure == 0` never counts as a hit.
- Tolerance edge: exactly `T × (1 + tol)` accepts; just above does not.
- Fallback: full sweep, then the final two moves are overshoot-then-approach in the seed direction, for both
  default and `ReverseInitialDirection`; direct move taken when already far enough on the far side.
- Verification failure triggers exactly one re-centered repeat; a second failure ends as a warning, not a failure.
- `FocuserOffset != 0` disables early stop.
- Inspector / Tilt / Optimizer paths do not set `TargetHfr` (regression guard on `GetOptions`).
- Options: round-trip, defaults, range validation, `ResetDefaults`.

Also: `documentation/docs/overview/autofocus.md` (options table + a short "Target HFR" section, following
`.claude/docs/documentation-style.md`).

## 7. Open points for the user

- Overshoot distance `max(stepSize, BacklashIn, BacklashOut)`: reasonable default, or do you want it as an option?
- Approach direction follows `ReverseInitialDirection`. Right for your focuser, or is your clean direction the other way?
- `FocuserOffset != 0` disables early stop. Acceptable?
- Refinement defaults: zone 10 % of the target, step factor 0.5. Right starting point, or do you want a smaller factor (e.g. 0.33)?

## 8. Additional tests for early stop without a final fit

- An early stop runs none of the final-fit paths (window, model selection, final focus point, LOO, quality
  gates); a seam or counter on the region state.
- The final position and HFR equal the accepted measurement, not the live curve's minimum.
- Live fits during a target-mode walk match a target-mode-off run on the same points (unchanged behavior).
- Early-stopped run: Completed event, `AutoFocusResult`, report and chart handle both empty and populated
  `Fittings`.

## 9. Additional tests for step refinement

- Factor 1.0 or zone 0: move history identical to a run without refinement.
- A point inside the zone makes the next step `fineStep`; a point outside makes it `stepSize` again.
- A narrow accept window that a coarse step would jump over is hit with refinement on (scenario test on a steep V).
- No refinement step reverses direction.
- The span condition: many fine points do not complete a side early; the fallback fit still has arm points.
- Seed walk: position-driven loop reaches `initial ∓ step` with and without a zone entry.
- Zone ≤ tolerance: refinement is inert and a single warning is logged.
- Options: round-trip, defaults, range validation, `ResetDefaults`; UI controls and tooltips present.

## 10. Phase 0 audit: consumers of the fit result on the completion path

Done before any engine code (plan Phase 0). Every reader of `Fittings` / `FinalFocusPoint` on a successful run, and what it
does for a `TargetReached` run (no final fit; `FinalFocusPoint = (accepted position, accepted HFR)`; `Fittings` hold the last
*live* fits, which may be empty or built from fewer than 3 points).

**Result shape (decided).** `AutoFocusRegionState` gets a method that sets `FinalFocusPoint` and `FinalHFR` directly from
the accepted measurement. A new `AutoFocusStopReason { Fitted, TargetReached }` rides on `AutoFocusState`,
`AutoFocusCompletedEventArgs` and `AutoFocusResult`. `Fitted` is the default, so every existing path is unchanged.

| Consumer | Reads | Behavior on a `TargetReached` run |
|---|---|---|
| `AutoFocusEngine.OnCompleted` | `s.FinalFocusPoint` -> `EstimatedFinalHFR/Position`, `FinalFocuserPosition`; `s.Fittings` | Final position/HFR come from the accepted point (correct). `Fittings` is passed through as the live fits. Does not assume the fit minimum equals the final position. Adds `StopReason`. |
| `AutoFocusEngine.RunImpl` -> `AutoFocusResult` | `rs.FinalFocusPoint`, `rs.Fittings` | Same as above; adds `StopReason`. |
| `AutoFocusEngine.WriteReplayMetadata` | `rs.FinalFocusPoint`, `rs.Fittings?.HyperbolicFitting?.RSquared`, `?.SelectedHyperbolicFitModel` | Already null-tolerant (`?.`). R² is the live fit's or null. A later replay re-fits the saved frames, so it will not reproduce the early stop; that is expected and documented. |
| `HocusFocusVM.AutoFocusEngine_CompletedNoReport` | `firstRegion.EstimatedFinal*` -> `FinalFocusPoint`; `firstRegion.Fittings` (guarded by `!= null`) re-synced into the VM fit properties | Final marker = measured point. Fit properties get the last live fits (possibly null members, which the chart already handles during a live run). No change needed. |
| `HocusFocusVM.AutoFocusEngine_Completed` | `firstRegion.FinalHFR ?? EstimatedFinalHFR`, then `GenerateReport` | `FinalHFR` is the accepted measurement. No change needed. |
| `HocusFocusReport.GenerateReport` | `fittings.TrendlineFitting/QuadraticFitting/HyperbolicFitting/GaussianFitting` | Null-tolerant on every member (`x != null ? ... : null`, `x?.Expression ?? ""`, `?? double.NaN`). `fittings` itself is never null (`new AutoFocusFitting()`). The report's `CalculatedFocusPoint` is the measured point. Phase 5 adds an optional `StopReason`. |
| `HocusFocusVM.AutoFocusEngine_MeasurementPointCompleted` | `e.Fittings.*` | Live path, unchanged by this feature. |
| NINA core sequence/AF consumers | `LastReport` (`CalculatedFocusPoint`, `MeasurePoints`, `Intersections`), `AutoFocusInfo(report.Temperature, report.CalculatedFocusPoint.Position, ...)` | Only needs the calculated position and temperature; `Intersections.*` are already nullable in the report. |
| `InspectorVM`, `TiltModel`, `TiltAdapterWizard`, Optimizer, `Rerun` | `RegionResults[i].Fittings`, `EstimatedFinal*` | Never opt in (`GetOptions` leaves `TargetHfr = 0`; the target mode also requires exactly one region), so they always have a full fit. A test pins this. |
| Chart / info panel | VM `FinalFocusPoint` + fit properties | Draws the live curve as today and marks the measured final point. Nothing derives the final position from the fit. |

Conclusion: no consumer needs to change for correctness; every one is either null-tolerant already or reads the explicitly-set
final point. The only additions are the `StopReason` plumbing (engine, event args, result, report).

## 11. Implementation notes (deviations from the text above)

- **Fine-step rounding.** `fineStep = max(1, round(stepSize x factor))` rounds halves away from zero, so step 5 at factor 0.5 is 3, not 2.
- **Overshoot clamp.** NINA's `FocuserInfo` exposes no travel limit, so only the lower bound (0) is known: a waypoint below 0 turns the move into a direct one (logged). A waypoint past the focuser's upper limit is clamped by the mediator, and the final move still arrives in the approach direction over a shorter run-up.
- **Repeat eligibility.** The single repeat is decided inside the final validation (`VerifyFittedPointAgainstTarget`): it needs the retry to be unused and the fitted point to differ from the current sweep center, the same guard `ShouldRetryFromCalculatedPoint` applies. When no repeat is available the run succeeds with a warning instead of failing.
- **Order of gates.** The HFR-regression gate runs before the target verification, so a real regression still fails and re-centers as before.
- **Regression gate on an early stop.** An accepted point always measures below the initial HFR (otherwise the initial position would have been accepted), so that gate cannot fail for an early stop in practice. It is kept as a safety net, not tested.
- **Chart.** For a `TargetReached` run the final-point marker is drawn at the measured point with no sigma bar, not at the live fit's vertex.
- **Report.** `HocusFocusReport.StopReason` (string, omitted when null) records `Fitted` or `TargetReached`. The four option values are already in the report through `HocusFocusAutoFocusOptions`.
