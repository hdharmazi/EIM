using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Sage.BOI;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Salesforce Account → Sage AR_Customer (reverse direction).
/// When BOI is active, writes SF-owned fields (phone, fax, email, website) via BOI.
/// When BOI is off, logs the intended change for manual review.
/// </summary>
public sealed class Account_To_Sage : IOrchestration
{
    private readonly SageBoiConfig? _boiConfig;
    private readonly ILogger<Account_To_Sage>? _logger;
    private readonly string? _verifyConnectionString;

    public Account_To_Sage() { }

    public Account_To_Sage(SageBoiConfig boiConfig, string verifyConnectionString, ILogger<Account_To_Sage> logger)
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
        stepLog.Log("Start", $"Account_To_Sage for {message.SourceId}");

        var source = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var customerNo = source.GetValueOrDefault("Sage_Customer_No__c")?.ToString();
        if (string.IsNullOrEmpty(customerNo))
        {
            stepLog.LogError("NoCustomerNo", "Sage_Customer_No__c missing from Account payload");
            throw new InvalidOperationException("Cannot write to Sage: Sage_Customer_No__c is missing.");
        }

        var boiFields = new Dictionary<string, string?>
        {
            ["TelephoneNo"] = source.GetValueOrDefault("Phone")?.ToString(),
            ["FaxNo"] = source.GetValueOrDefault("Fax")?.ToString(),
            ["URLAddress"] = source.GetValueOrDefault("Website")?.ToString(),
            ["EmailAddress"] = source.GetValueOrDefault("Sage_Email__c")?.ToString(),
        };

        stepLog.Log("MappedFields", $"SF→Sage fields for {customerNo}: {string.Join(", ", boiFields.Keys)}");

        if (_boiConfig is null || _logger is null || _verifyConnectionString is null)
        {
            stepLog.Log("BoiOff", "BOI not configured — change logged only.");
            return OrchestrationResult.Completed(
                $"Account {message.SourceId} (CustomerNo={customerNo}) logged (BOI off).", customerNo);
        }

        using var session = SageBoiSession.Connect(
            _boiConfig.HomePath, _boiConfig.CompanyCode, _boiConfig.Username, _boiConfig.Password, _logger);
        using var writer = new SageBoiWriter(session, _verifyConnectionString, _logger);

        var result = writer.UpdateCustomer(customerNo, boiFields);
        if (!result.IsSuccess)
        {
            stepLog.LogError("BoiWriteFailed", result.ErrorMessage ?? "unknown");
            throw new InvalidOperationException($"BOI write failed for CustomerNo={customerNo}: {result.ErrorMessage}");
        }

        stepLog.Log("BoiWrite", $"BOI update succeeded for CustomerNo={customerNo}");
        return OrchestrationResult.Completed(
            $"Account {message.SourceId} written to Sage AR_Customer {customerNo} via BOI.", customerNo);
    }
}
