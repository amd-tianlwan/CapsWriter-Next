namespace CapsWriter.Core.Llm;

public enum ThinkingSwitch
{
    /// <summary>The provider has no switch; nothing is sent.</summary>
    None,
    /// <summary>"thinking": {"type": "disabled"} (DeepSeek, Zhipu GLM).</summary>
    ThinkingType,
    /// <summary>"enable_thinking": false (Alibaba DashScope / Qwen).</summary>
    EnableThinking,
    /// <summary>Ollama's native "think" field.</summary>
    OllamaThink,
}

public sealed record LlmProvider(
    string Id,
    string Display,
    string BaseUrl,
    string DefaultModel,
    string LearnModel,
    double TimeoutSeconds,
    bool NeedsKey,
    ThinkingSwitch Thinking,
    bool OllamaNative = false)
{
    /// <summary>What lists show and screen readers say for this service.</summary>
    public override string ToString() => Display;
}

/// <summary>Service presets shown in the setup wizard and settings. All except Ollama use the OpenAI chat API.</summary>
public static class LlmProviders
{
    public static readonly IReadOnlyList<LlmProvider> All =
    [
        new("deepseek", "DeepSeek", "https://api.deepseek.com", "deepseek-flash", "deepseek-flash", 5, true, ThinkingSwitch.ThinkingType),
        new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-4.1-mini", "gpt-4.1", 5, true, ThinkingSwitch.None),
        new("qwen", "通义千问（阿里云百炼）", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-flash", "qwen-plus", 5, true, ThinkingSwitch.EnableThinking),
        new("moonshot", "Moonshot（Kimi）", "https://api.moonshot.cn/v1", "moonshot-v1-8k", "moonshot-v1-32k", 5, true, ThinkingSwitch.None),
        new("zhipu", "智谱 GLM", "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash", "glm-4-plus", 5, true, ThinkingSwitch.ThinkingType),
        new("volcengine", "火山引擎（豆包）", "https://ark.cn-beijing.volces.com/api/v3", "", "", 5, true, ThinkingSwitch.None),
        new("ollama", "Ollama（本机）", "http://127.0.0.1:11434", "qwen3:4b", "qwen3:8b", 5, false, ThinkingSwitch.OllamaThink, OllamaNative: true),
        new("lmstudio", "LM Studio（本机）", "http://127.0.0.1:1234/v1", "", "", 5, false, ThinkingSwitch.None),
        new("custom", "自定义（兼容 OpenAI 接口）", "", "", "", 5, true, ThinkingSwitch.None),
    ];

    public static LlmProvider Get(string? id)
        => All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[^1];
}
