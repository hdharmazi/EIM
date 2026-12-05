using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Salesforce;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Sage SO_InvoiceHeader → Salesforce Sage_Invoice__c UPSERT on Sage_Invoice_No__c.
/// Live sync only — no historical bulk load.
/// </summary>
public sealed class Invoice_To_Salesforce : IOrchestration
{
    private readonly SalesforceClientFactory _sfFactory;

    public Invoice_To_Salesforce(SalesforceClientFactory sfFactory) => _sfFactory = sfFactory;

    public async Task<OrchestrationResult> ProcessAsync(
        QueueMessageContract message,
        string connectionString,
        IOrchestrationLogger stepLog,
        CancellationToken ct = default)
    {
        stepLog.Log("Start", $"Invoice_To_Salesforce for {message.SourceId}");

        var source = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var customerNo = source.GetValueOrDefault("CustomerNo")?.ToString() ?? "";

        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);

        var accountId = await ResolveAccountIdAsync(sf, customerNo, ct);
        if (accountId is null)
        {
            stepLog.LogError("AccountNotFound", $"No Account for CustomerNo={customerNo}");
            throw new InvalidOperationException($"Account not found for CustomerNo={customerNo}.");
        }

        var invoice = MapToInvoice(source, accountId);
        stepLog.Log("MapToInvoice", $"Mapped {message.SourceId} → Sage_Invoice__c");

        var result = await sf.CompositeUpsertAsync(
            "Sage_Invoice__c", "Sage_Invoice_No__c", [invoice], ct);

        var firstResult = result.EnumerateArray().FirstOrDefault();
        var success = firstResult.TryGetProperty("success", out var s) && s.GetBoolean();
        var sfId = firstResult.TryGetProperty("id", out var id) ? id.GetString() : null;

        if (!success)
        {
            var errors = firstResult.TryGetProperty("errors", out var e) ? e.ToString() : "unknown";
            stepLog.LogError("UpsertFailed", errors);
            throw new InvalidOperationException($"Invoice upsert failed for {message.SourceId}: {errors}");
        }

        stepLog.Log("UpsertResult", $"Sage_Invoice__c {sfId} upserted");
        return OrchestrationResult.Completed(
            $"Invoice {message.SourceId} upserted to Sage_Invoice__c {sfId}.", sfId);
    }

    private static async Task<string?> ResolveAccountIdAsync(
        SalesforceClient sf, string customerNo, CancellationToken ct)
    {
        var soql = $"SELECT Id FROM Account WHERE Sage_Customer_No__c = '{customerNo}' LIMIT 1";
        var result = await sf.QueryAsync(soql, ct);
        var records = result.GetProperty("records");
        if (records.GetArrayLength() == 0) return null;
        return records[0].GetProperty("Id").GetString();
    }

    private static Dictionary<string, object?> MapToInvoice(
        Dictionary<string, object?> sage, string accountId)
    {
        string? invoiceDate = null;
        var invDateVal = sage.GetValueOrDefault("InvoiceDate");
        if (invDateVal is DateTime dt)
            invoiceDate = dt.ToString("yyyy-MM-dd");
        else if (invDateVal is JsonElement je && je.ValueKind == JsonValueKind.String)
            if (DateTime.TryParse(je.GetString(), out var parsed))
                invoiceDate = parsed.ToString("yyyy-MM-dd");

        var totalAmt = (GetDecimal(sage, "TaxableAmt") ?? 0)
                      + (GetDecimal(sage, "NonTaxableAmt") ?? 0)
                      + (GetDecimal(sage, "SalesTaxAmt") ?? 0)
                      + (GetDecimal(sage, "FreightAmt") ?? 0);

        return new Dictionary<string, object?>
        {
            ["Sage_Invoice_No__c"] = sage.GetValueOrDefault("InvoiceNo"),
            ["Name"] = $"INV-{sage.GetValueOrDefault("InvoiceNo")}",
            ["Account__c"] = accountId,
            ["Invoice_Date__c"] = invoiceDate,
            ["Invoice_Type__c"] = sage.GetValueOrDefault("InvoiceType"),
            ["Sales_Order_No__c"] = sage.GetValueOrDefault("SalesOrderNo"),
            ["Terms_Code__c"] = sage.GetValueOrDefault("TermsCode"),
            ["Salesperson__c"] = sage.GetValueOrDefault("SalespersonNo"),
            ["Taxable_Amt__c"] = GetDecimal(sage, "TaxableAmt"),
            ["Non_Taxable_Amt__c"] = GetDecimal(sage, "NonTaxableAmt"),
            ["Tax_Amt__c"] = GetDecimal(sage, "SalesTaxAmt"),
            ["Discount_Amt__c"] = GetDecimal(sage, "DiscountAmt"),
            ["Freight_Amt__c"] = GetDecimal(sage, "FreightAmt"),
            ["Deposit_Amt__c"] = GetDecimal(sage, "DepositAmt"),
            ["Total_Amt__c"] = totalAmt,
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
