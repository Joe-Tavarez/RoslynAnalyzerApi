using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RoslynAnalyzerMcp;

/// <summary>
/// Translates paths between the agent's view of the repository and the API's. OpenHands runs the
/// agent in a Linux container (repo at e.g. /workspace/Polly) while the API reads the same files
/// on the host (C:\...\App-vNext__Polly). Configure PathMap:Agent and PathMap:Host to enable;
/// with neither set, paths pass through unchanged. Relative paths never need mapping.
/// </summary>
public sealed class PathMapper
{
    private readonly string? _agentRoot;
    private readonly string? _hostRoot;
    private readonly Regex? _hostPathInText;

    public PathMapper(IConfiguration config)
    {
        var agent = config["PathMap:Agent"];
        var host = config["PathMap:Host"];
        if (string.IsNullOrWhiteSpace(agent) || string.IsNullOrWhiteSpace(host))
            return;

        _agentRoot = agent.TrimEnd('/', '\\');
        _hostRoot = host.TrimEnd('/', '\\');
        // The host root followed by any path characters, inside a longer string (e.g. a diagnostic
        // message quoting a project path). Windows paths are matched case-insensitively.
        _hostPathInText = new Regex(
            Regex.Escape(_hostRoot) + @"(?=$|[\\/'""\s:)\]])([\\/][^'""\s:)\]]*)?",
            HostIsWindows ? RegexOptions.IgnoreCase : RegexOptions.None);
    }

    public bool Enabled => _agentRoot is not null;

    private bool HostIsWindows => _hostRoot is { Length: >= 2 } h && h[1] == ':';

    /// <summary>Agent path → host path (only absolute paths under the agent root are changed).</summary>
    public string? ToHost(string? path)
    {
        if (!Enabled || path is null)
            return path;
        var normalized = path.Replace('\\', '/');
        if (normalized != _agentRoot && !normalized.StartsWith(_agentRoot + "/", StringComparison.Ordinal))
            return path;
        var rest = normalized[_agentRoot!.Length..];
        return _hostRoot + (HostIsWindows ? rest.Replace('/', '\\') : rest);
    }

    public List<string>? ToHost(IEnumerable<string>? paths) => paths?.Select(p => ToHost(p)!).ToList();

    /// <summary>Rewrite every host path inside a JSON response (values and embedded text) to the agent's view.</summary>
    public string ToAgent(string json)
    {
        if (!Enabled || string.IsNullOrEmpty(json))
            return json;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return MapText(json);
        }
        return root is null ? json : Rewrite(root)!.ToJsonString();
    }

    private JsonNode? Rewrite(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                    obj[key] = Rewrite(obj[key]?.DeepClone());
                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    array[i] = Rewrite(array[i]?.DeepClone());
                return array;
            case JsonValue value when value.TryGetValue(out string? text):
                return JsonValue.Create(MapText(text));
            default:
                return node;
        }
    }

    private string MapText(string text) =>
        _hostPathInText!.Replace(text, m => _agentRoot + m.Groups[1].Value.Replace('\\', '/'));
}
