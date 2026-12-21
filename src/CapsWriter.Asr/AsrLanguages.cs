namespace CapsWriter.Asr;

/// <summary>Unified language codes (old engines/language.py) and the names Qwen3-ASR expects.</summary>
public static class AsrLanguages
{
    public static readonly IReadOnlyList<(string Code, string Qwen, string Display)> All =
    [
        ("auto", "", "自动"),
        ("chinese", "Chinese", "中文"),
        ("english", "English", "英文"),
        ("cantonese", "Cantonese", "粤语"),
        ("japanese", "Japanese", "日语"),
        ("korean", "Korean", "韩语"),
        ("arabic", "Arabic", "阿拉伯语"),
        ("german", "German", "德语"),
        ("french", "French", "法语"),
        ("spanish", "Spanish", "西班牙语"),
        ("portuguese", "Portuguese", "葡萄牙语"),
        ("indonesian", "Indonesian", "印尼语"),
        ("italian", "Italian", "意大利语"),
        ("russian", "Russian", "俄语"),
        ("thai", "Thai", "泰语"),
        ("vietnamese", "Vietnamese", "越南语"),
        ("turkish", "Turkish", "土耳其语"),
        ("hindi", "Hindi", "印地语"),
        ("malay", "Malay", "马来语"),
        ("dutch", "Dutch", "荷兰语"),
        ("swedish", "Swedish", "瑞典语"),
        ("danish", "Danish", "丹麦语"),
        ("finnish", "Finnish", "芬兰语"),
        ("polish", "Polish", "波兰语"),
        ("czech", "Czech", "捷克语"),
        ("filipino", "Filipino", "菲律宾语"),
        ("persian", "Persian", "波斯语"),
        ("greek", "Greek", "希腊语"),
        ("romanian", "Romanian", "罗马尼亚语"),
        ("hungarian", "Hungarian", "匈牙利语"),
        ("macedonian", "Macedonian", "马其顿语"),
    ];

    /// <summary>Qwen3-ASR language name, or null for automatic detection (also for unknown codes).</summary>
    public static string? ToQwen(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;
        foreach (var (c, qwen, _) in All)
        {
            if (string.Equals(c, code.Trim(), StringComparison.OrdinalIgnoreCase))
                return qwen.Length == 0 ? null : qwen;
        }
        return null;
    }
}
