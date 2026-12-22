using GoatShot.App.Services;

namespace GoatShot.Tests;

[TestClass]
public sealed class RecordingFramePacingTests
{
    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(34, 1)]
    [DataRow(40, 1)]
    [DataRow(68, 2)]
    [DataRow(167, 5)]
    [DataRow(5010, 149)]
    public void Mp4SampleSlot_UsesNearestCaptureDeadlineAndCapsAtLastSlot(int milliseconds, int expected)
    {
        Assert.AreEqual(expected, RecordingService.Mp4SampleSlot(TimeSpan.FromMilliseconds(milliseconds), 30, 150));
    }

    [TestMethod]
    public void RecordingFrameTimer_CanCancelPendingDeadline()
    {
        using var cancellation = new CancellationTokenSource();
        using var timer = new RecordingFrameTimer(cancellation.Token);
        timer.Wait(TimeSpan.Zero);
        cancellation.CancelAfter(25);
        Assert.ThrowsExactly<OperationCanceledException>(() => timer.Wait(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public void ExpectedMp4FrameCount_UsesDurationAndFps()
    {
        Assert.AreEqual(80, RecordingService.ExpectedMp4FrameCount(TimeSpan.FromSeconds(8), 10));
        Assert.AreEqual(375, RecordingService.ExpectedMp4FrameCount(TimeSpan.FromSeconds(12.5), 30));
    }

    [TestMethod]
    public void ExpectedMp4FrameCount_ClampsToRecordingFrameLimit()
    {
        Assert.AreEqual(1_800, RecordingService.ExpectedMp4FrameCount(TimeSpan.FromMinutes(20), 60));
    }

    [TestMethod]
    public void DesiredPacedMp4FrameCount_FillsMissedConstantFpsSlots()
    {
        var desired = RecordingService.DesiredPacedMp4FrameCount(
            TimeSpan.FromSeconds(4.5),
            TimeSpan.FromSeconds(8),
            framesPerSecond: 10,
            currentFrameCount: 32);

        Assert.AreEqual(45, desired);
    }

    [TestMethod]
    public void DesiredPacedMp4FrameCount_NeverMovesBackwardOrPastExpectedDuration()
    {
        var keepsCurrent = RecordingService.DesiredPacedMp4FrameCount(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(8),
            framesPerSecond: 10,
            currentFrameCount: 20);
        var clampsToExpected = RecordingService.DesiredPacedMp4FrameCount(
            TimeSpan.FromSeconds(12),
            TimeSpan.FromSeconds(8),
            framesPerSecond: 10,
            currentFrameCount: 72);

        Assert.AreEqual(20, keepsCurrent);
        Assert.AreEqual(80, clampsToExpected);
    }
}
