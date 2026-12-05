using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Sage;
using Loen.Integration.SageSF.Salesforce;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Sage SO_SalesOrderHeader + SO_SalesOrderDetail → Salesforce Order + OrderItem.
/// UPSERT header on Sage_Order_No__c, then UPSERT line items on Sage_Line_Key__c.
/// </summary>
public sealed class Order_To_Salesforce : IOrchestration
{
    private readonly SalesforceClientFactory _sfFactory;
    private readonly SageReaderFactory _sageReaderFactory;

    public Order_To_Salesforce(SalesforceClientFactory sfFactory, SageReaderFactory sageReaderFactory)
    {
        _sfFactory = sfFactory;
        _sageReaderFactory = sageReaderFactory;
    }

    public async Task<OrchestrationResult> ProcessAsync(
        QueueMessageContract message,
        string connectionString,
        IOrchestrationLogger stepLog,
        CancellationToken ct = default)
    {
        stepLog.Log("Start", $"Order_To_Salesforce for {message.SourceId}");

        var header = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var salesOrderNo = header.GetValueOrDefault("SalesOrderNo")?.ToString()
            ?? throw new InvalidOperationException("SalesOrderNo missing from payload.");

        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);

        // 1. Resolve AccountId via Sage_Customer_No__c
        var customerNo = header.GetValueOrDefault("CustomerNo")?.ToString() ?? "";
        var accountId = await ResolveAccountIdAsync(sf, customerNo, stepLog, ct);
        if (accountId is null)
        {
            stepLog.LogError("AccountNotFound", $"No Account found for CustomerNo={customerNo}");
            throw new InvalidOperationException($"Account not found for CustomerNo={customerNo}. Customer must sync before orders.");
        }

        // 2. Resolve standard Pricebook2Id
        var pricebookId = await ResolveStandardPricebookAsync(sf, stepLog, ct);

        // 3. Upsert Order header
        var order = MapToOrder(header, accountId, pricebookId);
        stepLog.Log("MapToOrder", $"Mapped {salesOrderNo} → Order");

        var result = await sf.CompositeUpsertAsync("Order", "Sage_Order_No__c", [order], ct);
        var firstResult = result.EnumerateArray().FirstOrDefault();
        var success = firstResult.TryGetProperty("success", out var s) && s.GetBoolean();
        var sfOrderId = firstResult.TryGetProperty("id", out var id) ? id.GetString() : null;

        if (!success)
        {
            var errors = firstResult.TryGetProperty("errors", out var e) ? e.ToString() : "unknown";
            stepLog.LogError("OrderUpsertFailed", errors);
            throw new InvalidOperationException($"Order upsert failed for {salesOrderNo}: {errors}");
        }

        stepLog.Log("OrderUpsert", $"Order {sfOrderId} upserted");

        // 4. Fetch detail lines from Sage and upsert OrderItems
        using var sage = _sageReaderFactory.Create("DEV");
        var details = await sage.ReadOrderDetailAsync(salesOrderNo, ct);
        stepLog.Log("ReadDetails", $"{details.Count} line items for {salesOrderNo}");

        if (details.Count > 0)
        {
            await UpsertOrderItemsAsync(sf, sfOrderId!, pricebookId, details, stepLog, ct);
        }

        return OrchestrationResult.Completed(
            $"Order {salesOrderNo} upserted to Order {sfOrderId} with {details.Count} line items.", sfOrderId);
    }

    private static async Task<string?> ResolveAccountIdAsync(
        SalesforceClient sf, string customerNo, IOrchestrationLogger stepLog, CancellationToken ct)
    {
        var soql = $"SELECT Id FROM Account WHERE Sage_Customer_No__c = '{customerNo}' LIMIT 1";
        var result = await sf.QueryAsync(soql, ct);
        var records = result.GetProperty("records");
        if (records.GetArrayLength() == 0) return null;
        return records[0].GetProperty("Id").GetString();
    }

    private static async Task<string> ResolveStandardPricebookAsync(
        SalesforceClient sf, IOrchestrationLogger stepLog, CancellationToken ct)
    {
        var result = await sf.QueryAsync("SELECT Id FROM Pricebook2 WHERE IsStandard = true LIMIT 1", ct);
        var records = result.GetProperty("records");
        if (records.GetArrayLength() == 0)
            throw new InvalidOperationException("No standard Pricebook2 found in Salesforce.");
        return records[0].GetProperty("Id").GetString()!;
    }

    private async Task UpsertOrderItemsAsync(
        SalesforceClient sf, string sfOrderId, string pricebookId,
        IReadOnlyList<Dictionary<string, object?>> details,
        IOrchestrationLogger stepLog, CancellationToken ct)
    {
        var items = new List<Dictionary<string, object?>>();

        foreach (var detail in details)
        {
            var itemCode = detail.GetValueOrDefault("ItemCode")?.ToString();
            if (string.IsNullOrEmpty(itemCode)) continue;

            var pbeId = await ResolvePricebookEntryAsync(sf, itemCode, pricebookId, ct);
            if (pbeId is null)
            {
                stepLog.LogWarning("PBENotFound",
                    $"No PricebookEntry for ItemCode={itemCode} — skipping line.");
                continue;
            }

            var orderNo = detail.GetValueOrDefault("SalesOrderNo")?.ToString() ?? "";
            var lineKey = detail.GetValueOrDefault("LineKey")?.ToString() ?? "";

            items.Add(new Dictionary<string, object?>
            {
                ["Sage_Line_Key__c"] = $"{orderNo}-{lineKey}",
                ["OrderId"] = sfOrderId,
                ["PricebookEntryId"] = pbeId,
                ["Quantity"] = GetDecimal(detail, "QuantityOrdered") ?? 1,
                ["UnitPrice"] = GetDecimal(detail, "UnitPrice") ?? 0,
                ["Sage_Item_Code__c"] = itemCode,
                ["Sage_Qty_Ordered__c"] = GetDecimal(detail, "QuantityOrdered"),
                ["Sage_Qty_Shipped__c"] = GetDecimal(detail, "QuantityShipped"),
                ["Sage_Qty_Backordered__c"] = GetDecimal(detail, "QuantityBackordered"),
                ["Sage_Unit_Price__c"] = GetDecimal(detail, "UnitPrice"),
                ["Sage_Unit_Cost__c"] = GetDecimal(detail, "UnitCost"),
                ["Sage_Extension_Amt__c"] = GetDecimal(detail, "ExtensionAmt"),
                ["Sage_Migration_Source__c"] = "Sage100",
            });
        }

        if (items.Count == 0) return;

        // Batch in groups of 200 (sObject Collections limit)
        for (var i = 0; i < items.Count; i += 200)
        {
            var batch = items.Skip(i).Take(200).ToList();
            var result = await sf.CompositeUpsertAsync("OrderItem", "Sage_Line_Key__c", batch, ct);

            var failCount = 0;
            foreach (var r in result.EnumerateArray())
            {
                if (!(r.TryGetProperty("success", out var sv) && sv.GetBoolean()))
                    failCount++;
            }
            if (failCount > 0)
                stepLog.LogWarning("OrderItemErrors", $"{failCount}/{batch.Count} OrderItem upserts failed in batch.");
        }

        stepLog.Log("OrderItems", $"{items.Count} OrderItem records upserted");
    }

    private static async Task<string?> ResolvePricebookEntryAsync(
        SalesforceClient sf, string itemCode, string pricebookId, CancellationToken ct)
    {
        var soql = $"SELECT Id FROM PricebookEntry WHERE Product2.Sage_Product_Id__c = '{itemCode}' AND Pricebook2Id = '{pricebookId}' AND IsActive = true LIMIT 1";
        var result = await sf.QueryAsync(soql, ct);
        var records = result.GetProperty("records");
        if (records.GetArrayLength() == 0) return null;
        return records[0].GetProperty("Id").GetString();
    }

    private static Dictionary<string, object?> MapToOrder(
        Dictionary<string, object?> sage, string accountId, string pricebookId)
    {
        var orderDate = sage.GetValueOrDefault("OrderDate");
        string effectiveDate;
        if (orderDate is DateTime dt)
            effectiveDate = dt.ToString("yyyy-MM-dd");
        else if (orderDate is JsonElement je && je.ValueKind == JsonValueKind.String)
            effectiveDate = DateTime.Parse(je.GetString()!).ToString("yyyy-MM-dd");
        else
            effectiveDate = DateTime.UtcNow.ToString("yyyy-MM-dd");

        string? shipDate = null;
        var shipExpire = sage.GetValueOrDefault("ShipExpireDate");
        if (shipExpire is DateTime sdt && sdt.Year > 1900)
            shipDate = sdt.ToString("yyyy-MM-dd");
        else if (shipExpire is JsonElement sje && sje.ValueKind == JsonValueKind.String)
        {
            if (DateTime.TryParse(sje.GetString(), out var parsed) && parsed.Year > 1900)
                shipDate = parsed.ToString("yyyy-MM-dd");
        }

        var totalAmt = (GetDecimal(sage, "TaxableAmt") ?? 0)
                      + (GetDecimal(sage, "NonTaxableAmt") ?? 0)
                      + (GetDecimal(sage, "SalesTaxAmt") ?? 0)
                      + (GetDecimal(sage, "FreightAmt") ?? 0);

        return new Dictionary<string, object?>
        {
            ["Sage_Order_No__c"] = sage.GetValueOrDefault("SalesOrderNo"),
            ["AccountId"] = accountId,
            ["Pricebook2Id"] = pricebookId,
            ["EffectiveDate"] = effectiveDate,
            ["Status"] = "Draft",
            ["Sage_Order_Status__c"] = sage.GetValueOrDefault("OrderStatus"),
            ["Sage_Order_Date__c"] = effectiveDate,
            ["Sage_Ship_Date__c"] = shipDate,
            ["Sage_Terms__c"] = sage.GetValueOrDefault("TermsCode"),
            ["Sage_Salesperson__c"] = sage.GetValueOrDefault("SalespersonNo"),
            ["Sage_Warehouse__c"] = sage.GetValueOrDefault("WarehouseCode"),
            ["Sage_Ship_Method__c"] = sage.GetValueOrDefault("ShipVia"),
            ["Sage_Discount_Amt__c"] = GetDecimal(sage, "DiscountAmt"),
            ["Sage_Freight_Amt__c"] = GetDecimal(sage, "FreightAmt"),
            ["Sage_Tax_Amt__c"] = GetDecimal(sage, "SalesTaxAmt"),
            ["Sage_Order_Total__c"] = totalAmt,
            ["Sage_Migration_Source__c"] = "Sage100",
        };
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
}
