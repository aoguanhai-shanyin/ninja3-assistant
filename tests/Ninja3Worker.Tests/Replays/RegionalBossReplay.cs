using System.Runtime.InteropServices;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class RegionalBossReplay
{
    public static async Task<object> Verify(string repository, string assets)
    {
        string directory = Path.Combine(repository, "tests/fixtures/experiments/2026-11-27/regional-boss");
        string original = Path.Combine(directory, "user-card-original.png");
        string restored = Path.Combine(directory, "user-card-full.png");
        string expired = Path.Combine(directory, "current-screen.png");
        using (var crop = Cv2.ImRead(original))
        using (var enlarged = new Mat())
        using (var full = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC3, Scalar.Black))
        {
            if (crop.Empty()) throw new InvalidDataException("缺少用户提供的地区首领卡片裁图。");
            // Restore only the supplied pixels; the unobserved right-hand background remains blank.
            int height = (int)Math.Round(crop.Height * (double)RegionalBossChat.Area.Width / crop.Width);
            Cv2.Resize(crop, enlarged, new(RegionalBossChat.Area.Width, height));
            using var source = new Mat(enlarged, new Rect(0, 0, enlarged.Width, Math.Min(full.Height, enlarged.Height)));
            using var target = new Mat(full, new Rect(0, 0, source.Width, source.Height));
            source.CopyTo(target);
            Cv2.ImWrite(restored, full);
        }
        using var engine = await OnnxOcr.Open(assets);
        var available = Read(restored);
        Check(available.Chat.RegionSelected && available.Chat.Join is not null,
            $"用户提供的首领关卡、1/5人数与加入队伍按钮未通过真实OCR识别：{available.Text}；{available.Chat}");
        var unavailable = Read(expired);
        Check(unavailable.Chat.RegionSelected && unavailable.Chat.Join is null,
            "真实失效卡片被误判为可加入。");
        Check(OcrLabels.Find(unavailable.Words, "超时失效", RegionalBossChat.Area).Length != 0,
            "失效负例未实际识别到超时失效文字。");
        using (var current = Cv2.ImRead(expired))
        using (var navigation = new TaskMenuNavigation(assets))
        {
            navigation.Recognize(new(1, 1, Qpc.Now), SimulationReplay.ToCapture(current));
            Check(navigation.HasEnteredGame && !navigation.AwaitingKnownPage,
                "从真实地区聊天页启动时，前置主页导航没有可用的退出路径。");
        }
        using var resultReader = new RegionalBossResultReader(assets);
        using var victory = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.Black);
        using (var label = Cv2.ImRead(Path.Combine(assets, "hayabusa-victory.png")))
        using (var target = new Mat(victory, new Rect(400, 300, label.Width, label.Height)))
            Cv2.CvtColor(label, target, ColorConversionCodes.BGR2RGBA);
        Check(resultReader.Victory(victory) && !resultReader.Defeat(victory),
            "通用成功结算字样不应依赖Boss头像或名字。");
        using var blank = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.Black);
        Check(!resultReader.Victory(blank), "未知结果被判为成功。");
        return new
        {
            verified = true,
            positive = new { image = restored, available.Text, available.Chat, available.Words },
            expired = new { image = expired, unavailable.Text, unavailable.Chat, unavailable.Words },
            startFromChatNavigation = true,
            genericVictory = true,
            unknownNotSuccess = true
        };

        (string Text, OcrQueue.Word[] Words, RegionalBossChat.Reading Chat) Read(string path)
        {
            using var bgr = Cv2.ImRead(path);
            if (bgr.Empty() || bgr.Width != FrameLoop.Width || bgr.Height != FrameLoop.Height)
                throw new InvalidDataException($"地区聊天回放帧无效：{path}");
            using var bgra = new Mat();
            using var patch = new Mat(bgr, RegionalBossChat.Area);
            using var chat = new Mat();
            Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
            Cv2.CvtColor(patch, chat, ColorConversionCodes.BGR2BGRA);
            Check(RegionalBossChat.Visible(bgra), $"真实聊天帧未通过面板检测：{path}");
            byte[] pixels = new byte[chat.Width * chat.Height * 4];
            Marshal.Copy(chat.Data, pixels, 0, pixels.Length);
            var result = engine.Recognize(pixels, chat.Width, chat.Height);
            return (result.Text, result.Words, RegionalBossChat.Read(result.Words, bgra, bgra));
        }

        static void Check(bool valid, string message)
        {
            if (!valid) throw new InvalidOperationException(message);
        }
    }
}
