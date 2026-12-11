namespace OmnisRouter.Core.Model;

/// <summary>The wire protocol a provider speaks. Built-ins have their own kinds.</summary>
public enum ProviderKind
{
    Anthropic,
    OpenAI,
    Gemini,
    OpenRouter,
    OpenAiCompatible,
    AnthropicCompatible,
}

/// <summary>Claude Code's model families, each of which can be mapped to a fallback chain.</summary>
public enum ClaudeSlot
{
    Fable,
    Opus,
    Sonnet,
    Haiku,
}

/// <summary>Wire format a client speaks (the ingress/egress adapter family).</summary>
public enum ClientFormat
{
    Anthropic,
    OpenAI,
    Gemini,
}

/// <summary>Role of a message in the neutral conversation model.</summary>
public enum Role
{
    System,
    User,
    Assistant,
    Tool,
}

/// <summary>Reasoning/"thinking" effort level (provider-neutral bucket).</summary>
public enum ReasoningEffort
{
    None,
    Low,
    Medium,
    High,
    Max,
}

/// <summary>Cache-directive time-to-live (Anthropic breakpoint semantics).</summary>
public enum CacheTtl
{
    FiveMinutes,
    OneHour,
}

/// <summary>How the model must select tools.</summary>
public enum ToolChoiceKind
{
    Auto,
    Any,
    None,
    Specific,
}

/// <summary>Why a request-level generation stopped.</summary>
public enum StopReason
{
    EndTurn,
    ToolUse,
    MaxTokens,
    StopSequence,
    Refusal,
    Error,
}
