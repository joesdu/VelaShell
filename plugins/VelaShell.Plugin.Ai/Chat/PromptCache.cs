using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace VelaShell.Plugin.Ai.Chat;

/// <summary>在 Anthropic 适配器之前、函数循环之内,为每次实际请求标记系统前缀和最新的可缓存内容块。</summary>
internal sealed class PromptCache(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetResponseAsync(Prepare(messages, options), options, cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(Prepare(messages, options), options, cancellationToken);

    private static List<ChatMessage> Prepare(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        List<ChatMessage> outgoing = [.. messages];
        // 摘要、后续提问建议和探活都是单条独立的用户消息,不会复用,不为它们付缓存写入费。
        if (outgoing.Count == 1 && outgoing[0].Role == ChatRole.User && options?.Tools is not { Count: > 0 }
            && string.IsNullOrEmpty(options?.Instructions)) return outgoing;

        int systemEnd = 0;
        while (systemEnd < outgoing.Count && outgoing[systemEnd].Role == ChatRole.System) systemEnd++;
        MarkLast(outgoing, 0, systemEnd);
        MarkLast(outgoing, systemEnd, outgoing.Count);
        return outgoing;
    }

    private static void MarkLast(List<ChatMessage> messages, int start, int end)
    {
        for (int m = end - 1; m >= start; m--)
        {
            ChatMessage message = messages[m];
            for (int i = message.Contents.Count - 1; i >= 0; i--)
            {
                AIContent source = message.Contents[i];
                // SDK 原样回放的块(包括签名思考块)不改写。只复制将打标的块及它的属性字典。
                if (source.RawRepresentation is ContentBlockParam or TextBlockParam) continue;
                AIContent? copy = source switch
                {
                    TextContent t when !string.IsNullOrWhiteSpace(t.Text) => new TextContent(t.Text),
                    FunctionResultContent r => new FunctionResultContent(r.CallId, r.Result) { Exception = r.Exception },
                    FunctionCallContent c => new FunctionCallContent(c.CallId, c.Name, c.Arguments)
                    { Exception = c.Exception, InformationalOnly = c.InformationalOnly },
                    DataContent d when d.HasTopLevelMediaType("image") || d.HasTopLevelMediaType("text") || IsPdf(d.MediaType)
                        => new DataContent(d.Data, d.MediaType) { Name = d.Name },
                    UriContent u when u.HasTopLevelMediaType("image") || IsPdf(u.MediaType) => new UriContent(u.Uri, u.MediaType),
                    _ => null
                };
                if (copy is null) continue;
                copy.Annotations = source.Annotations;
                copy.RawRepresentation = source.RawRepresentation;
                copy.AdditionalProperties = source.AdditionalProperties is { } properties ? new(properties) : null;
                copy.WithCacheControl(new CacheControlEphemeral());
                ChatMessage marked = message.Clone();
                marked.Contents = [.. message.Contents];
                marked.Contents[i] = copy;
                messages[m] = marked;
                return;
            }
        }
    }

    private static bool IsPdf(string? mediaType) => string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase);
}
