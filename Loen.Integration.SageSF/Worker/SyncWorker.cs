using ARM.Integration.Core.Model;
using ARM.Integration.EIM;
using ARM.Integration.EIM.Orchestration;
using ARM.Integration.EIM.Retry;
using Loen.Integration.SageSF.Resilience;
using Loen.Integration.SageSF.Sage;
using Loen.Integration.SageSF.Salesforce;
using Loen.Integration.SageSF.Sync;
using System.Text.Json;

namespace Loen.Integration.SageSF.Worker;

public sealed class SyncWorker : BackgroundService
{
    private readonly IConfiguration _config;
    private readonly ILogger<SyncWorker> _logger;
    private readonly IReadOnlyDictionary<string, IOrchestration> _orchestrations;
    private readonly SyncLinkRepository _syncLinks;
    private readonly HashCalculator _hasher;
    private readonly SageReaderFactory _sageReaderFactory;
    private readonly SalesforceReader _sfReader;
    private readonly IFailureClassifier _failureClassifier;
    private readonly HeartbeatService _heartbeat;
    private readonly AlertService _alertService;

    public SyncWorker(
        IConfiguration config,
        ILogger<SyncWorker> logger,
        IReadOnlyDictionary<string, IOrchestration> orchestrations,
        SyncLinkRepository syncLinks,
        HashCalculator hasher,
        SageReaderFactory sageReaderFactory,
        SalesforceReader sfReader,
        IFailureClassifier failureClassifier,
        HeartbeatService heartbeat,
        AlertService alertService)
    {
        _config = config;
        _logger = logger;
        _orchestrations = orchestrations;
        _syncLinks = syncLinks;
        _hasher = hasher;
        _sageReaderFactory = sageReaderFactory;
        _sfReader = sfReader;
        _failureClassifier = failureClassifier;
        _heartbeat = heartbeat;
        _alertService = alertService;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalSec = _config.GetValue("Sync:IntervalSeconds", 300);
        var eimConnectionString = _config.GetConnectionString("EIMDB")
            ?? throw new InvalidOperationException("ConnectionStrings:EIMDB is not configured.");

        _logger.LogInformation(
            "SyncWorker starting. Poll interval: {Interval}s.", intervalSec);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCycleAsync(eimConnectionString, stoppingToken);
                _alertService.RecordCycleResult(true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _alertService.RecordCycleResult(false);
                _alertService.RaiseAlert(AlertService.AlertLevel.Warning, "CycleFailed", ex.Message);
                _logger.LogError(ex, "Sync cycle failed. Will retry next interval.");
            }

            await Task.Delay(TimeSpan.FromSeconds(intervalSec), stoppingToken);
        }
    }

    private async Task RunCycleAsync(string eimConnectionString, CancellationToken ct)
    {
        var entities = SyncEntityConfig.GetAll(_config);
        var totalSynced = 0;
        string? lastError = null;

        foreach (var entity in entities)
        {
            if (ct.IsCancellationRequested) break;

            if (entity.SageToSfEnabled)
            {
                await RunSageToSfAsync(entity, eimConnectionString, ct);
            }

            if (entity.SfToSageEnabled)
            {
                await RunSfToSageAsync(entity, eimConnectionString, ct);
            }
        }

        await RunLookupFanOutAsync(eimConnectionString, ct);

        await RunNewCustomerPickupAsync(eimConnectionString, ct);

        var (ok, fail, error) = await DrainQueueAsync(eimConnectionString, ct);
        totalSynced += ok;
        if (error is not null) lastError = error;

        await _heartbeat.RecordCycleAsync(totalSynced, lastError, ct);
    }

    private async Task<(int ok, int fail, string? lastError)> DrainQueueAsync(
        string eimConnectionString, CancellationToken ct)
    {
        var controller = new EIMController(
            eimConnectionString, _logger, _orchestrations, _failureClassifier);
        var pendingIds = controller.GetPendingMessageIds();

        if (pendingIds.Count == 0) return (0, 0, null);

        _logger.LogInformation("Draining queue: {Count} pending messages.", pendingIds.Count);
        var ok = 0;
        var fail = 0;
        string? lastError = null;

        foreach (var id in pendingIds)
        {
            if (ct.IsCancellationRequested) break;

            try
            {
                var message = controller.GetMessage(id);
                await controller.ProcessMessageAsync(id, ct);
                ok++;

                await WriteSfIdBackAsync(eimConnectionString, id, message, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                fail++;
                lastError = $"[{id}] {ex.GetType().Name}: {ex.Message}";
                _logger.LogError(ex, "Failed to process message {MessageId}.", id);
            }
        }

        _logger.LogInformation(
            "Queue drain complete: {Ok} succeeded, {Fail} failed.", ok, fail);
        return (ok, fail, lastError);
    }

    private async Task WriteSfIdBackAsync(
        string eimConnectionString, string messageId, QueueMessageContract message, CancellationToken ct)
    {
        try
        {
            var sfId = ReadDestinationId(eimConnectionString, messageId);
            if (sfId is null || message.SourceEntity is null || message.SourceId is null) return;

            await _syncLinks.UpdateSfIdAsync(message.SourceEntity, message.SourceId, sfId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write SF ID back to sync_link for message {MessageId}.", messageId);
        }
    }

    private static string? ReadDestinationId(string connectionString, string messageId)
    {
        using var conn = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        using var cmd = new Microsoft.Data.SqlClient.SqlCommand(
            "SELECT DESTINATIONID FROM MESSAGEQUEUETABLE WHERE ID = @ID", conn);
        cmd.Parameters.AddWithValue("@ID", messageId);
        conn.Open();
        return cmd.ExecuteScalar() as string;
    }

    private async Task RunSageToSfAsync(
        SyncEntityConfig entity, string eimConnectionString, CancellationToken ct)
    {
        var orchestrationType = $"{entity.Name}_To_Salesforce";

        if (!_orchestrations.ContainsKey(orchestrationType))
        {
            _logger.LogWarning("No orchestration registered for {Type}. Skipping.", orchestrationType);
            return;
        }

        var integrationKey = $"Sage_{entity.Name}_SageToSf";

        // 1. Read watermark
        var lastRun = EIMWatermark.GetLastRun(eimConnectionString, integrationKey);
        var (watermarkDate, watermarkTime) = SageTimestamp.FromDateTime(lastRun, entity.OverlapSec);

        _logger.LogInformation(
            "Starting Sage→SF cycle for {Entity}. Watermark: {Date:yyyy-MM-dd} + {Time:F5}h.",
            entity.Name, watermarkDate, watermarkTime);

        // 2. Query Sage for delta records
        using var reader = _sageReaderFactory.Create("DEV");
        var records = entity.Name switch
        {
            "Customer" => await reader.ReadCustomerDeltaAsync(watermarkDate, watermarkTime, ct),
            "Contact" => await reader.ReadContactDeltaAsync(watermarkDate, watermarkTime, ct),
            "Item" => await reader.ReadItemDeltaAsync(watermarkDate, watermarkTime, ct),
            "Order" => await reader.ReadOrderHeaderDeltaAsync(watermarkDate, watermarkTime, ct),
            "ShipTo" => await reader.ReadShipToDeltaAsync(watermarkDate, watermarkTime, ct),
            "Invoice" => await reader.ReadInvoiceHeaderDeltaAsync(watermarkDate, watermarkTime, ct),
            _ => throw new InvalidOperationException($"Unknown entity: {entity.Name}")
        };

        if (records.Count == 0)
        {
            _logger.LogDebug("No changes for {Entity}.", entity.Name);
            return;
        }

        _logger.LogInformation("Read {Count} delta records for {Entity}.", records.Count, entity.Name);

        // 3. Hash check + insert messages
        var controller = new EIMController(eimConnectionString, _logger, _orchestrations, _failureClassifier);
        var inserted = 0;
        var skippedEcho = 0;
        DateTime latestModified = lastRun ?? DateTime.MinValue;

        foreach (var record in records)
        {
            if (ct.IsCancellationRequested) break;

            var sageKey = GetSageKey(entity.Name, record);
            if (sageKey is null) continue;

            var hash = _hasher.Compute(record);
            var link = await _syncLinks.GetAsync(entity.Name, sageKey, ct);

            if (link?.SageHash == hash)
            {
                skippedEcho++;
                continue;
            }

            var payload = JsonSerializer.Serialize(record);
            var messageId = controller.InsertMessage(new MessageRequest
            {
                Environment = "DEV",
                SourceId = sageKey,
                SourceSystem = "Sage",
                DestinationSystem = "Salesforce",
                Type = orchestrationType,
                Payload = payload,
                SourceEntity = entity.Name,
                DestinationEntity = GetDestinationEntity(entity.Name),
                DedupeKey = $"{entity.Name}:{sageKey}:{hash}",
            });

            var recordModified = SageTimestamp.ToDateTime(record);
            await _syncLinks.UpsertAsync(new SyncLink
            {
                Entity = entity.Name,
                SageKey = sageKey,
                SfId = link?.SfId,
                SageHash = hash,
                SfHash = link?.SfHash,
                SageModified = recordModified,
                SfModified = link?.SfModified,
                LastSyncedAt = DateTime.UtcNow,
                LastDirection = "SageToSf",
                State = "active",
            }, ct);

            if (recordModified > latestModified)
                latestModified = recordModified;

            inserted++;
        }

        // 4. Advance watermark to latest record timestamp
        if (inserted > 0)
        {
            EIMWatermark.UpdateLastRun(eimConnectionString, integrationKey, latestModified);
        }

        _logger.LogInformation(
            "Sage→SF cycle for {Entity}: {Inserted} queued, {Skipped} echo-skipped, {Total} total.",
            entity.Name, inserted, skippedEcho, records.Count);
    }

    private async Task RunSfToSageAsync(
        SyncEntityConfig entity, string eimConnectionString, CancellationToken ct)
    {
        var orchestrationType = $"{GetDestinationEntity(entity.Name)}_To_Sage";

        if (!_orchestrations.ContainsKey(orchestrationType))
        {
            _logger.LogWarning("No reverse orchestration registered for {Type}. Skipping.", orchestrationType);
            return;
        }

        var integrationKey = $"SF_{entity.Name}_SfToSage";
        var lastRun = EIMWatermark.GetLastRun(eimConnectionString, integrationKey);
        var watermark = lastRun ?? DateTime.UtcNow.AddMinutes(-10);

        _logger.LogInformation(
            "Starting SF→Sage cycle for {Entity}. Watermark: {Watermark:o}.",
            entity.Name, watermark);

        var records = entity.Name switch
        {
            "Customer" => await _sfReader.ReadAccountDeltaAsync(watermark, ct),
            "Contact" => await _sfReader.ReadContactDeltaAsync(watermark, ct),
            "Item" => await _sfReader.ReadProductDeltaAsync(watermark, ct),
            _ => Array.Empty<Dictionary<string, object?>>()
        };

        if (records.Count == 0)
        {
            _logger.LogDebug("No SF changes for {Entity}.", entity.Name);
            return;
        }

        _logger.LogInformation("Read {Count} SF delta records for {Entity}.", records.Count, entity.Name);

        var controller = new EIMController(eimConnectionString, _logger, _orchestrations, _failureClassifier);
        var inserted = 0;
        var skippedEcho = 0;
        DateTime latestModified = watermark;

        foreach (var record in records)
        {
            if (ct.IsCancellationRequested) break;

            var sageKey = GetSfToSageKey(entity.Name, record);
            if (sageKey is null) continue;

            var hash = _hasher.Compute(record);
            var link = await _syncLinks.GetAsync(entity.Name, sageKey, ct);

            if (link?.SfHash == hash)
            {
                skippedEcho++;
                continue;
            }

            var payload = JsonSerializer.Serialize(record);
            controller.InsertMessage(new MessageRequest
            {
                Environment = "DEV",
                SourceId = record.GetValueOrDefault("Id")?.ToString() ?? sageKey,
                SourceSystem = "Salesforce",
                DestinationSystem = "Sage",
                Type = orchestrationType,
                Payload = payload,
                SourceEntity = GetDestinationEntity(entity.Name),
                DestinationEntity = entity.Name,
                DedupeKey = $"SF:{entity.Name}:{sageKey}:{hash}",
            });

            var modstamp = record.GetValueOrDefault("SystemModstamp")?.ToString();
            var recordModified = modstamp is not null && DateTime.TryParse(modstamp, out var dt)
                ? dt.ToUniversalTime() : DateTime.UtcNow;

            await _syncLinks.UpsertAsync(new SyncLink
            {
                Entity = entity.Name,
                SageKey = sageKey,
                SfId = record.GetValueOrDefault("Id")?.ToString() ?? link?.SfId,
                SageHash = link?.SageHash,
                SfHash = hash,
                SageModified = link?.SageModified,
                SfModified = recordModified,
                LastSyncedAt = DateTime.UtcNow,
                LastDirection = "SfToSage",
                State = "active",
            }, ct);

            if (recordModified > latestModified)
                latestModified = recordModified;

            inserted++;
        }

        if (inserted > 0)
        {
            EIMWatermark.UpdateLastRun(eimConnectionString, integrationKey, latestModified);
        }

        _logger.LogInformation(
            "SF→Sage cycle for {Entity}: {Inserted} queued, {Skipped} echo-skipped, {Total} total.",
            entity.Name, inserted, skippedEcho, records.Count);
    }

    private async Task RunLookupFanOutAsync(string eimConnectionString, CancellationToken ct)
    {
        using var sage = _sageReaderFactory.Create("DEV");
        var controller = new EIMController(eimConnectionString, _logger, _orchestrations, _failureClassifier);

        await FanOutLookupAsync(
            "TermsCode", "Sage_TermsCode_Fanout", eimConnectionString,
            sage.ReadTermsCodeDeltaAsync, "TermsCode",
            sage.ReadCustomersByTermsCodeAsync,
            controller, ct);

        await FanOutLookupAsync(
            "Salesperson", "Sage_Salesperson_Fanout", eimConnectionString,
            sage.ReadSalespersonDeltaAsync, "SalespersonNo",
            sage.ReadCustomersBySalespersonAsync,
            controller, ct);
    }

    private async Task FanOutLookupAsync(
        string lookupName,
        string watermarkKey,
        string eimConnectionString,
        Func<DateTime, decimal, CancellationToken, Task<IReadOnlyList<Dictionary<string, object?>>>> readDelta,
        string codeField,
        Func<string, CancellationToken, Task<IReadOnlyList<string>>> readDependents,
        EIMController controller,
        CancellationToken ct)
    {
        var lastRun = EIMWatermark.GetLastRun(eimConnectionString, watermarkKey);
        var (watermarkDate, watermarkTime) = SageTimestamp.FromDateTime(lastRun, 300);

        IReadOnlyList<Dictionary<string, object?>> changed;
        try
        {
            changed = await readDelta(watermarkDate, watermarkTime, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lookup fan-out for {Lookup} failed to read delta — skipping.", lookupName);
            return;
        }

        if (changed.Count == 0) return;

        _logger.LogInformation("Lookup fan-out: {Count} changed {Lookup} records.", changed.Count, lookupName);

        var totalRequeued = 0;
        DateTime latestModified = lastRun ?? DateTime.MinValue;

        foreach (var record in changed)
        {
            if (ct.IsCancellationRequested) break;

            var code = record.GetValueOrDefault(codeField)?.ToString();
            if (string.IsNullOrEmpty(code)) continue;

            var dependents = await readDependents(code, ct);

            foreach (var customerNo in dependents)
            {
                controller.InsertMessage(new MessageRequest
                {
                    Environment = "DEV",
                    SourceId = customerNo,
                    SourceSystem = "Sage",
                    DestinationSystem = "Salesforce",
                    Type = "Customer_To_Salesforce",
                    Payload = "{}",
                    SourceEntity = "Customer",
                    DestinationEntity = "Account",
                    DedupeKey = $"Fanout:{lookupName}:{code}:{customerNo}",
                });
                totalRequeued++;
            }

            var recordModified = SageTimestamp.ToDateTime(record);
            if (recordModified > latestModified)
                latestModified = recordModified;
        }

        if (totalRequeued > 0)
        {
            EIMWatermark.UpdateLastRun(eimConnectionString, watermarkKey, latestModified);
            _logger.LogInformation(
                "Lookup fan-out for {Lookup}: {Count} customer messages re-queued.",
                lookupName, totalRequeued);
        }
    }

    /// <summary>
    /// §8a: Poll SF for Accounts where Sage_Customer_Request__c = 'Approved' (no Sage number yet).
    /// Set status to Creating and queue a NewCustomer_To_Sage message.
    /// </summary>
    private async Task RunNewCustomerPickupAsync(string eimConnectionString, CancellationToken ct)
    {
        if (!_orchestrations.ContainsKey("NewCustomer_To_Sage"))
        {
            _logger.LogDebug("NewCustomer_To_Sage not registered — skipping pickup.");
            return;
        }

        var soql = "SELECT Id, Name, Phone, Fax, " +
                   "BillingStreet, BillingCity, BillingState, BillingPostalCode, BillingCountry, " +
                   "Sage_Requested_Terms__c, Sage_Tax_Status__c, Sage_Tax_Schedule__c, " +
                   "Sage_Salesperson__c, Sage_Price_Level__c, Sage_Primary_Warehouse__c, " +
                   "Sage_Credit_Limit__c, Sage_Request_Notes__c, Sage_Customer_Request__c " +
                   "FROM Account " +
                   "WHERE Sage_Customer_Request__c = 'Approved' " +
                   "AND Sage_Customer_No__c = null " +
                   "ORDER BY CreatedDate ASC LIMIT 50";

        IReadOnlyList<Dictionary<string, object?>> accounts;
        try
        {
            accounts = await QuerySfAsync(soql, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "NewCustomer pickup: failed to query SF — skipping this cycle.");
            return;
        }

        if (accounts.Count == 0) return;

        _logger.LogInformation("NewCustomer pickup: {Count} approved requests found.", accounts.Count);

        var controller = new EIMController(eimConnectionString, _logger, _orchestrations, _failureClassifier);

        foreach (var account in accounts)
        {
            if (ct.IsCancellationRequested) break;

            var sfId = account.GetValueOrDefault("Id")?.ToString();
            if (sfId is null) continue;

            var payload = JsonSerializer.Serialize(account);
            controller.InsertMessage(new MessageRequest
            {
                Environment = "DEV",
                SourceId = sfId,
                SourceSystem = "Salesforce",
                DestinationSystem = "Sage",
                Type = "NewCustomer_To_Sage",
                Payload = payload,
                SourceEntity = "Account",
                DestinationEntity = "Customer",
                DedupeKey = $"NewCust:{sfId}",
            });
        }

        _logger.LogInformation("NewCustomer pickup: {Count} messages queued.", accounts.Count);
    }

    private async Task<IReadOnlyList<Dictionary<string, object?>>> QuerySfAsync(string soql, CancellationToken ct)
    {
        var records = await _sfReader.ReadRawSoqlAsync(soql, ct);
        return records;
    }

    private static string? GetSfToSageKey(string entityName, Dictionary<string, object?> record) =>
        entityName switch
        {
            "Customer" => record.GetValueOrDefault("Sage_Customer_No__c")?.ToString(),
            "Contact" => record.GetValueOrDefault("Sage_Contact_Ext_Id__c")?.ToString(),
            "Item" => record.GetValueOrDefault("Sage_Product_Id__c")?.ToString(),
            _ => null
        };

    private static string? GetSageKey(string entityName, Dictionary<string, object?> record) =>
        entityName switch
        {
            "Customer" => record.GetValueOrDefault("CustomerNo")?.ToString(),
            "Contact" => $"{record.GetValueOrDefault("CustomerNo")}-{record.GetValueOrDefault("ContactCode")}",
            "Item" => record.GetValueOrDefault("ItemCode")?.ToString(),
            "Order" => record.GetValueOrDefault("SalesOrderNo")?.ToString(),
            "ShipTo" => $"{record.GetValueOrDefault("CustomerNo")}-{record.GetValueOrDefault("ShipToCode")}",
            "Invoice" => record.GetValueOrDefault("InvoiceNo")?.ToString(),
            _ => null
        };

    private static string GetDestinationEntity(string entityName) =>
        entityName switch
        {
            "Customer" => "Account",
            "Contact" => "Contact",
            "Item" => "Product2",
            "Order" => "Order",
            "ShipTo" => "Sage_Ship_To__c",
            "Invoice" => "Sage_Invoice__c",
            _ => entityName
        };
}

public enum SyncDirection
{
    SageToSf,
    SfToSage
}
