using CapsWriter.Core.Text;

namespace CapsWriter.Core.Config;

/// <summary>The regex rules that shipped with CapsWriter-Offline (hot-rule.txt).</summary>
public static class DefaultRules
{
    public static List<RegexRule> Create() =>
    [
        new("毫安时", "mAh"),
        new("赫兹", "Hz"),
        new("伏特", "V"),
        new("二、", "二"),
        new("负一", "-1"),
        new(@"(艾特)\s*(QQ)\s*点\s*", "@qq."),
        new(@"(艾特)\s*([一幺]六三)\s*点\s*", "@163."),
        new(@"(艾特)\s*(\w+)\s*(点)\s*(\w+)", @"@\2.\4"),
        new("欧拉玛", "Ollama"),
        new(@"\/sil", ""),
        new(@"\[breath\]", ""),
        new("(^逗号[，。]?)|([，。]?逗号$)", "，"),
        new("(^句号[，。]?)|([，。]?句号$)", "。"),
        new("(^问号[，。]?)|([，。]?问号$)", "？"),
        new("(?<=^)[，。]?回车[，。 ]?|(?<=回车)回车[，。 ]?|(?<=回车[，。 ])回车[，。 ]?|[，。]?回车[，。]?(?=回车)|[，。]?回车$", @"\n"),
    ];
}
