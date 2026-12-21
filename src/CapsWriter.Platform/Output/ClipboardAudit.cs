namespace CapsWriter.Platform.Output;

/// <summary>Records ownership metadata only; diagnostics must never change delivery behavior.</summary>
internal static class ClipboardAudit
{
    public static void Write(Action<string>? log, string operation, uint before, uint after, int? characters = null)
    {
        if (log is null)
            return;
        try
        {
            log($"Clipboard operation: {operation}, before={before}, after={after}" +
                (characters is { } length ? $", chars={length}" : ""));
        }
        catch (Exception)
        {
            // Logging failure cannot turn a completed clipboard operation into an input failure.
        }
    }
}
