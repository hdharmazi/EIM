using Microsoft.Extensions.Logging;

namespace Loen.Integration.SageSF.Worker;

/// <summary>
/// §10: Write-back safety circuit breaker.
/// Tracks consecutive BOI failures and auto-disables writes after threshold.
/// Also enforces max items per run and per day limits.
/// </summary>
public sealed class CircuitBreaker
{
    private readonly ILogger _logger;

    private int _consecutiveFailures;
    private int _itemsThisRun;
    private int _itemsToday;
    private DateOnly _currentDay;
    private bool _tripped;

    public int MaxConsecutiveFailures { get; set; } = 5;
    public int MaxItemsPerRun { get; set; } = 200;
    public int MaxItemsPerDay { get; set; } = 2000;

    public bool IsTripped => _tripped;

    public CircuitBreaker(ILogger logger)
    {
        _logger = logger;
        _currentDay = DateOnly.FromDateTime(DateTime.UtcNow);
    }

    public bool CanProceed()
    {
        ResetDayIfNeeded();

        if (_tripped)
        {
            _logger.LogWarning("Circuit breaker is OPEN — BOI writes are disabled until manual reset.");
            return false;
        }

        if (_itemsThisRun >= MaxItemsPerRun)
        {
            _logger.LogInformation("Circuit breaker: max items per run ({Max}) reached.", MaxItemsPerRun);
            return false;
        }

        if (_itemsToday >= MaxItemsPerDay)
        {
            _logger.LogWarning("Circuit breaker: max items per day ({Max}) reached.", MaxItemsPerDay);
            return false;
        }

        return true;
    }

    public void RecordSuccess()
    {
        _consecutiveFailures = 0;
        _itemsThisRun++;
        _itemsToday++;
    }

    public void RecordFailure()
    {
        _consecutiveFailures++;
        _itemsThisRun++;
        _itemsToday++;

        if (_consecutiveFailures >= MaxConsecutiveFailures)
        {
            _tripped = true;
            _logger.LogError(
                "Circuit breaker TRIPPED after {Count} consecutive BOI failures. " +
                "BOI writes disabled until manual reset.",
                _consecutiveFailures);
        }
    }

    public void ResetRun() => _itemsThisRun = 0;

    public void ManualReset()
    {
        _tripped = false;
        _consecutiveFailures = 0;
        _logger.LogInformation("Circuit breaker manually reset — BOI writes re-enabled.");
    }

    private void ResetDayIfNeeded()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (today != _currentDay)
        {
            _currentDay = today;
            _itemsToday = 0;
        }
    }
}
