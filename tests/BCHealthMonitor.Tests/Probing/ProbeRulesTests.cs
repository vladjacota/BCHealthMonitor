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
    public void Latch_SmallThreshold_MarginAtLeastOne()
    {
        Assert.True(ProbeRules.Latch(false, 5, 5, 10));   // out at 5
        Assert.True(ProbeRules.Latch(true, 4, 5, 10));    // 5 - max(1, 0) = 4: still out at 4
        Assert.False(ProbeRules.Latch(true, 3, 5, 10));   // back in at 3
    }
}
