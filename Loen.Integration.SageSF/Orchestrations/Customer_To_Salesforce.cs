using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM;
using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Salesforce;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Sage AR_Customer → Salesforce Account UPSERT on Sage_Customer_No__c.
/// </summary>
public sealed class Customer_To_Salesforce : IOrchestration
{
    private readonly SalesforceClientFactory _sfFactory;

    public Customer_To_Salesforce(SalesforceClientFactory sfFactory) => _sfFactory = sfFactory;

    public async Task<OrchestrationResult> ProcessAsync(
        QueueMessageContract message,
        string connectionString,
        IOrchestrationLogger stepLog,
        CancellationToken ct = default)
    {
        stepLog.Log("Start", $"Customer_To_Salesforce for {message.SourceId}");

        var source = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var account = MapToAccount(source);
        stepLog.Log("MapToAccount", $"Mapped {message.SourceId} → Account");

        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);

        var result = await sf.CompositeUpsertAsync(
            "Account", "Sage_Customer_No__c", [account], ct);

        var firstResult = result.EnumerateArray().FirstOrDefault();
        var success = firstResult.TryGetProperty("success", out var s) && s.GetBoolean();
        var sfId = firstResult.TryGetProperty("id", out var id) ? id.GetString() : null;

        if (!success)
        {
            var errors = firstResult.TryGetProperty("errors", out var e) ? e.ToString() : "unknown";
            stepLog.LogError("UpsertFailed", errors);
            throw new InvalidOperationException($"Account upsert failed for {message.SourceId}: {errors}");
        }

        stepLog.Log("UpsertResult", $"Account {sfId} upserted");
        return OrchestrationResult.Completed(
            $"Customer {message.SourceId} upserted to Account {sfId}.", sfId);
    }

    private static Dictionary<string, object?> MapToAccount(Dictionary<string, object?> sage)
    {
        return new Dictionary<string, object?>
        {
            ["Sage_Customer_No__c"] = sage.GetValueOrDefault("CustomerNo"),
            ["Name"] = sage.GetValueOrDefault("CustomerName")?.ToString() is { Length: > 0 } name
                ? name : $"Customer {sage.GetValueOrDefault("CustomerNo")}",
            ["BillingStreet"] = JoinAddress(
                sage.GetValueOrDefault("AddressLine1")?.ToString(),
                sage.GetValueOrDefault("AddressLine2")?.ToString()),
            ["BillingCity"] = sage.GetValueOrDefault("City"),
            ["BillingStateCode"] = sage.GetValueOrDefault("State"),
            ["BillingPostalCode"] = sage.GetValueOrDefault("ZipCode"),
            ["BillingCountryCode"] = ToIsoCountry(sage.GetValueOrDefault("CountryCode")?.ToString()),
            ["Phone"] = sage.GetValueOrDefault("TelephoneNo"),
            ["Fax"] = sage.GetValueOrDefault("FaxNo"),
            ["Sage_Email__c"] = FirstEmail(sage.GetValueOrDefault("EmailAddress")?.ToString()),
            ["Website"] = sage.GetValueOrDefault("URLAddress"),
            ["Sage_Customer_Type__c"] = sage.GetValueOrDefault("CustomerType"),
            ["Sage_Price_Level__c"] = sage.GetValueOrDefault("PriceLevel"),
            ["Sage_Salesperson__c"] = sage.GetValueOrDefault("SalespersonNo"),
            ["Sage_Terms__c"] = sage.GetValueOrDefault("TermsCode"),
            ["Sage_Credit_Limit__c"] = sage.GetValueOrDefault("CreditLimit"),
            ["Sage_Tax_Schedule__c"] = sage.GetValueOrDefault("TaxSchedule"),
            ["Sage_Primary_Warehouse__c"] = sage.GetValueOrDefault("PrimaryShipToCode"),
            ["Sage_Customer_Status__c"] = sage.GetValueOrDefault("CustomerStatus"),
            ["Sage_Migration_Source__c"] = "Sage100",
        };
    }

    private static string? JoinAddress(string? line1, string? line2)
    {
        var parts = new[] { line1, line2 }.Where(s => !string.IsNullOrWhiteSpace(s));
        var joined = string.Join("\n", parts);
        return string.IsNullOrEmpty(joined) ? null : joined;
    }

    private static readonly Dictionary<string, string> CountryMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USA"] = "US", ["CAN"] = "CA", ["MEX"] = "MX",
        ["US"] = "US", ["CA"] = "CA", ["MX"] = "MX",
    };

    private static string? ToIsoCountry(string? sageCode)
    {
        if (string.IsNullOrWhiteSpace(sageCode)) return null;
        return CountryMap.TryGetValue(sageCode.Trim(), out var iso) ? iso : sageCode.Trim();
    }

    private static readonly System.Text.RegularExpressions.Regex EmailPattern =
        new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string? FirstEmail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var first = raw.Split(';', ',')[0].Trim();
        if (string.IsNullOrEmpty(first)) return null;
        return EmailPattern.IsMatch(first) ? first : null;
    }
}
