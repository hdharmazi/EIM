using Loen.Integration.SageSF.Sage;
using Loen.Integration.SageSF.Salesforce;
using Loen.Integration.SageSF.Sync;

namespace Loen.Integration.SageSF.Worker;

/// <summary>
/// Periodic full-key reconciliation to detect Sage hard deletes.
/// Compares all Sage keys to sync_link records; missing keys → Sage_Deleted__c = true in SF.
/// Runs every 6 hours (configurable).
/// </summary>
public sealed class ReconciliationWorker : BackgroundService
{
    private readonly IConfiguration _config;
    private readonly ILogger<ReconciliationWorker> _logger;
    private readonly SyncLinkRepository _syncLinks;
    private readonly SageReaderFactory _sageReaderFactory;
    private readonly SalesforceClientFactory _sfFactory;

    public ReconciliationWorker(
        IConfiguration config,
        ILogger<ReconciliationWorker> logger,
        SyncLinkRepository syncLinks,
        SageReaderFactory sageReaderFactory,
        SalesforceClientFactory sfFactory)
    {
        _config = config;
        _logger = logger;
        _syncLinks = syncLinks;
        _sageReaderFactory = sageReaderFactory;
        _sfFactory = sfFactory;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalHours = _config.GetValue("Reconciliation:IntervalHours", 6);
        var enabled = _config.GetValue("Reconciliation:Enabled", false);

        if (!enabled)
        {
            _logger.LogInformation("ReconciliationWorker is disabled.");
            return;
        }

        _logger.LogInformation(
            "ReconciliationWorker starting. Interval: {Hours}h.", intervalHours);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunReconciliationAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Reconciliation cycle failed.");
            }

            await Task.Delay(TimeSpan.FromHours(intervalHours), stoppingToken);
        }
    }

    private async Task RunReconciliationAsync(CancellationToken ct)
    {
        _logger.LogInformation("Starting reconciliation cycle.");

        using var sage = _sageReaderFactory.Create("DEV");

        await ReconcileEntityAsync("Customer", sage.ReadAllCustomerKeysAsync, "Account", ct);
        await ReconcileEntityAsync("Contact", sage.ReadAllContactKeysAsync, "Contact", ct);
        await ReconcileEntityAsync("Item", sage.ReadAllItemKeysAsync, "Product2", ct);
        await ReconcileEntityAsync("Order", sage.ReadAllOrderKeysAsync, "Order", ct);
        await ReconcileEntityAsync("ShipTo", sage.ReadAllShipToKeysAsync, "Sage_Ship_To__c", ct);
        await ReconcileEntityAsync("Invoice", sage.ReadAllInvoiceKeysAsync, "Sage_Invoice__c", ct);

        _logger.LogInformation("Reconciliation cycle complete.");
    }

    private async Task ReconcileEntityAsync(
        string entityName,
        Func<CancellationToken, Task<HashSet<string>>> readKeysFunc,
        string sfObjectName,
        CancellationToken ct)
    {
        var sageKeys = await readKeysFunc(ct);
        var syncLinks = await _syncLinks.GetAllByEntityAsync(entityName, ct);

        var deletedKeys = new List<string>();
        foreach (var link in syncLinks)
        {
            if (!sageKeys.Contains(link.SageKey))
            {
                deletedKeys.Add(link.SageKey);
            }
        }

        if (deletedKeys.Count == 0)
        {
            _logger.LogDebug("Reconciliation for {Entity}: no deletions detected.", entityName);
            return;
        }

        _logger.LogWarning(
            "Reconciliation for {Entity}: {Count} records deleted in Sage.",
            entityName, deletedKeys.Count);

        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);

        var externalIdField = entityName switch
        {
            "Customer" => "Sage_Customer_No__c",
            "Contact" => "Sage_Contact_Ext_Id__c",
            "Item" => "Sage_Product_Id__c",
            "Order" => "Sage_Order_No__c",
            "ShipTo" => "Sage_Ship_To_Key__c",
            "Invoice" => "Sage_Invoice_No__c",
            _ => throw new InvalidOperationException($"Unknown entity: {entityName}")
        };

        foreach (var key in deletedKeys)
        {
            if (ct.IsCancellationRequested) break;

            try
            {
                var soql = $"SELECT Id FROM {sfObjectName} WHERE {externalIdField} = '{key}' LIMIT 1";
                var result = await sf.QueryAsync(soql, ct);
                var records = result.GetProperty("records");

                if (records.GetArrayLength() > 0)
                {
                    var sfId = records[0].GetProperty("Id").GetString()!;

                    if (sfObjectName == "Order")
                    {
                        _logger.LogWarning(
                            "Order {SfId} (key={Key}) deleted in Sage — marked in sync_link only (Order has no Sage_Deleted__c).",
                            sfId, key);
                    }
                    else
                    {
                        var updates = new Dictionary<string, object?> { ["Sage_Deleted__c"] = true };

                        if (sfObjectName == "Product2")
                            updates["IsActive"] = false;

                        await sf.PatchAsync(sfObjectName, sfId, updates, ct);
                        _logger.LogInformation(
                            "Flagged {Object} {SfId} as Sage-deleted (key={Key}).",
                            sfObjectName, sfId, key);
                    }
                }

                await _syncLinks.UpdateStateAsync(entityName, key, "deleted", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to flag deletion for {Entity} key={Key}.", entityName, key);
            }
        }
    }
}
