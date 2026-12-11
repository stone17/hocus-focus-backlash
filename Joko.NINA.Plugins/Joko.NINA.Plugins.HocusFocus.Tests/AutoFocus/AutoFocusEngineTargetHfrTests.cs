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

        private static DegradationScenario SteepScenario() {
            return new DegradationScenario(Focus, StepSize) {
                BaselineHfr = pos => Math.Sqrt(1.0 + Math.Pow(0.12 * (pos - Focus), 2.0))
            };
        }

        private static async Task<RunOutcome> RunSweep(int start, Action<AutoFocusEngineOptions> configure) {
            var scenario = SteepScenario();
            var options = AutoFocusEngineSweepBatteryTests.DefaultSweepOptions(scenario, OffsetSteps);
            configure?.Invoke(options);
            var harness = AutoFocusEngineSweepBatteryTests.BuildHarness(scenario, options, start, Focus - 5000, Focus + 5000);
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
            // Nothing ever reaches 0.5 (the floor is 1.0), so target mode must never accept. Until Phase 4 changes the
            // fallback, the walk AND the final fit move must be exactly the target-off run: serializing the analysis
            // changes timing, not the trajectory.
            var off = await RunSweep(Focus + 10, null);
            var unreachable = await RunSweep(Focus + 10, o => o.TargetHfr = 0.5);

            Assert.Multiple(() => {
                Assert.That(unreachable.Result.Succeeded, Is.True);
                Assert.That(unreachable.Result.StopReason, Is.EqualTo(AutoFocusStopReason.Fitted));
                Assert.That(unreachable.History, Is.EqualTo(off.History).AsCollection);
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
    }
}
