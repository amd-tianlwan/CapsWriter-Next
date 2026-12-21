using System.Text.Json;
using CapsWriter.Core.Llm;

namespace CapsWriter.Tests;

/// <summary>What the proofreading check for an Agent or a terminal lets the model change since 1.6.0, and what it still refuses.</summary>
public class AgentProofreadingTests
{
    private const string Terms = "Claude <- Cloud\nGEAK <- Geek\nGLM-5.2\nMegakernel\nDeepSeek";

    private static string Edit(string find, string replace, bool all = false) => all
        ? JsonSerializer.Serialize(new { find, replace, all })
        : JsonSerializer.Serialize(new { find, replace });

    private static string? Apply(string input, params string[] edits) =>
        AgentProofreading.Apply(input, $$"""{"edits":[{{string.Join(",", edits)}}]}""", Terms, out _);

    [Theory]
    [InlineData("这个实验要跨跨卡跑", "跨跨卡", "跨卡", "这个实验要跨卡跑")]
    [InlineData("按经经验来看两张卡就够了", "经经", "经", "按经验来看两张卡就够了")]
    [InlineData("我我我很多时间都在等", "我我我很多时间", "我很多时间", "我很多时间都在等")]
    [InlineData("能能能能体现这个差别", "能能能能体现", "能体现", "能体现这个差别")]
    [InlineData("让模型从头跑跑到尾", "跑跑", "跑", "让模型从头跑到尾")]
    [InlineData("你再去改改进一下", "改改进", "改进", "你再去改进一下")]
    [InlineData("我，我先看一下日志", "我，我", "我", "我先看一下日志")]
    [InlineData("然后再在在右边加一栏", "在在", "在", "然后再在右边加一栏")]
    public void ACharacterStutteredAtTheStartOfAWordMayGo(string input, string find, string replace, string expected) =>
        Assert.Equal(expected, Apply(input, Edit(find, replace)));

    [Theory]
    [InlineData("你先看看日志", "看看", "看")]
    [InlineData("改完跑跑看", "跑跑", "跑")]
    [InlineData("你再改改一下", "改改", "改")]
    [InlineData("这个你再改改。", "改改", "改")]
    [InlineData("报告性能能不能对上", "能能", "能")]
    [InlineData("它能能不能跑起来", "能能", "能")]
    [InlineData("这个时间间隔太长", "间间", "间")]
    [InlineData("然后后边的话再说", "后后", "后")]
    [InlineData("我现在在浏览器上看", "在在", "在")]
    [InlineData("把目录清理得干干净净", "干干", "干")]
    [InlineData("声音断断续续的", "断断", "断")]
    [InlineData("结果陆陆续续的出来了", "续续", "续")]
    [InlineData("写一段 C 加加的代码", "加加", "加")]
    [InlineData("刚刚那个任务跑完了", "刚刚", "刚")]
    [InlineData("天天都要跑一遍", "天天", "天")]
    [InlineData("这个不不行", "不不", "不")]
    [InlineData("一共三三两两地来", "三三", "三")]
    public void WhatIsDoubledOnPurposeOrByTwoWordsStays(string input, string find, string replace) =>
        Assert.Null(Apply(input, Edit(find, replace)));

    [Theory]
    [InlineData("你把这个脚本从头跑到从头跑到尾", "从头跑到从头跑到尾", "从头跑到尾", "你把这个脚本从头跑到尾")]
    [InlineData("我们先把，我们先把基线跑出来", "我们先把，我们先把", "我们先把", "我们先把基线跑出来")]
    [InlineData("改完然后然后重新跑一遍", "然后然后", "然后", "改完然后重新跑一遍")]
    [InlineData("这个这个这个准确性不够", "这个这个这个", "这个", "这个准确性不够")]
    [InlineData("看一下挂载的挂载的盘符", "挂载的挂载的", "挂载的", "看一下挂载的盘符")]
    [InlineData("把 readme， readme，都更新一下", "readme， readme，", "readme，", "把 readme，都更新一下")]
    public void TheStartOfAClauseSaidAgainMayGo(string input, string find, string replace, string expected) =>
        Assert.Equal(expected, Apply(input, Edit(find, replace)));

    [Theory]
    [InlineData("这个问题你再研究研究", "研究研究", "研究")]
    [InlineData("好的好的，开始吧", "好的好的", "好的")]
    [InlineData("这个非常非常重要", "非常非常", "非常")]
    [InlineData("一个一个文件地检查", "一个一个", "一个")]
    [InlineData("先跑 3 次 3 次都记录", "3 次 3 次", "3 次")]
    [InlineData("不用不用不用管它", "不用不用不用管", "不用管")]
    [InlineData("no no, wait a moment", "no no", "no")]
    [InlineData("先用 32，不对，改 64", "32，不对，改 64", "64")]
    [InlineData("第，首先，第15页有问题", "第，首先，第15页", "首先，第15页")]
    [InlineData("使用的机器太慢了", "使用的机器太慢", "使用的机器")]
    [InlineData("拜拜。你觉得呢", "拜拜。", "")]
    public void ARepetitionThatMeansSomethingAndACorrectionInTwoStepsStay(string input, string find, string replace) =>
        Assert.Null(Apply(input, Edit(find, replace)));

    [Fact]
    public void AHesitationInsideASentenceMayGoWithItsCommas()
    {
        Assert.Equal("你再去丰富一下", Apply("你再去呃丰富一下", Edit("你再去呃丰富", "你再去丰富")));
        Assert.Equal("黄金，是在涨", Apply("黄金，呃，是在涨", Edit("，呃，", "，")));
        Assert.Equal("然后你也要自己看", Apply("然后你也要，呃，自己看", Edit("，呃，", "")));
        // Without a place it means every one of them, except what somebody is quoted saying.
        Assert.Equal("你先看日志，再跑一遍，然后告诉我", Apply("你先看日志，呃，再跑一遍，呃，然后告诉我", Edit("呃，", "")));
        Assert.Equal("他说“呃，再等等”，我们就先跑", Apply("他说“呃，再等等”，呃，我们就先跑", Edit("呃，", "")));
        // A sentence of its own goes with its full stop; two punctuation marks in a row are not left behind.
        Assert.Equal("为什么不能扩展到多 batch？", Apply("为什么不能扩展到多 batch？嗯。", Edit("嗯。", "")));
        Assert.Null(Apply("为什么不能扩展到多 batch？嗯。", Edit("嗯。", "。")));
        Assert.Equal("黄金，是在涨", Apply("黄金，呃，是在涨", Edit("呃", "")));
        Assert.Null(Apply("然后？呃。是在涨", Edit("呃", "")));
        Assert.Null(Apply("先跑一遍嗯。再看结果", Edit("嗯。", "")));
        Assert.Null(Apply("嗯。", Edit("嗯。", "")));
        Assert.Null(Apply("啊，那没事了", Edit("啊，", "")));
        Assert.Null(Apply("他说“呃，再等等”就走了", Edit("呃，", "")));
    }

    [Fact]
    public void OneWrongWordIsCorrectedAtEveryPlace()
    {
        const string input = "这个用力先跳过，下一个用力要加断言，把所有用力的结果汇总";
        string corrected = input.Replace("用力", "用例");
        Assert.Equal(corrected, Apply(input, Edit("用力", "用例", all: true)));
        // The same edit listed once for each place means the same.
        Assert.Equal(corrected, Apply(input, Edit("用力", "用例"), Edit("用力", "用例"), Edit("用力", "用例")));
        Assert.Null(Apply(input, Edit("用力", "用例"), Edit("用力", "用例")));
        Assert.Null(AgentProofreading.Apply(input, $$"""{"edits":[{{Edit("用力", "用例")}}]}""", "", out var error));
        Assert.Contains("\"all\": true", error);
        // A place inside a command, a path or code keeps its text.
        Assert.Equal("运行 `用力检查` 之前，把用例和别的用例都补上",
            Apply("运行 `用力检查` 之前，把用力和别的用力都补上", Edit("用力", "用例", all: true)));
        // One character is another word somewhere else, and "all" does not verify what a single place would not.
        Assert.Null(Apply("我在试一次，在这个目录下", Edit("在", "再", all: true)));
        Assert.Null(Apply("这台机器和那台机器都要重启", Edit("机器", "服务器", all: true)));
        Assert.Null(Apply("第 3 组和第 3 组对比", Edit("3", "三", all: true)));
    }

    [Fact]
    public void WhenOtherEditsFailTheVerifiedOnesComeBackWithAll()
    {
        const string input = "这个用力先跳过，下一个用力的机器太慢";
        Assert.Null(AgentProofreading.Apply(input,
            $$"""{"edits":[{{Edit("用力", "用例")}},{{Edit("用力", "用例")}},{{Edit("机器太慢", "机器")}}]}""", "", out var error));
        Assert.Contains("""{"edits":[{"find":"用力","replace":"用例","all":true}]}""", error);
    }

    [Theory]
    [InlineData("这个 Cloud 模型不错", "Cloud 模型", "Claude 模型", "这个 Claude 模型不错")]
    [InlineData("把它集成到 Geek 里", "集成到 Geek", "集成到 GEAK", "把它集成到 GEAK 里")]
    [InlineData("这个绘画。先别关", "绘画。", "会话。", "这个会话。先别关")]
    [InlineData("把这个用力加到开发自测用力里面", "把这个用力加到开发自测用力里面", "把这个用例加到开发自测用例里面", "把这个用例加到开发自测用例里面")]
    [InlineData("打开 Jupiter Notebook 看看", "Jupiter Notebook", "Jupyter Notebook", "打开 Jupyter Notebook 看看")]
    [InlineData("用 GLM 5.2 跑一遍", "GLM 5.2", "GLM-5.2", "用 GLM-5.2 跑一遍")]
    [InlineData("用 G L M 5.2 跑一遍", "G L M 5.2", "GLM-5.2", "用 GLM-5.2 跑一遍")]
    [InlineData("这个 Mega Kernel 的方案", "Mega Kernel", "Megakernel", "这个 Megakernel 的方案")]
    [InlineData("换成 Deep Seek 试试", "Deep Seek", "DeepSeek", "换成 DeepSeek 试试")]
    [InlineData("换成 deepseek 试试", "deepseek", "DeepSeek", "换成 DeepSeek 试试")]
    public void TheWordInsideAQuotedPhraseIsCheckedOnItsOwn(string input, string find, string replace, string expected) =>
        Assert.Equal(expected, Apply(input, Edit(find, replace)));

    [Theory]
    [InlineData("这个 Cloud 模型不错", "Cloud 模型", "GPT 模型")]
    [InlineData("用 GLM 5.2 跑一遍", "GLM 5.2", "GLM-5.3")]
    [InlineData("三句话带走这个结论", "三句话带走", "三句话总结")]
    [InlineData("放到每日待做里面", "每日待做", "每日待办")]
    [InlineData("把报告规章一下", "规章", "归档")]
    [InlineData("把这个分子拆开", "分子", "算子")]
    [InlineData("机器是 H18 杠08", "H18 杠08", "pc08-14")]
    [InlineData("MiMo 的数据也要", "MiMo", "MIMO")]
    [InlineData("把 TEST 19 的名字改一下", "TEST 19", "test19")]
    [InlineData("重新生成这个 Excuse", "Excuse", "excuse")]
    public void AGuessWithoutASoundOrAGlossaryEntryIsRefused(string input, string find, string replace) =>
        Assert.Null(Apply(input, Edit(find, replace)));

    [Theory]
    [InlineData("打开 index .html 看看", "index .html", "index.html", "打开 index.html 看看")]
    [InlineData("ABC 乐团？是否会？演出。", "ABC 乐团？是否会？演出。", "ABC 乐团是否会演出。", "ABC 乐团是否会演出。")]
    [InlineData("TPEPPP 都要支持", "TPEPPP", "TP、EP、PP", "TP、EP、PP 都要支持")]
    public void PunctuationAndSpacesMayChangeAcrossSeveralWords(string input, string find, string replace, string expected) =>
        Assert.Equal(expected, Apply(input, Edit(find, replace)));

    [Theory]
    [InlineData("先跑 1, 2 两组", "1, 2", "12")]
    [InlineData("版本是 T40 的", "T40", "T4.0")]
    [InlineData("跑 12468 这几组", "12468", "1、2、4、6、8")]
    [InlineData("先执行命令 mytool status", "mytool status", "mytoolstatus")]
    public void NumbersAndCommandsKeepTheirPunctuationAndSpaces(string input, string find, string replace) =>
        Assert.Null(Apply(input, Edit(find, replace)));

    [Theory]
    [InlineData("先看一下信能数据", "信能", "性能", "先看一下性能数据")]
    [InlineData("优化这个陈序的启动", "陈序", "程序", "优化这个程序的启动")]
    [InlineData("这个牛程太长了", "牛程", "流程", "这个流程太长了")]
    [InlineData("现在资持多卡吗", "资持", "支持", "现在支持多卡吗")]
    public void SoundsCommonlyMixedUpCountAsTheSameSound(string input, string find, string replace, string expected) =>
        Assert.Equal(expected, Apply(input, Edit(find, replace)));

    [Theory]
    [InlineData("你能帮我取来分析吗", "取来", "去来", null)]
    [InlineData("这个拦截是命分支本来应该做的", "命分支", "明分支", null)]
    [InlineData("然后包括 T3 期，近期也不要安排", "T3 期", "T3 起", null)]
    [InlineData("只要有子事项是今日在座的", "在座", "在做", "只要有子事项是今日在做的")]
    [InlineData("把肌内通信打开", "肌内", "机内", "把机内通信打开")]
    [InlineData("父石像也标成绿色", "石像", "事项", "父事项也标成绿色")]
    public void ASingleCharacterChangesOnlyForOneOfTheSameTone(string input, string find, string replace, string? expected) =>
        Assert.Equal(expected, Apply(input, Edit(find, replace)));

    [Fact]
    public void TheCheckOf157StaysAsItWasForTheComparison()
    {
        static string? Old(string input, string edit) => AgentProofreading.Apply(input, $$"""{"edits":[{{edit}}]}""", Terms, out _, recall: false);
        Assert.Null(Old("这个实验要跨跨卡跑", Edit("跨跨卡", "跨卡")));
        Assert.Null(Old("这个用力先跳过，下一个用力要加断言", Edit("用力", "用例", all: true)));
        Assert.Null(Old("这个 Cloud 模型不错", Edit("Cloud 模型", "Claude 模型")));
        Assert.Null(Old("先看一下信能数据", Edit("信能", "性能")));
        Assert.Equal("这个 Claude 不错", Old("这个 Cloud 不错", Edit("Cloud", "Claude")));
    }

    [Fact]
    public void OfTheLastReplyTheEditsThatPassAreKept()
    {
        const string input = "这个实验要跨跨卡跑，用的机器太慢";
        string raw = $$"""{"edits":[{{Edit("跨跨卡", "跨卡")}},{{Edit("机器太慢", "机器")}}]}""";
        Assert.Null(AgentProofreading.Apply(input, raw, "", out _));
        Assert.Equal("这个实验要跨卡跑，用的机器太慢", AgentProofreading.Apply(input, raw, "", out _, partial: true));
        Assert.Null(AgentProofreading.Apply(input, raw, "", out _, recall: false, partial: true));
        Assert.Null(AgentProofreading.Apply(input, """{"edits":[""", "", out _, partial: true));
        // A reply with nothing that passes is not a proofreading at all.
        Assert.Null(AgentProofreading.Apply(input, $$"""{"edits":[{{Edit("机器太慢", "机器")}}]}""", "", out _, partial: true));
    }

    [Fact]
    public void WhatProofreadingLeftIsCountedByTheSameRules()
    {
        Assert.Equal(["跨跨卡跑", "然后然后重新"], AgentProofreading.Slips("这个实验要跨跨卡跑，然后然后重新看看日志，性能能不能对上"));
        Assert.Empty(AgentProofreading.Slips("你先看看日志，研究研究，一个一个来，好的好的。"));
    }
}
