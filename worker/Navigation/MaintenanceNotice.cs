using OpenCvSharp;

namespace Ninja3Worker;

internal enum MaintenanceState { None, Checking, Closed }

// A short-lived response to opening a feature. It can fade before the next 1 Hz menu frame.
internal sealed class MaintenanceNotice(OcrQueue ocr)
{
    private const string Region = "maintenance-notice";
    private FrameStamp? request;
    private bool seen;
    private readonly byte[] page = new byte[16 * 11 * 3];

    public MaintenanceState Read(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        if (request is { } sent)
        {
            if (sent.Generation == frame.Generation && frame.CapturedAt - sent.CapturedAt <= Qpc.Milliseconds(2500) &&
                pixels.Length == FrameLoop.BufferSize && SamePage(pixels))
            {
                var result = ocr.TakeConfirmed(frame, item => item.Frame == sent && item.Region == Region);
                if (result is null) return MaintenanceState.Checking;
                request = null;
                if (result is { Error: null, Text: { } text } && IsClosure(text))
                    return MaintenanceState.Closed;
            }
            request = null;
        }
        // One notice belongs to one activity, even when the next task starts in the same courtyard.
        if (!HasBanner(pixels)) seen = false;
        else if (!seen)
        {
            seen = true;
            SamplePage(pixels, page);
            Submit(frame, pixels);
            request = frame;
            return MaintenanceState.Checking;
        }
        return MaintenanceState.None;
    }

    internal static bool IsClosure(string value)
    {
        string text = OcrLabels.Compact(value);
        return text.Contains("服务器维护中") && (text.Contains("暂时关闭") || text.Contains("维护结束后")) ||
            text.Contains("服务器维护期间") && text.Contains("部分功能将无法使用");
    }

    private static int Offset(int x, int y) => ((FrameLoop.Height - 1 - y) * FrameLoop.Width + x) * 4;

    // Both notices span seven blocks of white strokes between dark margins. Reject ordinary
    // menus here without allocating an image or competing with the activity for the OCR queue.
    internal static bool HasBanner(ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length != FrameLoop.BufferSize) return false;
        for (int left = 360; left < 920; left += 80)
        {
            int dark = 0, white = 0;
            for (int x = left; x < left + 80; x += 4)
            {
                for (int y = 240; y <= 276; y += 36)
                {
                    int p = Offset(x, y);
                    if (pixels[p] < 128 && pixels[p + 1] < 128 && pixels[p + 2] < 128) dark++;
                }
                for (int y = 246; y < 270; y += 3)
                {
                    int p = Offset(x, y);
                    if (pixels[p] > 180 && pixels[p + 1] > 180 && pixels[p + 2] > 180) white++;
                }
            }
            if (dark < 32 || white is < 20 or > 110) return false;
        }
        return true;
    }

    // Compare the page behind the animated strip even if the text has faded.
    private bool SamePage(ReadOnlySpan<byte> pixels)
    {
        Span<byte> current = stackalloc byte[page.Length];
        SamplePage(pixels, current);
        int difference = 0;
        for (int i = 0; i < current.Length; i++) difference += Math.Abs(current[i] - page[i]);
        return difference < 20 * current.Length;
    }

    private static void SamplePage(ReadOnlySpan<byte> pixels, Span<byte> sample)
    {
        int i = 0;
        for (int y = 30; y < FrameLoop.Height; y += 60)
        {
            if (y is >= 234 and < 284) continue;
            for (int x = 40; x < FrameLoop.Width; x += 80)
            {
                pixels.Slice(Offset(x, y), 3).CopyTo(sample.Slice(i, 3));
                i += 3;
            }
        }
    }

    private unsafe void Submit(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        fixed (byte* address = pixels)
        {
            using var raw = Mat.FromPixelData(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, (nint)address);
            using var strip = new Mat(raw, new Rect(260, FrameLoop.Height - 284, 760, 50));
            using var upright = new Mat();
            Cv2.Flip(strip, upright, FlipMode.X);
            Cv2.CvtColor(upright, upright, ColorConversionCodes.RGBA2BGRA);
            ocr.Submit(frame, Region, upright);
        }
    }
}
