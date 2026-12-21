using System.Globalization;

namespace CapsWriter.Core.Memory;

/// <summary>The 语音记录 page: the newest outputs grouped by day (今天、昨天、10月27日 周二).</summary>
public static class HistoryDays
{
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");

    public sealed record Day(string Label, List<(DateTime Time, HistoryItem Item)> Items);

    /// <summary>The newest <paramref name="limit"/> items, newest first; items with an unreadable time are skipped.</summary>
    public static List<Day> Group(IReadOnlyList<HistoryItem> items, DateTime today, int limit)
    {
        var days = new List<Day>();
        int taken = 0;
        for (int i = items.Count - 1; i >= 0 && taken < limit; i--)
        {
            var item = items[i];
            if (!DateTime.TryParseExact(item.Time, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                continue;
            taken++;
            var label = Label(time.Date, today.Date);
            if (days.Count == 0 || days[^1].Label != label)
                days.Add(new Day(label, []));
            days[^1].Items.Add((time, item));
        }
        return days;
    }

    public static string Label(DateTime day, DateTime today) =>
        day == today ? "今天"
        : day == today.AddDays(-1) ? "昨天"
        : day.Year == today.Year ? day.ToString("M月d日 ddd", Chinese)
        : day.ToString("yyyy年M月d日 ddd", Chinese);
}
