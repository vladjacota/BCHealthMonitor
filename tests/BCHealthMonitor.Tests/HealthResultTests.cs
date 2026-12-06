using BCHealthMonitor.Models;

namespace BCHealthMonitor.Tests;

public class HealthResultTests
{
    [Theory]
    [InlineData(HealthStatus.Healthy, 200)]
    [InlineData(HealthStatus.Degraded, 200)]
    [InlineData(HealthStatus.Unhealthy, 503)]
    [InlineData(HealthStatus.Unreachable, 503)] // 504 means "gateway timeout"; out of rotation is always 503
    public void GetHttpStatusCode_ReturnsCorrectCode(HealthStatus status, int expectedCode)
    {
        var result = new HealthResult { Status = status };
        Assert.Equal(expectedCode, result.GetHttpStatusCode());
    }

    [Fact]
    public void HealthResult_DefaultsToHealthy()
    {
        var result = new HealthResult();
        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public void HealthResult_TimestampIsSet()
    {
        var before = DateTime.UtcNow;
        var result = new HealthResult();
        var after = DateTime.UtcNow;

        Assert.True(result.Timestamp >= before);
        Assert.True(result.Timestamp <= after);
    }

    [Fact]
    public void CheckResult_NullableFieldsAreNull()
    {
        var check = new CheckResult { Status = HealthStatus.Healthy };

        Assert.Null(check.Value);
        Assert.Null(check.Warning);
        Assert.Null(check.Max);
        Assert.Null(check.LatencyMs);
        Assert.Null(check.Message);
        Assert.Null(check.Source);
    }
}
