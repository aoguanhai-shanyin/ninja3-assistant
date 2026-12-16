using System.Runtime.InteropServices;

namespace Ninja3Worker;

internal static class SdkSessionVerification
{
    public static void Run(string folder, int index, bool starting, bool cancel)
    {
        string root = Path.GetFullPath(folder);
        nint module = MuMuCapture.LoadSdk(root);
        try
        {
            if (!NativeLibrary.TryGetExport(module, "ninja_test_recording_sdk", out _))
                throw new InvalidOperationException("SDK verification requires the recording fixture.");
            VerifySession(root, index, starting, cancel);
        }
        finally { NativeLibrary.Free(module); }
    }

    private static void VerifySession(string folder, int index, bool starting, bool cancel)
    {
        using var stopped = new CancellationTokenSource();
        int notices = 0;
        void DisplayPending(string _)
        {
            notices++;
            if (cancel) stopped.Cancel();
        }

        try
        {
            const string package = "com.pandadastudio.ninjamustdie3.mi";
            using var capture = new MuMuCapture(folder, index, package, stopped.Token,
                starting || cancel ? DisplayPending : null);
            if (cancel || notices != (starting ? 1 : 0))
                throw new InvalidOperationException("Unexpected game display startup result.");
            var device = new NativeTouchDevice(capture);
            byte[] pixels = new byte[FrameLoop.Width * FrameLoop.Height * 4];
            using (device.Connect())
            {
                capture.Capture(pixels);
                if (!capture.IsGameDisplay())
                    throw new InvalidOperationException("SDK could not validate the game on its existing connection.");
                if (device.TryDown(0, 320, 240, Qpc.Now - 1, out _))
                    throw new InvalidOperationException("Expired press reached the SDK.");
                VerifyLockDeadline(device, capture.SdkGate);
                Press(device);
            }
            // Disposing the input lease must leave the capture-owned SDK session usable.
            capture.Capture(pixels);
            using (device.Connect())
                Press(device);
        }
        catch (OperationCanceledException) when (cancel && stopped.IsCancellationRequested && notices == 1) { }
    }

    private static void Press(NativeTouchDevice device)
    {
        long before = Qpc.Now;
        if (!device.TryDown(0, 320, 240, long.MaxValue, out long started) || started < before || started > Qpc.Now)
            throw new InvalidOperationException("Recording SDK press timestamp is invalid.");
        device.Up(0);
    }

    private static void VerifyLockDeadline(NativeTouchDevice device, object gate)
    {
        using var entered = new ManualResetEventSlim();
        bool accepted = true;
        Exception? failure = null;
        long deadline = Qpc.Now + Qpc.Milliseconds(25);
        var blocked = new Thread(() =>
        {
            entered.Set();
            try { accepted = device.TryDown(0, 320, 240, deadline, out _); }
            catch (Exception error) { failure = error; }
        });
        lock (gate)
        {
            blocked.Start();
            if (!entered.Wait(TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException("Press thread did not start.");
            while (Qpc.Now <= deadline)
                Thread.Sleep(1);
        }
        if (!blocked.Join(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("Press thread did not leave the SDK lock.");
        if (failure is not null || accepted)
            throw new InvalidOperationException("Press was not rejected after waiting for the SDK lock.", failure);
    }
}
