using Loen.Integration.SageSF.Salesforce;
using Loen.Integration.SageSF.Sync;
using Microsoft.Extensions.Logging;

namespace Loen.Integration.SageSF.Resilience;

public sealed class HeartbeatService
{
    private readonly SalesforceClientFactory _sfFactory;
    private readonly SyncConflictRepository? _conflictRepo;
    private readonly ILogger<HeartbeatService> _logger;
    private long _cycleCount;

    public DateTime LastHeartbeat { get; private set; } = DateTime.MinValue;

    public HeartbeatService(SalesforceClientFactory sfFactory, ILogger<HeartbeatService> logger,
        SyncConflictRepository? conflictRepo = null)
    {
        _sfFactory = sfFactory;
        _logger = logger;
        _conflictRepo = conflictRepo;
    }

    public async Task RecordCycleAsync(int recordsSynced, string? lastError, CancellationToken ct)
    {
        var cycle = Interlocked.Increment(ref _cycleCount);

        try
        {
            using var sf = _sfFactory.Create("DEV");
            await sf.AuthenticateAsync(ct);

            var unreviewedConflicts = 0;
            if (_conflictRepo is not null)
            {
                try { unreviewedConflicts = await _conflictRepo.CountUnreviewedAsync(ct); }
                catch { /* non-fatal */ }
            }

            var status = lastError is not null ? "Warning"
                : unreviewedConflicts > 0 ? "Attention"
                : "Healthy";

            var upsertFields = new Dictionary<string, object?>
            {
                ["Status_Key__c"] = "SageSF_Worker",
                ["Last_Heartbeat__c"] = DateTime.UtcNow.ToString("o"),
                ["Status__c"] = status,
                ["Cycle_Count__c"] = cycle,
                ["Records_Synced_Last_Cycle__c"] = recordsSynced,
                ["Messages_Failed__c"] = lastError is not null ? 1 : 0,
                ["Unreviewed_Conflicts__c"] = unreviewedConflicts,
                ["Last_Error__c"] = lastError,
            };

            var records = new List<Dictionary<string, object?>> { upsertFields };
            await sf.CompositeUpsertAsync(
                "Integration_Status__c", "Status_Key__c", records, ct);

            LastHeartbeat = DateTime.UtcNow;
            _logger.LogDebug(
                "Heartbeat recorded: cycle {Cycle}, {Records} synced, status={Status}, conflicts={Conflicts}.",
                cycle, recordsSynced, status, unreviewedConflicts);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record heartbeat — non-fatal, will retry next cycle.");
        }
    }
}
