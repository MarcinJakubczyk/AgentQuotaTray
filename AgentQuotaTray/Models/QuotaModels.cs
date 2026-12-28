using System.Globalization;
using System.Text.Json.Serialization;

namespace AgentQuotaTray.Models;

public enum QuotaStatus
{
    Unknown,
    Ok,
    Moderate,
    Low
}

public enum TrayIconStyle
{
    NumberWithWeeklyBar,
    DualBars,
    RingGauge
}

public enum ProviderDetectionMode
{
    AutoDetect,
    Enabled,
    Disabled
}

public readonly record struct ProviderAvailability(bool Antigravity, bool Codex, bool GitHubCopilot = false)
{
    public int ActiveCount => (Antigravity ? 1 : 0) + (Codex ? 1 : 0) + (GitHubCopilot ? 1 : 0);

    public PrimaryQuotaSource GetTrayPreference(PrimaryQuotaSource preference) =>
        (Antigravity, Codex, GitHubCopilot, preference) switch
        {
            (false, true, false, _) => PrimaryQuotaSource.OpenAiCodex,
            (false, false, true, _) => PrimaryQuotaSource.GitHubCopilot,
            (true, false, false, PrimaryQuotaSource.OpenAiCodex or PrimaryQuotaSource.GitHubCopilot) => PrimaryQuotaSource.Auto,
            (false, _, _, PrimaryQuotaSource.AntigravityGemini or PrimaryQuotaSource.AntigravityClaude) =>
                Codex ? PrimaryQuotaSource.OpenAiCodex : PrimaryQuotaSource.GitHubCopilot,
            (_, false, _, PrimaryQuotaSource.OpenAiCodex) =>
                Antigravity ? PrimaryQuotaSource.Auto : PrimaryQuotaSource.GitHubCopilot,
            (_, _, false, PrimaryQuotaSource.GitHubCopilot) =>
                Antigravity ? PrimaryQuotaSource.Auto : PrimaryQuotaSource.OpenAiCodex,
            _ => preference
        };

    public bool HasSeparateCodexTrayIcon(AppSettings settings) =>
        Antigravity && Codex && settings.ShowCodexTrayIcon;

    public PrimaryQuotaSource ResolveTraySource(AppSettings settings, QuotaSnapshot? snapshot)
    {
        if (HasSeparateCodexTrayIcon(settings))
        {
            return settings.PrimaryQuotaSource switch
            {
                PrimaryQuotaSource.AntigravityGemini => PrimaryQuotaSource.AntigravityGemini,
                PrimaryQuotaSource.AntigravityClaude => PrimaryQuotaSource.AntigravityClaude,
                PrimaryQuotaSource.GitHubCopilot when GitHubCopilot => PrimaryQuotaSource.GitHubCopilot,
                _ when snapshot is { Gemini5h: null, GeminiWeekly: null } &&
                       (snapshot.Claude5h is not null || snapshot.ClaudeWeekly is not null) =>
                    PrimaryQuotaSource.AntigravityClaude,
                _ => PrimaryQuotaSource.AntigravityGemini
            };
        }

        var preference = GetTrayPreference(settings.PrimaryQuotaSource);
        return snapshot?.ResolvePrimarySource(preference) ??
            (preference == PrimaryQuotaSource.Auto
                ? (Antigravity ? PrimaryQuotaSource.AntigravityGemini : Codex ? PrimaryQuotaSource.OpenAiCodex : PrimaryQuotaSource.GitHubCopilot)
                : preference);
    }
}

public enum PrimaryQuotaSource
{
    Auto,
    AntigravityGemini,
    AntigravityClaude,
    OpenAiCodex,
    GitHubCopilot
}

public enum CopilotQuotaAuthState
{
    Unknown = 0,
    Authorized = 1,
    Unauthorized = 2,
    PolicyRestricted = 3,
    Unavailable = 4
}

public enum CopilotPlanTier
{
    Unknown = 0,
    Free = 1,
    Pro = 2,
    ProPlus = 3,
    Business = 4,
    Enterprise = 5
}

public sealed record CopilotQuotaMetric(
    string QuotaId,
    double? Entitlement,
    double? Remaining,
    double? PercentRemaining,
    bool Unlimited,
    bool HasQuota,
    bool TokenBasedBilling,
    double? CreditsUsed,
    double? OverageCount,
    bool OveragePermitted);

public sealed record CopilotQuotaStatus(
    DateTimeOffset TimestampUtc,
    CopilotQuotaAuthState AuthState,
    CopilotPlanTier PlanTier,
    string? RawPlanName,
    string? OrganizationName,
    bool TokenBasedBilling,
    DateTimeOffset ResetUtc,
    CopilotQuotaMetric? PremiumInteractions,
    CopilotQuotaMetric? Chat,
    CopilotQuotaMetric? Completions,
    string? StatusMessage = null)
{
    public QuotaBucket? ToPrimaryBucket()
    {
        if (AuthState != CopilotQuotaAuthState.Authorized)
        {
            return null;
        }

        if (PremiumInteractions is { Unlimited: true }) return null;
        return ToBucket(PremiumInteractions) ?? ToBucket(Chat) ?? ToBucket(Completions);
    }

    internal QuotaBucket? ToBucket(CopilotQuotaMetric? metric)
    {
        if (AuthState != CopilotQuotaAuthState.Authorized || metric is not { HasQuota: true, Unlimited: false }) return null;

        double? fraction = metric.PercentRemaining is double pct && double.IsFinite(pct)
            ? Math.Clamp(pct / 100.0, 0.0, 1.0)
            : metric.Entitlement is > 0 && metric.Remaining is >= 0
                ? Math.Clamp(metric.Remaining.Value / metric.Entitlement.Value, 0.0, 1.0)
                : null;
        if (fraction is null)
        {
            return null;
        }

        var rounded = (int)Math.Round(fraction.Value * 100.0, MidpointRounding.AwayFromZero);
        var limitType = ReferenceEquals(metric, PremiumInteractions) ? "Premium requests" : ReferenceEquals(metric, Chat) ? "Chat" : "Completions";
        return new QuotaBucket(
            "GitHub Copilot",
            limitType,
            "monthly",
            fraction.Value,
            rounded,
            QuotaSnapshot.StatusFromPercent(rounded),
            ResetUtc);
    }
}

public enum AppLanguage
{
    En,
    Pl
}

public enum ExchangeRateMode
{
    Auto,
    Manual
}

public readonly record struct EffectiveExchangeRate(
    double? Rate,
    ExchangeRateMode Mode,
    string? EffectiveDate,
    string? TableNumber)
{
    public bool HasRate => Rate is > 0 && double.IsFinite(Rate.Value);
    public bool IsManual => Mode == ExchangeRateMode.Manual;
}

public sealed record QuotaBucket(
    string ModelGroup,
    string LimitType,
    string Window,
    double RemainingFraction,
    int RemainingPercent,
    QuotaStatus Status,
    DateTimeOffset ResetUtc)
{
    public bool HasResetTime => ResetUtc > DateTimeOffset.UnixEpoch;

    public bool IsResetDue(DateTimeOffset nowUtc) => HasResetTime && ResetUtc <= nowUtc;

    internal static QuotaBucket? AfterCodexReset(QuotaBucket? bucket, DateTimeOffset nowUtc) =>
        bucket is not null && bucket.IsResetDue(nowUtc)
            ? bucket with { RemainingFraction = 1, RemainingPercent = 100, Status = QuotaStatus.Ok,
                ResetUtc = DateTimeOffset.UnixEpoch }
            : bucket;

    public string ResetLocalText
    {
        get
        {
            if (!HasResetTime)
            {
                return "-";
            }

            var local = ResetUtc.ToLocalTime();
            var today = DateTimeOffset.Now.Date;
            return local.Date == today
                ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
                : local.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
        }
    }

    public string FormatResetIn(DateTimeOffset nowUtc, AppLanguage language = AppLanguage.En)
    {
        if (!HasResetTime)
        {
            return "-";
        }

        var delta = ResetUtc.ToUniversalTime() - nowUtc.ToUniversalTime();
        if (delta.TotalSeconds <= 0)
        {
            return language == AppLanguage.Pl ? "teraz" : "now";
        }

        if (delta.Days > 0)
        {
            return $"{delta.Days}d {delta.Hours}h";
        }

        if (delta.Hours > 0)
        {
            return $"{delta.Hours}h {delta.Minutes}m";
        }

        return $"{Math.Max(1, delta.Minutes)}m";
    }

    public TimeSpan? GetWindowDuration()
    {
        if (Window.Equals("5h", StringComparison.OrdinalIgnoreCase))
        {
            return TimeSpan.FromHours(5);
        }

        if (Window.Equals("weekly", StringComparison.OrdinalIgnoreCase))
        {
            return TimeSpan.FromDays(7);
        }

        if (Window.Equals("monthly", StringComparison.OrdinalIgnoreCase))
        {
            return HasResetTime ? ResetUtc - ResetUtc.AddMonths(-1) : null;
        }

        return null;
    }

    /// <summary>
    /// Returns rising progress toward reset in range [0.0, 1.0]:
    /// 0.0 at window start, 1.0 when reset is due. Returns null if reset or window is unknown.
    /// </summary>
    public double? GetResetProgressFraction(DateTimeOffset nowUtc)
    {
        if (!HasResetTime)
        {
            return null;
        }

        var duration = GetWindowDuration();
        if (duration is null || duration.Value.TotalSeconds <= 0)
        {
            return null;
        }

        var remainingSeconds = (ResetUtc.ToUniversalTime() - nowUtc.ToUniversalTime()).TotalSeconds;
        var elapsedFraction = 1.0 - (remainingSeconds / duration.Value.TotalSeconds);
        return Math.Clamp(elapsedFraction, 0.0, 1.0);
    }
}

public sealed record ImageQuotaCooldown(
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ResetUtc,
    TimeSpan ReportedDuration)
{
    public static readonly TimeSpan WindowDuration = TimeSpan.FromHours(5);

    public bool IsActive(DateTimeOffset nowUtc) => ResetUtc.ToUniversalTime() > nowUtc.ToUniversalTime();

    public TimeSpan GetRemaining(DateTimeOffset nowUtc)
    {
        var remaining = ResetUtc.ToUniversalTime() - nowUtc.ToUniversalTime();
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// Returns rising progress toward reset in range [0.0, 1.0] against the 5-hour cooldown window.
    /// </summary>
    public double GetCooldownProgressFraction(DateTimeOffset nowUtc)
    {
        var remainingSeconds = GetRemaining(nowUtc).TotalSeconds;
        return Math.Clamp(1.0 - (remainingSeconds / WindowDuration.TotalSeconds), 0.0, 1.0);
    }

    public QuotaBucket ToBucket() => new(
        "Nano Banana",
        "Image generation cooldown",
        "5h",
        0.0,
        0,
        QuotaStatus.Low,
        ResetUtc);
}

public sealed record QuotaSnapshot(
    DateTimeOffset TimestampUtc,
    QuotaBucket? Gemini5h,
    QuotaBucket? GeminiWeekly,
    QuotaBucket? Claude5h,
    QuotaBucket? ClaudeWeekly,
    int? RemainingCredits,
    bool? UseAiCreditsEnabled,
    string? ErrorMessage)
{
    public QuotaBucket? Codex5h { get; init; }
    public QuotaBucket? CodexWeekly { get; init; }
    public CopilotQuotaStatus? Copilot { get; init; }
    public QuotaBucket? CopilotMonthly => Copilot?.ToPrimaryBucket();
    public ImageQuotaCooldown? ImageCooldown { get; init; }
    internal DateTimeOffset? AntigravityObservedUtc { get; init; }
    internal DateTimeOffset? CodexObservedUtc { get; init; }
    internal DateTimeOffset? CopilotObservedUtc { get; init; }
    internal bool CodexResetEstimated { get; init; }

    public PrimaryQuotaSource ResolvePrimarySource(PrimaryQuotaSource preference)
    {
        if (preference != PrimaryQuotaSource.Auto)
        {
            return preference;
        }

        if (Gemini5h is not null || GeminiWeekly is not null)
        {
            return PrimaryQuotaSource.AntigravityGemini;
        }

        if (Codex5h is not null || CodexWeekly is not null)
        {
            return PrimaryQuotaSource.OpenAiCodex;
        }

        if (CopilotMonthly is not null)
        {
            return PrimaryQuotaSource.GitHubCopilot;
        }

        return Claude5h is not null || ClaudeWeekly is not null
            ? PrimaryQuotaSource.AntigravityClaude
            : PrimaryQuotaSource.AntigravityGemini;
    }

    public (QuotaBucket? FiveHour, QuotaBucket? Weekly) GetBuckets(PrimaryQuotaSource preference) =>
        ResolvePrimarySource(preference) switch
        {
            PrimaryQuotaSource.AntigravityClaude => (Claude5h, ClaudeWeekly),
            PrimaryQuotaSource.OpenAiCodex => (Codex5h, CodexWeekly),
            PrimaryQuotaSource.GitHubCopilot => (null, CopilotMonthly),
            _ => (Gemini5h, GeminiWeekly)
        };

    public static QuotaStatus StatusFromPercent(int percent) => percent switch
    {
        < 20 => QuotaStatus.Low,
        < 40 => QuotaStatus.Moderate,
        _ => QuotaStatus.Ok
    };

    public static QuotaSnapshot Failure(DateTimeOffset timestampUtc, string errorMessage, bool? useAiCreditsEnabled = null) =>
        new(timestampUtc, null, null, null, null, null, useAiCreditsEnabled, errorMessage);
}

public sealed record HistoryPoint(
    DateTimeOffset T,
    int? G5,
    int? Gw,
    int? C5,
    int? Cw,
    int? Cr,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Models = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Codex5hPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? CodexWeeklyPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CodexActiveModels = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Codex5hResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CodexWeeklyResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Gemini5hResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? GeminiWeeklyResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Claude5hResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ClaudeWeeklyResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CopilotPremiumPercent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CopilotResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CopilotActiveModels { get; init; }

    [JsonIgnore]
    public bool HasAntigravityData => G5.HasValue || Gw.HasValue || C5.HasValue || Cw.HasValue || Cr.HasValue;

    [JsonIgnore]
    public bool HasCodexData => Codex5hPercent.HasValue || CodexWeeklyPercent.HasValue;

    [JsonIgnore]
    public bool HasCopilotData => CopilotPremiumPercent.HasValue;
}

public sealed record PopupGeometry(int X, int Y, double? Width = null, double? Height = null, string? FullScreenDisplay = null);

public sealed record PopupZoomSettings(int CompactPercent = 100, int FullScreenPercent = 100);

public sealed class AppSettings
{
    public const int DefaultPollIntervalMinutes = 1;
    internal const int MaxPollIntervalMinutes = 60;
    internal const double DefaultHeavyPromptHudPercent = 2;
    internal const double MinHeavyPromptHudPercent = 0.01;
    internal const double MaxHeavyPromptHudPercent = 100;
    private double _heavyPromptHudPercent = DefaultHeavyPromptHudPercent;

    public int PollIntervalMinutes { get; set; } = DefaultPollIntervalMinutes;
    public ProviderDetectionMode AntigravityProviderMode { get; set; } = ProviderDetectionMode.AutoDetect;
    public ProviderDetectionMode CodexProviderMode { get; set; } = ProviderDetectionMode.AutoDetect;
    public ProviderDetectionMode GitHubCopilotProviderMode { get; set; } = ProviderDetectionMode.AutoDetect;
    public PrimaryQuotaSource PrimaryQuotaSource { get; set; } = PrimaryQuotaSource.Auto;
    public TrayIconStyle TrayIconStyle { get; set; } = TrayIconStyle.NumberWithWeeklyBar;
    public bool ShowCodexTrayIcon { get; set; }
    public string? CustomIconFolder { get; set; }
    public bool ShowSessionModelBackground { get; set; } = true;
    private int _sessionModelOpacity = 30;
    public int SessionModelOpacity
    {
        get => _sessionModelOpacity;
        set => _sessionModelOpacity = Math.Clamp(value, 0, 100);
    }
    public bool ShowSessionMonitorIcon { get; set; } = true;
    public SessionIconStyle SessionIconStyle { get; set; } = SessionIconStyle.ContextFireIceRing;
    public bool EnableLiveHudNotifications { get; set; } = true;
    public bool ShowCacheTtlHudCountdown { get; set; } = true;
    public bool ShowToolLoopHudNotifications { get; set; } = true;
    public bool ShowPromptCompletedHud { get; set; }
    public bool ShowHeavyPromptHud { get; set; } = true;
    public double HeavyPromptHudPercent
    {
        get => _heavyPromptHudPercent;
        set => _heavyPromptHudPercent = value is >= MinHeavyPromptHudPercent and <= MaxHeavyPromptHudPercent
            ? value : DefaultHeavyPromptHudPercent;
    }
    public bool ShowBackgroundCostHud { get; set; } = true;
    public bool ShowCacheBustHud { get; set; } = true;

    // Older settings used the countdown switch for all three cache notices.
    private bool? _showWarmCacheHud;
    private bool? _showExpiringCacheHud;
    private bool? _showExpiredCacheHud;
    public bool ShowWarmCacheHud { get => _showWarmCacheHud ?? ShowCacheTtlHudCountdown; set => _showWarmCacheHud = value; }
    public bool ShowExpiringCacheHud { get => _showExpiringCacheHud ?? ShowCacheTtlHudCountdown; set => _showExpiringCacheHud = value; }
    public bool ShowExpiredCacheHud { get => _showExpiredCacheHud ?? ShowCacheTtlHudCountdown; set => _showExpiredCacheHud = value; }
    public bool OpenOnHover { get; set; } = true;
    public bool AutostartEnabled { get; set; } = true;
    public int ChartRangeHours { get; set; } = 24;
    public bool ShowClaudeOnChart { get; set; } = false;
    public AppLanguage Language { get; set; } = AppLanguage.En;
    public PopupGeometry? QuotaPopupGeometry { get; set; }
    public PopupZoomSettings QuotaPopupZoom { get; set; } = new();
    public bool RestoreQuotaPopup { get; set; }
    public bool AntigravityQuotaSectionExpanded { get; set; } = true;
    public bool CodexQuotaSectionExpanded { get; set; } = true;
    public bool GitHubCopilotQuotaSectionExpanded { get; set; } = true;
    public PopupGeometry? SessionPopupGeometry { get; set; }
    public PopupZoomSettings SessionPopupZoom { get; set; } = new();
    public bool RestoreSessionPopup { get; set; }
    public bool? SessionPopupAboveQuota { get; set; }
    public ExchangeRateMode UsdPlnRateMode { get; set; } = ExchangeRateMode.Auto;
    public double? ManualUsdPlnRate { get; set; }
    public double? CachedNbpUsdPlnRate { get; set; }
    public string? CachedNbpEffectiveDate { get; set; }
    public string? CachedNbpTableNumber { get; set; }
    public DateTimeOffset? CachedNbpFetchedUtc { get; set; }

    public EffectiveExchangeRate GetEffectiveUsdPlnRate()
    {
        if (UsdPlnRateMode == ExchangeRateMode.Manual)
        {
            var manual = ManualUsdPlnRate is > 0 && double.IsFinite(ManualUsdPlnRate.Value)
                ? ManualUsdPlnRate
                : null;
            return new EffectiveExchangeRate(manual, ExchangeRateMode.Manual, null, null);
        }

        var cached = CachedNbpUsdPlnRate is > 0 && double.IsFinite(CachedNbpUsdPlnRate.Value)
            ? CachedNbpUsdPlnRate
            : null;
        return new EffectiveExchangeRate(
            cached,
            ExchangeRateMode.Auto,
            cached.HasValue ? CachedNbpEffectiveDate : null,
            cached.HasValue ? CachedNbpTableNumber : null);
    }
}
