using System.Net.Http;
using System.Text.Json;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed record NbpExchangeRate(
    double Mid,
    string EffectiveDate,
    string? TableNumber);

public enum ExchangeRateRefreshStatus
{
    Updated,
    SkippedManual,
    SkippedAlreadyFetchedToday,
    SkippedRetryCooldown,
    FailedRetainedCache,
    FailedNoCache
}

public sealed record ExchangeRateRefreshResult(
    ExchangeRateRefreshStatus Status,
    NbpExchangeRate? Rate = null,
    string? ErrorMessage = null)
{
    public bool SettingsModified => Status == ExchangeRateRefreshStatus.Updated;
}

public sealed class ExchangeRateService : IDisposable
{
    public const string NbpUsdTableAUrl = "https://api.nbp.pl/api/exchangerates/rates/a/usd/?format=json";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FailureRetryCooldown = TimeSpan.FromMinutes(15);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly TimeZoneInfo _timeZone;
    private readonly AppLogger? _logger;
    private DateTimeOffset? _lastFailedAttemptUtc;

    public ExchangeRateService(
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        TimeZoneInfo? timeZone = null,
        AppLogger? logger = null)
    {
        _ownsClient = handler is null;
        _httpClient = handler is null
            ? new HttpClient()
            : new HttpClient(handler, disposeHandler: false);
        _httpClient.Timeout = timeout ?? DefaultTimeout;
        _timeZone = timeZone ?? TimeZoneInfo.Local;
        _logger = logger;
    }

    public bool ShouldRefresh(AppSettings settings, DateTimeOffset nowUtc, bool force = false)
    {
        if (settings.UsdPlnRateMode == ExchangeRateMode.Manual)
        {
            return false;
        }

        if (settings.CachedNbpUsdPlnRate is > 0 &&
            double.IsFinite(settings.CachedNbpUsdPlnRate.Value) &&
            settings.CachedNbpFetchedUtc is { } fetchedUtc)
        {
            var fetchedDate = TimeZoneInfo.ConvertTime(fetchedUtc, _timeZone).Date;
            var currentDate = TimeZoneInfo.ConvertTime(nowUtc, _timeZone).Date;
            if (fetchedDate == currentDate)
            {
                return false;
            }
        }

        if (!force &&
            _lastFailedAttemptUtc is { } lastFailed &&
            nowUtc - lastFailed < FailureRetryCooldown)
        {
            return false;
        }

        return true;
    }

    public async Task<ExchangeRateRefreshResult> RefreshIfNeededAsync(
        AppSettings settings,
        DateTimeOffset? nowUtc = null,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;

        if (settings.UsdPlnRateMode == ExchangeRateMode.Manual)
        {
            return new ExchangeRateRefreshResult(ExchangeRateRefreshStatus.SkippedManual);
        }

        if (settings.CachedNbpUsdPlnRate is > 0 &&
            double.IsFinite(settings.CachedNbpUsdPlnRate.Value) &&
            settings.CachedNbpFetchedUtc is { } fetchedUtc)
        {
            var fetchedDate = TimeZoneInfo.ConvertTime(fetchedUtc, _timeZone).Date;
            var currentDate = TimeZoneInfo.ConvertTime(now, _timeZone).Date;
            if (fetchedDate == currentDate)
            {
                return new ExchangeRateRefreshResult(ExchangeRateRefreshStatus.SkippedAlreadyFetchedToday);
            }
        }

        if (!force &&
            _lastFailedAttemptUtc is { } lastFailed &&
            now - lastFailed < FailureRetryCooldown)
        {
            return new ExchangeRateRefreshResult(ExchangeRateRefreshStatus.SkippedRetryCooldown);
        }

        try
        {
            using var response = await _httpClient.GetAsync(NbpUsdTableAUrl, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = ParseNbpResponse(json);
            if (parsed is null)
            {
                return RecordFailure(settings, now, "NBP response did not contain a valid USD/PLN rate.");
            }

            // Guard against mode changing while HTTP request was in flight.
            if (settings.UsdPlnRateMode == ExchangeRateMode.Manual)
            {
                return new ExchangeRateRefreshResult(ExchangeRateRefreshStatus.SkippedManual);
            }

            _lastFailedAttemptUtc = null;
            settings.CachedNbpUsdPlnRate = parsed.Mid;
            settings.CachedNbpEffectiveDate = parsed.EffectiveDate;
            settings.CachedNbpTableNumber = parsed.TableNumber;
            settings.CachedNbpFetchedUtc = now;

            _logger?.Info($"Updated NBP USD/PLN rate: {parsed.Mid:0.0000} (table {parsed.TableNumber ?? "A"}, effective {parsed.EffectiveDate}).");
            return new ExchangeRateRefreshResult(ExchangeRateRefreshStatus.Updated, parsed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return RecordFailure(settings, now, ex.Message, ex);
        }
    }

    public static NbpExchangeRate? ParseNbpResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("rates", out var rates) ||
                rates.ValueKind != JsonValueKind.Array ||
                rates.GetArrayLength() == 0)
            {
                return null;
            }

            var first = rates[0];
            if (!first.TryGetProperty("mid", out var midElement) ||
                !midElement.TryGetDouble(out var mid) ||
                mid <= 0 ||
                !double.IsFinite(mid))
            {
                return null;
            }

            var effectiveDate = first.TryGetProperty("effectiveDate", out var dateElement) &&
                dateElement.ValueKind == JsonValueKind.String
                ? dateElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(effectiveDate))
            {
                return null;
            }

            var tableNumber = first.TryGetProperty("no", out var noElement) &&
                noElement.ValueKind == JsonValueKind.String
                ? noElement.GetString()
                : null;

            return new NbpExchangeRate(
                mid,
                effectiveDate.Trim(),
                string.IsNullOrWhiteSpace(tableNumber) ? null : tableNumber.Trim());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private ExchangeRateRefreshResult RecordFailure(AppSettings settings, DateTimeOffset now, string message, Exception? ex = null)
    {
        _lastFailedAttemptUtc = now;
        var hasCache = settings.CachedNbpUsdPlnRate is > 0 && double.IsFinite(settings.CachedNbpUsdPlnRate.Value);
        _logger?.Warn($"NBP USD/PLN rate fetch failed ({(hasCache ? "retaining cached rate" : "no cached rate available")}): {message}", ex);
        return new ExchangeRateRefreshResult(
            hasCache ? ExchangeRateRefreshStatus.FailedRetainedCache : ExchangeRateRefreshStatus.FailedNoCache,
            ErrorMessage: message);
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
