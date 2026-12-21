using System.Globalization;

namespace CapsWriter.Core.Config;

/// <summary>Byte/count/time decisions shared by the history and diagnostic storage adapters.</summary>
public static class RetentionPolicy
{
    public const int MaximumHistoryLineBytes = 1024 * 1024;
    public static bool HistoryEntryFits(int bytes, long maxBytes) => bytes > 0 && bytes <= Math.Min(MaximumHistoryLineBytes, maxBytes);
    public static bool MustCompactHistory(long existingBytes, int existingItems, int additionalBytes, long maxBytes, int maxItems) =>
        (long)existingItems + 1 > maxItems || additionalBytes > maxBytes - existingBytes;
    public static bool MustRotateLog(long existingBytes, int additionalBytes, long maxBytes) =>
        existingBytes > 0 && additionalBytes > maxBytes - existingBytes;
    public static bool IsExpired(DateTime timestamp, DateTime now, int days) => timestamp < now.AddDays(-days);
    public static bool KeepHistoryTime(string value, DateTime now, int days) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp) && !IsExpired(timestamp, now, days);
}
