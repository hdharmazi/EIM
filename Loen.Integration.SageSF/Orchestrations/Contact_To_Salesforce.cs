using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM;
using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Salesforce;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Sage AR_CustomerContact → Salesforce Contact UPSERT on Sage_Contact_Ext_Id__c.
/// External ID is composite: CustomerNo-ContactCode.
/// </summary>
public sealed class Contact_To_Salesforce : IOrchestration
{
    private readonly SalesforceClientFactory _sfFactory;

    public Contact_To_Salesforce(SalesforceClientFactory sfFactory) => _sfFactory = sfFactory;

    public async Task<OrchestrationResult> ProcessAsync(
        QueueMessageContract message,
        string connectionString,
        IOrchestrationLogger stepLog,
        CancellationToken ct = default)
    {
        stepLog.Log("Start", $"Contact_To_Salesforce for {message.SourceId}");

        var source = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var contact = MapToContact(source);
        stepLog.Log("MapToContact", $"Mapped {message.SourceId} → Contact");

        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);

        var result = await sf.CompositeUpsertAsync(
            "Contact", "Sage_Contact_Ext_Id__c", [contact], ct);

        var firstResult = result.EnumerateArray().FirstOrDefault();
        var success = firstResult.TryGetProperty("success", out var s) && s.GetBoolean();
        var sfId = firstResult.TryGetProperty("id", out var id) ? id.GetString() : null;

        if (!success)
        {
            var errors = firstResult.TryGetProperty("errors", out var e) ? e.ToString() : "unknown";
            stepLog.LogError("UpsertFailed", errors);
            throw new InvalidOperationException($"Contact upsert failed for {message.SourceId}: {errors}");
        }

        stepLog.Log("UpsertResult", $"Contact {sfId} upserted");
        return OrchestrationResult.Completed(
            $"Contact {message.SourceId} upserted to Contact {sfId}.", sfId);
    }

    private static Dictionary<string, object?> MapToContact(Dictionary<string, object?> sage)
    {
        var customerNo = sage.GetValueOrDefault("CustomerNo")?.ToString() ?? "";
        var contactCode = sage.GetValueOrDefault("ContactCode")?.ToString() ?? "";

        return new Dictionary<string, object?>
        {
            ["Sage_Contact_Ext_Id__c"] = $"{customerNo}-{contactCode}",
            ["LastName"] = sage.GetValueOrDefault("ContactName")?.ToString() is { Length: > 0 } name
                ? name : $"Contact {contactCode}",
            ["Title"] = sage.GetValueOrDefault("ContactTitle"),
            ["Email"] = SanitizeEmail(sage.GetValueOrDefault("EmailAddress")?.ToString()),
            ["Phone"] = sage.GetValueOrDefault("TelephoneNo1"),
            ["Account"] = new Dictionary<string, object?>
            {
                ["attributes"] = new { type = "Account" },
                ["Sage_Customer_No__c"] = customerNo
            },
            ["Sage_Migration_Source__c"] = "Sage100",
        };
    }

    private static readonly System.Text.RegularExpressions.Regex EmailPattern =
        new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string? SanitizeEmail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var first = raw.Split(';', ',')[0].Trim();
        if (string.IsNullOrEmpty(first)) return null;
        return EmailPattern.IsMatch(first) ? first : null;
    }
}
