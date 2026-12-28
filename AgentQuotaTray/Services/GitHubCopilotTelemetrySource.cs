using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentQuotaTray.Models;

namespace AgentQuotaTray.Services;

public sealed record CopilotSourceRoots(
    IReadOnlyList<string> VsCodeUserRoots,
    string? CopilotHome,
    string? VisualStudioTempLogs,
    string? VisualStudioLocalAppData,
    IReadOnlyList<string>? ExtraOtelPaths = null)
{
    public static CopilotSourceRoots Default()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var copilotHome = Environment.GetEnvironmentVariable("COPILOT_HOME");
        if (string.IsNullOrWhiteSpace(copilotHome) && !string.IsNullOrWhiteSpace(userProfile))
        {
            copilotHome = Path.Combine(userProfile, ".copilot");
        }

        var vsCodeRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(appData))
        {
            vsCodeRoots.Add(Path.Combine(appData, "Code", "User"));
            var insiders = Path.Combine(appData, "Code - Insiders", "User");
            if (Directory.Exists(insiders))
            {
                vsCodeRoots.Add(insiders);
            }
        }

        var extraOtel = new List<string>();
        var envOtel = Environment.GetEnvironmentVariable("COPILOT_OTEL_FILE_EXPORTER_PATH");
        if (!string.IsNullOrWhiteSpace(envOtel))
        {
            extraOtel.Add(envOtel);
        }

        if (!string.IsNullOrWhiteSpace(copilotHome))
        {
            var cfg = ReadConfigTelemetryFilePath(Path.Combine(copilotHome, "config.json"));
            if (!string.IsNullOrWhiteSpace(cfg))
            {
                extraOtel.Add(cfg);
            }
        }

        return new CopilotSourceRoots(
            vsCodeRoots,
            copilotHome,
            Path.Combine(Path.GetTempPath(), "VSGitHubCopilotLogs"),
            string.IsNullOrWhiteSpace(localAppData) ? null : Path.Combine(localAppData, "Microsoft", "VisualStudio"),
            extraOtel);
    }

    private static string? ReadConfigTelemetryFilePath(string configPath)
    {
        if (!File.Exists(configPath))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            var path = doc.RootElement.Property("telemetry").Text("filePath");
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(home, path[2..]);
            }

            return path;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }
}

public sealed partial class GitHubCopilotTelemetrySource : ISessionTelemetrySource
{
    private static readonly TimeSpan ActiveSessionWindow = TimeSpan.FromMinutes(2);
    private readonly CopilotSourceRoots _roots;
    private readonly Dictionary<string, CachedFile> _fileCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<bool>? _enabled;
    private RawFragment[] _lastFragments = [];
    private IReadOnlyList<SessionTelemetryLog> _lastLogs = [];

    public GitHubCopilotTelemetrySource(CopilotSourceRoots? roots = null, Func<bool>? enabled = null)
    {
        _enabled = enabled;
        _roots = roots ?? CopilotSourceRoots.Default();
        WatchRoots = BuildWatchRoots(_roots);
        WatchRoot = WatchRoots.FirstOrDefault() ?? Path.Combine(Path.GetTempPath(), "AgentQuotaTray-Copilot");
    }

    public AiProvider Provider => AiProvider.GitHubCopilot;
    public string WatchRoot { get; }
    public IReadOnlyList<string> WatchRoots { get; }

    public IReadOnlyList<SessionTelemetryLog> ReadSessions()
    {
        if (_enabled?.Invoke() == false)
        {
            _fileCache.Clear();
            _lastFragments = [];
            return _lastLogs = [];
        }

        var fragments = new List<RawFragment>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in DiscoverFiles())
        {
            if (!seenFiles.Add(file.Path)) continue;
            fragments.AddRange(ReadFileCached(file));
        }

        foreach (var stale in _fileCache.Keys.Where(k => !seenFiles.Contains(k)).ToArray())
        {
            _fileCache.Remove(stale);
        }

        if (fragments.SequenceEqual(_lastFragments)) return _lastLogs;
        _lastFragments = fragments.ToArray();
        return _lastLogs = MergeFragments(fragments);
    }

    private static IReadOnlyList<string> BuildWatchRoots(CopilotSourceRoots roots)
    {
        var list = new List<string>();
        foreach (var vsCode in roots.VsCodeUserRoots)
        {
            if (!string.IsNullOrWhiteSpace(vsCode))
            {
                list.Add(Path.Combine(vsCode, "workspaceStorage"));
                list.Add(Path.Combine(vsCode, "globalStorage", "github.copilot-chat"));
            }
        }

        if (!string.IsNullOrWhiteSpace(roots.CopilotHome))
        {
            list.Add(Path.Combine(roots.CopilotHome, "session-state"));
            list.Add(Path.Combine(roots.CopilotHome, "telemetry"));
        }

        if (!string.IsNullOrWhiteSpace(roots.VisualStudioTempLogs))
        {
            list.Add(roots.VisualStudioTempLogs);
        }

        if (!string.IsNullOrWhiteSpace(roots.VisualStudioLocalAppData))
        {
            list.Add(roots.VisualStudioLocalAppData);
        }

        if (roots.ExtraOtelPaths is not null)
        {
            foreach (var extra in roots.ExtraOtelPaths)
            {
                if (string.IsNullOrWhiteSpace(extra)) continue;
                list.Add(Directory.Exists(extra) ? extra : Path.GetDirectoryName(extra) ?? extra);
            }
        }

        return list.Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private IEnumerable<DiscoveredFile> DiscoverFiles()
    {
        foreach (var vsCode in _roots.VsCodeUserRoots)
        {
            var wsRoot = Path.Combine(vsCode, "workspaceStorage");
            if (Directory.Exists(wsRoot))
            {
                foreach (var wsDir in SafeEnumerateDirectories(wsRoot))
                {
                    var chatDir = Path.Combine(wsDir, "chatSessions");
                    if (Directory.Exists(chatDir))
                    {
                        foreach (var f in SafeEnumerateFiles(chatDir, "*.jsonl", SearchOption.TopDirectoryOnly))
                            yield return new(f, SourceKind.VsCodeChatSessionJsonl, CopilotEnvironment.VsCode);
                        foreach (var f in SafeEnumerateFiles(chatDir, "*.json", SearchOption.TopDirectoryOnly))
                            yield return new(f, SourceKind.VsCodeChatSessionJson, CopilotEnvironment.VsCode);
                    }

                    var transcriptsDir = Path.Combine(wsDir, "GitHub.copilot-chat", "transcripts");
                    if (Directory.Exists(transcriptsDir))
                    {
                        foreach (var f in SafeEnumerateFiles(transcriptsDir, "*.jsonl", SearchOption.TopDirectoryOnly))
                            yield return new(f, SourceKind.UnifiedEventsJsonl, CopilotEnvironment.VsCode);
                    }

                    var debugLogsDir = Path.Combine(wsDir, "GitHub.copilot-chat", "debug-logs");
                    if (Directory.Exists(debugLogsDir))
                    {
                        foreach (var f in SafeEnumerateFiles(debugLogsDir, "*.jsonl", SearchOption.AllDirectories))
                            yield return new(f, SourceKind.OtelJsonl, CopilotEnvironment.VsCode);
                    }
                }
            }

            var globalTranscripts = Path.Combine(vsCode, "globalStorage", "github.copilot-chat", "transcripts");
            foreach (var f in SafeEnumerateFiles(globalTranscripts, "*.jsonl", SearchOption.TopDirectoryOnly))
                yield return new(f, SourceKind.UnifiedEventsJsonl, CopilotEnvironment.VsCode);

            var globalDebug = Path.Combine(vsCode, "globalStorage", "github.copilot-chat", "debug-logs");
            if (Directory.Exists(globalDebug))
            {
                foreach (var f in SafeEnumerateFiles(globalDebug, "*.jsonl", SearchOption.AllDirectories))
                    yield return new(f, SourceKind.OtelJsonl, CopilotEnvironment.VsCode);
            }
        }

        if (!string.IsNullOrWhiteSpace(_roots.CopilotHome))
        {
            var sessionState = Path.Combine(_roots.CopilotHome, "session-state");
            if (Directory.Exists(sessionState))
            {
                foreach (var f in SafeEnumerateFiles(sessionState, "events.jsonl", SearchOption.AllDirectories))
                    yield return new(f, SourceKind.UnifiedEventsJsonl, CopilotEnvironment.CopilotCli);
            }

            var telemetryDir = Path.Combine(_roots.CopilotHome, "telemetry");
            if (Directory.Exists(telemetryDir))
            {
                foreach (var f in SafeEnumerateFiles(telemetryDir, "*.jsonl", SearchOption.AllDirectories)
                    .Concat(SafeEnumerateFiles(telemetryDir, "*.json", SearchOption.AllDirectories)))
                    yield return new(f, SourceKind.OtelJsonl, CopilotEnvironment.Unknown);
            }
        }

        if (!string.IsNullOrWhiteSpace(_roots.VisualStudioTempLogs) && Directory.Exists(_roots.VisualStudioTempLogs))
        {
            foreach (var f in SafeEnumerateFiles(_roots.VisualStudioTempLogs, "*.jsonl", SearchOption.AllDirectories))
                yield return new(f, SourceKind.VisualStudioJsonl, CopilotEnvironment.VisualStudio);
            foreach (var f in SafeEnumerateFiles(_roots.VisualStudioTempLogs, "*.json", SearchOption.AllDirectories))
                yield return new(f, SourceKind.VisualStudioJsonl, CopilotEnvironment.VisualStudio);
        }

        if (!string.IsNullOrWhiteSpace(_roots.VisualStudioLocalAppData) && Directory.Exists(_roots.VisualStudioLocalAppData))
        {
            foreach (var instanceDir in SafeEnumerateDirectories(_roots.VisualStudioLocalAppData))
            {
                var vsCopilotDir = Path.Combine(instanceDir, "copilot");
                if (!Directory.Exists(vsCopilotDir)) continue;
                foreach (var f in SafeEnumerateFiles(vsCopilotDir, "*.jsonl", SearchOption.AllDirectories))
                    yield return new(f, SourceKind.VisualStudioJsonl, CopilotEnvironment.VisualStudio);
                foreach (var f in SafeEnumerateFiles(vsCopilotDir, "*.json", SearchOption.AllDirectories))
                    yield return new(f, SourceKind.VisualStudioJsonl, CopilotEnvironment.VisualStudio);
            }
        }

        if (_roots.ExtraOtelPaths is not null)
        {
            foreach (var extra in _roots.ExtraOtelPaths)
            {
                if (string.IsNullOrWhiteSpace(extra)) continue;
                if (File.Exists(extra))
                {
                    yield return new(extra, SourceKind.OtelJsonl, CopilotEnvironment.Unknown);
                }
                else if (Directory.Exists(extra))
                {
                    foreach (var f in SafeEnumerateFiles(extra, "*.jsonl", SearchOption.AllDirectories))
                        yield return new(f, SourceKind.OtelJsonl, CopilotEnvironment.Unknown);
                    foreach (var f in SafeEnumerateFiles(extra, "*.json", SearchOption.AllDirectories))
                        yield return new(f, SourceKind.OtelJsonl, CopilotEnvironment.Unknown);
                }
            }
        }
    }

    private IReadOnlyList<RawFragment> ReadFileCached(DiscoveredFile file)
    {
        try
        {
            var info = new FileInfo(file.Path);
            if (!info.Exists || info.Length == 0)
            {
                return [];
            }

            var workspaceWriteUtc = file.Kind == SourceKind.UnifiedEventsJsonl
                ? File.GetLastWriteTimeUtc(Path.Combine(info.DirectoryName!, "workspace.yaml")) : default;
            if (_fileCache.TryGetValue(file.Path, out var cached) &&
                cached.Length == info.Length &&
                cached.LastWriteUtc == info.LastWriteTimeUtc &&
                cached.WorkspaceWriteUtc == workspaceWriteUtc &&
                cached.Fragments.All(f => f.RunState == SessionRunState.Idle))
            {
                return cached.Fragments;
            }

            var fragments = ParseFile(file, info.LastWriteTimeUtc);
            _fileCache[file.Path] = new CachedFile(info.Length, info.LastWriteTimeUtc, workspaceWriteUtc, fragments);
            return fragments;
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
        catch (ArgumentException) { return []; }
        catch (FormatException) { return []; }
    }

    private static IReadOnlyList<RawFragment> ParseFile(DiscoveredFile file, DateTime fileWriteUtc)
    {
        var fallbackTime = new DateTimeOffset(DateTime.SpecifyKind(fileWriteUtc, DateTimeKind.Utc));
        return file.Kind switch
        {
            SourceKind.VsCodeChatSessionJsonl => ParseVsCodeChatSessionJsonl(file.Path, fallbackTime),
            SourceKind.VsCodeChatSessionJson => ParseVsCodeChatSessionJson(file.Path, fallbackTime),
            SourceKind.UnifiedEventsJsonl => ParseUnifiedEventsJsonl(file.Path, file.DefaultEnvironment, fallbackTime),
            SourceKind.VisualStudioJsonl => ParseVisualStudioFile(file.Path, fallbackTime),
            SourceKind.OtelJsonl => ParseOtelFile(file.Path, file.DefaultEnvironment, fallbackTime),
            _ => []
        };
    }

    // 1. VS Code chatSessions/*.jsonl (JSON-patch v3) and *.json
    private static IReadOnlyList<RawFragment> ParseVsCodeChatSessionJsonl(string path, DateTimeOffset fileWriteUtc)
    {
        JsonObject? root = null;
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var patch = JsonNode.Parse(line) as JsonObject;
                if (patch is null) continue;
                if (patch["kind"] is not JsonValue kindValue || !kindValue.TryGetValue<int>(out var kind)) continue;
                if (kind == 0)
                {
                    root = patch["v"] as JsonObject;
                }
                else if (kind is 1 or 2 && root is not null && patch["k"] is JsonArray pathArr)
                {
                    ApplyJsonPatch(root, pathArr, patch["v"], kind, GetLong(patch, "i"));
                }
            }
            catch (JsonException)
            {
                // Partial trailing line while VS Code writes.
            }
            catch (InvalidOperationException) { }
        }

        if (root is null)
        {
            return [];
        }

        return ExtractVsCodeSession(root, Path.GetFileNameWithoutExtension(path), fileWriteUtc);
    }

    private static IReadOnlyList<RawFragment> ParseVsCodeChatSessionJson(string path, DateTimeOffset fileWriteUtc)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
            var root = JsonNode.Parse(stream) as JsonObject;
            return root is null ? [] : ExtractVsCodeSession(root, Path.GetFileNameWithoutExtension(path), fileWriteUtc);
        }
        catch (JsonException) { return []; }
    }

    private static void ApplyJsonPatch(JsonObject root, JsonArray path, JsonNode? value, int kind, long? truncateAt)
    {
        if (path.Count is 0 or > 64) return;

        JsonNode? current = root;
        for (var i = 0; i < path.Count - 1; i++)
        {
            var seg = path[i];
            if (current is JsonObject obj && seg?.GetValueKind() == JsonValueKind.String)
            {
                var key = seg.GetValue<string>();
                if (!obj.TryGetPropertyValue(key, out var next) || next is null)
                {
                    var nextIsIndex = path[i + 1]?.GetValueKind() == JsonValueKind.Number;
                    next = nextIsIndex ? new JsonArray() : new JsonObject();
                    obj[key] = next;
                }
                current = next;
            }
            else if (current is JsonArray arr && seg?.GetValueKind() == JsonValueKind.Number)
            {
                var idx = seg.GetValue<int>();
                if (idx < 0 || idx > arr.Count) return;
                while (arr.Count <= idx)
                {
                    arr.Add(new JsonObject());
                }
                current = arr[idx] ??= new JsonObject();
            }
            else
            {
                return;
            }
        }

        var last = path[^1];
        var cloned = value?.DeepClone();
        if (current is JsonObject targetObj && last?.GetValueKind() == JsonValueKind.String)
        {
            var prop = last.GetValue<string>();
            if (kind == 2 && targetObj[prop] is JsonArray existingArr)
            {
                if (truncateAt is { } size)
                    while (existingArr.Count > size) existingArr.RemoveAt(existingArr.Count - 1);
                if (cloned is not JsonArray appendArr) return;
                foreach (var item in appendArr)
                {
                    existingArr.Add(item?.DeepClone());
                }
            }
            else
            {
                targetObj[prop] = cloned;
            }
        }
        else if (current is JsonArray targetArr && last?.GetValueKind() == JsonValueKind.Number)
        {
            var idx = last.GetValue<int>();
            if (idx < 0 || idx > targetArr.Count) return;
            while (targetArr.Count <= idx)
            {
                targetArr.Add(null);
            }
            targetArr[idx] = cloned;
        }
    }

    private static IReadOnlyList<RawFragment> ExtractVsCodeSession(JsonObject root, string fallbackId, DateTimeOffset fileWriteUtc)
    {
        var sessionId = NormalizeSessionId(GetString(root, "sessionId")) ?? fallbackId;
        var title = GetString(root, "customTitle");
        var creationTime = ParseTimestamp(root["creationDate"]) ?? fileWriteUtc;
        var lastMessageTime = ParseTimestamp(root["lastMessageDate"]) ?? creationTime;
        var defaultModel = CopilotModelPricing.NormalizeModelId(
            GetString(root["selectedModel"] as JsonObject, "identifier") ??
            GetString(root["selectedModel"] as JsonObject, "id"));

        var requests = root["requests"] as JsonArray;
        var pending = root["pendingRequests"] as JsonArray;
        if ((requests is null || requests.Count == 0) && (pending is null || pending.Count == 0))
        {
            return [];
        }

        var fragment = new RawFragment(sessionId, CopilotEnvironment.VsCode)
        {
            Title = title,
            LastActivityUtc = lastMessageTime
        };

        var hasActiveRequest = pending is { Count: > 0 };
        var hasPendingTool = false;

        if (requests is not null)
        {
            for (var i = 0; i < requests.Count; i++)
            {
                if (requests[i] is not JsonObject req) continue;

                var reqTime = ParseTimestamp(req["timestamp"]) ?? creationTime;
                var promptText = GetString(req["message"] as JsonObject, "text") ?? GetString(req, "message") ?? string.Empty;
                var resultObj = req["result"] as JsonObject;
                var metadataObj = resultObj?["metadata"] as JsonObject;
                var modelState = req["modelState"] as JsonObject;
                var completedAt = ParseTimestamp(modelState?["completedAt"]);
                var elapsedMs = GetLong(req, "elapsedMs") ?? GetLong(resultObj?["timings"] as JsonObject, "totalElapsed");
                if (completedAt is null && resultObj is not null)
                {
                    completedAt = elapsedMs is > 0 ? reqTime.AddMilliseconds(elapsedMs.Value) : reqTime;
                }

                if (resultObj is null && completedAt is null && (DateTimeOffset.UtcNow - fileWriteUtc) <= ActiveSessionWindow)
                {
                    hasActiveRequest = true;
                }

                fragment.Prompts.Add(new RawPrompt(i, promptText, reqTime, completedAt));
                if (!string.IsNullOrWhiteSpace(promptText))
                {
                    fragment.Activity.Add(new SessionActivity(reqTime, ActivityKind.Prompt, promptText.Trim()));
                }

                var model = ResolveVsCodeRequestModel(req, metadataObj, defaultModel);
                if (!string.IsNullOrWhiteSpace(model))
                {
                    fragment.CurrentModel = model;
                }

                var contextWindow = GetLong(req, "contextWindow") ?? GetLong(metadataObj, "contextWindow");
                if (contextWindow is > 0)
                {
                    fragment.ContextWindow = contextWindow;
                }

                var details = GetString(resultObj, "details");
                var (detailsCredits, detailsPremium) = ParseDetailsString(details);
                var rawCredits = GetDouble(req, "copilotCredits") ?? GetDouble(resultObj, "copilotCredits") ?? GetDouble(metadataObj, "copilotCredits") ?? detailsCredits;
                var premium = GetDouble(req, "premiumRequests") ?? GetDouble(metadataObj, "premiumRequests");
                var creditsObserved = rawCredits.HasValue;

                var promptTokens = GetLong(req, "promptTokens") ?? GetLong(metadataObj, "promptTokens") ?? GetLong(metadataObj, "inputTokens");
                var cumulativeCompletion = GetLong(req, "completionTokens");
                var metaOutput = GetLong(metadataObj, "outputTokens");
                var outputTokens = cumulativeCompletion.HasValue && metaOutput.HasValue
                    ? Math.Max(cumulativeCompletion.Value, metaOutput.Value)
                    : cumulativeCompletion ?? metaOutput;
                var cacheReadTokens = GetLong(req, "cacheReadTokens") ?? GetLong(metadataObj, "cacheReadTokens") ?? GetLong(metadataObj, "cachedTokens");
                var cacheWriteTokens = GetLong(req, "cacheWriteTokens") ?? GetLong(metadataObj, "cacheWriteTokens");

                var rounds = metadataObj?["toolCallRounds"] as JsonArray;
                var tools = new List<string>();
                if (rounds is not null)
                {
                    foreach (var roundNode in rounds)
                    {
                        if (roundNode is not JsonObject round) continue;
                        var roundTime = ParseTimestamp(round["timestamp"]) ?? reqTime;
                        var roundTools = round["toolCalls"] as JsonArray;
                        if (roundTools is not null)
                        {
                            foreach (var tcNode in roundTools)
                            {
                                if (tcNode is not JsonObject tc) continue;
                                var toolName = GetString(tc, "name");
                                if (!string.IsNullOrWhiteSpace(toolName))
                                {
                                    tools.Add(toolName);
                                    fragment.Activity.Add(SessionToolPreview.Create(roundTime, toolName, GetString(tc, "arguments")));
                                }
                            }
                        }

                        var respText = GetString(round, "response");
                        if (!string.IsNullOrWhiteSpace(respText))
                        {
                            fragment.Activity.Add(new SessionActivity(roundTime, ActivityKind.Answer, respText.Trim()));
                        }
                    }
                }

                // Also inspect streaming response array if toolCallRounds wasn't finalized yet
                if (tools.Count == 0 && req["response"] is JsonArray respArr)
                {
                    foreach (var itemNode in respArr)
                    {
                        if (itemNode is not JsonObject item) continue;
                        if (GetString(item, "kind") == "toolInvocationSerialized")
                        {
                            var msg = GetString(item["invocationMessage"] as JsonObject, "value") ??
                                      GetString(item, "invocationMessage") ?? "tool";
                            tools.Add(msg);
                            if (item["isComplete"]?.GetValueKind() == JsonValueKind.False)
                            {
                                hasPendingTool = true;
                            }
                        }
                    }
                }

                var turnTime = completedAt ?? reqTime;
                if (turnTime > fragment.LastActivityUtc)
                {
                    fragment.LastActivityUtc = turnTime;
                }

                var turnKey = GetString(metadataObj, "responseId") ?? GetString(metadataObj, "modelMessageId") ?? GetString(req, "requestId");
                var metrics = new CopilotUsageMetrics(
                    promptTokens,
                    outputTokens,
                    cacheReadTokens,
                    cacheWriteTokens,
                    TokensEstimated: false,
                    rawCredits,
                    creditsObserved,
                    premium ?? detailsPremium,
                    premium.HasValue);

                fragment.Turns.Add(new RawTurn(
                    turnTime,
                    model,
                    i,
                    tools,
                    metrics,
                    turnKey));

                if (completedAt.HasValue)
                {
                    fragment.Activity.Add(new SessionActivity(completedAt.Value, ActivityKind.Completed));
                }
            }
        }

        var recent = DateTimeOffset.UtcNow - fileWriteUtc <= ActiveSessionWindow;
        fragment.RunState = hasPendingTool && recent ? SessionRunState.RunningTools :
            hasActiveRequest && recent ? SessionRunState.Thinking : SessionRunState.Idle;
        return [fragment];
    }

    private static string? ResolveVsCodeRequestModel(JsonObject req, JsonObject? metadata, string defaultModel)
    {
        var resolved = GetString(metadata, "resolvedModel");
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return CopilotModelPricing.NormalizeModelId(resolved);
        }

        if (req["response"] is JsonArray respArr)
        {
            foreach (var item in respArr)
            {
                if (item is JsonObject obj && GetString(obj, "kind") == "autoModeResolution")
                {
                    var autoResolved = GetString(obj, "resolvedModel");
                    if (!string.IsNullOrWhiteSpace(autoResolved))
                    {
                        return CopilotModelPricing.NormalizeModelId(autoResolved);
                    }
                }
            }
        }

        var direct = CopilotModelPricing.NormalizeModelId(GetString(req, "modelId"));
        if (!string.IsNullOrWhiteSpace(direct) && !direct.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return direct;
        }

        return string.IsNullOrWhiteSpace(defaultModel) ? null : defaultModel;
    }

    internal static (double? Credits, double? PremiumRequests) ParseDetailsString(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return (null, null);
        }

        double? credits = null;
        double? premium = null;

        var cm = CreditsRegex().Match(details);
        if (cm.Success && double.TryParse(cm.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cVal))
        {
            credits = cVal;
        }

        var pm = PremiumMultiplierRegex().Match(details);
        if (pm.Success && double.TryParse(pm.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pVal))
        {
            premium = pVal;
        }

        return (credits, premium);
    }

    // 2. Unified events.jsonl (~/.copilot/session-state/{id}/events.jsonl & VS Code transcripts/*.jsonl)
    private static IReadOnlyList<RawFragment> ParseUnifiedEventsJsonl(
        string path,
        CopilotEnvironment defaultEnv,
        DateTimeOffset fileWriteUtc)
    {
        var env = defaultEnv;
        var wsYaml = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "workspace.yaml");
        string? yamlTitle = null;
        if (File.Exists(wsYaml))
        {
            (env, yamlTitle) = ReadWorkspaceYaml(wsYaml, env);
        }

        var sessionId = NormalizeSessionId(defaultEnv == CopilotEnvironment.VsCode
            ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(Path.GetDirectoryName(path))) ??
                        Path.GetFileNameWithoutExtension(path);

        var fragment = new RawFragment(sessionId, env) { Title = yamlTitle };
        string? currentModel = null;
        var currentPromptIdx = -1;
        var pendingTools = new List<string>();
        var activeTurn = false;
        var activeTool = false;

        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = root.Text("type");
                var data = root.Property("data");
                var time = ParseTimestamp(root.Property("timestamp")) ?? data.Timestamp("startTime") ?? fileWriteUtc;
                if (time > fragment.LastActivityUtc) fragment.LastActivityUtc = time;

                switch (type)
                {
                    case "session.start":
                        var sid = NormalizeSessionId(data.Text("sessionId"));
                        if (!string.IsNullOrWhiteSpace(sid)) fragment.SessionId = sid;
                        var producer = data.Text("producer") ?? data.Text("clientName");
                        if (!string.IsNullOrWhiteSpace(producer))
                        {
                            fragment.Environment = ClassifyEnvironment(producer, fragment.Environment);
                        }
                        if (!string.IsNullOrWhiteSpace(data.Text("vsVersion")))
                        {
                            fragment.Environment = CopilotEnvironment.VisualStudio;
                        }
                        else if (!string.IsNullOrWhiteSpace(data.Text("vscodeVersion")))
                        {
                            fragment.Environment = CopilotEnvironment.VsCode;
                        }
                        break;

                    case "session.model_change":
                        var nextModel = CopilotModelPricing.NormalizeModelId(data.Text("newModel") ?? data.Text("model"));
                        if (!string.IsNullOrWhiteSpace(nextModel))
                        {
                            currentModel = nextModel;
                            fragment.CurrentModel = nextModel;
                        }
                        break;

                    case "user.message":
                        var userText = data.Text("content") ?? data.Text("message") ?? string.Empty;
                        currentPromptIdx++;
                        fragment.Prompts.Add(new RawPrompt(currentPromptIdx, userText, time, null));
                        if (!string.IsNullOrWhiteSpace(userText))
                        {
                            fragment.Activity.Add(new SessionActivity(time, ActivityKind.Prompt, userText.Trim()));
                        }
                        activeTurn = true;
                        break;

                    case "assistant.turn_start":
                        activeTurn = true;
                        break;

                    case "tool.execution_start":
                        activeTool = true;
                        var toolName = data.Text("toolName") ?? data.Text("name") ?? "tool";
                        pendingTools.Add(toolName);
                        fragment.Activity.Add(SessionToolPreview.Create(time, toolName, data.Text("arguments")));
                        break;

                    case "tool.execution_complete":
                        activeTool = false;
                        break;

                    case "assistant.message":
                        var content = data.Text("content");
                        if (!string.IsNullOrWhiteSpace(content))
                        {
                            fragment.Activity.Add(new SessionActivity(time, ActivityKind.Answer, content.Trim()));
                        }
                        break;

                    case "assistant.usage":
                        var model = CopilotModelPricing.NormalizeModelId(data.Text("model")) is { Length: > 0 } m
                            ? m
                            : currentModel;
                        if (!string.IsNullOrWhiteSpace(model)) fragment.CurrentModel = currentModel = model;

                        var inTok = data.Count("inputTokens");
                        var outTok = data.Count("outputTokens");
                        var cacheRead = data.Count("cacheReadTokens");
                        var cacheWrite = data.Count("cacheWriteTokens");
                        var credits = DoubleProp(data, "copilotCredits") ?? DoubleProp(data, "aiCredits");
                        var premReq = DoubleProp(data, "premiumRequests");

                        var promptIdx = currentPromptIdx >= 0 ? currentPromptIdx : (int?)null;
                        var turnKey = data.Text("responseId") ?? data.Text("messageId") ?? data.Text("turnId") ?? root.Text("id");
                        fragment.Turns.Add(new RawTurn(
                            time,
                            model,
                            promptIdx,
                            pendingTools.ToArray(),
                            new CopilotUsageMetrics(
                                inTok, outTok, cacheRead, cacheWrite,
                                TokensEstimated: false,
                                credits, credits.HasValue,
                                premReq, premReq.HasValue),
                            turnKey));
                        pendingTools.Clear();
                        break;

                    case "assistant.turn_end":
                        activeTurn = false;
                        activeTool = false;
                        if (currentPromptIdx >= 0 && currentPromptIdx < fragment.Prompts.Count)
                        {
                            var p = fragment.Prompts[currentPromptIdx];
                            fragment.Prompts[currentPromptIdx] = p with { CompletedUtc = time };
                        }
                        fragment.Activity.Add(new SessionActivity(time, ActivityKind.Completed));
                        break;

                    case "session.usage_info":
                        var limit = data.Count("tokenLimit");
                        if (limit is > 0) fragment.ContextWindow = limit;
                        break;

                    case "session.shutdown":
                        activeTurn = false;
                        activeTool = false;
                        fragment.TotalPremiumRequests = DoubleProp(data, "totalPremiumRequests") ?? fragment.TotalPremiumRequests;
                        break;
                }
            }
            catch (JsonException) { }
        }

        var isRecent = (DateTimeOffset.UtcNow - fileWriteUtc) <= ActiveSessionWindow;
        fragment.RunState = isRecent && activeTool ? SessionRunState.RunningTools :
            isRecent && activeTurn ? SessionRunState.Thinking : SessionRunState.Idle;
        return fragment.Turns.Count > 0 || fragment.Prompts.Count > 0 || fragment.TotalPremiumRequests.HasValue ? [fragment] : [];
    }

    private static (CopilotEnvironment Env, string? Title) ReadWorkspaceYaml(string yamlPath, CopilotEnvironment fallback)
    {
        var env = fallback;
        string? repo = null;
        string? cwd = null;
        try
        {
            foreach (var rawLine in File.ReadLines(yamlPath))
            {
                var idx = rawLine.IndexOf(':');
                if (idx <= 0) continue;
                var key = rawLine[..idx].Trim();
                var val = rawLine[(idx + 1)..].Trim().Trim('\'', '"');
                if (key.Equals("client_name", StringComparison.OrdinalIgnoreCase))
                {
                    env = ClassifyEnvironment(val, env);
                }
                else if (key.Equals("repository", StringComparison.OrdinalIgnoreCase) && val.Length > 0)
                {
                    repo = val;
                }
                else if (key.Equals("cwd", StringComparison.OrdinalIgnoreCase) && val.Length > 0)
                {
                    cwd = Path.GetFileName(val.TrimEnd('\\', '/'));
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return (env, repo ?? cwd);
    }

    // 3. Visual Studio IDE Copilot logs/sessions
    private static IReadOnlyList<RawFragment> ParseVisualStudioFile(string path, DateTimeOffset fileWriteUtc)
    {
        var fragments = new Dictionary<string, RawFragment>(StringComparer.OrdinalIgnoreCase);
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var text = reader.ReadToEnd();
            if (text.Contains("\"resourceSpans\"", StringComparison.Ordinal) || text.Contains("\"gen_ai.", StringComparison.Ordinal))
            {
                return ParseOtelFile(path, CopilotEnvironment.VisualStudio, fileWriteUtc);
            }
            TryParseVisualStudioRecord(text, Path.GetFileNameWithoutExtension(path), fileWriteUtc, fragments);
        }
        else
        {
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (line.Contains("\"resourceSpans\"", StringComparison.Ordinal) || line.Contains("\"gen_ai.", StringComparison.Ordinal))
                {
                    ParseOtelLine(line, CopilotEnvironment.VisualStudio, fileWriteUtc, fragments);
                    continue;
                }
                TryParseVisualStudioRecord(line, Path.GetFileNameWithoutExtension(path), fileWriteUtc, fragments);
            }
        }

        return fragments.Values.ToArray();
    }

    private static void TryParseVisualStudioRecord(
        string json,
        string fallbackId,
        DateTimeOffset fileWriteUtc,
        IDictionary<string, RawFragment> fragments)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var record in root.EnumerateArray())
                    TryParseVisualStudioRecord(record.GetRawText(), fallbackId, fileWriteUtc, fragments);
                return;
            }
            if (root.ValueKind != JsonValueKind.Object) return;

            var sid = NormalizeSessionId(root.Text("sessionId") ?? root.Text("conversationId") ?? root.Text("id")) ?? fallbackId;
            if (!fragments.TryGetValue(sid, out var fragment))
            {
                fragment = fragments[sid] = new RawFragment(sid, CopilotEnvironment.VisualStudio);
            }

            fragment.Title ??= root.Text("title") ?? root.Text("summary");
            var time = ParseTimestamp(root.Property("timestamp")) ?? root.Timestamp("createdAt") ?? fileWriteUtc;
            if (time > fragment.LastActivityUtc) fragment.LastActivityUtc = time;

            var model = CopilotModelPricing.NormalizeModelId(root.Text("model") ?? root.Text("modelName") ?? root.Text("resolvedModel"));
            if (!string.IsNullOrWhiteSpace(model)) fragment.CurrentModel = model;

            var promptText = root.Text("prompt") ?? root.Text("userMessage");
            int? promptIdx = null;
            if (!string.IsNullOrWhiteSpace(promptText))
            {
                promptIdx = fragment.Prompts.Count;
                fragment.Prompts.Add(new RawPrompt(promptIdx.Value, promptText, time, time));
                fragment.Activity.Add(new SessionActivity(time, ActivityKind.Prompt, promptText.Trim()));
            }

            var inTok = root.Count("inputTokens") ?? root.Count("promptTokens");
            var outTok = root.Count("outputTokens") ?? root.Count("completionTokens");
            var cacheRead = root.Count("cacheReadInputTokens") ?? root.Count("cacheReadTokens") ?? root.Count("cachedTokens");
            var cacheWrite = root.Count("cacheCreationInputTokens") ?? root.Count("cacheWriteTokens");
            var credits = DoubleProp(root, "copilotCredits") ?? DoubleProp(root, "aiCredits");
            var premReq = DoubleProp(root, "premiumRequests");

            if (inTok.HasValue || outTok.HasValue || cacheRead.HasValue || cacheWrite.HasValue || credits.HasValue || premReq.HasValue)
            {
                var turnKey = root.Text("requestId") ?? root.Text("responseId") ?? root.Text("turnId");
                fragment.Turns.Add(new RawTurn(
                    time,
                    model,
                    promptIdx,
                    [],
                    new CopilotUsageMetrics(inTok, outTok, cacheRead, cacheWrite, false, credits, credits.HasValue, premReq, premReq.HasValue),
                    turnKey));
            }
        }
        catch (JsonException) { }
    }

    // 4. OpenTelemetry (OTLP JSON resourceSpans + flat JSONL spans)
    private static IReadOnlyList<RawFragment> ParseOtelFile(string path, CopilotEnvironment defaultEnv, DateTimeOffset fileWriteUtc)
    {
        var fragments = new Dictionary<string, RawFragment>(StringComparer.OrdinalIgnoreCase);
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            ParseOtelLine(reader.ReadToEnd(), defaultEnv, fileWriteUtc, fragments);
        }
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            ParseOtelLine(line, defaultEnv, fileWriteUtc, fragments);
        }

        return fragments.Values.Where(f => f.Turns.Count > 0 || f.Prompts.Count > 0).ToArray();
    }

    private static void ParseOtelLine(
        string line,
        CopilotEnvironment defaultEnv,
        DateTimeOffset fileWriteUtc,
        IDictionary<string, RawFragment> fragments)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            // Case A: OTLP ExportTraceServiceRequest (resourceSpans)
            if (root.Property("resourceSpans") is { ValueKind: JsonValueKind.Array } resourceSpans)
            {
                foreach (var rs in resourceSpans.EnumerateArray())
                {
                    var resAttrs = ReadOtelAttributes(rs.Property("resource").Property("attributes"));
                    var env = ClassifyEnvironment(
                        GetAttr(resAttrs, "service.name") ?? GetAttr(resAttrs, "client.name") ?? GetAttr(resAttrs, "ide.name"),
                        defaultEnv);
                    if (rs.Property("scopeSpans") is not { ValueKind: JsonValueKind.Array } scopeSpans) continue;
                    foreach (var ss in scopeSpans.EnumerateArray())
                    {
                        if (ss.Property("spans") is not { ValueKind: JsonValueKind.Array } spans) continue;
                        foreach (var span in spans.EnumerateArray())
                        {
                            var attrs = ReadOtelAttributes(span.Property("attributes"));
                            foreach (var pair in resAttrs) attrs.TryAdd(pair.Key, pair.Value);
                            var time = ParseUnixNano(span.Property("endTimeUnixNano")) ??
                                       ParseUnixNano(span.Property("startTimeUnixNano")) ?? fileWriteUtc;
                            IngestOtelSpan(span.Text("name"), span.Text("spanId"), time, env, attrs, fragments);
                        }
                    }
                }
                return;
            }

            // Case B: Flat JSONL span (e.g. VS Code debug-logs/main.jsonl or Copilot CLI JSONL exporter)
            var flatAttrs = ReadOtelAttributes(root.Property("attrs"));
            if (flatAttrs.Count == 0)
            {
                flatAttrs = ReadOtelAttributes(root.Property("attributes"));
            }

            if (flatAttrs.Count == 0) flatAttrs = ReadOtelAttributes(root);
            foreach (var pair in ReadOtelAttributes(root.Property("resource").Property("attributes")))
                flatAttrs.TryAdd(pair.Key, pair.Value);
            var flatSid = NormalizeSessionId(root.Text("sid") ?? root.Text("sessionId") ?? GetAttr(flatAttrs, "gen_ai.conversation.id") ??
                                             GetAttr(flatAttrs, "github.copilot.session_id") ?? GetAttr(flatAttrs, "session.id"));
            if (string.IsNullOrWhiteSpace(flatSid)) return;

            flatAttrs["gen_ai.conversation.id"] = flatSid;
            var flatEnv = ClassifyEnvironment(
                GetAttr(flatAttrs, "service.name") ?? GetAttr(flatAttrs, "client.name") ?? GetAttr(flatAttrs, "ide.name") ??
                (flatAttrs.ContainsKey("vsVersion") ? "visualstudio" : flatAttrs.ContainsKey("vscodeVersion") ? "vscode" : null),
                defaultEnv);
            var flatTime = ParseUnixNano(root.Property("endTimeUnixNano")) ?? ParseUnixNano(root.Property("startTimeUnixNano")) ?? ParseTimestamp(root.Property("ts")) ?? ParseTimestamp(root.Property("timestamp")) ?? fileWriteUtc;
            IngestOtelSpan(root.Text("name") ?? root.Text("type"), root.Text("spanId"), flatTime, flatEnv, flatAttrs, fragments);
        }
        catch (JsonException) { }
    }

    private static void IngestOtelSpan(
        string? spanName,
        string? spanId,
        DateTimeOffset time,
        CopilotEnvironment env,
        Dictionary<string, string> attrs,
        IDictionary<string, RawFragment> fragments)
    {
        var sid = NormalizeSessionId(
            GetAttr(attrs, "gen_ai.conversation.id") ??
            GetAttr(attrs, "github.copilot.session_id") ??
            GetAttr(attrs, "session.id"));
        if (string.IsNullOrWhiteSpace(sid))
        {
            return;
        }

        if (!fragments.TryGetValue(sid, out var fragment))
        {
            fragment = fragments[sid] = new RawFragment(sid, env);
        }
        else if (fragment.Environment == CopilotEnvironment.Unknown && env != CopilotEnvironment.Unknown)
        {
            fragment.Environment = env;
        }

        if (time > fragment.LastActivityUtc)
        {
            fragment.LastActivityUtc = time;
        }

        var toolName = GetAttr(attrs, "gen_ai.tool.name");
        if (!string.IsNullOrWhiteSpace(toolName))
        {
            fragment.Activity.Add(SessionToolPreview.Create(time, toolName, GetAttr(attrs, "gen_ai.tool.call.arguments")));
        }

        var inTok = LongAttr(attrs, "gen_ai.usage.input_tokens");
        var outTok = LongAttr(attrs, "gen_ai.usage.output_tokens");
        var cacheRead = LongAttr(attrs, "gen_ai.usage.cache_read.input_tokens") ?? LongAttr(attrs, "gen_ai.usage.cached_tokens");
        var cacheWrite = LongAttr(attrs, "gen_ai.usage.cache_creation.input_tokens") ?? LongAttr(attrs, "gen_ai.usage.cache_write.input_tokens");
        var credits = DoubleAttr(attrs, "github.copilot.ai_credits") ?? DoubleAttr(attrs, "github.copilot.cost");
        var premReq = DoubleAttr(attrs, "github.copilot.premium_requests");
        var model = CopilotModelPricing.NormalizeModelId(GetAttr(attrs, "gen_ai.response.model") ?? GetAttr(attrs, "gen_ai.request.model"));

        if (!string.IsNullOrWhiteSpace(model))
        {
            fragment.CurrentModel = model;
        }

        if (inTok.HasValue || outTok.HasValue || cacheRead.HasValue || cacheWrite.HasValue || credits.HasValue || premReq.HasValue)
        {
            var turnKey = GetAttr(attrs, "gen_ai.response.id") ?? GetAttr(attrs, "github.copilot.turn_id") ?? spanId;
            var tools = string.IsNullOrWhiteSpace(toolName) ? Array.Empty<string>() : [toolName];
            fragment.Turns.Add(new RawTurn(
                time,
                string.IsNullOrWhiteSpace(model) ? null : model,
                null,
                tools,
                new CopilotUsageMetrics(inTok, outTok, cacheRead, cacheWrite, false, credits, credits.HasValue, premReq, premReq.HasValue),
                turnKey));
        }
    }

    // 5. Cross-source deduplication & merge
    internal static IReadOnlyList<SessionTelemetryLog> MergeFragments(IReadOnlyList<RawFragment> fragments)
    {
        var results = new List<SessionTelemetryLog>();
        foreach (var group in fragments.GroupBy(f => f.SessionId, StringComparer.OrdinalIgnoreCase))
        {
            var orderedFragments = group.OrderBy(f => f.Environment == CopilotEnvironment.Unknown ? 1 : 0)
                .ThenByDescending(f => f.LastActivityUtc)
                .ToArray();

            var envs = orderedFragments.Select(f => f.Environment)
                .Where(e => e != CopilotEnvironment.Unknown)
                .Distinct()
                .ToArray();
            var primaryEnv = envs.FirstOrDefault();

            var title = orderedFragments.Select(f => f.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            var lastActivity = orderedFragments.Max(f => f.LastActivityUtc);
            var contextWindow = orderedFragments.Select(f => f.ContextWindow).FirstOrDefault(w => w is > 0);
            var runState = orderedFragments.Any(f => f.RunState == SessionRunState.RunningTools)
                ? SessionRunState.RunningTools
                : orderedFragments.Any(f => f.RunState == SessionRunState.Thinking)
                    ? SessionRunState.Thinking
                    : SessionRunState.Idle;

            var mergedPrompts = new List<SessionPrompt>();
            var mergedRawTurns = new List<RawTurn>();
            var keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var fragment in orderedFragments)
            {
                var promptMap = new Dictionary<int, int>();
                var used = new HashSet<int>();
                foreach (var p in fragment.Prompts)
                {
                    var index = mergedPrompts.FindIndex(existing => !used.Contains(existing.Index) &&
                        (existing.StartedUtc - p.StartedUtc).Duration() <= TimeSpan.FromSeconds(3) &&
                        string.Equals(existing.Text.Trim(), p.Text.Trim(), StringComparison.Ordinal));
                    if (index < 0)
                    {
                        index = mergedPrompts.Count;
                        mergedPrompts.Add(new SessionPrompt(index, p.Text, p.StartedUtc, p.CompletedUtc));
                    }
                    else if (mergedPrompts[index].CompletedUtc is null && p.CompletedUtc.HasValue)
                        mergedPrompts[index] = mergedPrompts[index] with { CompletedUtc = p.CompletedUtc };
                    used.Add(index);
                    promptMap[p.Index] = index;
                }

                // Time proximity is only a fallback across sources. Two rapid calls in one log are distinct.
                var previousCount = mergedRawTurns.Count;
                used.Clear();
                foreach (var raw in fragment.Turns)
                {
                    var turn = raw.PromptIndex is int id && promptMap.TryGetValue(id, out var mapped)
                        ? raw with { PromptIndex = mapped } : raw;
                    if (string.IsNullOrWhiteSpace(turn.TurnKey) || !keys.TryGetValue(turn.TurnKey, out var index))
                        index = FindMatchingTurn(mergedRawTurns, previousCount, used, turn);
                    if (index < 0)
                    {
                        index = mergedRawTurns.Count;
                        mergedRawTurns.Add(turn);
                    }
                    else mergedRawTurns[index] = MergeTurn(mergedRawTurns[index], turn);
                    used.Add(index);
                    if (!string.IsNullOrWhiteSpace(turn.TurnKey)) keys[turn.TurnKey] = index;
                }
            }

            var prompts = mergedPrompts.OrderBy(p => p.StartedUtc).ToArray();
            var indices = prompts.Select((p, i) => (p.Index, i)).ToDictionary(x => x.Index, x => x.i);
            mergedPrompts = prompts.Select((p, i) => p with { Index = i }).ToList();
            var totalPremium = orderedFragments.Select(f => f.TotalPremiumRequests).FirstOrDefault(t => t.HasValue);
            // A shutdown total cannot be attributed to individual turns in a multi-turn session.
            if (totalPremium.HasValue && mergedRawTurns.Count == 1 && !mergedRawTurns[0].Metrics.PremiumRequestsObserved)
            {
                var turn = mergedRawTurns[0];
                mergedRawTurns[0] = turn with { Metrics = turn.Metrics with
                    { PremiumRequests = totalPremium, PremiumRequestsObserved = true } };
            }

            var sessionTurns = new List<SessionTurn>(mergedRawTurns.Count);
            string? previousModel = null;
            DateTimeOffset? previousTurnTime = null;
            long latestContextTokens = 0;
            DateTimeOffset? lastCacheActivity = null;
            var cacheInvalidated = false;

            foreach (var raw in mergedRawTurns.OrderBy(t => t.TimestampUtc))
            {
                var model = string.IsNullOrWhiteSpace(raw.Model) ? null : raw.Model;
                var modelChanged = previousModel is not null && model is not null &&
                    !string.Equals(previousModel, model, StringComparison.OrdinalIgnoreCase);

                var m = raw.Metrics;
                var input = m.InputTokens ?? 0;
                var cacheRead = m.CacheReadTokens ?? 0;
                var fresh = m.InputTokens.HasValue ? Math.Max(0, input - cacheRead) : 0;
                var output = m.OutputTokens ?? 0;

                var aiCredits = m.AiCredits;
                var aiCreditsObserved = m.AiCreditsObserved;
                if (!aiCredits.HasValue)
                {
                    aiCredits = CopilotModelPricing.EstimateAiCredits(
                        model, m.InputTokens, m.OutputTokens, m.CacheReadTokens, m.CacheWriteTokens);
                    aiCreditsObserved = false;
                }

                var enrichedMetrics = m with { AiCredits = aiCredits, AiCreditsObserved = aiCreditsObserved };
                var usage = new SessionTokenUsage(fresh, cacheRead, output);
                var gap = previousTurnTime is { } prev && raw.TimestampUtc >= prev ? raw.TimestampUtc - prev : (TimeSpan?)null;
                var promptIdx = raw.PromptIndex is int index ? indices[index] : FindPromptIndex(mergedPrompts, raw.TimestampUtc);

                sessionTurns.Add(new SessionTurn(
                    raw.TimestampUtc,
                    model,
                    usage,
                    promptIdx,
                    raw.Tools,
                    gap,
                    modelChanged)
                {
                    CopilotMetrics = enrichedMetrics
                });

                if (usage.Context > 0)
                {
                    latestContextTokens = usage.Context;
                    lastCacheActivity = m.CacheReadTokens.HasValue ? raw.TimestampUtc : null;
                }

                if (modelChanged)
                {
                    cacheInvalidated = enrichedMetrics.CacheReadTokens == 0;
                }
                else if (enrichedMetrics.CacheReadTokens is > 0)
                {
                    cacheInvalidated = false;
                }

                if (!string.IsNullOrWhiteSpace(model))
                {
                    previousModel = model;
                }

                previousTurnTime = raw.TimestampUtc;
            }

            var currentModel = sessionTurns.Count > 0 ? sessionTurns[^1].Model :
                orderedFragments.Select(f => f.CurrentModel).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));
            var estimatedWindow = contextWindow is null ? CopilotModelPricing.GetContextWindow(currentModel) : null;
            var cleanTitle = SessionLogBuilder.CleanTitle(title)
                             ?? SessionLogBuilder.CleanTitle(mergedPrompts.FirstOrDefault()?.Text)
                             ?? group.Key;
            var activity = orderedFragments.SelectMany(f => f.Activity)
                .DistinctBy(a => (a.Time, a.Kind, a.Detail))
                .OrderByDescending(a => a.Time)
                .ToArray();

            results.Add(new SessionTelemetryLog(
                AiProvider.GitHubCopilot,
                group.Key,
                cleanTitle,
                currentModel,
                lastActivity,
                runState,
                Array.AsReadOnly(sessionTurns.ToArray()),
                Array.AsReadOnly(mergedPrompts.ToArray()),
                [])
            {
                ContextTokens = latestContextTokens,
                ContextWindow = contextWindow,
                EstimatedContextWindow = estimatedWindow,
                LastCacheActivityUtc = lastCacheActivity,
                CacheInvalidated = cacheInvalidated,
                Activity = Array.AsReadOnly(activity),
                CopilotTotalPremiumRequests = totalPremium,
                CopilotEnvironment = primaryEnv,
                CopilotEnvironments = Array.AsReadOnly(envs)
            });
        }

        return results.OrderByDescending(l => l.LastActivityUtc).ToArray();
    }

    private static int FindMatchingTurn(List<RawTurn> existing, int count, HashSet<int> used, RawTurn candidate)
    {
        var match = -1;
        var best = TimeSpan.MaxValue;
        for (var i = 0; i < count; i++)
        {
            if (used.Contains(i)) continue;
            var e = existing[i];
            if (e.PromptIndex.HasValue && candidate.PromptIndex.HasValue && e.PromptIndex != candidate.PromptIndex) continue;
            if (!string.IsNullOrWhiteSpace(e.Model) && !string.IsNullOrWhiteSpace(candidate.Model) &&
                !string.Equals(e.Model, candidate.Model, StringComparison.OrdinalIgnoreCase)) continue;
            var delta = (e.TimestampUtc - candidate.TimestampUtc).Duration();
            if (delta <= TimeSpan.FromSeconds(3) && delta < best)
            {
                match = i;
                best = delta;
            }
        }
        return match;
    }

    private static RawTurn MergeTurn(RawTurn a, RawTurn b)
    {
        var ma = a.Metrics;
        var mb = b.Metrics;

        var credits = ma.AiCreditsObserved ? ma.AiCredits :
                      mb.AiCreditsObserved ? mb.AiCredits :
                      ma.AiCredits ?? mb.AiCredits;
        var creditsObserved = ma.AiCreditsObserved || mb.AiCreditsObserved;

        var prem = ma.PremiumRequestsObserved ? ma.PremiumRequests :
                   mb.PremiumRequestsObserved ? mb.PremiumRequests :
                   ma.PremiumRequests ?? mb.PremiumRequests;
        var premObserved = ma.PremiumRequestsObserved || mb.PremiumRequestsObserved;

        var mergedMetrics = new CopilotUsageMetrics(
            ma.InputTokens ?? mb.InputTokens,
            ma.OutputTokens ?? mb.OutputTokens,
            ma.CacheReadTokens ?? mb.CacheReadTokens,
            ma.CacheWriteTokens ?? mb.CacheWriteTokens,
            ma.TokensEstimated && mb.TokensEstimated,
            credits,
            creditsObserved,
            prem,
            premObserved);

        var tools = a.Tools.Concat(b.Tools).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new RawTurn(
            a.TimestampUtc >= b.TimestampUtc ? a.TimestampUtc : b.TimestampUtc,
            string.IsNullOrWhiteSpace(a.Model) ? b.Model : a.Model,
            a.PromptIndex ?? b.PromptIndex,
            tools,
            mergedMetrics,
            a.TurnKey ?? b.TurnKey);
    }

    private static int? FindPromptIndex(IReadOnlyList<SessionPrompt> prompts, DateTimeOffset turnTime)
    {
        for (var i = prompts.Count - 1; i >= 0; i--)
        {
            if (prompts[i].StartedUtc <= turnTime.AddSeconds(1))
            {
                return prompts[i].Index;
            }
        }

        return prompts.Count > 0 ? prompts[0].Index : null;
    }

    private static CopilotEnvironment ClassifyEnvironment(string? hint, CopilotEnvironment fallback)
    {
        if (string.IsNullOrWhiteSpace(hint)) return fallback;
        var h = hint.ToLowerInvariant();
        if (h.Contains("visual studio code", StringComparison.Ordinal)) return CopilotEnvironment.VsCode;
        if (h.Contains("visualstudio", StringComparison.Ordinal) || h.Contains("visual studio", StringComparison.Ordinal) || h.Contains("devenv", StringComparison.Ordinal))
            return CopilotEnvironment.VisualStudio;
        if (h.Contains("vscode", StringComparison.Ordinal) || h.Contains("vs code", StringComparison.Ordinal))
            return CopilotEnvironment.VsCode;
        if (h.Contains("cli", StringComparison.Ordinal) || h.Contains("terminal", StringComparison.Ordinal))
            return CopilotEnvironment.CopilotCli;
        return fallback;
    }

    private static string? NormalizeSessionId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var trimmed = id.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["sha256:".Length..];
        }
        return Guid.TryParse(trimmed, out var guid) ? guid.ToString("D") : trimmed.Length == 0 ? null : trimmed;
    }

    private static string? GetString(JsonObject? obj, string name) =>
        obj is not null && obj.TryGetPropertyValue(name, out var node) && node?.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : null;

    private static long? GetLong(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node) || node is null) return null;
        return node.GetValueKind() == JsonValueKind.Number && node.AsValue().TryGetValue<long>(out var val) && val >= 0 ? val : null;
    }

    private static double? GetDouble(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node) || node is null) return null;
        return node.GetValueKind() == JsonValueKind.Number && node.AsValue().TryGetValue<double>(out var val) && double.IsFinite(val) ? val : null;
    }

    private static DateTimeOffset? ParseTimestamp(JsonNode? node)
    {
        if (node is null) return null;
        if (node.GetValueKind() == JsonValueKind.Number && node.AsValue().TryGetValue<long>(out var ms) && ms > 0)
        {
            return ms > 10_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : DateTimeOffset.FromUnixTimeSeconds(ms);
        }
        if (node.GetValueKind() == JsonValueKind.String &&
            DateTimeOffset.TryParse(node.GetValue<string>(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            return dt;
        }
        return null;
    }

    private static DateTimeOffset? ParseTimestamp(JsonElement prop)
    {
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var ms) && ms > 0)
        {
            return ms > 10_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : DateTimeOffset.FromUnixTimeSeconds(ms);
        }
        if (prop.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            return dt;
        }
        return null;
    }

    private static DateTimeOffset? ParseUnixNano(JsonElement prop)
    {
        long nanos = 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out nanos) && nanos > 0)
            return DateTimeOffset.FromUnixTimeMilliseconds(nanos / 1_000_000);
        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out nanos) && nanos > 0)
            return DateTimeOffset.FromUnixTimeMilliseconds(nanos / 1_000_000);
        return null;
    }

    private static double? DoubleProp(JsonElement element, string name)
    {
        var prop = element.Property(name);
        return prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var v) && double.IsFinite(v) ? v : null;
    }

    private static Dictionary<string, string> ReadOtelAttributes(JsonElement attrs)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (attrs.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in attrs.EnumerateObject())
            {
                map[p.Name] = p.Value.ValueKind == JsonValueKind.String ? (p.Value.GetString() ?? "") : p.Value.ToString();
            }
        }
        else if (attrs.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in attrs.EnumerateArray())
            {
                var key = item.Text("key");
                if (string.IsNullOrWhiteSpace(key)) continue;
                var val = item.Property("value");
                if (val.ValueKind == JsonValueKind.Object)
                {
                    var str = val.Text("stringValue")
                              ?? (val.Property("intValue") is { ValueKind: JsonValueKind.Number or JsonValueKind.String } iv ? iv.ToString() : null)
                              ?? (val.Property("doubleValue") is { ValueKind: JsonValueKind.Number or JsonValueKind.String } dv ? dv.ToString() : null);
                    if (str is not null) map[key] = str;
                }
            }
        }
        return map;
    }

    private static string? GetAttr(Dictionary<string, string> attrs, string key) =>
        attrs.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;

    private static long? LongAttr(Dictionary<string, string> attrs, string key) =>
        attrs.TryGetValue(key, out var val) && long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : null;

    private static double? DoubleAttr(Dictionary<string, string> attrs, string key) =>
        attrs.TryGetValue(key, out var val) && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try { return Directory.GetDirectories(path); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string path, string pattern, SearchOption option)
    {
        try { return option == SearchOption.AllDirectories ? Directory.GetFiles(path, pattern, SessionLogReader.Recursive) : Directory.GetFiles(path, pattern, option); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    [GeneratedRegex(@"(?<val>\d+(?:\.\d+)?)\s*credits?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreditsRegex();

    [GeneratedRegex(@"(?<val>\d+(?:\.\d+)?)x\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PremiumMultiplierRegex();

    private enum SourceKind { VsCodeChatSessionJsonl, VsCodeChatSessionJson, UnifiedEventsJsonl, VisualStudioJsonl, OtelJsonl }
    private sealed record DiscoveredFile(string Path, SourceKind Kind, CopilotEnvironment DefaultEnvironment);
    private sealed record CachedFile(long Length, DateTime LastWriteUtc, DateTime WorkspaceWriteUtc, IReadOnlyList<RawFragment> Fragments);
    internal sealed record RawPrompt(int Index, string Text, DateTimeOffset StartedUtc, DateTimeOffset? CompletedUtc);
    internal sealed record RawTurn(DateTimeOffset TimestampUtc, string? Model, int? PromptIndex, IReadOnlyList<string> Tools, CopilotUsageMetrics Metrics, string? TurnKey);

    internal sealed class RawFragment(string sessionId, CopilotEnvironment environment)
    {
        public string SessionId { get; set; } = sessionId;
        public CopilotEnvironment Environment { get; set; } = environment;
        public string? Title { get; set; }
        public string? CurrentModel { get; set; }
        public DateTimeOffset LastActivityUtc { get; set; }
        public SessionRunState RunState { get; set; }
        public long? ContextWindow { get; set; }
        public double? TotalPremiumRequests { get; set; }
        public List<RawPrompt> Prompts { get; } = [];
        public List<RawTurn> Turns { get; } = [];
        public List<SessionActivity> Activity { get; } = [];
    }
}
