using System;
using System.Collections.Generic;
using NINA.Joko.Plugins.HocusFocus.AutoFocus;
using NINA.Joko.Plugins.HocusFocus.Interfaces;
using NINA.Joko.Plugins.HocusFocus.Tests.TestDoubles;
using NINA.Profile.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace NINA.Joko.Plugins.HocusFocus.Tests.AutoFocus;

[TestFixture]
public class AutoFocusOptionsTests {

    private static (AutoFocusOptions options, InMemoryPluginOptionsAccessor store, IProfileService profile) Build() {
        var profile = Substitute.For<IProfileService>();
        var store = new InMemoryPluginOptionsAccessor();
        var options = new AutoFocusOptions(profile, store);
        return (options, store, profile);
    }

    [Test]
    public void Defaults_AreLoadedFromAccessor() {
        var (options, _, _) = Build();
        Assert.Multiple(() => {
            Assert.That(options.MaxConcurrent, Is.EqualTo(0));
            Assert.That(options.AutoFocusTimeoutSeconds, Is.EqualTo((int)TimeSpan.FromMinutes(10).TotalSeconds));
            Assert.That(options.ValidateHfrImprovement, Is.True);
            Assert.That(options.HFRImprovementThreshold, Is.EqualTo(0.15));
            Assert.That(options.SavePath, Is.EqualTo(""));
            Assert.That(options.Save, Is.False);
            Assert.That(options.KeepFramesForReview, Is.False);
            Assert.That(options.LastSelectedLoadPath, Is.EqualTo(""));
            Assert.That(options.FocuserOffset, Is.EqualTo(0));
            // Wave 14: 1 -> 0. The Grubbs rejection is OFF by default; a profile that stores 1 keeps 1.
            Assert.That(options.MaxOutlierRejections, Is.EqualTo(0));
            Assert.That(options.OutlierRejectionConfidence, Is.EqualTo(0.95));
            Assert.That(options.WeightedHyperbolicFitEnabled, Is.True);
        });
    }

    [Test]
    public void Setters_PersistToAccessor() {
        var (options, store, _) = Build();
        options.MaxConcurrent = 4;
        options.AutoFocusTimeoutSeconds = 900;
        options.ValidateHfrImprovement = false;
        options.HFRImprovementThreshold = 0.25;
        options.SavePath = @"C:\AF";
        options.Save = true;
        options.KeepFramesForReview = true;
        options.LastSelectedLoadPath = @"C:\AF\last";
        options.FocuserOffset = -10;
        options.MaxOutlierRejections = 3;
        options.OutlierRejectionConfidence = 0.93;
        options.WeightedHyperbolicFitEnabled = false;

        Assert.Multiple(() => {
            Assert.That(store.Snapshot["MaxConcurrent"], Is.EqualTo(4));
            Assert.That(store.Snapshot["AutoFocusTimeoutSeconds"], Is.EqualTo(900));
            Assert.That(store.Snapshot["ValidateHfrImprovement"], Is.False);
            Assert.That(store.Snapshot["HFRImprovementThreshold"], Is.EqualTo(0.25));
            Assert.That(store.Snapshot["SavePath"], Is.EqualTo(@"C:\AF"));
            Assert.That(store.Snapshot["Save"], Is.True);
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.KeepFramesForReview)], Is.True);
            Assert.That(store.Snapshot["LastSelectedLoadPath"], Is.EqualTo(@"C:\AF\last"));
            Assert.That(store.Snapshot["FocuserOffset"], Is.EqualTo(-10));
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.MaxOutlierRejections)], Is.EqualTo(3));
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.OutlierRejectionConfidence)], Is.EqualTo(0.93));
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.WeightedHyperbolicFitEnabled)], Is.False);
        });
    }

    [Test]
    public void ResetDefaults_RestoresDocumentedDefaults() {
        var (options, _, _) = Build();
        options.MaxConcurrent = 8;
        options.HFRImprovementThreshold = 0.99;
        options.Save = true;
        options.KeepFramesForReview = true;
        options.MaxOutlierRejections = 4;
        options.OutlierRejectionConfidence = 0.80;

        options.ResetDefaults();

        Assert.Multiple(() => {
            Assert.That(options.MaxConcurrent, Is.EqualTo(0));
            Assert.That(options.HFRImprovementThreshold, Is.EqualTo(0.15));
            Assert.That(options.Save, Is.False);
            Assert.That(options.KeepFramesForReview, Is.False);
            // Wave 14: 1 -> 0. `ResetDefaults` and the accessor fall-back are the SAME default and must not
            // drift apart -- a Reset that restored 1 while a fresh install resolved 0 is two products.
            Assert.That(options.MaxOutlierRejections, Is.EqualTo(0));
            Assert.That(options.OutlierRejectionConfidence, Is.EqualTo(0.95));
            Assert.That(options.WeightedHyperbolicFitEnabled, Is.True);
        });
    }

    [Test]
    public void TheTwoCodeDefaultSites_ResolveToTheSameBudget_OrAFreshInstallAndAResetAreTwoProducts() {
        // NOT a witness for wave 14's 1 -> 0 change: this assertion held before it and holds after, which is
        // exactly the point. `MaxOutlierRejections` has TWO code-default sites -- `InitializeOptions`'s
        // `GetValueInt32(..., N)` fall-back and `ResetDefaults`'s literal -- and the two tests above pin them
        // SEPARATELY, so they cannot drift to the same wrong value but they CAN drift to two different ones:
        // a fresh install would then resolve one budget and "Reset to defaults" would install another, with
        // nothing in the product saying so. Verified to fail against a mutant with the two sites disagreeing.
        var (fresh, _, _) = Build();
        var fallBack = fresh.MaxOutlierRejections;

        var (reset, _, _) = Build();
        reset.MaxOutlierRejections = 4;
        reset.ResetDefaults();

        Assert.That(reset.MaxOutlierRejections, Is.EqualTo(fallBack),
            "ResetDefaults and the accessor fall-back are the same default and must move together");
    }

    [TestCase(nameof(AutoFocusOptions.MaxConcurrent), 4)]
    [TestCase(nameof(AutoFocusOptions.AutoFocusTimeoutSeconds), 1200)]
    [TestCase(nameof(AutoFocusOptions.ValidateHfrImprovement), false)]
    [TestCase(nameof(AutoFocusOptions.HFRImprovementThreshold), 0.5)]
    [TestCase(nameof(AutoFocusOptions.Save), true)]
    [TestCase(nameof(AutoFocusOptions.KeepFramesForReview), true)]
    [TestCase(nameof(AutoFocusOptions.SavePath), "x")]
    [TestCase(nameof(AutoFocusOptions.LastSelectedLoadPath), "y")]
    [TestCase(nameof(AutoFocusOptions.FocuserOffset), 5)]
    [TestCase(nameof(AutoFocusOptions.MaxOutlierRejections), 2)]
    [TestCase(nameof(AutoFocusOptions.OutlierRejectionConfidence), 0.93)]
    [TestCase(nameof(AutoFocusOptions.WeightedHyperbolicFitEnabled), false)]
    public void Setter_RaisesPropertyChanged(string propertyName, object newValue) {
        var (options, _, _) = Build();
        var raised = new List<string>();
        options.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        var prop = typeof(AutoFocusOptions).GetProperty(propertyName);
        prop.SetValue(options, Convert.ChangeType(newValue, prop.PropertyType));
        Assert.That(raised, Does.Contain(propertyName));
    }

    [Test]
    public void HFRImprovementThreshold_RejectsNonFinite() {
        var (options, _, _) = Build();
        Assert.Multiple(() => {
            Assert.Throws<ArgumentException>(() => options.HFRImprovementThreshold = double.NaN);
            Assert.Throws<ArgumentException>(() => options.HFRImprovementThreshold = double.PositiveInfinity);
        });
    }

    [Test]
    public void AutoFocusTimeoutSeconds_RejectsZeroOrNegative() {
        var (options, _, _) = Build();
        Assert.Throws<ArgumentException>(() => options.AutoFocusTimeoutSeconds = 0);
        Assert.Throws<ArgumentException>(() => options.AutoFocusTimeoutSeconds = -5);
    }

    [Test]
    public void OutlierRejectionConfidence_RejectsOutOfRange() {
        var (options, _, _) = Build();
        Assert.Throws<ArgumentException>(() => options.OutlierRejectionConfidence = 0.5);
        Assert.Throws<ArgumentException>(() => options.OutlierRejectionConfidence = 1.0);
    }

    [Test]
    public void Setter_DoesNotRaiseWhenUnchanged() {
        var (options, _, _) = Build();
        options.MaxConcurrent = 5;
        var raised = new List<string>();
        options.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        options.MaxConcurrent = 5;
        Assert.That(raised, Is.Empty);
    }

    [Test]
    public void ProfileChanged_ReinitializesValues() {
        var profile = Substitute.For<IProfileService>();
        var store = new InMemoryPluginOptionsAccessor();
        var options = new AutoFocusOptions(profile, store);
        options.MaxConcurrent = 7;
        Assert.That(options.MaxConcurrent, Is.EqualTo(7));

        store.Clear();
        profile.ProfileChanged += Raise.Event<EventHandler>(profile, EventArgs.Empty);

        Assert.That(options.MaxConcurrent, Is.EqualTo(0));
    }

    [Test]
    public void Constructor_ThrowsOnNullAccessor() {
        var profile = Substitute.For<IProfileService>();
        Assert.Throws<ArgumentNullException>(() => new AutoFocusOptions(profile, null));
    }

    [Test]
    public void HyperbolicFitModel_DefaultsToHybrid() {
        // A profile that never chose a fit model => the Hybrid best-fit model is the default.
        var (options, _, _) = Build();
        Assert.That(options.HyperbolicFitModel, Is.EqualTo(HyperbolicFitModel.Hybrid));
    }

    [Test]
    public void HyperbolicFitModel_IgnoresLegacyUnevenBoolean() {
        // The legacy UnevenHyperbolicFitEnabled boolean has been removed. A value left in the store from an
        // older version must no longer influence the fit model: a profile that never chose a HyperbolicFitModel
        // still defaults to Hybrid.
        var profile = Substitute.For<IProfileService>();
        var store = new InMemoryPluginOptionsAccessor();
        store.SetValueBoolean("UnevenHyperbolicFitEnabled", true);

        var options = new AutoFocusOptions(profile, store);

        Assert.That(options.HyperbolicFitModel, Is.EqualTo(HyperbolicFitModel.Hybrid));
    }

    [Test]
    public void HyperbolicFitModel_SetterPersistsEnum() {
        var (options, store, _) = Build();
        options.HyperbolicFitModel = HyperbolicFitModel.TiltedHyperbola;
        Assert.That(store.Snapshot[nameof(AutoFocusOptions.HyperbolicFitModel)], Is.EqualTo(HyperbolicFitModel.TiltedHyperbola));
    }

    [Test]
    public void HyperbolicFitModel_ResetRestoresHybrid() {
        var (options, _, _) = Build();
        options.HyperbolicFitModel = HyperbolicFitModel.SmoothBlend;
        options.ResetDefaults();
        Assert.That(options.HyperbolicFitModel, Is.EqualTo(HyperbolicFitModel.Hybrid));
    }

    [Test]
    public void FitRejectionCriterion_Defaults() {
        var (options, _, _) = Build();
        Assert.Multiple(() => {
            Assert.That(options.FitRejectionCriterion, Is.EqualTo(FitRejectionCriterion.RSquared));
            Assert.That(options.ReducedChiSquaredRejectionThreshold, Is.EqualTo(5.0));
        });
    }

    [Test]
    public void FitRejectionCriterion_SettersPersist() {
        var (options, store, _) = Build();
        options.FitRejectionCriterion = FitRejectionCriterion.ReducedChiSquared;
        options.ReducedChiSquaredRejectionThreshold = 8.0;
        Assert.Multiple(() => {
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.FitRejectionCriterion)], Is.EqualTo(FitRejectionCriterion.ReducedChiSquared));
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.ReducedChiSquaredRejectionThreshold)], Is.EqualTo(8.0));
        });
    }

    [Test]
    public void FitRejectionCriterion_ResetRestoresDefaults() {
        var (options, _, _) = Build();
        options.FitRejectionCriterion = FitRejectionCriterion.ReducedChiSquared;
        options.ReducedChiSquaredRejectionThreshold = 12.0;
        options.ResetDefaults();
        Assert.Multiple(() => {
            Assert.That(options.FitRejectionCriterion, Is.EqualTo(FitRejectionCriterion.RSquared));
            Assert.That(options.ReducedChiSquaredRejectionThreshold, Is.EqualTo(5.0));
        });
    }

    [Test]
    public void FitRejectionCriterion_SetterRaisesPropertyChanged() {
        var (options, _, _) = Build();
        var raised = new List<string>();
        options.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        options.FitRejectionCriterion = FitRejectionCriterion.ReducedChiSquared;
        options.ReducedChiSquaredRejectionThreshold = 7.5;
        Assert.Multiple(() => {
            Assert.That(raised, Does.Contain(nameof(AutoFocusOptions.FitRejectionCriterion)));
            Assert.That(raised, Does.Contain(nameof(AutoFocusOptions.ReducedChiSquaredRejectionThreshold)));
        });
    }

    [Test]
    public void ReducedChiSquaredRejectionThreshold_RejectsNonFinite() {
        var (options, _, _) = Build();
        Assert.Multiple(() => {
            Assert.Throws<ArgumentException>(() => options.ReducedChiSquaredRejectionThreshold = double.NaN);
            Assert.Throws<ArgumentException>(() => options.ReducedChiSquaredRejectionThreshold = double.PositiveInfinity);
        });
    }

    // ---- Target HFR early stop ----

    [Test]
    public void TargetHfr_Defaults() {
        var (options, _, _) = Build();
        Assert.Multiple(() => {
            Assert.That(options.TargetHfr, Is.EqualTo(0.0), "0 = feature off");
            Assert.That(options.TargetHfrTolerancePercent, Is.EqualTo(3.0));
            Assert.That(options.TargetHfrRefineZonePercent, Is.EqualTo(10.0));
            Assert.That(options.TargetHfrRefineStepFactor, Is.EqualTo(0.5));
        });
    }

    [Test]
    public void TargetHfr_SettersPersistAndRoundTripThroughTheAccessor() {
        var (options, store, profile) = Build();
        options.TargetHfr = 2.4;
        options.TargetHfrTolerancePercent = 5.0;
        options.TargetHfrRefineZonePercent = 20.0;
        options.TargetHfrRefineStepFactor = 0.25;

        Assert.Multiple(() => {
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.TargetHfr)], Is.EqualTo(2.4));
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.TargetHfrTolerancePercent)], Is.EqualTo(5.0));
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.TargetHfrRefineZonePercent)], Is.EqualTo(20.0));
            Assert.That(store.Snapshot[nameof(AutoFocusOptions.TargetHfrRefineStepFactor)], Is.EqualTo(0.25));
        });

        // A second instance over the same store sees the persisted values (profile reload path).
        var reloaded = new AutoFocusOptions(profile, store);
        Assert.Multiple(() => {
            Assert.That(reloaded.TargetHfr, Is.EqualTo(2.4));
            Assert.That(reloaded.TargetHfrTolerancePercent, Is.EqualTo(5.0));
            Assert.That(reloaded.TargetHfrRefineZonePercent, Is.EqualTo(20.0));
            Assert.That(reloaded.TargetHfrRefineStepFactor, Is.EqualTo(0.25));
        });
    }

    [Test]
    public void TargetHfr_ResetDefaultsRestoresDefaults() {
        var (options, _, _) = Build();
        options.TargetHfr = 3.0;
        options.TargetHfrTolerancePercent = 10.0;
        options.TargetHfrRefineZonePercent = 50.0;
        options.TargetHfrRefineStepFactor = 0.2;

        options.ResetDefaults();

        Assert.Multiple(() => {
            Assert.That(options.TargetHfr, Is.EqualTo(0.0));
            Assert.That(options.TargetHfrTolerancePercent, Is.EqualTo(3.0));
            Assert.That(options.TargetHfrRefineZonePercent, Is.EqualTo(10.0));
            Assert.That(options.TargetHfrRefineStepFactor, Is.EqualTo(0.5));
        });
    }

    [TestCase(nameof(AutoFocusOptions.TargetHfr), 2.5)]
    [TestCase(nameof(AutoFocusOptions.TargetHfrTolerancePercent), 7.0)]
    [TestCase(nameof(AutoFocusOptions.TargetHfrRefineZonePercent), 25.0)]
    [TestCase(nameof(AutoFocusOptions.TargetHfrRefineStepFactor), 0.75)]
    public void TargetHfr_SettersRaisePropertyChanged(string propertyName, double newValue) {
        var (options, _, _) = Build();
        var raised = new List<string>();
        options.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        typeof(AutoFocusOptions).GetProperty(propertyName).SetValue(options, newValue);
        Assert.That(raised, Does.Contain(propertyName));
    }

    // Each row: property, lowest accepted, highest accepted (null = unbounded above), just-outside-low, just-outside-high.
    [TestCase(nameof(AutoFocusOptions.TargetHfr), 0.0, 1000.0, -0.001, null)]
    [TestCase(nameof(AutoFocusOptions.TargetHfrTolerancePercent), 0.5, 50.0, 0.499, 50.001)]
    [TestCase(nameof(AutoFocusOptions.TargetHfrRefineZonePercent), 0.0, 100.0, -0.001, 100.001)]
    [TestCase(nameof(AutoFocusOptions.TargetHfrRefineStepFactor), 0.1, 1.0, 0.099, 1.001)]
    public void TargetHfr_RangeBoundariesAreAcceptedAndJustOutsideIsRejected(
        string propertyName, double lowestAccepted, double highestAccepted, double belowLow, double? aboveHigh) {
        var (options, store, _) = Build();
        var prop = typeof(AutoFocusOptions).GetProperty(propertyName);

        Assert.Multiple(() => {
            // Move off the default first so a boundary equal to the default still exercises the setter.
            Assert.DoesNotThrow(() => prop.SetValue(options, highestAccepted), $"{propertyName} high boundary");
            Assert.That(prop.GetValue(options), Is.EqualTo(highestAccepted));
            Assert.DoesNotThrow(() => prop.SetValue(options, lowestAccepted), $"{propertyName} low boundary");
            Assert.That(prop.GetValue(options), Is.EqualTo(lowestAccepted));

            var ex = Assert.Throws<System.Reflection.TargetInvocationException>(() => prop.SetValue(options, belowLow));
            Assert.That(ex.InnerException, Is.TypeOf<ArgumentException>());
            if (aboveHigh.HasValue) {
                var exHigh = Assert.Throws<System.Reflection.TargetInvocationException>(() => prop.SetValue(options, aboveHigh.Value));
                Assert.That(exHigh.InnerException, Is.TypeOf<ArgumentException>());
            }

            // A rejected value must neither stick nor persist: the setters throw, they do not clamp.
            Assert.That(prop.GetValue(options), Is.EqualTo(lowestAccepted));
            Assert.That(store.Snapshot[propertyName], Is.EqualTo(lowestAccepted));
        });
    }

    [TestCase(nameof(AutoFocusOptions.TargetHfr))]
    [TestCase(nameof(AutoFocusOptions.TargetHfrTolerancePercent))]
    [TestCase(nameof(AutoFocusOptions.TargetHfrRefineZonePercent))]
    [TestCase(nameof(AutoFocusOptions.TargetHfrRefineStepFactor))]
    public void TargetHfr_RejectsNaNAndInfinity(string propertyName) {
        var (options, _, _) = Build();
        var prop = typeof(AutoFocusOptions).GetProperty(propertyName);
        var before = prop.GetValue(options);

        Assert.Multiple(() => {
            foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity }) {
                var ex = Assert.Throws<System.Reflection.TargetInvocationException>(() => prop.SetValue(options, bad), $"{propertyName}={bad}");
                Assert.That(ex.InnerException, Is.TypeOf<ArgumentException>());
            }
            Assert.That(prop.GetValue(options), Is.EqualTo(before));
        });
    }
}
