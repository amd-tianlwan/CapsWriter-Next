using System.Text;
using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Llm;

/// <summary>
/// Types a streamed LLM result as it arrives (old llm_output_typing). Only the first line is typed: a typed newline
/// is Enter, which would send a half-finished chat message, so everything from the first newline on is pasted at
/// the end. Trailing punctuation that may still be stripped is held back until the end.
/// </summary>
public sealed class StreamingTyper
{
    private readonly ITextOutput _output;
    private readonly string _trashPunctuation;
    private readonly StringBuilder _all = new();
    private readonly StringBuilder _rest = new();
    private readonly StringBuilder _typed = new();
    private string _pending = "";
    private bool _started;
    private Task _typing = Task.CompletedTask;
    private readonly Lock _gate = new();

    public StreamingTyper(ITextOutput output, string trashPunctuation)
    {
        _output = output;
        _trashPunctuation = trashPunctuation;
    }

    public string AllText
    {
        get
        {
            lock (_gate)
                return _all.ToString();
        }
    }

    public bool TypedAnything
    {
        get
        {
            lock (_gate)
                return _typed.Length > 0;
        }
    }

    /// <summary>Receives a streamed piece (from the LLM runner's callback).</summary>
    public void OnText(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;
        lock (_gate)
        {
            _all.Append(chunk);
            if (_rest.Length > 0)
            {
                _rest.Append(chunk);
                return;
            }
            var current = _pending + chunk;
            if (!_started)
            {
                current = current.TrimStart('\r', '\n');
                if (current.Length == 0)
                    return;
                _started = true;
            }

            int newline = current.IndexOfAny(['\r', '\n']);
            if (newline >= 0)
            {
                Type(current[..newline]);
                _rest.Append(current[newline..]);
                _pending = "";
                return;
            }

            int keep = current.Length;
            while (keep > 0 && (current[keep - 1] == '\n' || _trashPunctuation.Contains(current[keep - 1])))
                keep--;
            Type(current[..keep]);
            _pending = current[keep..];
        }
    }

    private void Type(string text)
    {
        if (text.Length == 0)
            return;
        _typed.Append(text);
        var previous = _typing;
        _typing = previous.ContinueWith(_ => _output.TypeAsync(text), TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// After the stream ended: types whatever of <paramref name="finalFirstLine"/> was held back (punctuation that
    /// the final check kept) and pastes the remaining lines.
    /// </summary>
    public async Task CompleteAsync(string finalFirstLine, bool restoreClipboard)
    {
        string rest;
        lock (_gate)
        {
            var typed = _typed.ToString();
            if (finalFirstLine.StartsWith(typed, StringComparison.Ordinal) && finalFirstLine.Length > typed.Length && _rest.Length == 0)
                Type(finalFirstLine[typed.Length..]);
            rest = _rest.ToString().TrimEnd();
        }
        await _typing.ConfigureAwait(false);
        if (rest.Trim().Length > 0)
            await _output.PasteAsync(rest, restoreClipboard).ConfigureAwait(false);
    }

    /// <summary>Waits for the typing queued so far (after a stop).</summary>
    public Task FlushAsync()
    {
        lock (_gate)
            return _typing;
    }
}
