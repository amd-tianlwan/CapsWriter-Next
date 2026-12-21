using CapsWriter.Core.Audio;
using CapsWriter.Core.Config;
using CapsWriter.Core.Input;
using CapsWriter.Core.Output;

namespace CapsWriter.Tests;

public class AudioAndDiaryTests
{
    private sealed class CountingSource : CapsWriter.Platform.Audio.IAudioSource
    {
        public event Action<float[], int>? Block;
        public int Leases;

        public void Push(int frames) => Block?.Invoke(new float[frames * 2], 2);

        public IDisposable Acquire()
        {
            Interlocked.Increment(ref Leases);
            return new Lease(this);
        }

        private sealed class Lease(CountingSource owner) : IDisposable
        {
            private int _done;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 0)
                    Interlocked.Decrement(ref owner.Leases);
            }
        }
    }

    [Fact]
    public async Task MicrophoneRunsOnlyWhileRecording()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cw-lease-" + Guid.NewGuid().ToString("N"));
        var source = new CountingSource();
        using var worker = new CapsWriter.Asr.AsrWorker(() => throw new InvalidOperationException("no model in unit tests"));
        using var recorder = new CapsWriter.Platform.Audio.DictationRecorder(source, worker, () => new CapsWriter.Platform.Audio.RecorderSettings
        {
            BaseDir = dir,
            TempDir = dir,
            SaveAudio = false,
            Asr = new CapsWriter.Asr.AsrSessionOptions(),
        });
        var finished = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        recorder.Finished += _ => finished.TrySetResult();
        recorder.Cancelled += () => cancelled.TrySetResult();

        Assert.Equal(0, source.Leases);
        recorder.Begin();
        Assert.Equal(1, source.Leases);
        source.Push(4800);
        recorder.Finish();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, source.Leases);

        recorder.Begin();
        Assert.Equal(1, source.Leases);
        recorder.Cancel();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, source.Leases);
    }

    [Fact]
    public void DecimatorMatchesOldNumpyCode()
    {
        var golden = Golden.Load("decimator.json");
        var input = golden.GetProperty("input").EnumerateArray().Select(e => (float)e.GetDouble()).ToArray();
        var expected = golden.GetProperty("output").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        var dec = new Decimator();
        var output = new List<float>();
        int pos = 0;
        foreach (var n in golden.GetProperty("blocks").EnumerateArray().Select(e => e.GetInt32()))
        {
            output.AddRange(dec.Process(input.AsSpan(pos, n)));
            pos += n;
        }
        Assert.Equal(expected.Length, output.Count);
        double maxDiff = expected.Zip(output, (e, a) => Math.Abs(e - a)).Max();
        Assert.True(maxDiff < 2e-6, $"max diff {maxDiff}");
    }

    [Fact]
    public void DiaryUsesOldFormatWithWorkingLinks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cw-diary-" + Guid.NewGuid().ToString("N"));
        try
        {
            var diary = new DiaryWriter(dir);
            var start = new DateTime(2026, 10, 28, 11, 29, 15);
            var audio = Path.Combine(RecordingNames.Folder(dir, start), RecordingNames.Stem(start, "Could the reviewer clarify which", 20) + ".mp3");
            var file = diary.Write("Could the reviewer clarify which experimental result is unclear?", start, audio);
            diary.Write("嗯", start.AddSeconds(5), null);

            Assert.Equal(Path.Combine(dir, "2026", "10", "28.md"), file);
            var bytes = File.ReadAllBytes(file);
            Assert.NotEqual(0xEF, bytes[0]);
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.StartsWith("```txt\r\n正则表达式 Tip\r\n", text);
            Assert.Contains("替换为文件链接：[$2]($1) \r\n```\r\n\r\n\r\n", text);
            Assert.EndsWith(
                "[11:29:15](assets/(20261028-112915)Could%20the%20reviewer%20c.mp3) Could the reviewer clarify which experimental result is unclear?\r\n\r\n" +
                "11:29:20 嗯\r\n\r\n", text);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RecordingNamesFollowOldRules()
    {
        var start = new DateTime(2026, 10, 28, 9, 5, 7);
        Assert.Equal("(20261028-090507)a b c d e f g h i j", RecordingNames.Stem(start, "a/b\\c:d\"e*f?g<h>i|j", 20));
        Assert.Equal("(20261028-090507)一二三", RecordingNames.Stem(start, "一二三四五", 3));
        Assert.Equal("(20261028-090507)", RecordingNames.Stem(start, "", 20));
    }
}
