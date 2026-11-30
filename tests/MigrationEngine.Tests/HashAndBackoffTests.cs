namespace MigrationEngine.Tests;

public class ContentHashTests
{
    private static MigrationItem Item(string body = "hello", DateTimeOffset? modified = null) => new(
        "msg-0001", "Subject", "a@b.example", body,
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        modified ?? new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void SameItem_ProducesSameHash()
    {
        Assert.Equal(ContentHash.Compute(Item()), ContentHash.Compute(Item()));
    }

    [Fact]
    public void ChangedBody_ProducesDifferentHash()
    {
        Assert.NotEqual(ContentHash.Compute(Item()), ContentHash.Compute(Item(body: "hello!")));
    }

    [Fact]
    public void RestampedModifiedUtc_ProducesDifferentHash()
    {
        var later = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero);
        Assert.NotEqual(ContentHash.Compute(Item()), ContentHash.Compute(Item(modified: later)));
    }
}

public class BackoffPolicyTests
{
    private readonly BackoffPolicy _policy = new();

    [Fact]
    public void Delay_DoublesEachAttempt()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(100), _policy.ComputeDelay(0, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromMilliseconds(200), _policy.ComputeDelay(1, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromMilliseconds(400), _policy.ComputeDelay(2, TimeSpan.Zero));
    }

    [Fact]
    public void Delay_NeverBelowRetryAfter()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(500), _policy.ComputeDelay(0, TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void Delay_IsCapped()
    {
        Assert.Equal(_policy.MaxDelay, _policy.ComputeDelay(20, TimeSpan.Zero));
    }

    [Fact]
    public void JitteredDelay_StillHonoursRetryAfterFloor()
    {
        for (var i = 0; i < 50; i++)
        {
            var delay = _policy.ComputeDelayWithJitter(0, TimeSpan.FromSeconds(1));
            Assert.True(delay >= TimeSpan.FromSeconds(1), $"jittered delay {delay} fell below the RetryAfter floor");
        }
    }
}
