using OpenCvSharp;

namespace Ninja3Worker;

internal static class HayabusaWeaponReplay
{
    public static object Verify(string directory)
    {
        using var cooldown = Load("cooldown.png");
        using var thirdReady = Load("third-ready.png");
        using var bothReady = Load("both-ready.png");
        using var result = Load("settlement.png");
        using var relay = Load("relay-ready.png");
        using var cooldown28 = Load("fourth-cooldown-28.png");
        using var cooldown95 = Load("fourth-cooldown-95.png");
        var second = new ScreenPoint(522, 618);
        var third = new ScreenPoint(634, 618);
        var first = new ScreenPoint(380, 628);
        var fourth = new ScreenPoint(900, 628);
        var weapons = new HayabusaWeapons(requireBossBar: false);
        int checks = 0, time = 0;

        Check(cooldown, null);
        Check(thirdReady, null);
        Check(thirdReady, first);
        weapons.Accepted(first, Task.FromResult(true));
        Check(thirdReady, third);
        weapons.Accepted(third, Task.FromResult(true));
        Check(thirdReady, null);
        Check(bothReady, null);
        Check(bothReady, second);
        weapons.Accepted(second, Task.FromResult(false));
        Check(bothReady, second);
        weapons.Accepted(second, Task.FromResult(true));
        Check(bothReady, null, first);
        Check(cooldown, null);
        Check(bothReady, null);
        Check(bothReady, null);
        for (int i = 0; i <= 5; i++) Check(cooldown, null);
        Check(bothReady, null);
        Check(bothReady, second);
        weapons.Reset();
        Check(result, null);
        Check(result, null);
        using var rgba = bothReady.CvtColor(ColorConversionCodes.BGR2RGBA);
        Check(rgba, null);
        Check(rgba, second);
        foreach (Mat frame in new[] { cooldown28, cooldown95, relay })
        {
            weapons.Reset();
            Check(frame, null);
            Check(frame, first);
            weapons.Accepted(first, Task.FromResult(true));
            for (int i = 0; i < 4; i++) Check(frame, null);
            Check(frame, frame == relay ? fourth : null);
        }
        weapons.Accepted(fourth, Task.FromResult(true));
        Check(relay, null);
        weapons.Reset();
        Check(cooldown, first, first);
        return new { passed = true, checks, slots = 4 };

        void Check(Mat frame, ScreenPoint? expected, ScreenPoint? firstReady = null)
        {
            ScreenPoint? actual = weapons.Observe(frame, firstReady, Qpc.Milliseconds(time += 200));
            if (actual != expected)
                throw new InvalidDataException($"隼白武器回放第 {checks + 1} 帧应为 {expected}，读到 {actual}。");
            checks++;
        }

        Mat Load(string name)
        {
            string path = Path.Combine(directory, name);
            var frame = Cv2.ImRead(path);
            if (frame.Size() == new Size(FrameLoop.Width, FrameLoop.Height)) return frame;
            frame.Dispose();
            throw new InvalidDataException($"隼白武器回放需要 1280×720 画面 {path}。");
        }
    }
}
