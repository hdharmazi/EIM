using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Sage.BOI;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Salesforce Contact → Sage AR_CustomerContact (reverse direction).
/// When BOI is active, writes contact fields via BOI.
/// </summary>
public sealed class Contact_To_Sage : IOrchestration
{
    private readonly SageBoiConfig? _boiConfig;
    private readonly ILogger<Contact_To_Sage>? _logger;
    private readonly string? _verifyConnectionString;

    public Contact_To_Sage() { }

    public Contact_To_Sage(SageBoiConfig boiConfig, string verifyConnectionString, ILogger<Contact_To_Sage> logger)
    {
        _boiConfig = boiConfig;
        _verifyConnectionString = verifyConnectionString;
        _logger = logger;
    }

    public async Task<OrchestrationResult> ProcessAsync(
        QueueMessageContract message,
        string connectionString,
        IOrchestrationLogger stepLog,
        CancellationToken ct = default)
    {
        stepLog.Log("Start", $"Contact_To_Sage for {message.SourceId}");

        var source = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var extId = source.GetValueOrDefault("Sage_Contact_Ext_Id__c")?.ToString();
        if (string.IsNullOrEmpty(extId))
        {
            stepLog.LogError("NoExtId", "Sage_Contact_Ext_Id__c missing from Contact payload");
            throw new InvalidOperationException("Cannot write to Sage: Sage_Contact_Ext_Id__c is missing.");
        }

        var parts = extId.Split('-', 2);
        var customerNo = parts.Length > 0 ? parts[0] : "";
        var contactCode = parts.Length > 1 ? parts[1] : "";

        var boiFields = new Dictionary<string, string?>
        {
            ["ContactName"] = $"{source.GetValueOrDefault("FirstName")} {source.GetValueOrDefault("LastName")}".Trim(),
            ["ContactTitle"] = source.GetValueOrDefault("Title")?.ToString(),
            ["EmailAddress"] = source.GetValueOrDefault("Email")?.ToString(),
            ["TelephoneNo1"] = source.GetValueOrDefault("Phone")?.ToString(),
        };

        stepLog.Log("MappedFields", $"SF→Sage fields for {extId}: {string.Join(", ", boiFields.Keys)}");

        if (_boiConfig is null || _logger is null || _verifyConnectionString is null)
        {
            stepLog.Log("BoiOff", "BOI not configured — change logged only.");
            return OrchestrationResult.Completed(
                $"Contact {message.SourceId} (ExtId={extId}) logged (BOI off).", extId);
        }

        using var session = SageBoiSession.Connect(
            _boiConfig.HomePath, _boiConfig.CompanyCode, _boiConfig.Username, _boiConfig.Password, _logger);
        using var writer = new SageBoiWriter(session, _verifyConnectionString, _logger);

        var result = writer.UpdateContact(customerNo, contactCode, boiFields);
        if (!result.IsSuccess)
        {
            stepLog.LogError("BoiWriteFailed", result.ErrorMessage ?? "unknown");
            throw new InvalidOperationException($"BOI write failed for {extId}: {result.ErrorMessage}");
        }

        stepLog.Log("BoiWrite", $"BOI update succeeded for {extId}");
        return OrchestrationResult.Completed(
            $"Contact {message.SourceId} written to Sage AR_CustomerContact {extId} via BOI.", extId);
    }
}
