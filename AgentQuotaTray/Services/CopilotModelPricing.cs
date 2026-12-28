using System.IO;
using System.Text.Json;

namespace AgentQuotaTray.Services;

public readonly record struct CopilotTokenPrice(
    double BatchSize,
    double InputPrice,
    double OutputPrice,
    double CacheReadPrice,
    double CacheWritePrice,
    long? ContextMax)
{
    public bool IsZeroPriced => BatchSize <= 0 ||
        (InputPrice == 0 && OutputPrice == 0 && CacheReadPrice == 0 && CacheWritePrice == 0);
}

public static class CopilotModelPricing
{
    private static readonly object Gate = new();
    private static DateTimeOffset _lastScanUtc = DateTimeOffset.MinValue;
    private static Dictionary<string, CopilotTokenPrice> _catalog = new(StringComparer.OrdinalIgnoreCase);

    private static readonly (string Pattern, CopilotTokenPrice Price)[] FallbackRules =
    [
        ("claude-opus-4.8-fast", new(1_000_000, 1000, 5000, 100, 1250, 200_000)),
        ("claude-opus", new(1_000_000, 500, 2500, 50, 625, 200_000)),
        ("claude-fable", new(1_000_000, 1000, 5000, 100, 1250, 200_000)),
        ("claude-sonnet", new(1_000_000, 300, 1500, 30, 375, 200_000)),
        ("claude-haiku", new(1_000_000, 100, 500, 10, 125, 200_000)),
        ("mai-code", new(1_000_000, 20, 120, 2, 25, 128_000)),
        ("gpt-5-mini", new(1_000_000, 25, 200, 2, 0, 128_000)),
        ("gpt-5.6-luna", new(1_000_000, 20, 120, 2, 25, 200_000)),
        ("gpt-5", new(1_000_000, 200, 800, 20, 0, 200_000)),
        ("gpt-41-copilot", new(1_000_000, 200, 800, 50, 0, 128_000)),
        ("gpt-4.1", new(0, 0, 0, 0, 0, 128_000)),
        ("gpt-4o", new(0, 0, 0, 0, 0, 128_000)),
        ("gpt-4-turbo", new(1_000_000, 1000, 3000, 0, 0, 128_000)),
        ("gpt-4", new(1_000_000, 250, 1000, 125, 0, 128_000)),
        ("gpt-3.5", new(0, 0, 0, 0, 0, 16_384)),
        ("gemini-2.5-pro", new(1_000_000, 125, 500, 12.5, 0, 1_000_000)),
        ("gemini-2.0-flash", new(1_000_000, 10, 40, 1, 0, 1_000_000)),
        ("gemini-3", new(1_000_000, 125, 500, 12.5, 0, 1_000_000)),
        ("o3-mini", new(1_000_000, 110, 440, 55, 0, 200_000)),
        ("o3", new(1_000_000, 200, 800, 50, 0, 200_000)),
        ("o4-mini", new(1_000_000, 110, 440, 27.5, 0, 200_000))
    ];

    public static string NormalizeModelId(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return string.Empty;
        }

        var trimmed = model.Trim();
        if (trimmed.StartsWith("copilot/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["copilot/".Length..];
        }

        return trimmed.Trim();
    }

    public static double WeightMultiplier(string? model)
    {
        var normalized = NormalizeModelId(model).ToLowerInvariant();
        if (normalized.Length == 0 || normalized is "unknown" or "auto")
        {
            return 1.0;
        }

        if (normalized.Contains("opus", StringComparison.Ordinal) || normalized.Contains("fable", StringComparison.Ordinal))
        {
            return 2.5;
        }

        if (normalized.Contains("sonnet", StringComparison.Ordinal))
        {
            return 1.5;
        }

        if (normalized.Contains("haiku", StringComparison.Ordinal))
        {
            return 0.5;
        }

        if (normalized.Contains("mini", StringComparison.Ordinal) || normalized.Contains("flash", StringComparison.Ordinal) ||
            normalized.Contains("gpt-4o", StringComparison.Ordinal) || normalized.Contains("gpt-4.1", StringComparison.Ordinal))
        {
            return 0.25;
        }

        return 1.0;
    }

    public static long? GetContextWindow(string? model)
    {
        return TryGetPricing(model, out var price) ? price.ContextMax : null;
    }

    public static double? EstimateAiCredits(
        string? model,
        long? inputTokens,
        long? outputTokens,
        long? cacheReadTokens,
        long? cacheWriteTokens,
        bool inputIncludesCache = true)
    {
        var normalized = NormalizeModelId(model);
        if (normalized.Length == 0 ||
            normalized.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!inputTokens.HasValue && !outputTokens.HasValue && !cacheReadTokens.HasValue && !cacheWriteTokens.HasValue)
        {
            return null;
        }

        if (!TryGetPricing(normalized, out var price))
        {
            return null;
        }

        if (price.IsZeroPriced)
        {
            return 0.0;
        }

        var rawInput = Math.Max(0, inputTokens ?? 0);
        var cacheRead = Math.Max(0, cacheReadTokens ?? 0);
        var cacheWrite = Math.Max(0, cacheWriteTokens ?? 0);
        var freshInput = inputIncludesCache
            ? Math.Max(0, rawInput - cacheRead)
            : rawInput;
        var output = Math.Max(0, outputTokens ?? 0);

        var credits = (freshInput * price.InputPrice +
                       cacheRead * price.CacheReadPrice +
                       cacheWrite * price.CacheWritePrice +
                       output * price.OutputPrice) / price.BatchSize;
        return double.IsFinite(credits) ? credits : null;
    }

    public static bool TryGetPricing(string? model, out CopilotTokenPrice price)
    {
        var normalized = NormalizeModelId(model);
        if (normalized.Length == 0)
        {
            price = default;
            return false;
        }

        EnsureCatalogLoaded();
        lock (Gate)
        {
            if (_catalog.TryGetValue(normalized, out price))
            {
                return true;
            }
        }

        var lower = normalized.ToLowerInvariant();
        foreach (var (pattern, fallback) in FallbackRules)
        {
            if (lower.Contains(pattern, StringComparison.Ordinal))
            {
                price = fallback;
                return true;
            }
        }

        price = default;
        return false;
    }

    internal static void LoadModelsJsonInto(string path, IDictionary<string, CopilotTokenPrice> target)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, SessionLogReader.Sharing);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var id = item.Text("id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var billing = item.Property("billing");
                var tokenPrices = billing.Property("token_prices");
                if (tokenPrices.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (DoubleValue(tokenPrices, "batch_size") is not double batch || batch <= 0) continue;
                var def = tokenPrices.Property("default");
                if (def.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (DoubleValue(def, "input_price") is not double input ||
                    DoubleValue(def, "output_price") is not double output) continue;
                var cacheRead = DoubleValue(def, "cache_price") ?? 0;
                var cacheWrite = DoubleValue(def, "cache_write_price") ?? 0;
                var contextMax = def.Count("context_max") ?? item.Property("capabilities").Property("limits").Count("max_context_window_tokens");

                target[NormalizeModelId(id)] = new CopilotTokenPrice(batch, input, output, cacheRead, cacheWrite, contextMax);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
    }

    private static void EnsureCatalogLoaded()
    {
        var now = DateTimeOffset.UtcNow;
        lock (Gate)
        {
            if (now - _lastScanUtc < TimeSpan.FromMinutes(5))
            {
                return;
            }

            _lastScanUtc = now;
            var updated = new Dictionary<string, CopilotTokenPrice>(StringComparer.OrdinalIgnoreCase);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                var candidates = new List<FileInfo>();
                foreach (var root in new[]
                         {
                             Path.Combine(appData, "Code", "User", "globalStorage", "github.copilot-chat", "debug-logs"),
                             Path.Combine(appData, "Code - Insiders", "User", "globalStorage", "github.copilot-chat", "debug-logs"),
                             Path.Combine(appData, "Code", "User", "workspaceStorage")
                         })
                {
                    try
                    {
                        if (!Directory.Exists(root))
                        {
                            continue;
                        }

                        candidates.AddRange(new DirectoryInfo(root).EnumerateFiles("models.json", SessionLogReader.Recursive));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                foreach (var file in candidates.OrderBy(f => f.LastWriteTimeUtc))
                {
                    LoadModelsJsonInto(file.FullName, updated);
                }
            }

            if (updated.Count > 0)
            {
                _catalog = updated;
            }
        }
    }

    private static double? DoubleValue(JsonElement element, string name)
    {
        var prop = element.Property(name);
        return prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var value) && double.IsFinite(value)
            ? value
            : null;
    }
}
