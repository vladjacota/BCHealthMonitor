using BCHealthMonitor.Models;

namespace BCHealthMonitor.Tests;

public class SessionCountsTests
{
    [Fact]
    public void Total_CalculatesCorrectly()
    {
        var sessions = new SessionCounts
        {
            WebClient = 100,
            WebService = 50,
            Background = 10
        };

        Assert.Equal(160, sessions.Total);
    }

    [Fact]
    public void FromSql_SetsSourceCorrectly()
    {
        var sessions = SessionCounts.FromSql(100, 50, 10);

        Assert.Equal("sql", sessions.Source);
        Assert.Equal(100, sessions.WebClient);
        Assert.Equal(50, sessions.WebService);
        Assert.Equal(10, sessions.Background);
        Assert.True(sessions.IsValid);
    }

    [Fact]
    public void FromApi_SetsSourceCorrectly()
    {
        var sessions = SessionCounts.FromApi(100, 50, 10);

        Assert.Equal("api", sessions.Source);
        Assert.True(sessions.IsValid);
    }

    [Fact]
    public void FromPerfCounter_AssumesAllClientSessions()
    {
        var sessions = SessionCounts.FromPerfCounter(150);

        Assert.Equal("perfcounter", sessions.Source);
        Assert.Equal(150, sessions.WebClient);
        Assert.Equal(0, sessions.WebService);
        Assert.Equal(0, sessions.Background);
        Assert.Equal(150, sessions.Total);
        Assert.True(sessions.IsValid);
    }

    [Fact]
    public void Empty_WithError_SetsIsValidFalse()
    {
        var sessions = SessionCounts.Empty("test", "Connection failed");

        Assert.False(sessions.IsValid);
        Assert.Equal("Connection failed", sessions.ErrorMessage);
        Assert.Equal("test", sessions.Source);
    }

    [Fact]
    public void Empty_WithoutError_SetsIsValidTrue()
    {
        var sessions = SessionCounts.Empty("test");

        Assert.True(sessions.IsValid);
        Assert.Null(sessions.ErrorMessage);
    }
}
