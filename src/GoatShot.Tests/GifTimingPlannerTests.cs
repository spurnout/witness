using GoatShot.App.Models;
using GoatShot.App.Services;

namespace GoatShot.Tests;

[TestClass]
public sealed class GifTimingPlannerTests
{
    [TestMethod]
    [DataRow(120)]
    [DataRow(60)]
    [DataRow(30)]
    [DataRow(7)]
    public void EncodingFrames_PreservesASecondAtTheSourceRate(int fps)
    {
        var plan = GifTimingPlanner.Plan(new RecordingSettings { FramesPerSecond = fps });
        var frames = Enumerable.Range(0, fps).Select(_ => new object()).ToArray();
        var encoded = plan.EncodingFrames(frames).ToArray();
        Assert.AreEqual(plan.EffectiveGifFrameRate, encoded.Length);
        Assert.AreEqual(1000, encoded.Sum(frame => frame.DelayMs));
        Assert.IsTrue(encoded.All(frame => frame.DelayMs > 0 && frame.DelayMs % 10 == 0));
    }

    [TestMethod]
    public void EncodingFrames_CoalescesPacingSlotsAndPreservesCompanionTimeline()
    {
        var plan = GifTimingPlanner.Plan(new RecordingSettings { FramesPerSecond = 120 });
        var first = new object();
        var last = new object();
        var frames = Enumerable.Repeat(first, 90).Concat(Enumerable.Repeat(last, 60)).ToArray();
        CollectionAssert.AreEqual(new[] { (0, 750), (90, 500) }, plan.EncodingFrames(frames).ToArray());
        Assert.AreEqual(150, frames.Length);
    }

    [TestMethod]
    public void EncodingFrames_RespectsExplicitMaxSpeed()
    {
        var plan = GifTimingPlanner.Plan(new RecordingSettings { FramesPerSecond = 30 },
            new AnimationExportOptions { GifTimingMode = "MaxSpeed" });
        Assert.AreEqual(20, plan.EncodingFrames(new[] { new object(), new object() }).Sum(frame => frame.DelayMs));
    }

    [TestMethod]
    public void BuildDelayPattern_ApproximatesSixtyFpsWithTenAndTwentyMillisecondDelays()
    {
        var delays = GifTimingPlanner.BuildDelayPattern(60);

        CollectionAssert.AreEqual(new[] { 20, 20, 10 }, delays.ToArray());
    }

    [TestMethod]
    public void Plan_CapsGifTimingAndRecommendsCompanionAboveOneHundredFps()
    {
        var plan = GifTimingPlanner.Plan(
            new RecordingSettings { FramesPerSecond = 120 },
            new AnimationExportOptions { CompanionFormat = "webm" });

        Assert.AreEqual(120, plan.CaptureFrameRate);
        Assert.AreEqual(100, plan.EffectiveGifFrameRate);
        Assert.IsTrue(plan.CompanionRecommended);
        Assert.AreEqual("webm", plan.CompanionFormat);
        StringAssert.Contains(plan.Message, "GIF timing capped");
    }

    [TestMethod]
    public void Plan_ClampsFrameRateAndFrameBudget()
    {
        var plan = GifTimingPlanner.Plan(
            new RecordingSettings { FramesPerSecond = 500 },
            new AnimationExportOptions { MaxFrames = 99_000 });

        Assert.AreEqual(120, plan.CaptureFrameRate);
        Assert.AreEqual(GifTimingPlanner.AbsoluteMaxFrames, plan.MaxFrames);
    }

    [TestMethod]
    public void Plan_MaxSpeedUsesTenMillisecondDelay()
    {
        var plan = GifTimingPlanner.Plan(
            new RecordingSettings { FramesPerSecond = 60 },
            new AnimationExportOptions { GifTimingMode = "max-speed" });

        CollectionAssert.AreEqual(new[] { 10 }, plan.FrameDelaysMs.ToArray());
    }
}
