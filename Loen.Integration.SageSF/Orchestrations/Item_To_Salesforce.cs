using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM;
using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Salesforce;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Sage CI_Item → Salesforce Product2 UPSERT on Sage_Product_Id__c,
/// plus PricebookEntry for the standard price.
/// </summary>
public sealed class Item_To_Salesforce : IOrchestration
{
    private readonly SalesforceClientFactory _sfFactory;

    public Item_To_Salesforce(SalesforceClientFactory sfFactory) => _sfFactory = sfFactory;

    public async Task<OrchestrationResult> ProcessAsync(
        QueueMessageContract message,
        string connectionString,
        IOrchestrationLogger stepLog,
        CancellationToken ct = default)
    {
        stepLog.Log("Start", $"Item_To_Salesforce for {message.SourceId}");

        var source = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var product = MapToProduct(source);
        stepLog.Log("MapToProduct", $"Mapped {message.SourceId} → Product2");

        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);

        // 1. Upsert Product2
        var result = await sf.CompositeUpsertAsync(
            "Product2", "Sage_Product_Id__c", [product], ct);

        var firstResult = result.EnumerateArray().FirstOrDefault();
        var success = firstResult.TryGetProperty("success", out var s) && s.GetBoolean();
        var sfId = firstResult.TryGetProperty("id", out var id) ? id.GetString() : null;

        if (!success)
        {
            var errors = firstResult.TryGetProperty("errors", out var e) ? e.ToString() : "unknown";
            stepLog.LogError("UpsertFailed", errors);
            throw new InvalidOperationException($"Product2 upsert failed for {message.SourceId}: {errors}");
        }

        stepLog.Log("UpsertResult", $"Product2 {sfId} upserted");

        // 2. Upsert PricebookEntry (standard pricebook) if price is available
        var whPrice = GetDecimal(source, "StandardUnitPrice");
        if (whPrice is > 0)
        {
            await UpsertPricebookEntryAsync(sf, sfId!, whPrice.Value, stepLog, ct);
        }

        return OrchestrationResult.Completed(
            $"Item {message.SourceId} upserted to Product2 {sfId}.", sfId);
    }

    private static async Task UpsertPricebookEntryAsync(
        SalesforceClient sf, string product2Id, decimal unitPrice,
        IOrchestrationLogger stepLog, CancellationToken ct)
    {
        // Get the standard pricebook Id
        var pbResult = await sf.QueryAsync(
            "SELECT Id FROM Pricebook2 WHERE IsStandard = true LIMIT 1", ct);
        var records = pbResult.GetProperty("records");
        if (records.GetArrayLength() == 0)
        {
            stepLog.LogWarning("PricebookEntry", "No standard Pricebook2 found — skipping price.");
            return;
        }
        var pricebookId = records[0].GetProperty("Id").GetString()!;

        // Check if PricebookEntry already exists for this product + standard pricebook
        var existingPbe = await sf.QueryAsync(
            $"SELECT Id FROM PricebookEntry WHERE Product2Id = '{product2Id}' AND Pricebook2Id = '{pricebookId}' LIMIT 1", ct);
        var existingRecords = existingPbe.GetProperty("records");

        if (existingRecords.GetArrayLength() > 0)
        {
            // Update existing PricebookEntry
            var pbeId = existingRecords[0].GetProperty("Id").GetString()!;
            var updatePayload = new Dictionary<string, object?>
            {
                ["UnitPrice"] = unitPrice,
                ["IsActive"] = true,
            };
            await sf.PatchAsync("PricebookEntry", pbeId, updatePayload, ct);
            stepLog.Log("PricebookEntry", $"Updated PBE {pbeId}, UnitPrice={unitPrice}");
        }
        else
        {
            // Insert new PricebookEntry
            var insertPayload = new Dictionary<string, object?>
            {
                ["Pricebook2Id"] = pricebookId,
                ["Product2Id"] = product2Id,
                ["UnitPrice"] = unitPrice,
                ["IsActive"] = true,
            };
            var insertResult = await sf.PostAsync("PricebookEntry", insertPayload, ct);
            var pbeId = insertResult.TryGetProperty("id", out var pbeIdEl) ? pbeIdEl.GetString() : "?";
            stepLog.Log("PricebookEntry", $"Created PBE {pbeId}, UnitPrice={unitPrice}");
        }
    }

    private static decimal? GetDecimal(Dictionary<string, object?> record, string key)
    {
        var val = record.GetValueOrDefault(key);
        return val switch
        {
            decimal d => d,
            double dbl => (decimal)dbl,
            int i => i,
            long l => l,
            JsonElement je when je.ValueKind == JsonValueKind.Number => je.GetDecimal(),
            string s when decimal.TryParse(s, out var parsed) => parsed,
            _ => null
        };
    }

    private static Dictionary<string, object?> MapToProduct(Dictionary<string, object?> sage)
    {
        return new Dictionary<string, object?>
        {
            ["Sage_Product_Id__c"] = sage.GetValueOrDefault("ItemCode"),
            ["Name"] = sage.GetValueOrDefault("ItemCodeDesc"),
            ["ProductCode"] = sage.GetValueOrDefault("ItemCode"),
            ["Family"] = sage.GetValueOrDefault("ProductLine"),
            ["IsActive"] = !string.Equals(
                sage.GetValueOrDefault("InactiveItem")?.ToString(), "Y",
                StringComparison.OrdinalIgnoreCase),
            ["Sage_Category1__c"] = sage.GetValueOrDefault("Category1"),
            ["Sage_Category2__c"] = sage.GetValueOrDefault("Category2"),
            ["Sage_Category3__c"] = sage.GetValueOrDefault("Category3"),
            ["Sage_Category4__c"] = sage.GetValueOrDefault("Category4"),
            ["Sage_UOM__c"] = sage.GetValueOrDefault("StandardUnitOfMeasure"),
            ["Sage_Migration_Source__c"] = "Sage100",
        };
    }
}
