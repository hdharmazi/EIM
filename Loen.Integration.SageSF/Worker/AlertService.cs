using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Loen.Integration.SageSF.Worker;

/// <summary>
/// §11.1: Queues alerts by severity level and tracks consecutive cycle failures.
/// Critical alerts are logged immediately; warnings accumulate and flush hourly.
/// Email delivery is stubbed pending Q5 (mailbox decision).
/// </summary>
public sealed class AlertService
{
    private readonly ILogger<AlertService> _logger;
    private readonly int _consecutiveFailureThreshold;

    private int _consecutiveFailures;
    private DateTime? _lastSuccessfulCycle;
    private readonly ConcurrentQueue<AlertEntry> _pendingAlerts = new();

    public AlertService(ILogger<AlertService> logger, IConfiguration config)
    {
        _logger = logger;
        _consecutiveFailureThreshold = config.GetValue("Alerts:ConsecutiveFailureThreshold", 3);
    }

    public void RecordCycleResult(bool success)
    {
        if (success)
        {
            _consecutiveFailures = 0;
            _lastSuccessfulCycle = DateTime.UtcNow;
            return;
        }

        _consecutiveFailures++;

        if (_consecutiveFailures >= _consecutiveFailureThreshold)
        {
            var minutes = _lastSuccessfulCycle.HasValue
                ? (int)(DateTime.UtcNow - _lastSuccessfulCycle.Value).TotalMinutes
                : _consecutiveFailures * 5;

            RaiseAlert(AlertLevel.Critical, "CycleFailure",
                $"No successful sync cycle for ~{minutes} minutes ({_consecutiveFailures} consecutive failures).");
        }
    }

    public void RaiseAlert(AlertLevel level, string category, string message, string? entity = null)
    {
        var entry = new AlertEntry(level, category, message, entity, DateTime.UtcNow);
        _pendingAlerts.Enqueue(entry);

        switch (level)
        {
            case AlertLevel.Critical:
                _logger.LogError("[CRITICAL ALERT] {Category}: {Message}", category, message);
                SendCriticalStub(entry);
                break;
            case AlertLevel.Warning:
                _logger.LogWarning("[WARNING ALERT] {Category}: {Message}", category, message);
                break;
            default:
                _logger.LogInformation("[ALERT] {Category}: {Message}", category, message);
                break;
        }
    }

    public IReadOnlyList<AlertEntry> FlushWarnings()
    {
        var warnings = DrainWhere(e => e.Level == AlertLevel.Warning);
        if (warnings.Count > 0)
        {
            _logger.LogInformation("Flushing {Count} warning alerts.", warnings.Count);
            SendWarningBatchStub(warnings);
        }
        return warnings;
    }

    public IReadOnlyList<AlertEntry> FlushAll()
    {
        var all = DrainWhere(_ => true);
        if (all.Count > 0)
        {
            _logger.LogInformation("Daily digest: {Count} alerts.", all.Count);
            SendDailyDigestStub(all);
        }
        return all;
    }

    private List<AlertEntry> DrainWhere(Func<AlertEntry, bool> predicate)
    {
        var matched = new List<AlertEntry>();
        var kept = new List<AlertEntry>();

        while (_pendingAlerts.TryDequeue(out var entry))
        {
            if (predicate(entry))
                matched.Add(entry);
            else
                kept.Add(entry);
        }

        foreach (var k in kept)
            _pendingAlerts.Enqueue(k);

        return matched;
    }

    private void SendCriticalStub(AlertEntry entry)
    {
        _logger.LogWarning(
            "EMAIL STUB: Would send critical alert to IT — {Category}: {Message}",
            entry.Category, entry.Message);
    }

    private void SendWarningBatchStub(IReadOnlyList<AlertEntry> entries)
    {
        _logger.LogWarning(
            "EMAIL STUB: Would send {Count} warning alerts to configured recipients.",
            entries.Count);
    }

    private void SendDailyDigestStub(IReadOnlyList<AlertEntry> entries)
    {
        _logger.LogWarning(
            "EMAIL STUB: Would send daily digest ({Count} items) to IT + AR.",
            entries.Count);
    }

    public enum AlertLevel { Critical, Warning, Info }

    public sealed record AlertEntry(
        AlertLevel Level,
        string Category,
        string Message,
        string? Entity,
        DateTime RaisedAtUtc);
}
