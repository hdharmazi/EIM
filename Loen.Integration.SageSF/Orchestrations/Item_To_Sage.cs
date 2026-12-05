using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM.Orchestration;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Salesforce Product2 → Sage CI_Item (reverse direction).
/// Per ownership rules, all Item fields are Sage-owned (read-only in SF).
/// This orchestration logs changes but does not write back — no SF-owned Item fields exist.
/// </summary>
public sealed class Item_To_Sage : IOrchestration
{
    public Task<OrchestrationResult> ProcessAsync(
        QueueMessageContract message,
        string connectionString,
        IOrchestrationLogger stepLog,
        CancellationToken ct = default)
    {
        stepLog.Log("Start", $"Item_To_Sage for {message.SourceId}");

        var source = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var itemCode = source.GetValueOrDefault("Sage_Product_Id__c")?.ToString();
        if (string.IsNullOrEmpty(itemCode))
        {
            stepLog.LogError("NoItemCode", "Sage_Product_Id__c missing from Product2 payload");
            throw new InvalidOperationException("Cannot write to Sage: Sage_Product_Id__c is missing.");
        }

        stepLog.Log("Info", $"Item {itemCode}: all fields are Sage-owned — no write-back.");

        return Task.FromResult(OrchestrationResult.Completed(
            $"Product2 {message.SourceId} (ItemCode={itemCode}) — no SF-owned fields to write back.",
            itemCode));
    }
}
