#region "copyright"

/*
    Copyright © 2021 - 2026 George Hilios <ghilios+NINA@googlemail.com>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using NINA.Core.Enum;
using NINA.Joko.Plugins.HocusFocus.AutoFocus;
using NINA.Joko.Plugins.HocusFocus.Interfaces;
using NINA.Joko.Plugins.HocusFocus.Tests.AutoFocus.Harness;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.Joko.Plugins.HocusFocus.Tests.AutoFocus {

    /// <summary>
    /// Target HFR early stop (docs/target-hfr-early-stop-design.md, plan Phase 2). Drives full in-process sweeps through
    /// the same deterministic harness as <see cref="AutoFocusEngineSweepBatteryTests"/>.
    ///
    /// <para>Geometry: the steep analytic hyperbola HFR(pos) = sqrt(1 + (0.12 * (pos - Focus))^2), step 5, 5 offset
    /// steps, so HFR is exactly 1.000 at Focus, 1.166 at +/-5, 1.562 at +/-10, 2.059 at +/-15, 2.600 at +/-20. With the
    /// default direction the seeds are reached by decreasing moves from start+25 down to start+5, then the walk steps
    /// left; reversed, the seeds ascend from start-25 to start-5 and the walk steps right. Behavior B is off.</para>
    /// </summary>
    [TestFixture]
    public class AutoFocusEngineTargetHfrTests {
        private const int Focus = 10000;
        private const int StepSize = 5;
        private const int OffsetSteps = 5;

        [SetUp]
        public void ResetStaticGuardBefore() => AutoFocusEngine.ResetAutoFocusInProgressForTests();

        [TearDown]
        public void ResetStaticGuardAfter() => AutoFocusEngine.ResetAutoFocusInProgressForTests();

        // ---- pure helpers -------------------------------------------------------------------------------------------

        [TestCase(1.0, 1.0, 3.0, true, TestName = "exactly at the target")]
        [TestCase(0.5, 1.0, 3.0, true, TestName = "better than the target")]
        [TestCase(2.2, 2.0, 10.0, true, TestName = "exactly at target*(1+tol) accepts")]
        [TestCase(0.0, 1.0, 3.0, false, TestName = "Measure == 0 (no stars) is never a hit")]
        [TestCase(-1.0, 1.0, 3.0, false, TestName = "negative measure is never a hit")]
        [TestCase(double.NaN, 1.0, 3.0, false, TestName = "NaN measure is never a hit")]
        [TestCase(1.0, 0.0, 3.0, false, TestName = "target 0 disables the check")]
        public void IsTargetReached_Table(double measure, double target, double tolerancePercent, bool expected) {
            Assert.That(AutoFocusEngine.IsTargetReached(measure, target, tolerancePercent), Is.EqualTo(expected));
        }

        [Test]
        public void IsTargetReached_JustAboveTheThresholdDoesNotAccept() {
            var threshold = 2.0 * (1.0 + 10.0 / 100.0);
            Assert.That(AutoFocusEngine.IsTargetReached(Math.BitIncrement(threshold), 2.0, 10.0), Is.False);
            Assert.That(AutoFocusEngine.IsTargetReached(threshold, 2.0, 10.0), Is.True);
        }

        [Test]
        public void IsTargetModeActive_RequiresATargetNoOffsetAndHfrMethod() {
            AutoFocusEngineOptions Make(Action<AutoFocusEngineOptions> configure = null) {
                var o = new AutoFocusEngineOptions { AutoFocusMethod = AFMethodEnum.STARHFR, TargetHfr = 2.0, FocuserOffset = 0 };
                configure?.Invoke(o);
                return o;
            }

            Assert.Multiple(() => {
                Assert.That(AutoFocusEngine.IsTargetModeActive(Make()), Is.True);
                Assert.That(AutoFocusEngine.IsTargetModeActive(Make(o => o.TargetHfr = 0.0)), Is.False, "0 = off");
                Assert.That(AutoFocusEngine.IsTargetModeActive(Make(o => o.TargetHfr = -1.0)), Is.False);
                Assert.That(AutoFocusEngine.IsTargetModeActive(Make(o => o.FocuserOffset = 3)), Is.False, "an offset contradicts 'stay where the target was measured'");
                Assert.That(AutoFocusEngine.IsTargetModeActive(Make(o => o.AutoFocusMethod = AFMethodEnum.CONTRASTDETECTION)), Is.False);
                Assert.That(AutoFocusEngine.IsTargetModeActive(null), Is.False);
            });
        }

        [Test]
        public void EngineOptionsDefaults_LeaveTheFeatureOff() {
            var o = new AutoFocusEngineOptions();
            Assert.Multiple(() => {
                Assert.That(o.TargetHfr, Is.EqualTo(0.0));
                Assert.That(AutoFocusEngine.IsTargetModeActive(o), Is.False);
            });
        }

        [Test]
        public void ApplyTargetHfrOptions_CopiesTheUserSettingsIntoTheRunOptions() {
            var user = Substitute.For<IAutoFocusOptions>();
            user.TargetHfr.Returns(2.4);
            user.TargetHfrTolerancePercent.Returns(5.0);
            user.TargetHfrRefineZonePercent.Returns(20.0);
            user.TargetHfrRefineStepFactor.Returns(0.25);
            var options = new AutoFocusEngineOptions();

            HocusFocusVM.ApplyTargetHfrOptions(options, user);

            Assert.Multiple(() => {
                Assert.That(options.TargetHfr, Is.EqualTo(2.4));
                Assert.That(options.TargetHfrTolerancePercent, Is.EqualTo(5.0));
                Assert.That(options.TargetHfrRefineZonePercent, Is.EqualTo(20.0));
                Assert.That(options.TargetHfrRefineStepFactor, Is.EqualTo(0.25));
            });
        }

        // ---- full sweeps --------------------------------------------------------------------------------------------

        private sealed record RunOutcome(AutoFocusResult Result, int[] History, AutoFocusCompletedEventArgs Completed);

        private static DegradationScenario SteepScenario(Func<int, double> extraHfr = null) {
            return new DegradationScenario(Focus, StepSize) {
                BaselineHfr = pos => Math.Sqrt(1.0 + Math.Pow(0.12 * (pos - Focus), 2.0)) + (extraHfr?.Invoke(pos) ?? 0.0)
            };
        }

        private static async Task<RunOutcome> RunSweep(int start, Action<AutoFocusEngineOptions> configure, DegradationScenario scenario = null, Action<NINA.Profile.Interfaces.IProfileService> configureProfile = null) {
            scenario ??= SteepScenario();
            var options = AutoFocusEngineSweepBatteryTests.DefaultSweepOptions(scenario, OffsetSteps);
            configure?.Invoke(options);
            var harness = AutoFocusEngineSweepBatteryTests.BuildHarness(scenario, options, start, Focus - 5000, Focus + 5000, configureProfile);
            AutoFocusCompletedEventArgs completed = null;
            harness.Engine.Completed += (_, e) => completed = e;

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var result = await harness.Engine.Run(options, imagingFilter: null, token: cts.Token, progress: null);
            Assert.That(result, Is.Not.Null, "Run() must always produce a result (null means the in-progress guard rejected the run)");
            return new RunOutcome(result, harness.Focuser.MoveHistory.ToArray(), completed);
        }

        private static int[] Offsets(params int[] fromFocus) => fromFocus.Select(o => Focus + o).ToArray();

        [Test]
        public async Task FeatureOff_TargetKnobsAreInert() {
            var plain = await RunSweep(Focus + 10, null);
            var knobsSet = await RunSweep(Focus + 10, o => {
                o.TargetHfr = 0.0;
                o.TargetHfrTolerancePercent = 40.0;
                o.TargetHfrRefineZonePercent = 90.0;
                o.TargetHfrRefineStepFactor = 0.1;
            });

            Assert.Multiple(() => {
                Assert.That(plain.Result.Succeeded, Is.True);
                Assert.That(plain.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted));
                Assert.That(knobsSet.Result.Succeeded, Is.True);
                Assert.That(knobsSet.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted));
                Assert.That(knobsSet.History, Is.EqualTo(plain.History).AsCollection, "with TargetHfr = 0 the other knobs change nothing");
                Assert.That(knobsSet.Result.RegionResults[0].EstimatedFinalFocuserPosition,
                    Is.EqualTo(plain.Result.RegionResults[0].EstimatedFinalFocuserPosition));
            });
        }

        [Test]
        public async Task InitialPositionAlreadyWithinThreshold_StopsWithoutMovingTheFocuser() {
            // HFR at Focus is exactly 1.000; threshold = 1.05 * 1.03 = 1.0815.
            var run = await RunSweep(Focus, o => o.TargetHfr = 1.05);

            Assert.Multiple(() => {
                Assert.That(run.Result.Succeeded, Is.True);
                Assert.That(run.Result.StopReason, Is.EqualTo(AutoFocusStopReason.TargetReached));
                Assert.That(run.History, Is.Empty, "the focuser never moves");
                Assert.That(run.Result.RegionResults[0].EstimatedFinalFocuserPosition, Is.EqualTo(Focus));
                Assert.That(run.Result.RegionResults[0].EstimatedFinalHFR, Is.EqualTo(1.0).Within(1e-9));
                Assert.That(run.Completed, Is.Not.Null);
                Assert.That(run.Completed.StopReason, Is.EqualTo(AutoFocusStopReason.TargetReached));
            });
        }

        [Test]
        public async Task AcceptsOnASeedPoint_AndMakesNoFurtherMoves() {
            // Start 20 below focus (HFR 2.6): the seeds are Focus+5 (1.166, miss) then Focus (1.000, hit).
            var run = await RunSweep(Focus - 20, o => o.TargetHfr = 1.05);

            Assert.Multiple(() => {
                Assert.That(run.Result.Succeeded, Is.True);
                Assert.That(run.Result.StopReason, Is.EqualTo(AutoFocusStopReason.TargetReached));
                Assert.That(run.History, Is.EqualTo(Offsets(5, 0)).AsCollection, "stop at the hit: no remaining seeds, no walk, no fit move");
                Assert.That(run.Result.RegionResults[0].EstimatedFinalFocuserPosition, Is.EqualTo(Focus));
                Assert.That(run.Completed.StopReason, Is.EqualTo(AutoFocusStopReason.TargetReached));
                Assert.That(run.Completed.RegionHFRs[0].EstimatedFinalFocuserPosition, Is.EqualTo(Focus));
                Assert.That(run.Completed.RegionHFRs[0].FinalHFR, Is.EqualTo(1.0).Within(1e-9));
            });
        }

        [Test]
        public async Task FinalPositionIsTheAcceptedMeasurement_NotTheFittedMinimum() {
            // threshold = 1.2 * 1.03 = 1.236, so the first seed (Focus+5, HFR 1.166) is accepted. A fit through the points
            // measured so far would put the vertex near Focus; the accepted point must win.
            var run = await RunSweep(Focus - 20, o => o.TargetHfr = 1.2);

            Assert.Multiple(() => {
                Assert.That(run.Result.StopReason, Is.EqualTo(AutoFocusStopReason.TargetReached));
                Assert.That(run.History, Is.EqualTo(Offsets(5)).AsCollection);
                Assert.That(run.Result.RegionResults[0].EstimatedFinalFocuserPosition, Is.EqualTo(Focus + 5));
                Assert.That(run.Result.RegionResults[0].EstimatedFinalHFR, Is.EqualTo(Math.Sqrt(1.0 + 0.36)).Within(1e-9));
                Assert.That(run.Result.RegionResults[0].Fittings, Is.Not.Null, "the live fits are carried through, possibly empty");
                Assert.That(run.Completed.RegionHFRs[0].FinalFocuserPosition, Is.EqualTo(Focus + 5));
            });
        }

        [Test]
        public async Task AcceptsOnALeftWalkPoint_AndMakesNoFurtherMoves() {
            // Start 10 above focus: seeds Focus+35..Focus+15 all miss, then the walk steps left: +10, +5, then 0 hits.
            var run = await RunSweep(Focus + 10, o => o.TargetHfr = 1.05);

            Assert.Multiple(() => {
                Assert.That(run.Result.Succeeded, Is.True);
                Assert.That(run.Result.StopReason, Is.EqualTo(AutoFocusStopReason.TargetReached));
                Assert.That(run.History, Is.EqualTo(Offsets(35, 30, 25, 20, 15, 10, 5, 0)).AsCollection);
                Assert.That(run.Result.RegionResults[0].EstimatedFinalFocuserPosition, Is.EqualTo(Focus));
            });
        }

        [Test]
        public async Task AcceptsOnARightWalkPoint_WhenTheInitialDirectionIsReversed() {
            // Mirror of the left-walk case: seeds Focus-35..Focus-15 ascend, then the walk steps right: -10, -5, 0 hits.
            var run = await RunSweep(Focus - 10, o => {
                o.TargetHfr = 1.05;
                o.ReverseInitialDirection = true;
            });

            Assert.Multiple(() => {
                Assert.That(run.Result.Succeeded, Is.True);
                Assert.That(run.Result.StopReason, Is.EqualTo(AutoFocusStopReason.TargetReached));
                Assert.That(run.History, Is.EqualTo(Offsets(-35, -30, -25, -20, -15, -10, -5, 0)).AsCollection);
                Assert.That(run.Result.RegionResults[0].EstimatedFinalFocuserPosition, Is.EqualTo(Focus));
            });
        }

        [Test]
        public async Task AcceptsWithoutHfrImprovementValidation() {
            // ValidateHfrImprovement off => no initial frame is measured, so no initial-position shortcut; the seed hit
            // still stops the sweep.
            var run = await RunSweep(Focus - 20, o => {
                o.TargetHfr = 1.05;
                o.ValidateHfrImprovement = false;
            });

            Assert.Multiple(() => {
                Assert.That(run.Result.Succeeded, Is.True);
                Assert.That(run.Result.StopReason, Is.EqualTo(AutoFocusStopReason.TargetReached));
                Assert.That(run.History, Is.EqualTo(Offsets(5, 0)).AsCollection);
            });
        }

        [Test]
        public async Task TargetBelowTheCurveFloor_RunsTheNormalSweepUnchanged() {
            // Nothing ever reaches 0.5 (the floor is 1.0), so target mode must never accept. The blind walk must be exactly
            // the target-off run (serializing the analysis changes timing, not the trajectory); only the final approach
            // differs, by the backlash-safe waypoint above the fitted point.
            var off = await RunSweep(Focus + 10, null);
            var unreachable = await RunSweep(Focus + 10, o => o.TargetHfr = 0.5);

            Assert.Multiple(() => {
                Assert.That(unreachable.Result.Succeeded, Is.True);
                Assert.That(unreachable.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted));
                Assert.That(unreachable.History.Take(off.History.Length - 1).ToArray(), Is.EqualTo(off.History.Take(off.History.Length - 1).ToArray()).AsCollection,
                    "the walk is unchanged");
                Assert.That(unreachable.History.TakeLast(2).ToArray(), Is.EqualTo(new[] { Focus + StepSize, Focus }).AsCollection, "overshoot, then approach");
                Assert.That(unreachable.Result.RegionResults[0].EstimatedFinalFocuserPosition,
                    Is.EqualTo(off.Result.RegionResults[0].EstimatedFinalFocuserPosition));
            });
        }

        [Test]
        public async Task FocuserOffset_DisablesTheEarlyStop() {
            var run = await RunSweep(Focus - 20, o => {
                o.TargetHfr = 1.05;
                o.FocuserOffset = 3;
            });

            Assert.Multiple(() => {
                Assert.That(run.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted), "an offset contradicts staying where the target was measured");
                Assert.That(run.History.Length, Is.GreaterThan(OffsetSteps), "the full sweep ran instead of stopping at the first seeds");
            });
        }

        // ---- Phase 3: step refinement ------------------------------------------------------------------------------
        //
        // Fine step for step 5 at factor 0.5 is Math.Round(2.5, AwayFromZero) = 3. Narrow-window geometry: target 1.0 with a
        // 1% tolerance accepts only |d| <= 1.18 from focus, i.e. d in {-1, 0, 1}. A step-5 grid that sits at d = 2 mod 5
        // (..., 7, 2, -3, ...) steps over that window; refinement (a 10% zone) takes the 3-step from d = 2 to d = -1 and hits.

        [Test]
        public void ChooseStep_Table() {
            Assert.Multiple(() => {
                Assert.That(AutoFocusEngine.ChooseStep(1.05, 1.0, 10.0, 0.5, 3.0, 5), Is.EqualTo(3), "inside the zone");
                Assert.That(AutoFocusEngine.ChooseStep(1.10, 1.0, 10.0, 0.5, 3.0, 5), Is.EqualTo(3), "exactly on the zone edge");
                Assert.That(AutoFocusEngine.ChooseStep(1.1001, 1.0, 10.0, 0.5, 3.0, 5), Is.EqualTo(5), "just outside the zone is coarse again");
                Assert.That(AutoFocusEngine.ChooseStep(null, 1.0, 10.0, 0.5, 3.0, 5), Is.EqualTo(5), "no measurement at the frontier");
                Assert.That(AutoFocusEngine.ChooseStep(0.0, 1.0, 10.0, 0.5, 3.0, 5), Is.EqualTo(5), "a failed (Measure 0) frontier is never in the zone");
                Assert.That(AutoFocusEngine.ChooseStep(1.05, 1.0, 10.0, 1.0, 3.0, 5), Is.EqualTo(5), "factor 1.0 disables refinement");
                Assert.That(AutoFocusEngine.ChooseStep(1.05, 1.0, 0.0, 0.5, 3.0, 5), Is.EqualTo(5), "zone 0 disables refinement");
                Assert.That(AutoFocusEngine.ChooseStep(1.05, 1.0, 3.0, 0.5, 3.0, 5), Is.EqualTo(5), "zone == tolerance is inert");
                Assert.That(AutoFocusEngine.ChooseStep(1.05, 1.0, 2.0, 0.5, 3.0, 5), Is.EqualTo(5), "zone < tolerance is inert");
                Assert.That(AutoFocusEngine.ChooseStep(1.05, 0.0, 10.0, 0.5, 3.0, 5), Is.EqualTo(5), "no target");
                Assert.That(AutoFocusEngine.ChooseStep(1.05, 1.0, 10.0, 0.1, 3.0, 5), Is.EqualTo(1), "never below one focuser step");
                Assert.That(AutoFocusEngine.ChooseStep(1.05, 1.0, 10.0, 0.5, 3.0, 1), Is.EqualTo(1), "a one-step size has no finer step");
            });
        }

        private static void NarrowWindow(AutoFocusEngineOptions o) {
            o.TargetHfr = 1.0;
            o.TargetHfrTolerancePercent = 1.0;
            o.TargetHfrRefineZonePercent = 10.0;
            o.TargetHfrRefineStepFactor = 0.5;
        }

        [Test]
        public async Task NarrowAcceptWindow_IsHitOnlyWithRefinement() {
            var refined = await RunSweep(Focus + 12, NarrowWindow);
            var coarse = await RunSweep(Focus + 12, o => {
                NarrowWindow(o);
                o.TargetHfrRefineStepFactor = 1.0;
            });

            Assert.Multiple(() => {
                Assert.That(refined.Result.StopReason, Is.EqualTo(AutoFocusStopReason.TargetReached));
                Assert.That(refined.History, Is.EqualTo(Offsets(37, 32, 27, 22, 17, 12, 7, 2, -1)).AsCollection,
                    "coarse steps until d = 2 (HFR 1.0285, inside the 10% zone), then one 3-step onto d = -1 (HFR 1.0072)");
                Assert.That(refined.Result.RegionResults[0].EstimatedFinalFocuserPosition, Is.EqualTo(Focus - 1));

                Assert.That(coarse.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted),
                    "a step-5 grid at d = 2 mod 5 never lands inside {-1, 0, 1}");
                Assert.That(coarse.History.Take(8), Is.EqualTo(Offsets(37, 32, 27, 22, 17, 12, 7, 2)).AsCollection);
            });
        }

        [Test]
        public async Task NoRefinementStepReversesDirection() {
            var refined = await RunSweep(Focus + 12, NarrowWindow);
            var deltas = refined.History.Zip(refined.History.Skip(1), (a, b) => b - a).ToArray();

            Assert.That(deltas, Is.All.LessThan(0), "seed and walk moves, fine or coarse, keep going the same way");
        }

        [Test]
        public async Task FactorOne_ZeroZone_AndZoneNotAboveTolerance_AllMatchTheUnrefinedHistory() {
            var factorOne = await RunSweep(Focus + 12, o => {
                NarrowWindow(o);
                o.TargetHfrRefineStepFactor = 1.0;
            });
            var zoneZero = await RunSweep(Focus + 12, o => {
                NarrowWindow(o);
                o.TargetHfrRefineZonePercent = 0.0;
            });
            var zoneEqualsTolerance = await RunSweep(Focus + 12, o => {
                NarrowWindow(o);
                o.TargetHfrRefineZonePercent = 1.0;
            });

            Assert.Multiple(() => {
                Assert.That(zoneZero.History, Is.EqualTo(factorOne.History).AsCollection);
                Assert.That(zoneEqualsTolerance.History, Is.EqualTo(factorOne.History).AsCollection);
                Assert.That(zoneZero.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted));
            });
        }

        [Test]
        public async Task SeedLoop_IsPositionDriven_AndStillEndsOnInitialMinusOneStep() {
            // Start 20 below focus (default direction): the seed run starts from an unmeasured d = +10 and must end on initial + step =
            // d = -15, entering the 25% zone along the way (d = 5 is the first measured seed, HFR 1.166).
            // Target 1.0 / tolerance 0.5% accepts only d = 0 (|d| < 0.5), which the 3-steps skip over: this isolates the seed
            // loop rather than the accept.
            var run = await RunSweep(Focus - 20, o => {
                o.TargetHfr = 1.0;
                o.TargetHfrTolerancePercent = 0.5;
                o.TargetHfrRefineZonePercent = 25.0;
                o.TargetHfrRefineStepFactor = 0.5;
            });

            Assert.That(run.History.Take(7), Is.EqualTo(Offsets(5, 2, -1, -4, -7, -12, -15)).AsCollection,
                "coarse into the zone, fine inside it, coarse again once d = -7 (HFR 1.306) leaves it, and the last step is clamped to d = -15");
        }

        [Test]
        public async Task SeedLoop_WithoutZoneEntry_MatchesTheCountDrivenSeeds() {
            var run = await RunSweep(Focus + 12, NarrowWindow);

            Assert.That(run.History.Take(OffsetSteps), Is.EqualTo(Offsets(37, 32, 27, 22, 17)).AsCollection,
                "far from the target every step is coarse, so the seeds land where the count-driven loop would put them");
        }

        [Test]
        public async Task FinePointsNearTheVertex_DoNotCompleteASideEarly() {
            // Unreachable target (floor is 1.0) with a 150% zone: nearly every walk point is fine (3-steps: ... 2, -1, -4, ...,
            // -16), so the left trend (points with HFR > min + 0.1, minimum at d = -1) reaches 5 points at d = -16, a span of
            // only 15. The span rule (>= (offsetSteps - 1) * step = 20) must keep the side extending, to d = -24 where the
            // frontier finally leaves the zone and the step goes coarse, so the final fit still gets arm points.
            var run = await RunSweep(Focus + 12, o => {
                o.TargetHfr = 0.99;
                o.TargetHfrTolerancePercent = 0.5;
                o.TargetHfrRefineZonePercent = 150.0;
                o.TargetHfrRefineStepFactor = 0.5;
            });

            Assert.Multiple(() => {
                Assert.That(run.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted), "the target is below the curve floor");
                Assert.That(run.Result.Succeeded, Is.True);
                Assert.That(run.History.Min(), Is.LessThanOrEqualTo(Focus - 21),
                    "the left arm spans at least 20 positions below the minimum (d = -1); without the span rule the side would complete at d = -16");
                Assert.That(run.Result.RegionResults[0].EstimatedFinalFocuserPosition, Is.EqualTo(Focus).Within(StepSize));
            });
        }

        // ---- Phase 4: fallback approach, verification and the single repeat ------------------------------------------
        //
        // An unreachable target (0.5; the curve floor is 1.0) forces the fit fallback. With an exact hyperbola the fitted
        // minimum HFR is ~1.0 and the verification frame at the fitted point measures ~1.0, so verification passes.

        [Test]
        public void PlanFinalApproach_Table() {
            Assert.Multiple(() => {
                // approachSign -1 (decreasing, the default): direct only when already >= overshoot ABOVE the fitted point.
                Assert.That(AutoFocusEngine.PlanFinalApproach(current: 1100, fitted: 1000, approachSign: -1, overshoot: 50, min: 0, max: 5000),
                    Is.EqualTo(((int?)null, 1000)), "100 above: direct");
                Assert.That(AutoFocusEngine.PlanFinalApproach(1050, 1000, -1, 50, 0, 5000), Is.EqualTo(((int?)null, 1000)), "exactly the overshoot above: direct");
                Assert.That(AutoFocusEngine.PlanFinalApproach(1049, 1000, -1, 50, 0, 5000), Is.EqualTo(((int?)1050, 1000)), "one short: waypoint above, then down");
                Assert.That(AutoFocusEngine.PlanFinalApproach(900, 1000, -1, 50, 0, 5000), Is.EqualTo(((int?)1050, 1000)), "below the point: waypoint above, then down");
                Assert.That(AutoFocusEngine.PlanFinalApproach(1000, 1000, -1, 50, 0, 5000), Is.EqualTo(((int?)1050, 1000)), "already on it: still approach from above");

                // approachSign +1 (ReverseInitialDirection): mirror image.
                Assert.That(AutoFocusEngine.PlanFinalApproach(900, 1000, 1, 50, 0, 5000), Is.EqualTo(((int?)null, 1000)), "100 below: direct");
                Assert.That(AutoFocusEngine.PlanFinalApproach(950, 1000, 1, 50, 0, 5000), Is.EqualTo(((int?)null, 1000)), "exactly the overshoot below: direct");
                Assert.That(AutoFocusEngine.PlanFinalApproach(951, 1000, 1, 50, 0, 5000), Is.EqualTo(((int?)950, 1000)), "one short: waypoint below, then up");
                Assert.That(AutoFocusEngine.PlanFinalApproach(1100, 1000, 1, 50, 0, 5000), Is.EqualTo(((int?)950, 1000)), "above the point: waypoint below, then up");

                // Clamping: a waypoint outside [min, max] is dropped and the move is direct.
                Assert.That(AutoFocusEngine.PlanFinalApproach(900, 1000, -1, 50, 0, 1040), Is.EqualTo(((int?)null, 1000)), "waypoint 1050 above the upper limit");
                Assert.That(AutoFocusEngine.PlanFinalApproach(1100, 20, 1, 50, 0, 5000), Is.EqualTo(((int?)null, 20)), "waypoint -30 below the lower limit");
                Assert.That(AutoFocusEngine.PlanFinalApproach(900, 1000, -1, 50, 0, 1050), Is.EqualTo(((int?)1050, 1000)), "waypoint exactly on the limit is kept");

                // Degenerate inputs.
                Assert.That(AutoFocusEngine.PlanFinalApproach(900, 1000, -1, 0, 0, 5000), Is.EqualTo(((int?)null, 1000)), "no overshoot distance");
                Assert.That(AutoFocusEngine.PlanFinalApproach(900, 1000, 0, 50, 0, 5000), Is.EqualTo(((int?)null, 1000)), "no direction");
            });
        }

        [Test]
        public async Task Fallback_SweepEndsBelowTheFittedPoint_OvershootsThenApproachesFromAbove() {
            // The default walk ends on the low side (9975) and the seed direction is decreasing, so the fitted point must be
            // approached from above: the only change from today's run is a waypoint at Focus + step (overshoot = step, no
            // backlash configured) inserted before the final move to Focus.
            var off = await RunSweep(Focus + 10, null);
            var fallback = await RunSweep(Focus + 10, o => o.TargetHfr = 0.5);

            var expected = off.History.Take(off.History.Length - 1).Concat(new[] { Focus + StepSize, Focus }).ToArray();
            Assert.Multiple(() => {
                Assert.That(off.History[^1], Is.EqualTo(Focus), "sanity: today's final move is the fitted point");
                Assert.That(fallback.Result.Succeeded, Is.True);
                Assert.That(fallback.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted));
                Assert.That(fallback.Completed.Iteration, Is.EqualTo(1), "the verification passed, so there is no repeat");
                Assert.That(fallback.History, Is.EqualTo(expected).AsCollection, "today's walk, then waypoint above, then down to the fit");
            });
        }

        [TestCase(false, -1)]
        [TestCase(true, 1)]
        public async Task Fallback_BacklashLargerThanTheRunUp_OvershootsThenApproachesInTheSeedDirection(bool reverse, int approachSign) {
            // BacklashIn 100 makes the overshoot distance 100, more than the 25 the sweep ends away from the fitted point,
            // so the last two moves are the waypoint (100 on the far side of the approach) and then the fitted point.
            var start = reverse ? Focus - 10 : Focus + 10;
            var run = await RunSweep(start, o => {
                o.TargetHfr = 0.5;
                o.ReverseInitialDirection = reverse;
            }, configureProfile: profile => profile.ActiveProfile.FocuserSettings.BacklashIn.Returns(100));

            var finalPosition = run.History[^1];
            Assert.Multiple(() => {
                Assert.That(run.Result.Succeeded, Is.True);
                Assert.That(run.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted));
                Assert.That(finalPosition, Is.EqualTo((int)Math.Round(run.Result.RegionResults[0].EstimatedFinalFocuserPosition)));
                Assert.That(run.History[^2], Is.EqualTo(finalPosition - approachSign * 100),
                    "the waypoint is the overshoot distance beyond the fitted point, against the approach direction");
                Assert.That(Math.Sign(finalPosition - run.History[^2]), Is.EqualTo(approachSign), "the last move arrives in the seed direction");
                Assert.That(run.Completed.Iteration, Is.EqualTo(1));
            });
        }

        // A single bad frame exactly at the vertex (Focus): the sweep grid at d = 2 mod 5 never samples it, so the fit is clean
        // and the fitted point lands on Focus, where the verification frame then reads 1.2 against a fitted minimum of ~1.0.
        private static DegradationScenario NotchAtFocus() => SteepScenario(pos => pos == Focus ? 0.2 : 0.0);

        [Test]
        public async Task Fallback_VerificationMiss_RepeatsExactlyOnce_AndASecondMissIsNotAFailure() {
            AutoFocusEngineOptions captured = null;
            var run = await RunSweep(Focus + 12, o => {
                captured = o;
                o.TargetHfr = 0.5;
            }, NotchAtFocus());

            Assert.Multiple(() => {
                Assert.That(run.Result.Succeeded, Is.True, "a verification miss is a warning, never a failure");
                Assert.That(run.Completed.Iteration, Is.EqualTo(2), "exactly one re-centered repeat, however the second pass ends");
                Assert.That(captured.TargetHfr, Is.EqualTo(0.5), "the run-local target T' is never written back to the option");
            });
        }

        [Test]
        public async Task Fallback_TakesTheVerificationFrameEvenWithoutHfrImprovementValidation() {
            // The repeat decision needs the verification frame; with ValidateHfrImprovement off today's path takes none. The
            // notch only exists in a frame measured AT the fitted point, so a repeat proves the frame was taken.
            var run = await RunSweep(Focus + 12, o => {
                o.TargetHfr = 0.5;
                o.ValidateHfrImprovement = false;
            }, NotchAtFocus());

            Assert.Multiple(() => {
                Assert.That(run.Result.Succeeded, Is.True);
                Assert.That(run.Completed.Iteration, Is.EqualTo(2));
            });
        }

        [Test]
        public async Task FeatureOff_NeverTakesAVerificationFrameWithoutHfrImprovementValidation() {
            // Same notch scenario with the feature off: nothing measures the fitted point, so there is no repeat.
            var run = await RunSweep(Focus + 12, o => o.ValidateHfrImprovement = false, NotchAtFocus());

            Assert.Multiple(() => {
                Assert.That(run.Result.Succeeded, Is.True);
                Assert.That(run.Completed.Iteration, Is.EqualTo(1));
            });
        }
    }
}
