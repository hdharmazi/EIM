using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Salesforce;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Sage SO_ShipToAddress → Salesforce Sage_Ship_To__c UPSERT on Sage_Ship_To_Key__c.
/// Key = "{CustomerNo}-{ShipToCode}".
/// </summary>
public sealed class ShipTo_To_Salesforce : IOrchestration
{
    private readonly SalesforceClientFactory _sfFactory;

    public ShipTo_To_Salesforce(SalesforceClientFactory sfFactory) => _sfFactory = sfFactory;

    public async Task<OrchestrationResult> ProcessAsync(
        QueueMessageContract message,
        string connectionString,
        IOrchestrationLogger stepLog,
        CancellationToken ct = default)
    {
        stepLog.Log("Start", $"ShipTo_To_Salesforce for {message.SourceId}");

        var source = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var customerNo = source.GetValueOrDefault("CustomerNo")?.ToString() ?? "";
        var shipToCode = source.GetValueOrDefault("ShipToCode")?.ToString() ?? "";

        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);

        var accountId = await ResolveAccountIdAsync(sf, customerNo, ct);
        if (accountId is null)
        {
            stepLog.LogError("AccountNotFound", $"No Account for CustomerNo={customerNo}");
            throw new InvalidOperationException($"Account not found for CustomerNo={customerNo}.");
        }

        var shipTo = MapToShipTo(source, accountId);
        stepLog.Log("MapToShipTo", $"Mapped {message.SourceId} → Sage_Ship_To__c");

        var result = await sf.CompositeUpsertAsync(
            "Sage_Ship_To__c", "Sage_Ship_To_Key__c", [shipTo], ct);

        var firstResult = result.EnumerateArray().FirstOrDefault();
        var success = firstResult.TryGetProperty("success", out var s) && s.GetBoolean();
        var sfId = firstResult.TryGetProperty("id", out var id) ? id.GetString() : null;

        if (!success)
        {
            var errors = firstResult.TryGetProperty("errors", out var e) ? e.ToString() : "unknown";
            stepLog.LogError("UpsertFailed", errors);
            throw new InvalidOperationException($"Ship-to upsert failed for {message.SourceId}: {errors}");
        }

        stepLog.Log("UpsertResult", $"Sage_Ship_To__c {sfId} upserted");
        return OrchestrationResult.Completed(
            $"Ship-to {message.SourceId} upserted to Sage_Ship_To__c {sfId}.", sfId);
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

    private static Dictionary<string, object?> MapToShipTo(
        Dictionary<string, object?> sage, string accountId)
    {
        var customerNo = sage.GetValueOrDefault("CustomerNo")?.ToString() ?? "";
        var shipToCode = sage.GetValueOrDefault("ShipToCode")?.ToString() ?? "";

        var street = JoinAddress(
            sage.GetValueOrDefault("ShipToAddress1")?.ToString(),
            sage.GetValueOrDefault("ShipToAddress2")?.ToString(),
            sage.GetValueOrDefault("ShipToAddress3")?.ToString());

        return new Dictionary<string, object?>
        {
            ["Sage_Ship_To_Key__c"] = $"{customerNo}-{shipToCode}",
            ["Name"] = sage.GetValueOrDefault("ShipToName")?.ToString() is { Length: > 0 } name
                ? name : $"{customerNo} {shipToCode}",
            ["Ship_To_Code__c"] = shipToCode,
            ["Account__c"] = accountId,
            ["Street__c"] = street,
            ["City__c"] = sage.GetValueOrDefault("ShipToCity"),
            ["State__c"] = sage.GetValueOrDefault("ShipToState"),
            ["Postal_Code__c"] = sage.GetValueOrDefault("ShipToZipCode"),
            ["Country__c"] = sage.GetValueOrDefault("ShipToCountryCode"),
            ["Phone__c"] = sage.GetValueOrDefault("TelephoneNo"),
            ["Sage_Migration_Source__c"] = "Sage100",
        };
    }

    private static string? JoinAddress(params string?[] parts)
    {
        var joined = string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        return string.IsNullOrEmpty(joined) ? null : joined;
    }
}
