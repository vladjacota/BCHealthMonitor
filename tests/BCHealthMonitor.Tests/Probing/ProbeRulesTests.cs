using BCHealthMonitor.Services.Probing;

namespace BCHealthMonitor.Tests.Probing;

public class ProbeRulesTests
{
    [Theory]
    [InlineData("http://localhost:9048/NMD-DEV-TST", "http://127.0.0.1:9048/NMD-DEV-TST/ODataV4/$metadata")]
    [InlineData("http://localhost:9048/NMD-DEV-TST/", "http://127.0.0.1:9048/NMD-DEV-TST/ODataV4/$metadata")]
    [InlineData("https://bcnode1.contoso.local:7048/BC", "https://bcnode1.contoso.local:7048/BC/ODataV4/$metadata")]
    public void FastUrl_IsTheInstancesOwnMetadata_AndAvoidsLocalhost(string baseUrl, string expected)
    {
        Assert.Equal(expected, ProbeRules.FastUrl(baseUrl).ToString());
    }

    [Fact]
    public void Https_KeepsTheHostName_ForCertificateValidation()
    {
        Assert.Equal("https://localhost:7048/BC/ODataV4/$metadata", ProbeRules.FastUrl("https://localhost:7048/BC").ToString());
        Assert.Equal("https://localhost:7048/BC/ODataV4/Company", ProbeRules.DeepUrl("https://localhost:7048/BC", "", "").ToString());
    }

    [Theory]
    [InlineData("/ODataV4/$metadata", "/ODataV4/Company")]   // 1.1.0 default in upgraded configs: too heavy every 30 s
    [InlineData("/odatav4/$METADATA", "/ODataV4/Company")]
    [InlineData("", "/ODataV4/Company")]
    [InlineData("/api/v2.0/companies", "/api/v2.0/companies")]
    public void DeepPath_MapsLegacyDefault(string configured, string expected)
    {
        Assert.Equal(expected, ProbeRules.DeepPath(configured));
    }

    [Theory]
    [InlineData("HTTP 400: The tenant 'default' is not mounted or does not exist.", true)]
    // Real BC 27 answer on a multitenant instance without ?tenant= (NMD-DEV-TST, 2026-12-06)
    [InlineData("HTTP 400: A tenant was not specified, but is needed because the system has multiple tenants. Contact your system administrator.", true)]
    [InlineData("HTTP 400: Your program license has expired.", false)]
    public void IsTenantProblem(string detail, bool expected)
    {
        Assert.Equal(expected, ProbeRules.IsTenantProblem(detail));
    }

    [Theory]
    // Real BC answers seen while NMD-DEV-TST was mounting its tenant after a restart (2026-12-06)
    [InlineData("The tenant 'master' is not accessible.  CorrelationId:  e829aa59-fd3f-4592-82ab-7666f8b3220c.", "The tenant 'master' is not accessible.")]
    [InlineData("The tenant 'master' is not accessible.  CorrelationId:  a37bb7b7-0ff5-44d3-b517-509bc94f4016.", "The tenant 'master' is not accessible.")]
    [InlineData("Your program license has expired.", "Your program license has expired.")]
    public void CorrelationId_IsStripped_SoRepeatedFailuresCompareEqual(string message, string expected)
    {
        Assert.Equal(expected, ProbeRules.WithoutCorrelationId(message));
    }

    private static FastResult Fast(bool answers, bool timedOut = false, int timeouts = 0) =>
        new(DateTimeOffset.UtcNow, true, answers, 3, timedOut ? "No answer from BC: timed out after 1000 ms" : "BC answers (HTTP 401)", timedOut, timeouts);

    [Fact]
    public void FastTimeout_OnceIsTolerated_TwiceIsDown()
    {
        // Peak load on every node: one slow answer must not drop the whole farm in a single round.
        var first = ProbeRules.ApplyTimeoutTolerance(Fast(false, timedOut: true), Fast(true), 2);
        Assert.True(first.BcAnswers);
        Assert.Equal(1, first.ConsecutiveTimeouts);
        Assert.Contains("slowly", first.Detail);

        var second = ProbeRules.ApplyTimeoutTolerance(Fast(false, timedOut: true), first, 2);
        Assert.False(second.BcAnswers);
        Assert.Equal(2, second.ConsecutiveTimeouts);

        var recovered = ProbeRules.ApplyTimeoutTolerance(Fast(true), second, 2);
        Assert.True(recovered.BcAnswers);
        Assert.Equal(0, recovered.ConsecutiveTimeouts);
    }

    [Fact]
    public void FastTimeout_NoToleranceWithoutAPreviousAnswer_OrForDefinitiveAnswers()
    {
        Assert.False(ProbeRules.ApplyTimeoutTolerance(Fast(false, timedOut: true), previous: null, 2).BcAnswers);
        Assert.False(ProbeRules.ApplyTimeoutTolerance(Fast(false, timedOut: true), Fast(false), 2).BcAnswers);
        // 503 from http.sys is definitive: down at once even after a good round
        Assert.False(ProbeRules.ApplyTimeoutTolerance(Fast(false), Fast(true), 2).BcAnswers);
    }

    [Theory]
    [InlineData("http://localhost:9048/NMD-DEV-TST", "/ODataV4/Company", "", "http://127.0.0.1:9048/NMD-DEV-TST/ODataV4/Company")]
    [InlineData("http://localhost:9048/NMD-DEV-TST", "/ODataV4/Company", "master", "http://127.0.0.1:9048/NMD-DEV-TST/ODataV4/Company?tenant=master")]
    [InlineData("http://localhost:9048/X", "", "", "http://127.0.0.1:9048/X/ODataV4/Company")]
    public void DeepUrl_AddsEndpointAndTenant(string baseUrl, string endpoint, string tenant, string expected)
    {
        Assert.Equal(expected, ProbeRules.DeepUrl(baseUrl, endpoint, tenant).ToString());
    }

    [Theory]
    // Verified on 2026-12-06 against instances sharing port 9048 through http.sys
    [InlineData(401, true)]   // running instance, anonymous request
    [InlineData(200, true)]
    [InlineData(503, false)]  // stopped instance whose URL is still reserved (http.sys answers)
    [InlineData(404, false)]  // unknown instance path
    [InlineData(400, false)]
    [InlineData(null, false)] // refused / timed out
    public void BcAnswers_IsInstanceSpecific(int? status, bool expected)
    {
        Assert.Equal(expected, ProbeRules.BcAnswers(status));
    }

    [Theory]
    [InlineData(200, DeepOutcome.Pass)]
    [InlineData(401, DeepOutcome.PassUnverified)]
    [InlineData(403, DeepOutcome.PassUnverified)]
    [InlineData(400, DeepOutcome.Fail)] // "Your program license has expired."
    [InlineData(500, DeepOutcome.Fail)]
    [InlineData(503, DeepOutcome.Fail)]
    [InlineData(null, DeepOutcome.Fail)]
    public void ClassifyDeep(int? status, DeepOutcome expected)
    {
        Assert.Equal(expected, ProbeRules.ClassifyDeep(status));
    }

    [Fact]
    public void DeepCadence_FastUntilFirstPass_AndWhileFailing()
    {
        var slow = TimeSpan.FromSeconds(30);
        var fast = TimeSpan.FromSeconds(2);
        var now = DateTimeOffset.UtcNow;

        Assert.Equal(fast, ProbeRules.NextDeepDelay(null, slow, fast));
        Assert.Equal(fast, ProbeRules.NextDeepDelay(new DeepResult(now, DeepOutcome.Fail, 1, 5, ""), slow, fast));
        Assert.Equal(slow, ProbeRules.NextDeepDelay(new DeepResult(now, DeepOutcome.Pass, 0, 5, ""), slow, fast));
        Assert.Equal(slow, ProbeRules.NextDeepDelay(new DeepResult(now, DeepOutcome.PassUnverified, 0, 5, ""), slow, fast));
    }

    [Fact]
    public void Latch_OutAtThreshold_BackOnlyBelowMargin_NoFlapping()
    {
        // Threshold 200, margin 10 % = 20: out at >= 200, back in below 180.
        var sequence = new[] { 150, 199, 200, 205, 195, 185, 180, 179, 190, 199, 200 };
        var expected = new[] { false, false, true, true, true, true, true, false, false, false, true };

        var latched = false;
        for (var i = 0; i < sequence.Length; i++)
        {
            latched = ProbeRules.Latch(latched, sequence[i], 200, 10);
            Assert.True(expected[i] == latched, $"step {i}: value {sequence[i]} -> {latched}, expected {expected[i]}");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void Latch_NoThreshold_NeverOut(int? threshold)
    {
        Assert.False(ProbeRules.Latch(true, 10_000, threshold, 10));
    }

    [Fact]
    public void Latch_ThresholdOne_EmptyNodeComesBack()
    {
        // Regression: margin 10 % of 1 -> at least 1 -> recovery boundary 0 kept even an empty node out.
        Assert.True(ProbeRules.Latch(false, 1, 1, 10));
        Assert.True(ProbeRules.Latch(true, 1, 1, 10));
        Assert.False(ProbeRules.Latch(true, 0, 1, 10));
        Assert.False(ProbeRules.Latch(true, 0, 2, 90)); // a large margin can't keep an empty node out either
    }

    [Theory]
    [InlineData("{\"error\":{\"code\":\"Unknown\",\"message\":\"Your program license has expired.\"}}", "Your program license has expired.")]
    [InlineData("{\"error\":{\"message\":{\"value\":\"failure\"}}}", "{\"error\":{\"message\":{\"value\":\"failure\"}}}")]
    [InlineData("{\"error\":\"plain\"}", "{\"error\":\"plain\"}")]
    [InlineData("[1,2]", "[1,2]")]
    [InlineData("Service Unavailable", "Service Unavailable")]
    [InlineData("", null)]
    public void ExtractBcErrorMessage_NeverThrows_FallsBackToRawText(string body, string? expected)
    {
        Assert.Equal(expected, ProbeRules.ExtractBcErrorMessage(body));
    }

    [Fact]
    public void Latch_SmallThreshold_MarginAtLeastOne()
    {
        Assert.True(ProbeRules.Latch(false, 5, 5, 10));   // out at 5
        Assert.True(ProbeRules.Latch(true, 4, 5, 10));    // 5 - max(1, 0) = 4: still out at 4
        Assert.False(ProbeRules.Latch(true, 3, 5, 10));   // back in at 3
    }
}
