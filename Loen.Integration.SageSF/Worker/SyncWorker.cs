using ARM.Integration.Core.Model;
using ARM.Integration.EIM;
using ARM.Integration.EIM.Orchestration;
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

    public SyncWorker(
        IConfiguration config,
        ILogger<SyncWorker> logger,
        IReadOnlyDictionary<string, IOrchestration> orchestrations,
        SyncLinkRepository syncLinks,
        HashCalculator hasher,
        SageReaderFactory sageReaderFactory,
        SalesforceReader sfReader)
    {
        _config = config;
        _logger = logger;
        _orchestrations = orchestrations;
        _syncLinks = syncLinks;
        _hasher = hasher;
        _sageReaderFactory = sageReaderFactory;
        _sfReader = sfReader;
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
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Sync cycle failed. Will retry next interval.");
            }

            await Task.Delay(TimeSpan.FromSeconds(intervalSec), stoppingToken);
        }
    }

    private async Task RunCycleAsync(string eimConnectionString, CancellationToken ct)
    {
        var entities = SyncEntityConfig.GetAll(_config);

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

        await DrainQueueAsync(eimConnectionString, ct);
    }

    private async Task DrainQueueAsync(string eimConnectionString, CancellationToken ct)
    {
        var controller = new EIMController(eimConnectionString, _logger, _orchestrations);
        var pendingIds = controller.GetPendingMessageIds();

        if (pendingIds.Count == 0) return;

        _logger.LogInformation("Draining queue: {Count} pending messages.", pendingIds.Count);
        var ok = 0;
        var fail = 0;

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
                _logger.LogError(ex, "Failed to process message {MessageId}.", id);
            }
        }

        _logger.LogInformation(
            "Queue drain complete: {Ok} succeeded, {Fail} failed.", ok, fail);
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
        var controller = new EIMController(eimConnectionString, _logger, _orchestrations);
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

        var controller = new EIMController(eimConnectionString, _logger, _orchestrations);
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
