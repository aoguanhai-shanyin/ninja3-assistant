using System.Numerics;
using System.Text.Json;

namespace Ninja3Worker;

internal readonly record struct HayabusaBoard(string Id, string Name, string Phase, float Confidence, float Margin,
    float Progress, bool Onset, long Epoch, long ConfirmedAt);

internal sealed class HayabusaBoards
{
    private const int Columns = 12, Rows = 8, Channel = 100, Features = 500;
    private static readonly string[] Kinds = ["fire", "blackfire", "shuriken", "slash", "flash"];
    internal sealed record Board(string Id, string Name, string Phase, string[] Families);
    private readonly Board[] boards;
    private readonly float[][] references;
    private readonly int[] labels;
    private readonly int[] sequences;
    private readonly float[] progress;
    private readonly float minimum;
    private readonly float marginRequired;
    private sealed record Sample(long At, float[] Normal, float[] Mirrored);
    private readonly Queue<Sample> history = new(8);
    private readonly float[] emptyCosts;
    private long last;
    private long sampled;
    private int? locked;
    private int? candidate;
    private long candidateStart;
    private long candidateAt;
    private int hits;
    private long epoch;
    private long supported;
    private long quiet;
    private HayabusaBoard? match;

    public HayabusaBoards(string assets)
    {
        using var description = JsonDocument.Parse(File.ReadAllText(Path.Combine(assets, "hayabusa-boards.json")));
        var bank = description.RootElement;
        if (bank.GetProperty("feature_version").GetString() != "attack-formation-subsequence-dtw-v3")
            throw new InvalidDataException("隼白板子库格式不匹配。");
        minimum = bank.GetProperty("min_confidence").GetSingle();
        marginRequired = bank.GetProperty("min_margin").GetSingle();
        boards = bank.GetProperty("boards").Deserialize(WorkerDataJson.Default.BoardArray)
            ?? throw new InvalidDataException("隼白板子库缺少目录。");
        using var reader = new BinaryReader(File.OpenRead(Path.Combine(assets, "hayabusa-boards.bin")));
        int version = reader.ReadInt32(), count = reader.ReadInt32();
        if (version != 1 || count is < 1 or > 100_000 || reader.BaseStream.Length != 8L + count * (12L + Features * 4))
            throw new InvalidDataException("隼白板子库数据无效。");
        labels = Enumerable.Range(0, count).Select(_ => reader.ReadInt32()).ToArray();
        sequences = Enumerable.Range(0, count).Select(_ => reader.ReadInt32()).ToArray();
        progress = Enumerable.Range(0, count).Select(_ => reader.ReadSingle()).ToArray();
        if (Array.Exists(labels, label => (uint)label >= (uint)boards.Length))
            throw new InvalidDataException("隼白板子库标签越界。");
        references = new float[count][];
        emptyCosts = new float[count];
        for (int i = 0; i < count; i++)
        {
            var row = new float[Features];
            for (int j = 0; j < Features; j++)
                row[j] = reader.ReadSingle();
            Normalize(row);
            references[i] = row;
            emptyCosts[i] = row.Any(value => value != 0) ? 1 : 0;
        }
    }

    public HayabusaBoard? Read(FrameStamp frame, int rope, IReadOnlyList<HayabusaObject> attacks)
    {
        long now = frame.CapturedAt;
        if (last != 0 && (now <= last || now - last > Qpc.Milliseconds(500)))
            Reset();
        last = now;
        while (history.TryPeek(out var oldest) && now - oldest.At > Qpc.Milliseconds(2000))
            history.Dequeue();
        if (attacks.Count == 0)
        {
            sampled = now;
            if (history.Count == 8) history.Dequeue();
            history.Enqueue(new(now, emptyCosts, emptyCosts));
            if (quiet == 0)
                quiet = now;
            if (locked is not null && now - quiet < Qpc.Milliseconds(550))
                return Current();
            locked = candidate = null;
            hits = 0;
            return match = null;
        }
        quiet = 0;
        if (sampled != 0 && now - sampled < Qpc.Milliseconds(90))
            return Current();
        sampled = now;
        var features = Formation(rope, attacks);
        if (history.Count == 8) history.Dequeue();
        history.Enqueue(new(now, LocalCosts(features), LocalCosts(Mirror(features))));
        float[] normal = Costs(mirror: false), reflected = Costs(mirror: true);
        var bestRows = Enumerable.Repeat(-1, boards.Length).ToArray();
        var scores = Enumerable.Repeat(-1f, boards.Length).ToArray();
        for (int i = 0; i < references.Length; i++)
        {
            int label = labels[i];
            float value = 1 - Math.Min(normal[i], reflected[i]);
            if (value > scores[label])
            {
                scores[label] = value;
                bestRows[label] = i;
            }
        }
        int[] order = Enumerable.Range(0, scores.Length).OrderBy(index => scores[index]).ToArray();
        int best = order[^1];
        float confidence = scores[best], margin = confidence - (order.Length > 1 ? scores[order[^2]] : 0);
        if (locked is { } own)
        {
            if (scores[own] >= .65)
                supported = now;
            else if (now - supported > Qpc.Milliseconds(800))
                locked = null;
        }
        if (confidence < minimum || margin < marginRequired)
        {
            if (candidate != locked)
            {
                candidate = null;
                hits = 0;
            }
            return Current();
        }
        bool switching = locked is { } current && current != best;
        bool overlap = switching && boards[best].Families.Intersect(boards[locked!.Value].Families).Any();
        if (switching && (confidence < (overlap ? .90 : .86) || margin < (overlap ? .15 : .10) ||
            confidence - scores[locked!.Value] < (overlap ? .15 : .12)))
        {
            candidate = null;
            hits = 0;
            return Current();
        }
        if (candidate != best || now - candidateAt > Qpc.Milliseconds(650))
        {
            candidate = best;
            candidateStart = now;
            hits = 1;
        }
        else
            hits++;
        candidateAt = now;
        if (hits < (switching ? overlap ? 5 : 4 : 3) ||
            now - candidateStart < Qpc.Milliseconds(switching ? overlap ? 400 : 250 : 120))
            return Current();
        bool onset = locked != best;
        if (onset)
            epoch++;
        locked = best;
        supported = now;
        Board board = boards[best];
        return match = new(board.Id, board.Name, board.Phase, confidence, margin, progress[bestRows[best]], onset, epoch, now);
    }

    private HayabusaBoard? Current() => locked is not null && match is { } value ? value with { Onset = false } : null;

    private float[] LocalCosts(float[] features)
    {
        var local = new float[references.Length];
        for (int row = 0; row < local.Length; row++)
            local[row] = 1 - Math.Clamp(Dot(references[row], features), -1, 1);
        return local;
    }

    private float[] Costs(bool mirror)
    {
        var previous = new float[references.Length];
        var current = new float[references.Length];
        int count = 0;
        foreach (Sample token in history)
        {
            float[] local = mirror ? token.Mirrored : token.Normal;
            if (++count == 1)
            {
                local.CopyTo(previous, 0);
                continue;
            }
            for (int i = 0; i < references.Length; i++)
            {
                float prior = previous[i] + .008f;
                if (i > 0 && sequences[i] == sequences[i - 1])
                    prior = Math.Min(prior, previous[i - 1]);
                if (i > 1 && sequences[i] == sequences[i - 2])
                    prior = Math.Min(prior, previous[i - 2] + .015f);
                current[i] = local[i] + prior;
            }
            (previous, current) = (current, previous);
        }
        for (int i = 0; i < previous.Length; i++)
            previous[i] /= count;
        return previous;
    }

    private static float[] Formation(int rope, IReadOnlyList<HayabusaObject> attacks)
    {
        float[] data = new float[Features];
        for (int channel = 0; channel < Kinds.Length; channel++)
        {
            int start = channel * Channel;
            var boxes = attacks.Where(item => item.Kind == Kinds[channel]).Select(item => item.Body).ToArray();
            if (boxes.Length == 0)
                continue;
            double height = 0;
            foreach (var box in boxes)
            {
                double x = (box.Left + box.Right) / 2 / 1280 * Columns - .5;
                double cy = (box.Top + box.Bottom) / 2;
                double y = (cy - rope + 320) / 520 * Rows - .5;
                double sx = Math.Clamp(box.Width / 1280 * Columns / 2, .55, 3);
                double sy = Math.Clamp(box.Height / 520 * Rows / 2, .5, 2);
                double amplitude = Math.Clamp(Math.Sqrt(box.Width * box.Height) / 40, .5, 2);
                height += cy - rope;
                for (int row = 0; row < Rows; row++)
                    for (int col = 0; col < Columns; col++)
                    {
                        double dx = (col - x) / sx, dy = (row - y) / sy;
                        int cell = start + row * Columns + col;
                        data[cell] += (float)(Math.Exp(-.5 * (dx * dx + dy * dy)) * amplitude);
                    }
            }
            for (int i = 0; i < 96; i++) data[start + i] = Math.Min(data[start + i], 3);
            data[start + 96] = Math.Min(boxes.Length, 16) / 8f;
            data[start + 97] = Math.Min(boxes.Average(box => box.Width), 400) / 200;
            data[start + 98] = Math.Min(boxes.Average(box => box.Height), 250) / 125;
            data[start + 99] = (float)Math.Clamp(height / boxes.Length / 320, -1, 1);
        }
        Normalize(data);
        return data;
    }

    private static float[] Mirror(float[] data)
    {
        var result = (float[])data.Clone();
        for (int kind = 0; kind < Kinds.Length; kind++)
            for (int row = 0; row < Rows; row++)
                Array.Reverse(result, kind * Channel + row * Columns, Columns);
        return result;
    }

    private static float Dot(float[] first, float[] second)
    {
        Vector<float> sum = Vector<float>.Zero;
        int i = 0;
        for (; i + Vector<float>.Count <= first.Length; i += Vector<float>.Count)
            sum += new Vector<float>(first, i) * new Vector<float>(second, i);
        float value = Vector.Sum(sum);
        for (; i < first.Length; i++)
            value += first[i] * second[i];
        return value;
    }

    private static void Normalize(float[] data)
    {
        float norm = MathF.Sqrt(Dot(data, data));
        if (norm > 1e-6f)
            for (int i = 0; i < data.Length; i++)
                data[i] /= norm;
    }

    public void Reset()
    {
        history.Clear();
        locked = candidate = null;
        match = null;
        last = sampled = candidateAt = candidateStart = supported = quiet = 0;
        hits = 0;
    }
}
