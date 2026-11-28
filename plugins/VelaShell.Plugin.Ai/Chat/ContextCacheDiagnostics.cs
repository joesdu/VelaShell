using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace VelaShell.Plugin.Ai.Chat;

/// <summary>Compares consecutive desktop requests, not provider cache outcomes. One instance per conversation.</summary>
internal sealed class ContextCacheDiagnostics
{
    private static int _nextStream;
    private readonly int _stream = Interlocked.Increment(ref _nextStream);
    private int _request;
    private int[] _tools = [];
    private int? _system;
    private int _summarizedThrough;
    private int _dropped;

    // Requests for one conversation are serialized. Keep only process-local fingerprints; the log
    // contains ordinals, counts and fixed reason codes, never a fingerprint or a breakdown label.
    internal string Observe(IReadOnlyList<ChatMessage> messages, ChatOptions? options, int summarizedThrough, int dropped)
    {
        int[] tools = options?.Tools?.Select(ToolSignature).ToArray() ?? [];
        int? system = SystemSignature(messages, options?.Instructions);
        string first = "unknown";
        string reset = "none-observed";
        if (_request == 0) first = "baseline";
        else
        {
            int i = tools.AsSpan().CommonPrefixLength(_tools);
            if (i < Math.Max(tools.Length, _tools.Length)) first = $"tools[{i}]";
            else if (system.HasValue && _system.HasValue && system != _system) first = "system";

            if (summarizedThrough != _summarizedThrough) reset = "summary-boundary";
            else if (dropped != _dropped) reset = "trim-boundary";
        }
        _tools = tools;
        _system = system;
        _summarizedThrough = summarizedThrough;
        _dropped = dropped;
        return $"AI cache diagnostic: stream={_stream} request={++_request} firstChange={first} contextReset={reset} tools={tools.Length} messages={messages.Count}";
    }

    private static int ToolSignature(AITool tool)
    {
        var hash = new HashCode();
        hash.Add(tool.Name);
        hash.Add(tool.Description);
        if (tool is AIFunctionDeclaration function && function.JsonSchema is { ValueKind: not JsonValueKind.Undefined } schema)
            hash.AddBytes(JsonMarshal.GetRawUtf8Value(schema));
        return hash.ToHashCode();
    }

    private static int? SystemSignature(IReadOnlyList<ChatMessage> messages, string? instructions)
    {
        var hash = new HashCode();
        hash.Add(instructions);
        foreach (ChatMessage message in messages)
        {
            if (message.Role != ChatRole.System) continue;
            hash.Add(message.Contents.Count);
            foreach (AIContent content in message.Contents)
            {
                if (content is not TextContent text) return null; // Don't serialize opaque content or images.
                hash.Add(text.Text);
            }
        }
        return hash.ToHashCode();
    }
}
