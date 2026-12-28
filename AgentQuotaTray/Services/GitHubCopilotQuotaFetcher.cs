using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using AgentQuotaTray.Models;

namespace AgentQuotaTray.Services;

public sealed class GitHubCopilotQuotaFetcher : IDisposable
{
    private static readonly Uri CopilotUserEndpoint = new("https://api.github.com/copilot_internal/user");
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(8);
    private readonly AppLogger? _logger;
    private readonly HttpClient _http;
    private readonly string? _copilotHomeOverride;
    private readonly string? _localAppDataOverride;

    public GitHubCopilotQuotaFetcher(
        AppLogger? logger = null,
        HttpClient? httpClient = null,
        string? copilotHomeOverride = null,
        string? localAppDataOverride = null)
    {
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = CliTimeout };
        _copilotHomeOverride = copilotHomeOverride;
        _localAppDataOverride = localAppDataOverride;
    }

    public static bool IsInstalled()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var copilotHome = Environment.GetEnvironmentVariable("COPILOT_HOME");

        if (!string.IsNullOrWhiteSpace(copilotHome) && Directory.Exists(copilotHome))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(userProfile) &&
            Directory.Exists(Path.Combine(userProfile, ".copilot")))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(localAppData) &&
            (Directory.Exists(Path.Combine(localAppData, "github-copilot")) ||
             Directory.Exists(Path.Combine(Path.GetTempPath(), "VSGitHubCopilotLogs"))))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(appData) &&
            (Directory.Exists(Path.Combine(appData, "Code", "User", "globalStorage", "github.copilot-chat")) ||
             Directory.Exists(Path.Combine(appData, "Code - Insiders", "User", "globalStorage", "github.copilot-chat"))))
        {
            return true;
        }

        try
        {
            var vsRoot = Path.Combine(localAppData, "Microsoft", "VisualStudio");
            if (Directory.Exists(vsRoot) &&
                Directory.EnumerateDirectories(vsRoot).Any(dir => Directory.Exists(Path.Combine(dir, "copilot"))))
            {
                return true;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return false;
    }

    public async Task<CopilotQuotaStatus> FetchAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;

        // 1. Try local GitHub CLI (`gh api /copilot_internal/user`)
        var cliResult = await TryFetchViaGhCliAsync(now, ct).ConfigureAwait(false);
        if (cliResult is not null && cliResult.AuthState is CopilotQuotaAuthState.Authorized or CopilotQuotaAuthState.PolicyRestricted)
        {
            return cliResult;
        }

        // 2. Fallback: local Copilot OAuth token (hosts.json / apps.json)
        var token = FindLocalOAuthToken();
        if (!string.IsNullOrWhiteSpace(token))
        {
            var httpResult = await TryFetchViaHttpAsync(token, now, ct).ConfigureAwait(false);
            if (httpResult is not null)
            {
                return httpResult;
            }
        }

        return cliResult ?? new CopilotQuotaStatus(
            now,
            CopilotQuotaAuthState.Unauthorized,
            CopilotPlanTier.Unknown,
            null,
            null,
            false,
            DateTimeOffset.UnixEpoch,
            null,
            null,
            null,
            "GitHub authentication unavailable");
    }

    private async Task<CopilotQuotaStatus?> TryFetchViaGhCliAsync(DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "gh",
                    Arguments = "api /copilot_internal/user",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            if (!process.Start())
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(CliTimeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                throw;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                return ParseUserJson(stdout, now);
            }

            return ClassifyCliError(stderr, now);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new CopilotQuotaStatus(now, CopilotQuotaAuthState.Unavailable, CopilotPlanTier.Unknown,
                null, null, false, DateTimeOffset.UnixEpoch, null, null, null, "Timed out waiting for gh CLI");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // gh CLI is not installed or not in PATH; allow OAuth token fallback.
            return null;
        }
    }

    private async Task<CopilotQuotaStatus?> TryFetchViaHttpAsync(string oauthToken, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, CopilotUserEndpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("token", oauthToken);
            request.Headers.UserAgent.ParseAdd("AgentQuotaTray/1.0");
            request.Headers.TryAddWithoutValidation("Editor-Version", "vscode/1.100.0");

            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(body))
            {
                return ParseUserJson(body, now);
            }

            var authState = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => CopilotQuotaAuthState.Unauthorized,
                HttpStatusCode.Forbidden when IsPolicyMessage(body) => CopilotQuotaAuthState.PolicyRestricted,
                HttpStatusCode.Forbidden => CopilotQuotaAuthState.Unauthorized,
                _ => CopilotQuotaAuthState.Unavailable
            };
            return new CopilotQuotaStatus(now, authState, CopilotPlanTier.Unknown, null, null, false,
                DateTimeOffset.UnixEpoch, null, null, null, $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            _logger?.Warn("GitHub Copilot quota HTTP request failed.");
            return new CopilotQuotaStatus(now, CopilotQuotaAuthState.Unavailable, CopilotPlanTier.Unknown,
                null, null, false, DateTimeOffset.UnixEpoch, null, null, null, "Network unavailable");
        }
    }

    internal static CopilotQuotaStatus ClassifyCliError(string stderr, DateTimeOffset now)
    {
        var msg = stderr.Trim();
        if (IsPolicyMessage(msg))
        {
            return new CopilotQuotaStatus(now, CopilotQuotaAuthState.PolicyRestricted, CopilotPlanTier.Unknown,
                null, null, false, DateTimeOffset.UnixEpoch, null, null, null, "Restricted by organization/enterprise policy");
        }

        if (msg.Contains("401", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("auth login", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("not logged", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("403", StringComparison.OrdinalIgnoreCase))
        {
            return new CopilotQuotaStatus(now, CopilotQuotaAuthState.Unauthorized, CopilotPlanTier.Unknown,
                null, null, false, DateTimeOffset.UnixEpoch, null, null, null, "Sign in with gh auth login or Copilot IDE");
        }

        return new CopilotQuotaStatus(now, CopilotQuotaAuthState.Unavailable, CopilotPlanTier.Unknown,
            null, null, false, DateTimeOffset.UnixEpoch, null, null, null, "Copilot quota endpoint unavailable");
    }

    private static bool IsPolicyMessage(string text) =>
        text.Contains("enterprise", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("organization", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("policy", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("SAML", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("SSO", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Copilot is not enabled", StringComparison.OrdinalIgnoreCase);

    internal string? FindLocalOAuthToken()
    {
        var localAppData = _localAppDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var copilotHome = _copilotHomeOverride ?? Environment.GetEnvironmentVariable("COPILOT_HOME");

        var candidateFiles = new List<string>();
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidateFiles.Add(Path.Combine(localAppData, "github-copilot", "hosts.json"));
            candidateFiles.Add(Path.Combine(localAppData, "github-copilot", "apps.json"));
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            candidateFiles.Add(Path.Combine(userProfile, ".config", "github-copilot", "hosts.json"));
            candidateFiles.Add(Path.Combine(userProfile, ".config", "github-copilot", "apps.json"));
        }

        if (!string.IsNullOrWhiteSpace(copilotHome))
        {
            candidateFiles.Add(Path.Combine(copilotHome, "hosts.json"));
            candidateFiles.Add(Path.Combine(copilotHome, "apps.json"));
        }

        foreach (var file in candidateFiles)
        {
            if (!File.Exists(file))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!prop.Name.Contains("github.com", StringComparison.OrdinalIgnoreCase) ||
                        prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var token = prop.Value.Text("oauth_token") ?? prop.Value.Text("token");
                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        return token;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (JsonException) { }
        }

        return null;
    }

    public static CopilotQuotaStatus ParseUserJson(string json, DateTimeOffset timestampUtc)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new CopilotQuotaStatus(timestampUtc, CopilotQuotaAuthState.Unavailable, CopilotPlanTier.Unknown,
                    null, null, false, DateTimeOffset.UnixEpoch, null, null, null, "Invalid response");
            }

            var rawPlan = root.Text("copilot_plan");
            var sku = root.Text("access_type_sku");
            var tokenBasedBilling = BoolValue(root, "token_based_billing") ?? false;
            var enterpriseList = root.Property("enterprise_list");
            var hasEnterprise = enterpriseList.ValueKind == JsonValueKind.Array && enterpriseList.GetArrayLength() > 0;
            var org = FirstOrgName(root);

            var planTier = ResolvePlanTier(rawPlan, sku, hasEnterprise);
            var resetUtc = ParseResetUtc(root);

            var snapshots = root.Property("quota_snapshots");
            CopilotQuotaMetric? premium = null;
            CopilotQuotaMetric? chat = null;
            CopilotQuotaMetric? completions = null;

            if (snapshots.ValueKind == JsonValueKind.Object)
            {
                premium = ParseMetric("premium_interactions", snapshots.Property("premium_interactions"));
                chat = ParseMetric("chat", snapshots.Property("chat"));
                completions = ParseMetric("completions", snapshots.Property("completions"));
            }

            // Fallback for older/limited schemas without quota_snapshots
            if (chat is null || completions is null)
            {
                var monthly = root.Property("monthly_quotas");
                var limited = root.Property("limited_user_quotas");
                chat ??= ParseLegacyMetric("chat", monthly, limited);
                completions ??= ParseLegacyMetric("completions", monthly, limited);
            }

            return new CopilotQuotaStatus(
                timestampUtc,
                CopilotQuotaAuthState.Authorized,
                planTier,
                rawPlan,
                org,
                tokenBasedBilling || premium?.TokenBasedBilling == true,
                resetUtc,
                premium,
                chat,
                completions);
        }
        catch (JsonException)
        {
            return new CopilotQuotaStatus(timestampUtc, CopilotQuotaAuthState.Unavailable, CopilotPlanTier.Unknown,
                null, null, false, DateTimeOffset.UnixEpoch, null, null, null, "Invalid JSON");
        }
    }

    private static CopilotPlanTier ResolvePlanTier(string? rawPlan, string? sku, bool hasEnterprise)
    {
        var combined = $"{rawPlan} {sku}".ToLowerInvariant();
        if (hasEnterprise || combined.Contains("enterprise", StringComparison.Ordinal))
        {
            return CopilotPlanTier.Enterprise;
        }

        if (combined.Contains("business", StringComparison.Ordinal))
        {
            return CopilotPlanTier.Business;
        }

        if (combined.Contains("pro+", StringComparison.Ordinal) ||
            combined.Contains("pro_plus", StringComparison.Ordinal) ||
            combined.Contains("proplus", StringComparison.Ordinal) ||
            combined.Contains("max", StringComparison.Ordinal))
        {
            return CopilotPlanTier.ProPlus;
        }

        if (combined.Contains("free", StringComparison.Ordinal) ||
            combined.Contains("limited", StringComparison.Ordinal))
        {
            return CopilotPlanTier.Free;
        }

        if (combined.Contains("pro", StringComparison.Ordinal) ||
            combined.Contains("individual", StringComparison.Ordinal) ||
            combined.Contains("edu", StringComparison.Ordinal))
        {
            return CopilotPlanTier.Pro;
        }

        return CopilotPlanTier.Unknown;
    }

    private static string? FirstOrgName(JsonElement root)
    {
        var logins = root.Property("organization_login_list");
        if (logins.ValueKind == JsonValueKind.Array && logins.GetArrayLength() > 0 &&
            logins[0].ValueKind == JsonValueKind.String)
        {
            return logins[0].GetString();
        }

        var orgs = root.Property("organization_list");
        if (orgs.ValueKind == JsonValueKind.Array && orgs.GetArrayLength() > 0 &&
            orgs[0].ValueKind == JsonValueKind.Object)
        {
            return orgs[0].Text("login") ?? orgs[0].Text("name");
        }

        return null;
    }

    private static DateTimeOffset ParseResetUtc(JsonElement root)
    {
        foreach (var field in new[] { "quota_reset_date_utc", "quota_reset_date", "limited_user_reset_date" })
        {
            var prop = root.Property(field);
            if (prop.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            {
                return dt;
            }
        }

        return DateTimeOffset.UnixEpoch;
    }

    private static CopilotQuotaMetric? ParseMetric(string id, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var entitlement = DoubleValue(element, "entitlement");
        var remaining = DoubleValue(element, "remaining") ?? DoubleValue(element, "quota_remaining");
        var percentRemaining = DoubleValue(element, "percent_remaining");
        var unlimited = BoolValue(element, "unlimited") ?? false;
        var hasQuota = BoolValue(element, "has_quota") ?? (unlimited || entitlement is > 0 || percentRemaining.HasValue);
        var tokenBasedBilling = BoolValue(element, "token_based_billing") ?? false;
        var creditsUsed = DoubleValue(element, "credits_used");
        var overageCount = DoubleValue(element, "overage_count");
        var overagePermitted = BoolValue(element, "overage_permitted") ?? false;

        if (!percentRemaining.HasValue && entitlement is > 0 && remaining is >= 0)
        {
            percentRemaining = Math.Clamp(100.0 * remaining.Value / entitlement.Value, 0.0, 100.0);
        }

        return new CopilotQuotaMetric(
            element.Text("quota_id") ?? id,
            entitlement,
            remaining,
            percentRemaining,
            unlimited,
            hasQuota,
            tokenBasedBilling,
            creditsUsed,
            overageCount,
            overagePermitted);
    }

    private static CopilotQuotaMetric? ParseLegacyMetric(string id, JsonElement monthly, JsonElement limited)
    {
        var entitlement = DoubleValue(monthly, id);
        var remaining = DoubleValue(limited, id);
        if (!entitlement.HasValue && !remaining.HasValue)
        {
            return null;
        }

        var pct = entitlement is > 0 && remaining is >= 0
            ? Math.Clamp(100.0 * remaining.Value / entitlement.Value, 0.0, 100.0)
            : (double?)null;
        return new CopilotQuotaMetric(id, entitlement, remaining, pct, false, true, false, null, null, false);
    }

    private static double? DoubleValue(JsonElement element, string name)
    {
        var prop = element.Property(name);
        return prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var value) && double.IsFinite(value)
            ? value
            : null;
    }

    private static bool? BoolValue(JsonElement element, string name)
    {
        var prop = element.Property(name);
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    public void Dispose() => _http.Dispose();
}
