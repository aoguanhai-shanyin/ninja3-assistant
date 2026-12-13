using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaFrameMotion
{
    private ulong previous;
    private long changed;
    public long ChangedAt => changed;

    public unsafe bool Observe(Mat image, long now)
    {
        ulong hash = 14695981039346656037UL;
        int channels = image.Channels();
        for (int y = 100; y < 550; y += 8)
        {
            byte* row = (byte*)image.Ptr(y);
            for (int x = 120; x < 1160; x += 8)
            {
                byte* p = row + x * channels;
                uint rgb = (uint)(p[0] | p[1] << 8 | p[2] << 16);
                hash = (hash ^ rgb) * 1099511628211UL;
            }
        }
        if (changed == 0 || previous != hash) changed = now;
        previous = hash;
        return now - changed < Qpc.Milliseconds(250);
    }

    public void Reset() => changed = 0;
}
