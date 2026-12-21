using System.Text.Json;
using System.Text.Json.Serialization;

namespace CapsWriter.Asr.Voice;

/// <summary>The user's voice: the average embedding of many stretches of their dictations.</summary>
public sealed record VoiceProfile
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    /// <summary>The embedding model the vector belongs to; another model needs a new profile.</summary>
    public string Model { get; init; } = SpeakerEmbedder.ModelFile;
    public DateTimeOffset Created { get; init; }
    /// <summary>"recordings": learned from saved dictations; "enrolled": recorded for the purpose.</summary>
    public string Source { get; init; } = "recordings";
    public int Recordings { get; init; }
    /// <summary>Stretches of speech that went into the average, and how many were left out as unlike the rest.</summary>
    public int Islands { get; init; }
    public int LeftOut { get; init; }
    public double Seconds { get; init; }
    [JsonConverter(typeof(VectorConverter))]
    public float[] Vector { get; init; } = [];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The profile in the file; null when there is none or it belongs to another model or version.</summary>
    public static VoiceProfile? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var profile = JsonSerializer.Deserialize<VoiceProfile>(File.ReadAllText(path), Json);
            return profile is { Version: CurrentVersion, Model: SpeakerEmbedder.ModelFile, Vector.Length: > 0 } ? profile : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, path, overwrite: true);
    }

    private sealed class VectorConverter : JsonConverter<float[]>
    {
        public override float[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var bytes = reader.GetBytesFromBase64();
            var vector = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, vector, 0, vector.Length * sizeof(float));
            return vector;
        }

        public override void Write(Utf8JsonWriter writer, float[] value, JsonSerializerOptions options)
        {
            var bytes = new byte[value.Length * sizeof(float)];
            Buffer.BlockCopy(value, 0, bytes, 0, bytes.Length);
            writer.WriteBase64StringValue(bytes);
        }
    }
}

/// <summary>
/// Learns the voice from recordings: every stretch of speech of a second or more is embedded, and the average is
/// taken over those that agree with it, so a colleague who speaks in a few of the recordings does not shift it.
/// On the user's recordings a profile from one day's dictations (441 of 460 stretches kept) separates the user's
/// own speech of later days better than a single 20 s sample.
/// </summary>
public sealed class VoiceProfileBuilder(ISpeakerEmbedder embedder)
{
    private const int Frame = SpeechActivity.FrameSamples;
    private const double MinIslandSeconds = 1.0;
    /// <summary>A stretch this unlike the average of all is somebody else or noise.</summary>
    private const double Agree = 0.35;

    /// <summary>Fewer stretches or less speech than this is not enough for a steady average.</summary>
    public const int MinIslands = 20;
    public const double MinSeconds = 40;

    private readonly List<(float[] Vector, double Seconds)> _islands = [];

    public int Recordings { get; private set; }
    public int Islands => _islands.Count;
    public double Seconds => _islands.Sum(i => i.Seconds);

    /// <summary>Adds one recording, 16 kHz mono.</summary>
    public void Add(ReadOnlySpan<float> recording)
    {
        var activity = new SpeechActivity(levelShare: 0);
        var tracker = new IslandTracker();
        var parts = new List<IslandTracker.Part>();
        activity.Append(recording, (_, sound) => parts.AddRange(tracker.Add(sound)));
        parts.AddRange(tracker.CutAt(tracker.Frames));
        int before = _islands.Count;
        foreach (var part in parts)
        {
            double seconds = part.Length * SpeechActivity.FrameSeconds;
            if (seconds < MinIslandSeconds) continue;
            if (embedder.Embed(recording.Slice(part.Start * Frame, part.Length * Frame)) is { } vector)
                _islands.Add((vector, seconds));
        }
        if (_islands.Count > before) Recordings++;
    }

    /// <summary>
    /// The profile, or null while there is too little speech. A recording made for the purpose holds only the user and
    /// may be shorter (<paramref name="minIslands"/>, <paramref name="minSeconds"/>).
    /// </summary>
    public VoiceProfile? Build(string source = "recordings", int minIslands = MinIslands, double minSeconds = MinSeconds)
    {
        if (_islands.Count < minIslands || Seconds < minSeconds) return null;
        var kept = _islands;
        float[] centroid = Mean(kept);
        // Twice: the first average still contains what the second leaves out.
        for (int round = 0; round < 2; round++)
        {
            var agreeing = _islands.Where(i => SpeakerEmbedder.Cosine(i.Vector, centroid) >= Agree).ToList();
            if (agreeing.Count < minIslands) break;
            kept = agreeing;
            centroid = Mean(kept);
        }
        return new VoiceProfile
        {
            Created = DateTimeOffset.Now, Source = source, Recordings = Recordings, Islands = kept.Count,
            LeftOut = _islands.Count - kept.Count, Seconds = Math.Round(kept.Sum(i => i.Seconds), 1), Vector = centroid,
        };
    }

    private static float[] Mean(List<(float[] Vector, double Seconds)> islands)
    {
        var sum = new float[islands[0].Vector.Length];
        foreach (var (vector, _) in islands)
            for (int i = 0; i < sum.Length; i++)
                sum[i] += vector[i];
        return SpeakerEmbedder.Normalize(sum);
    }
}
