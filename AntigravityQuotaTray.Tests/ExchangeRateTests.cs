using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Tests;

public sealed class ExchangeRateTests : IDisposable
{
    private readonly string _tempDir;

    public ExchangeRateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AntigravityExchangeRateTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup issues in temp folder.
        }
    }

    [Fact]
    public void ParseNbpResponse_ParsesValidTableAJson()
    {
        const string json = """
            {
              "table": "A",
              "currency": "dolar amerykański",
              "code": "USD",
              "rates": [
                {
                  "no": "249/A/NBP/2026",
                  "effectiveDate": "2026-12-24",
                  "mid": 4.0321
                }
              ]
            }
            """;

        var parsed = ExchangeRateService.ParseNbpResponse(json);

        Assert.NotNull(parsed);
        Assert.Equal(4.0321, parsed.Mid, 4);
        Assert.Equal("2026-12-24", parsed.EffectiveDate);
        Assert.Equal("249/A/NBP/2026", parsed.TableNumber);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"rates\":[]}")]
    [InlineData("{\"rates\":[{\"mid\":0,\"effectiveDate\":\"2026-12-24\"}]}")]
    [InlineData("{\"rates\":[{\"mid\":-4.1,\"effectiveDate\":\"2026-12-24\"}]}")]
    [InlineData("{\"rates\":[{\"mid\":4.1}]}")]
    [InlineData("not-json")]
    public void ParseNbpResponse_RejectsInvalidPayloads(string json)
    {
        Assert.Null(ExchangeRateService.ParseNbpResponse(json));
    }

    [Fact]
    public async Task RefreshIfNeededAsync_ThrottlesToOncePerDayInAutoMode()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            callCount++;
            var mid = callCount == 1 ? 4.01 : 4.09;
            var date = callCount == 1 ? "2026-12-28" : "2026-12-29";
            var json = $"{{\"table\":\"A\",\"code\":\"USD\",\"rates\":[{{\"no\":\"250/A/NBP/2026\",\"effectiveDate\":\"{date}\",\"mid\":{mid.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var service = new ExchangeRateService(handler, timeZone: TimeZoneInfo.Utc);
        var settings = new AppSettings();
        var day1Morning = new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);
        var day1Evening = new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.Zero);
        var day2Morning = new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);

        var first = await service.RefreshIfNeededAsync(settings, day1Morning);
        var sameDay = await service.RefreshIfNeededAsync(settings, day1Evening);
        var nextDay = await service.RefreshIfNeededAsync(settings, day2Morning);

        Assert.Equal(ExchangeRateRefreshStatus.Updated, first.Status);
        Assert.Equal(ExchangeRateRefreshStatus.SkippedAlreadyFetchedToday, sameDay.Status);
        Assert.Equal(ExchangeRateRefreshStatus.Updated, nextDay.Status);
        Assert.Equal(2, callCount);
        Assert.Equal(4.09, settings.CachedNbpUsdPlnRate);
        Assert.Equal("2026-12-29", settings.CachedNbpEffectiveDate);
    }

    [Fact]
    public async Task RefreshIfNeededAsync_NeverOverwritesManualMode()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"rates\":[{\"no\":\"250/A/NBP/2026\",\"effectiveDate\":\"2026-12-28\",\"mid\":3.95}]}", Encoding.UTF8, "application/json")
            };
        });

        using var service = new ExchangeRateService(handler, timeZone: TimeZoneInfo.Utc);
        var settings = new AppSettings
        {
            UsdPlnRateMode = ExchangeRateMode.Manual,
            ManualUsdPlnRate = 4.25,
            CachedNbpUsdPlnRate = 4.01,
            CachedNbpEffectiveDate = "2026-12-24",
            CachedNbpTableNumber = "249/A/NBP/2026",
            CachedNbpFetchedUtc = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero)
        };

        var result = await service.RefreshIfNeededAsync(settings, new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero), force: true);

        Assert.Equal(ExchangeRateRefreshStatus.SkippedManual, result.Status);
        Assert.Equal(0, callCount);
        Assert.Equal(ExchangeRateMode.Manual, settings.UsdPlnRateMode);
        Assert.Equal(4.25, settings.ManualUsdPlnRate);
        Assert.Equal(4.01, settings.CachedNbpUsdPlnRate);
        Assert.Equal(4.25, settings.GetEffectiveUsdPlnRate().Rate);
    }

    [Fact]
    public async Task RefreshIfNeededAsync_RetainsCachedRateOnNetworkError()
    {
        var handler = new StubHttpMessageHandler(_ => throw new HttpRequestException("Offline"));
        using var service = new ExchangeRateService(handler, timeZone: TimeZoneInfo.Utc);
        var originalFetched = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var settings = new AppSettings
        {
            UsdPlnRateMode = ExchangeRateMode.Auto,
            CachedNbpUsdPlnRate = 4.05,
            CachedNbpEffectiveDate = "2026-12-24",
            CachedNbpTableNumber = "249/A/NBP/2026",
            CachedNbpFetchedUtc = originalFetched
        };

        var result = await service.RefreshIfNeededAsync(settings, new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(ExchangeRateRefreshStatus.FailedRetainedCache, result.Status);
        Assert.Equal(4.05, settings.CachedNbpUsdPlnRate);
        Assert.Equal("2026-12-24", settings.CachedNbpEffectiveDate);
        Assert.Equal("249/A/NBP/2026", settings.CachedNbpTableNumber);
        Assert.Equal(originalFetched, settings.CachedNbpFetchedUtc);
        Assert.True(settings.GetEffectiveUsdPlnRate().HasRate);
    }

    [Fact]
    public async Task RefreshIfNeededAsync_ReportsFailedNoCacheWhenUnavailable()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var service = new ExchangeRateService(handler, timeZone: TimeZoneInfo.Utc);
        var settings = new AppSettings();

        var result = await service.RefreshIfNeededAsync(settings, new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(ExchangeRateRefreshStatus.FailedNoCache, result.Status);
        Assert.False(settings.GetEffectiveUsdPlnRate().HasRate);
    }

    [Fact]
    public void SettingsStore_RoundTripsExchangeRateSettingsLosslessly()
    {
        var store = new SettingsStore(_tempDir);
        var fetched = new DateTimeOffset(2026, 12, 28, 10, 30, 0, TimeSpan.Zero);
        var saved = new AppSettings
        {
            UsdPlnRateMode = ExchangeRateMode.Manual,
            ManualUsdPlnRate = 4.185,
            CachedNbpUsdPlnRate = 4.0123,
            CachedNbpEffectiveDate = "2026-12-24",
            CachedNbpTableNumber = "249/A/NBP/2026",
            CachedNbpFetchedUtc = fetched
        };

        store.Save(saved);
        var loaded = store.Load();

        Assert.Equal(ExchangeRateMode.Manual, loaded.UsdPlnRateMode);
        Assert.Equal(4.185, loaded.ManualUsdPlnRate);
        Assert.Equal(4.0123, loaded.CachedNbpUsdPlnRate);
        Assert.Equal("2026-12-24", loaded.CachedNbpEffectiveDate);
        Assert.Equal("249/A/NBP/2026", loaded.CachedNbpTableNumber);
        Assert.Equal(fetched, loaded.CachedNbpFetchedUtc);
    }

    [Fact]
    public void PrepaidMoney_UsesEffectiveRateInPolishAndMarksUnavailableWhenMissing()
    {
        var polishWithRate = SessionPopupText.PrepaidMoney(100, AppStrings.Polish, usdPlnRate: 4.05);
        var polishUnavailable = SessionPopupText.PrepaidMoney(100, AppStrings.Polish, usdPlnRate: null);
        var englishWithoutRate = SessionPopupText.PrepaidMoney(100, AppStrings.English, usdPlnRate: null);

        Assert.Equal("~4,05 zł", polishWithRate);
        Assert.DoesNotContain("4,90 zł", polishUnavailable);
        Assert.Contains("$1,00", polishUnavailable);
        Assert.Contains(AppStrings.Polish.UsdPlnConversionUnavailableShort, polishUnavailable);
        Assert.Equal("~$1.00", englishWithoutRate);
    }

    [Theory]
    [InlineData("4.05", true, 4.05)]
    [InlineData("4,1234", true, 4.1234)]
    [InlineData(" 3.98 ", true, 3.98)]
    [InlineData("", false, 0)]
    [InlineData("0", false, 0)]
    [InlineData("-4.05", false, 0)]
    [InlineData("abc", false, 0)]
    [InlineData("1001", false, 0)]
    public void TryParseManualUsdPlnRate_ValidatesInput(string input, bool expectedValid, double expectedRate)
    {
        var valid = PopupWindow.TryParseManualUsdPlnRate(input, out var rate);

        Assert.Equal(expectedValid, valid);
        if (expectedValid)
        {
            Assert.Equal(expectedRate, rate, 4);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
