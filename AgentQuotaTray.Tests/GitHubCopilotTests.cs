using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AgentQuotaTray.Models;
using AgentQuotaTray.Services;
using AgentQuotaTray.Tray;
using AgentQuotaTray.UI;
using Xunit;

namespace AgentQuotaTray.Tests;

[Collection("Tray and WPF integration")]
public sealed class GitHubCopilotTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("CopilotFixtures-").FullName;
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private const string Id = "96843066-a55e-49bb-b00a-a093a357b51d";
    private const string Workspace = "user/workspaceStorage/project/";
    private const string Events = """
        {"type":"user.message","timestamp":"2026-12-21T11:59:51Z","data":{}}
        {"type":"assistant.usage","timestamp":"2026-12-21T11:59:58Z","data":{"model":"gpt-5","inputTokens":100,"outputTokens":12,"turnId":"t1"}}
        {"type":"assistant.turn_end","timestamp":"2026-12-21T11:59:59Z","data":{}}
        {"type":"session.shutdown","timestamp":"2026-12-21T12:00:00Z","data":{"totalPremiumRequests":2}}
        """;
    private const string Enterprise = """
        {"copilot_plan":"enterprise","token_based_billing":true,"quota_reset_date":"2027-01-01",
         "quota_snapshots":{"premium_interactions":{"entitlement":1000,"remaining":740,"credits_used":0,"overage_count":3}}}
        """;
    private static readonly ProviderAvailability OnlyCopilot = new(false, false, true);
    private static readonly StringBundle En = AppStrings.For(AppLanguage.En);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string file, string value)
    {
        var path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime);
    }

    private GitHubCopilotTelemetrySource Source() => new(new CopilotSourceRoots(
        [Path.Combine(_root, "user")], Path.Combine(_root, "home"), Path.Combine(_root, "temp"),
        Path.Combine(_root, "vs"), [Path.Combine(_root, "otel")]));

    private static SessionMonitorSnapshot Snapshot(SessionTelemetryLog log)
    {
        var calibration = QuotaCapacityCalibrator.Analyze([log], [], Now);
        var session = SessionReceiptBuilder.Build(log, calibration, [], Now);
        return new(Now, [session], calibration.Capacities);
    }

    private static QuotaSnapshot Quota(string json = Enterprise) =>
        new(Now, null, null, null, null, null, null, null) { Copilot = GitHubCopilotQuotaFetcher.ParseUserJson(json, Now) };

    [Fact]
    public void VsCodePatchesAndLegacyPreserveZeroMissingAndEstimatedCredits()
    {
        Write(Workspace + "chatSessions/v3.jsonl", """
            {"kind":0,"v":{"requests":[]}}
            {"kind":2,"k":["requests"],"v":[{"modelId":"copilot/gpt-5","promptTokens":1000,"result":{}}]}
            {"kind":1,"k":["requests",0,"completionTokens"],"v":0}
            {"kind":2,"k":["requests"],"v":[{"modelId":"copilot/gpt-4.1","promptTokens":1000,"result":{}}]}
            {"kind":1
            """);
        Write(Workspace + "chatSessions/legacy.json", """
            {"requests":[{"copilotCredits":0,"premiumRequests":0,"result":{"metadata":{"cacheWriteTokens":0}}}]}
            """);
        var logs = Source().ReadSessions();
        Assert.Equal(2, logs.Count);
        var patch = logs.Single(l => l.Id == "v3");
        Assert.Equal(CopilotEnvironment.VsCode, patch.CopilotEnvironment);
        Assert.Equal(2, patch.Turns.Count);
        var paid = patch.Turns[0].CopilotMetrics!;
        Assert.Equal("gpt-5", patch.Turns[0].Model);
        Assert.Equal(0, paid.OutputTokens);
        Assert.Null(paid.CacheReadTokens);
        Assert.True(paid.AiCredits > 0);
        Assert.False(paid.AiCreditsObserved);
        Assert.Contains("AI Credits ~", SessionPopupText.CopilotCost(paid, En));
        Assert.Contains("estimate — token equivalent", SessionPopupText.CopilotCost(paid, En));
        Assert.Equal(0d, patch.Turns[1].CopilotMetrics!.AiCredits);
        Assert.False(patch.Turns[1].CacheBust);
        var legacy = Assert.Single(logs.Single(l => l.Id == "legacy").Turns);
        Assert.Null(legacy.Model);
        var details = SessionPopupText.CopilotDetails(legacy.CopilotMetrics, En, null);
        Assert.Contains("Cache write 0 (actual)", details);
        Assert.Contains("Input no data", details);
        Assert.Contains("Premium Requests 0 (actual)", details);
        Assert.Contains("AI Credits 0 (actual)", details);
        Assert.DoesNotContain("~", details);
        Assert.Equal("brak danych", SessionPopupText.Model(AiProvider.GitHubCopilot, null, AppStrings.For(AppLanguage.Pl)));
    }

    [Fact]
    public void CliAndTranscriptUseShutdownOnceAndKeepDistinctRapidTurns()
    {
        Write($"home/session-state/{Id}/workspace.yaml", "client_name: copilot-cli\nrepository: sample");
        Write($"home/session-state/{Id}/events.jsonl", Events);
        Write(Workspace + $"GitHub.copilot-chat/transcripts/{Id}.jsonl", Events);
        var source = Source();
        var log = Assert.Single(source.ReadSessions());
        Assert.Equal("sample", log.Title);
        Assert.Contains(CopilotEnvironment.CopilotCli, log.CopilotEnvironments);
        Assert.Contains(CopilotEnvironment.VsCode, log.CopilotEnvironments);
        var session = Assert.Single(Snapshot(log).Sessions);
        Assert.Equal(2d, Assert.Single(session.Turns).CopilotMetrics?.PremiumRequests);
        Assert.Equal(2d, Assert.Single(session.Receipts).CopilotMetrics?.PremiumRequests);
        Assert.Equal(2d, session.CopilotMetrics?.PremiumRequests);
        Write($"home/session-state/{Id}/events.jsonl", Events.Replace("""{"type":"assistant.turn_end""", """
            {"type":"assistant.usage","timestamp":"2026-12-21T11:59:59Z","data":{"model":"gpt-5","inputTokens":9,"turnId":"t2"}}
            {"type":"assistant.turn_end
            """));
        var multi = Snapshot(Assert.Single(source.ReadSessions())).Sessions.Single();
        Assert.Equal(2, multi.Turns.Count);
        Assert.Equal(109, multi.CopilotMetrics?.InputTokens);
        Assert.Equal(2d, multi.CopilotMetrics?.PremiumRequests);
        Assert.All(multi.Turns, t => Assert.Null(t.CopilotMetrics?.PremiumRequests));
    }

    [Fact]
    public void ChatStateTranscriptAndOtelMergeByIdentityWithoutDuplicatingCosts()
    {
        Write(Workspace + $"chatSessions/{Id}.json", """
            {"requests":[{"requestId":"t1","timestamp":"2026-12-21T11:59:51Z","modelId":"copilot/gpt-5",
             "promptTokens":100,"copilotCredits":5,"result":{}}]}
            """);
        Write(Workspace + $"GitHub.copilot-chat/transcripts/{Id}.jsonl", Events);
        Write($"home/session-state/{Id}/events.jsonl", Events);
        Write("otel/span.jsonl", $$$"""
            {"sid":"{{{Id}}}","attrs":{"gen_ai.response.id":"t1","gen_ai.usage.input_tokens":100,"gen_ai.usage.cache_read.input_tokens":35,"github.copilot.ai_credits":5}}
            """);
        var log = Assert.Single(Source().ReadSessions());
        var session = Assert.Single(Snapshot(log).Sessions);
        var turn = Assert.Single(session.Turns);
        Assert.Equal(new SessionTokenUsage(65, 35, 12), turn.Tokens);
        Assert.True(turn.CopilotMetrics!.AiCreditsObserved);
        Assert.Equal(5d, session.PrepaidCredits.Credits);
        Assert.Equal(5d, Assert.Single(session.Receipts).PrepaidCredits.Credits);
        Assert.Equal(Pool.Copilot, Assert.Single(PeriodUsage.Allocate(session)).Pool);
    }

    [Fact]
    public void VisualStudioTempAndInstanceLogsUseBothSchemas()
    {
        Write("temp/session.json", """
            [{"sessionId":"a","inputTokens":0,"cacheWriteTokens":9},{"sessionId":"b","copilotCredits":0}]
            """);
        Write("vs/17.0/copilot/activity.jsonl", """
            {"conversationId":"c","modelName":"gpt-5","promptTokens":80,"completionTokens":1,"cachedTokens":25,"premiumRequests":0}
            """);
        var logs = Source().ReadSessions();
        Assert.Equal(3, logs.Count);
        Assert.All(logs, l => Assert.Equal(CopilotEnvironment.VisualStudio, l.CopilotEnvironment));
        Assert.Equal(9, logs.Single(l => l.Id == "a").Turns.Single().CacheWriteTokens);
        Assert.Equal(55, logs.Single(l => l.Id == "c").Turns.Single().Tokens.Fresh);
    }

    [Fact]
    public void MultilineOtlpAndFlatSpansGuardCacheBustOnMissingRead()
    {
        Write("otel/export.json", """
            {"resourceSpans":[{"resource":{"attributes":[
              {"key":"service.name","value":{"stringValue":"copilot-cli"}},
              {"key":"gen_ai.conversation.id","value":{"stringValue":"otlp"}}]},
              "scopeSpans":[{"spans":[{"spanId":"a","attributes":[
                {"key":"gen_ai.usage.input_tokens","value":{"intValue":"20"}},
                {"key":"gen_ai.usage.cache_creation.input_tokens","value":{"intValue":0}},
                {"key":"github.copilot.ai_credits","value":{"doubleValue":1.25}}]}]}]}]}
            """);
        Write("otel/flat.jsonl", """
            {"sid":"flat","spanId":"a","attributes":{"gen_ai.request.model":"gpt-5","gen_ai.usage.input_tokens":42}}
            {"sid":"flat","spanId":"b","attributes":{"gen_ai.request.model":"gpt-4.1","gen_ai.usage.input_tokens":42}}
            {"sid":"flat","spanId":"c","attributes":{"gen_ai.request.model":"gpt-5","gen_ai.usage.input_tokens":42,"gen_ai.usage.cache_read.input_tokens":0}}
            """);
        var logs = Source().ReadSessions();
        var otlp = logs.Single(l => l.Id == "otlp");
        Assert.Equal(CopilotEnvironment.CopilotCli, otlp.CopilotEnvironment);
        var metrics = Assert.Single(otlp.Turns).CopilotMetrics!;
        Assert.Equal(1.25, metrics.AiCredits);
        Assert.Equal(20, metrics.InputTokens);
        Assert.Equal(0, metrics.CacheWriteTokens);
        var flat = logs.Single(l => l.Id == "flat");
        Assert.Equal(3, flat.Turns.Count);
        Assert.False(flat.Turns[1].CacheBust);
        Assert.True(flat.Turns[2].CacheBust);
        var hud = new LiveHudStateController();
        hud.UpdateSnapshot(Snapshot(flat with { Turns = flat.Turns.Take(2).ToArray() }), OnlyCopilot);
        Assert.Null(hud.ActiveNotification);
        hud.UpdateSnapshot(Snapshot(flat), OnlyCopilot);
        Assert.Equal(LiveHudKind.CacheBust, hud.ActiveNotification?.Kind);
    }

    [Theory]
    [InlineData("business", CopilotPlanTier.Business)]
    [InlineData("individual", CopilotPlanTier.Pro)]
    [InlineData("pro+", CopilotPlanTier.ProPlus)]
    [InlineData("free", CopilotPlanTier.Free)]
    public void PlanAndQuotaFallback(string plan, CopilotPlanTier expected)
    {
        var snapshot = Quota($$$"""
            {"copilot_plan":"{{{plan}}}","monthly_quotas":{"chat":50,"completions":2000},"limited_user_quotas":{"chat":0,"completions":1000}}
            """);
        Assert.Equal(expected, snapshot.Copilot!.PlanTier);
        Assert.Equal(0, snapshot.CopilotMonthly?.RemainingPercent);
        Assert.Equal(50d, snapshot.Copilot.Completions?.PercentRemaining);
    }

    [Fact]
    public void EnterpriseHistoryAndPolicyDoNotAffectOtherPools()
    {
        var snapshot = Quota();
        Assert.Equal(CopilotPlanTier.Enterprise, snapshot.Copilot!.PlanTier);
        Assert.True(snapshot.Copilot.TokenBasedBilling);
        Assert.Equal(1000d, snapshot.Copilot.PremiumInteractions!.Entitlement);
        Assert.Equal(74, snapshot.CopilotMonthly?.RemainingPercent);
        Assert.Equal(PrimaryQuotaSource.GitHubCopilot, OnlyCopilot.ResolveTraySource(new AppSettings(), snapshot));
        Assert.Contains("74%", TrayIconRenderer.BuildTooltipText(snapshot, AppLanguage.En, PrimaryQuotaSource.GitHubCopilot));
        Assert.Equal(QuotaWindows.Monthly, SessionPopupText.Windows(snapshot, AiProvider.GitHubCopilot));
        var store = new HistoryStore(_root);
        store.Append(snapshot);
        var point = Assert.Single(store.LoadRange(TimeSpan.FromDays(1), Now));
        Assert.Equal(74, point.CopilotPremiumPercent);
        Assert.Equal(snapshot.Copilot.ResetUtc, point.CopilotResetUtc);
        Assert.False(point.HasAntigravityData || point.HasCodexData);
        var denied = GitHubCopilotQuotaFetcher.ClassifyCliError("HTTP 403: restricted by organization policy", Now);
        Assert.Equal(CopilotQuotaAuthState.PolicyRestricted, denied.AuthState);
        Assert.Null(denied.ToPrimaryBucket());
    }

    [Theory]
    [InlineData("Visual Studio Code")]
    [InlineData("Visual Studio Code - Insiders")]
    [InlineData("Microsoft Visual Studio")]
    public void EditorActivationPrefersMatchingTitle(string suffix)
    {
        var key = new SessionKey(AiProvider.GitHubCopilot, Id);
        Assert.Equal("vscode://", key.AppTarget);
        nint selected = 0;
        SessionAppActivator.Activate(key, "sample", () => [new(1, 1, "other", false), new(2, 2, $"sample - {suffix}", false)],
            w => { selected = w.Handle; return true; }, _ => Assert.Fail("Unexpected URI launch"));
        Assert.Equal((nint)2, selected);
    }

    [Fact]
    public void PremiumOnlyReceiptUsesMonthlyEntitlementAndRespectsProviderSettings()
    {
        Write($"home/session-state/{Id}/events.jsonl", Events.Replace("gpt-5", "unpriced")
            .Replace("totalPremiumRequests\":2", "totalPremiumRequests\":20"));
        var snapshot = Snapshot(Assert.Single(Source().ReadSessions()));
        var hud = new LiveHudStateController();
        hud.UpdateProviders(OnlyCopilot, Quota());
        hud.UpdateSnapshot(snapshot);
        Assert.Equal(LiveHudKind.HeavyQueryReceipt, hud.ActiveNotification?.Kind);
        Assert.Contains("2% of monthly quota", hud.ActiveNotification!.HeadlineMetric);
        hud.UpdateProviders(new(true, true, false), Quota());
        Assert.Null(hud.ActiveNotification);
        Assert.Equal(200_000L, SessionTrayState.ContextLevel(snapshot.Sessions[0]).Window);
    }

    [Fact]
    public void ReportedCreditsOverridePricingAndLocalizeWithoutEstimatePrefix()
    {
        var metrics = new CopilotUsageMetrics(15, 0, 0, null, false, 5, true, null, false);
        var pl = AppStrings.For(AppLanguage.Pl);
        var details = SessionPopupText.CopilotDetails(metrics, pl, 4);
        Assert.Contains("0,20 zł", details);
        Assert.Contains("5 (rzeczywiste)", details);
        Assert.Contains("Zapis cache brak danych", details);
        Assert.DoesNotContain("~", details);
        Assert.Contains("szacunek — ekwiwalent tokenowy", SessionPopupText.CopilotCost(metrics with { AiCreditsObserved = false }, pl, 4));
    }

    private static IEnumerable<TextBlock> Labels(DependencyObject node)
    {
        if (node is TextBlock block) yield return block;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var label in Labels(child)) yield return label;
    }

    [Fact]
    public void UnifiedSectionShowsPlanNoticesAndFreeFallback() => SessionTrayTests.RunSta(() =>
    {
        var settings = new AppSettings { Language = AppLanguage.En };
        var window = new PopupWindow(settings);
        try
        {
            window.UpdateView(Quota(), [], settings, providers: new(true, true, true));
            Assert.Equal(Visibility.Visible, window.GitHubCopilotSection.Visibility);
            Assert.Equal(Visibility.Visible, window.GitHubCopilotHeader.Visibility);
            Assert.Equal("Enterprise", window.CopilotPlanText.Text);
            Assert.Equal("74%", window.CopilotPremiumPctText.Text);
            Assert.Contains("740 / 1000", window.CopilotPremiumDetail.Text);
            Assert.Contains("AI Credits 0", window.CopilotBilling.Text);
            Assert.Equal(5, window.PrimarySourceCombo.Items.Count);
            Assert.Equal(3, window.GitHubCopilotProviderCombo.Items.Count);
            window.UpdateView(Quota("""{"copilot_plan":"free","monthly_quotas":{"chat":50,"completions":2000},"limited_user_quotas":{"chat":10,"completions":0}}"""),
                [], settings, providers: OnlyCopilot);
            Assert.Equal(Visibility.Collapsed, window.GitHubCopilotHeader.Visibility);
            Assert.Equal("Chat", window.CopilotPremiumLabel.Text);
            Assert.Equal("0%", window.CopilotCompletionsPctText.Text);
            window.UpdateView(Quota("""{"quota_snapshots":{"premium_interactions":{"unlimited":true}}}"""), [], settings, providers: OnlyCopilot);
            Assert.Equal("Unlimited", window.CopilotPremiumDetail.Text);
            foreach (var state in new[] { CopilotQuotaAuthState.Unauthorized, CopilotQuotaAuthState.PolicyRestricted, CopilotQuotaAuthState.Unavailable })
            {
                var snapshot = Quota();
                window.UpdateView(snapshot with { Copilot = snapshot.Copilot! with { AuthState = state } }, [], settings, providers: OnlyCopilot);
                Assert.Equal(Visibility.Visible, window.CopilotStatusNotice.Visibility);
                Assert.Equal(En.CopilotNotice(state), window.CopilotStatusNotice.Text);
                Assert.Equal(Visibility.Collapsed, window.CopilotPremiumRow.Visibility);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void SessionBadgeCoachReceiptAndLiveHudUseCopilotEvidence() => SessionTrayTests.RunSta(() =>
    {
        Write("temp/session.json", """
            {"sessionId":"test","title":"Sample project","prompt":"Example","model":"gpt-5","inputTokens":1000,"outputTokens":25,"copilotCredits":5,"premiumRequests":1}
            """);
        var snapshot = Snapshot(Assert.Single(Source().ReadSessions()));
        var session = Assert.Single(snapshot.Sessions);
        var window = new SessionPopupWindow(AppLanguage.En);
        try
        {
            window.Diagnostics.Visibility = Visibility.Visible;
            window.UpdateView(snapshot, OnlyCopilot, En, Quota());
            window.FocusSession(AiProvider.GitHubCopilot, session.Id);
            var labels = Labels(window.Accordion).Select(x => x.Text).ToArray();
            Assert.Contains("VS", labels);
            Assert.Contains(labels, t => t.Contains("OpenTelemetry"));
            Assert.Contains(labels, t => t.Contains("Environment Visual Studio") && t.Contains("Cache read no data"));
            var receipt = SessionDetailsView.RenderReceipt(Assert.Single(session.Receipts), En,
                turns: session.Turns, expanded: true, environment: "Visual Studio");
            Assert.Contains(Labels(receipt), t => t.Text.Contains("AI Credits 5 (actual)") && t.Text.Contains("$0.05"));
            var hud = new LiveHudStateController();
            hud.UpdateSnapshot(snapshot, OnlyCopilot);
            Assert.Equal(LiveHudKind.HeavyQueryReceipt, hud.ActiveNotification?.Kind);
            Assert.Contains("5 AI Credits", hud.ActiveNotification!.HeadlineMetric);
            Assert.DoesNotContain("~", hud.ActiveNotification.HeadlineMetric);
        }
        finally { window.CloseForShutdown(); }
    });
}
