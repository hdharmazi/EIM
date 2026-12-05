using ARM.Integration.EIM.Retry;

namespace Loen.Integration.SageSF.Resilience;

/// <summary>
/// §11 retry schedule: 5m → 15m → 1h → 6h → 24h, 8 attempts max.
/// </summary>
public static class SageSfRetryOptions
{
    public static RetryOptions Create() => new()
    {
        MaxAttempts = 8,
        BaseDelay = TimeSpan.FromMinutes(5),
        MaxDelay = TimeSpan.FromHours(24),
        JitterFactor = 0.15,
        SweepBatchSize = 100,
    };
}
