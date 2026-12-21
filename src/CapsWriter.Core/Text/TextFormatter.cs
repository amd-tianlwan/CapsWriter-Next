namespace CapsWriter.Core.Text;

/// <summary>Final formatting of a recognition result (old server TextFormatter): ITN, then spacing.</summary>
public static class TextFormatter
{
    public static string Format(string text, bool convertNumbers = true, bool adjustSpacing = true, Action<string>? warn = null)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        if (convertNumbers)
        {
            try
            {
                text = ChineseItn.Convert(text);
            }
            catch (Exception ex)
            {
                warn?.Invoke($"ITN failed, keeping the text unconverted: {ex.Message}");
            }
        }
        // After ITN the boundaries between Chinese and digits are final, so spacing is adjusted once.
        if (adjustSpacing)
            text = SpaceAdjuster.Adjust(text);
        return text;
    }
}
