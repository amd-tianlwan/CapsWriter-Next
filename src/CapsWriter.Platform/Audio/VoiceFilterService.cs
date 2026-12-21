using System.Text.RegularExpressions;
using CapsWriter.Asr.Voice;
using CapsWriter.Platform.Files;

namespace CapsWriter.Platform.Audio;

public enum VoiceFilterState
{
    /// <summary>The model file or the profile is being read.</summary>
    Loading,
    /// <summary>The voice model is not on this computer: nothing is filtered.</summary>
    NoModel,
    /// <summary>The voice is being learned from saved dictations; an earlier profile keeps working meanwhile.</summary>
    Learning,
    /// <summary>The saved dictations hold too little speech for a profile: nothing is filtered yet.</summary>
    TooLittle,
    Ready,
    Failed,
}

public sealed record VoiceFilterStatus(VoiceFilterState State, VoiceProfile? Profile = null, string Detail = "");

/// <summary>
/// Owns what the filter of other voices needs: the embedding model and the user's voice profile (voice\profile.json
/// in the data folder). Without a profile it learns one from the most recent saved dictations, in the background;
/// until both are there, dictations are recognized unfiltered.
/// </summary>
public sealed partial class VoiceFilterService : IDisposable
{
    /// <summary>The most recent recordings are read until this many stretches of speech are in, at most this many files.</summary>
    private const int EnoughIslands = 300, MaxRecordings = 80;
    /// <summary>A recording made for the purpose holds only the user: a few sentences are enough.</summary>
    private const int EnrollIslands = 4;
    public const double EnrollSeconds = 12;

    private readonly string _modelPath, _profilePath, _recordingsRoot;
    private readonly Func<ISpeakerEmbedder> _load;
    private readonly Lock _gate = new();
    private volatile ISpeakerEmbedder? _embedder;
    private volatile VoiceProfile? _profile;
    private Task? _started;
    private int _learning;

    /// <summary>Whether the user has the filter switched on; read for every recording.</summary>
    public Func<bool> Enabled { get; set; } = () => true;
    public Action<string>? Log { get; set; }

    /// <summary>The status changed (raised on a background thread).</summary>
    public event Action? Changed;

    public VoiceFilterStatus Status { get; private set; } = new(VoiceFilterState.Loading);

    /// <param name="load">Creates the embedder; the default loads <paramref name="modelPath"/> with ONNX Runtime.</param>
    public VoiceFilterService(string modelPath, string profilePath, string recordingsRoot, Func<ISpeakerEmbedder>? load = null)
    {
        _modelPath = modelPath;
        _profilePath = profilePath;
        _recordingsRoot = recordingsRoot;
        _load = load ?? (() => new SpeakerEmbedder(modelPath));
    }

    /// <summary>Loads the model and the profile in the background, and learns a profile when there is none.</summary>
    public Task Start()
    {
        lock (_gate)
            return _started ??= Task.Run(Load);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_modelPath))
            {
                Set(new(VoiceFilterState.NoModel, Detail: _modelPath));
                Log?.Invoke($"Voice filter: the voice model is not at {_modelPath}; dictations are not filtered");
                return;
            }
            // On a new computer the file is still in the cloud; mapping it would wait in OneDrive's own queue.
            if (OneDriveFiles.IsCloudOnly(_modelPath))
                OneDriveFiles.Download([_modelPath], (_, _) => { });
            _embedder = _load();
            _profile = VoiceProfile.Load(_profilePath);
            if (_profile is { } profile)
            {
                Set(new(VoiceFilterState.Ready, profile));
                Log?.Invoke($"Voice filter ready: profile of {profile.Created:yyyy-MM-dd} from {profile.Islands} stretches of speech ({profile.Source})");
            }
            else
            {
                Learn();
            }
        }
        catch (Exception ex)
        {
            Set(new(VoiceFilterState.Failed, _profile, ex.Message));
            Log?.Invoke($"Voice filter could not start: {ex}");
        }
    }

    /// <summary>The filter of one recording; null when it is switched off, or the model or the profile is missing.</summary>
    public IVoiceFilter? Create() =>
        Enabled() && _embedder is { } embedder && _profile is { } profile ? new VoiceFilter(embedder, profile.Vector) : null;

    /// <summary>Learns the voice anew from the most recent saved dictations.</summary>
    public Task LearnAsync() => Task.Run(() =>
    {
        try
        {
            Learn();
        }
        catch (Exception ex)
        {
            Set(new(VoiceFilterState.Failed, _profile, ex.Message));
            Log?.Invoke($"Learning the voice failed: {ex}");
        }
    });

    private void Learn()
    {
        if (_embedder is not { } embedder || Interlocked.Exchange(ref _learning, 1) == 1) return;
        // Half a minute of decoding and comparing right after the app starts: dictation comes first.
        var priority = Thread.CurrentThread.Priority;
        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        try
        {
            Set(new(VoiceFilterState.Learning, _profile));
            var builder = new VoiceProfileBuilder(embedder);
            foreach (var file in RecentRecordings(_recordingsRoot).Take(MaxRecordings))
            {
                try
                {
                    builder.Add(Decode(file));
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                {
                    // A recording that cannot be read is one recording less.
                    continue;
                }
                if (builder.Islands >= EnoughIslands) break;
            }
            if (builder.Build() is { } profile)
            {
                profile.Save(_profilePath);
                _profile = profile;
                Set(new(VoiceFilterState.Ready, profile));
                Log?.Invoke($"Voice learned from {profile.Recordings} recordings: {profile.Islands} stretches of speech, {profile.Seconds:F0}s, {profile.LeftOut} left out as unlike the rest");
            }
            else
            {
                string detail = $"{builder.Islands} 段、{builder.Seconds:F0} 秒";
                Set(_profile is { } earlier ? new(VoiceFilterState.Ready, earlier, detail) : new(VoiceFilterState.TooLittle, Detail: detail));
                Log?.Invoke($"Too little speech in the saved dictations to learn the voice: {builder.Islands} stretches, {builder.Seconds:F0}s in {builder.Recordings} recordings");
            }
        }
        finally
        {
            Thread.CurrentThread.Priority = priority;
            Volatile.Write(ref _learning, 0);
        }
    }

    /// <summary>
    /// Takes the voice from a recording made for the purpose (16 kHz mono). False when it holds less than
    /// <see cref="EnrollSeconds"/> of speech, or the model is not loaded.
    /// </summary>
    public bool Enroll(ReadOnlySpan<float> recording)
    {
        if (_embedder is not { } embedder) return false;
        var builder = new VoiceProfileBuilder(embedder);
        builder.Add(recording);
        if (builder.Build("enrolled", EnrollIslands, EnrollSeconds) is not { } profile) return false;
        profile.Save(_profilePath);
        _profile = profile;
        Set(new(VoiceFilterState.Ready, profile));
        Log?.Invoke($"Voice enrolled: {profile.Islands} stretches of speech, {profile.Seconds:F0}s");
        return true;
    }

    private void Set(VoiceFilterStatus status)
    {
        Status = status;
        Changed?.Invoke();
    }

    private static float[] Decode(string path)
    {
        var samples = new List<float>();
        var chunks = AudioDecoder.DecodeAsync(path).GetAsyncEnumerator();
        try
        {
            while (chunks.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                samples.AddRange(chunks.Current);
        }
        finally
        {
            chunks.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        return [.. samples];
    }

    [GeneratedRegex(@"^\d{4}$")]
    private static partial Regex Year();

    [GeneratedRegex(@"^\d{2}$")]
    private static partial Regex Month();

    /// <summary>
    /// The saved dictations (YYYY\MM\assets), the newest first: their names start with the time of the recording.
    /// Files OneDrive keeps only in the cloud are left out, so learning does not download the archive.
    /// </summary>
    internal static IEnumerable<string> RecentRecordings(string root)
    {
        if (!Directory.Exists(root)) return [];
        var files = new List<string>();
        foreach (var year in Directory.EnumerateDirectories(root).Where(d => Year().IsMatch(Path.GetFileName(d))))
        {
            foreach (var month in Directory.EnumerateDirectories(year).Where(d => Month().IsMatch(Path.GetFileName(d))))
            {
                var assets = Path.Combine(month, "assets");
                if (!Directory.Exists(assets)) continue;
                files.AddRange(Directory.EnumerateFiles(assets).Where(f =>
                    Path.GetExtension(f).ToLowerInvariant() is ".mp3" or ".wav"));
            }
        }
        return files.OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).Where(f => !OneDriveFiles.IsCloudOnly(f));
    }

    public void Dispose() => (_embedder as IDisposable)?.Dispose();
}
