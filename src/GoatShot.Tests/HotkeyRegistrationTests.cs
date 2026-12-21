using System.Runtime.ExceptionServices;
using System.Windows.Interop;
using GoatShot.App.Models;
using GoatShot.App.Services;

namespace GoatShot.Tests;

[TestClass]
[DoNotParallelize]
public sealed class HotkeyRegistrationTests
{
    [TestMethod]
    public void Resume_RechecksOwnershipAndRecoversAfterAConflict()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                CheckRegistration();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static void CheckRegistration()
    {
        const HotkeyAction action = HotkeyAction.ToggleRecording;
        var bindings = KeybindCatalog.Definitions.Select(definition => new KeybindAssignment
        {
            Action = definition.Action,
            Gesture = definition.Action == action ? "Ctrl+Shift+Alt+F9" : ""
        }).ToArray();
        var owner = new System.Windows.Window();
        var competitor = new System.Windows.Window();
        try
        {
            new WindowInteropHelper(owner).EnsureHandle();
            new WindowInteropHelper(competitor).EnsureHandle();
            using var first = new HotkeyService(bindings);
            using var second = new HotkeyService(bindings);
            first.Attach(owner);
            if (!first.IsRegistered(action))
            {
                Assert.Inconclusive("The test shortcut is already owned by another application.");
            }

            first.Suspend();
            second.Attach(competitor);
            Assert.IsTrue(second.IsRegistered(action));
            first.Resume();
            Assert.IsFalse(first.IsRegistered(action));
            Assert.AreEqual(string.Empty, first.DisplayGesture(action));
            Assert.IsTrue(first.RegistrationReport.Any(line => line.EndsWith("unavailable", StringComparison.Ordinal)));

            second.Dispose();
            first.Suspend();
            first.Resume();
            Assert.IsTrue(first.IsRegistered(action));
            Assert.AreEqual("Ctrl + Alt + Shift + F9", first.DisplayGesture(action));
        }
        finally
        {
            owner.Close();
            competitor.Close();
        }
    }
}
