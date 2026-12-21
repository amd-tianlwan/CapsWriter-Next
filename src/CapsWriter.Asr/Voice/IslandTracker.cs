namespace CapsWriter.Asr.Voice;

/// <summary>
/// Groups the 20 ms frames with sound into islands while the recording arrives: sound closer than 0.1 s is one burst,
/// a burst under 60 ms is a click and dropped, bursts closer than <see cref="GapFrames"/> are one island, and an
/// island under <see cref="MinIslandFrames"/> is dropped. An island still open after <see cref="MaxPartFrames"/> is
/// handed out in parts of that length, so a judgement never waits longer. All positions are frames since the start.
/// </summary>
public sealed class IslandTracker
{
    /// <summary>A pause of 0.3 s ends an island.</summary>
    public const int GapFrames = 15;
    public const int MinIslandFrames = 15;
    /// <summary>6 s: long enough for a steady voice embedding, short enough to compute while recording.</summary>
    public const int MaxPartFrames = 300;
    private const int JoinFrames = 5, MinBurstFrames = 3;
    // After this many frames nothing that follows can still join or extend an island: a burst that starts within the
    // gap has by then either reached its minimum length or ended.
    private const int SettleFrames = GapFrames + JoinFrames;

    /// <summary>A part of an island: its frames and how many of them had sound.</summary>
    public readonly record struct Part(int Start, int End, int[] Bursts)
    {
        public int Length => End - Start;
    }

    private readonly List<bool> _sound = [];
    private int _from;

    public int Frames => _sound.Count;

    /// <summary>Adds a frame and returns the parts that are now certain.</summary>
    public List<Part> Add(bool sound)
    {
        _sound.Add(sound);
        var ready = new List<Part>();
        var islands = Islands(_from, _sound.Count);
        // A long pause: only its last frames can still belong to a burst that has not reached its minimum length.
        if (islands.Count == 0 && _sound.Count - _from > 2 * SettleFrames)
            _from = _sound.Count - SettleFrames;
        foreach (var island in islands)
        {
            if (_sound.Count - island.End >= SettleFrames)
            {
                Emit(island, ready);
                _from = island.End;
            }
            else
            {
                // The open island: hand out what is already a full part.
                var open = island;
                while (open.Length > MaxPartFrames)
                {
                    int end = open.Start + MaxPartFrames;
                    ready.Add(Clip(open, open.Start, end));
                    open = Clip(open, end, open.End);
                    _from = end;
                }
                break;
            }
        }
        return ready;
    }

    /// <summary>
    /// Settles everything before <paramref name="frame"/>, where the recording is cut for recognition: an island
    /// still open there is split, so the audio before the cut can be judged now.
    /// </summary>
    public List<Part> CutAt(int frame)
    {
        var ready = PeekAt(frame);
        _from = Math.Clamp(frame, _from, _sound.Count);
        return ready;
    }

    internal List<Part> PeekAt(int frame)
    {
        var ready = new List<Part>();
        frame = Math.Min(frame, _sound.Count);
        if (frame <= _from) return ready;
        foreach (var island in Islands(_from, frame))
            Emit(island, ready);
        return ready;
    }

    private static void Emit(Part island, List<Part> ready)
    {
        if (island.Length < MinIslandFrames) return;
        for (int start = island.Start; start < island.End; start += MaxPartFrames)
            ready.Add(Clip(island, start, Math.Min(island.End, start + MaxPartFrames)));
    }

    /// <summary>The part of an island between two frames, with the bursts clipped to it ([start, end) pairs).</summary>
    private static Part Clip(Part island, int start, int end)
    {
        var bursts = new List<int>();
        for (int i = 0; i < island.Bursts.Length; i += 2)
        {
            int a = Math.Max(start, island.Bursts[i]), b = Math.Min(end, island.Bursts[i + 1]);
            if (b > a) bursts.AddRange([a, b]);
        }
        return new Part(start, end, [.. bursts]);
    }

    /// <summary>The islands of the frames [from, to), short ones included, each as one part.</summary>
    private List<Part> Islands(int from, int to)
    {
        var bursts = new List<(int Start, int End)>();
        for (int i = from; i < to; i++)
        {
            if (!_sound[i]) continue;
            int end = i + 1;
            while (end < to && _sound[end]) end++;
            if (bursts.Count > 0 && i - bursts[^1].End < JoinFrames)
                bursts[^1] = (bursts[^1].Start, end);
            else
                bursts.Add((i, end));
            i = end;
        }
        var islands = new List<Part>();
        var current = new List<int>();
        foreach (var (start, end) in bursts)
        {
            if (end - start < MinBurstFrames) continue;
            if (current.Count > 0 && start - current[^1] >= GapFrames)
            {
                islands.Add(new Part(current[0], current[^1], [.. current]));
                current.Clear();
            }
            current.AddRange([start, end]);
        }
        if (current.Count > 0)
            islands.Add(new Part(current[0], current[^1], [.. current]));
        return islands;
    }
}
