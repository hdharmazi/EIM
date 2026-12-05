using ARM.Integration.Core.Helpers;
using ARM.Integration.Core.Model;
using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Sage.BOI;
using Loen.Integration.SageSF.Salesforce;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// §8a: Creates a new customer in Sage from an approved Salesforce prospect.
/// When BOI is active: creates AR_Customer + AR_CustomerContact via BOI,
/// writes back Sage_Customer_No__c, sets request status to Created.
/// When BOI is off: logs the request for manual fallback (AR creates in Sage by hand).
/// </summary>
public sealed class NewCustomer_To_Sage : IOrchestration
{
    private readonly SalesforceClientFactory _sfFactory;
    private readonly SageBoiConfig? _boiConfig;
    private readonly ILogger<NewCustomer_To_Sage>? _logger;
    private readonly string? _verifyConnectionString;

    public NewCustomer_To_Sage(SalesforceClientFactory sfFactory)
    {
        _sfFactory = sfFactory;
    }

    public NewCustomer_To_Sage(
        SalesforceClientFactory sfFactory,
        SageBoiConfig boiConfig,
        string verifyConnectionString,
        ILogger<NewCustomer_To_Sage> logger)
    {
        _sfFactory = sfFactory;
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
        stepLog.Log("Start", $"NewCustomer_To_Sage for {message.SourceId}");

        var source = JsonSerializer.Deserialize<Dictionary<string, object?>>(message.Payload)
            ?? throw new JsonException("Payload is null.");

        var sfAccountId = source.GetValueOrDefault("Id")?.ToString()
            ?? throw new InvalidOperationException("Account Id missing from payload.");
        var accountName = source.GetValueOrDefault("Name")?.ToString() ?? "";
        var billingZip = source.GetValueOrDefault("BillingPostalCode")?.ToString() ?? "";

        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);

        // 1. Duplicate guard: check for existing Account with same Name + BillingPostalCode that already has a Sage number
        var duplicateId = await CheckDuplicateAsync(sf, accountName, billingZip, sfAccountId, stepLog, ct);
        if (duplicateId is not null)
        {
            await UpdateRequestStatusAsync(sf, sfAccountId, "Failed",
                $"Possible duplicate: Account {duplicateId} has the same name and postal code with an existing Sage number. Review before creating.",
                ct);
            stepLog.LogWarning("DuplicateGuard",
                $"Possible duplicate with {duplicateId} — request held for review.");
            return OrchestrationResult.Completed(
                $"NewCustomer request for {sfAccountId} held — possible duplicate with {duplicateId}.", sfAccountId);
        }

        // 2. BOI off (default) → manual fallback
        if (_boiConfig is null || _logger is null || _verifyConnectionString is null)
        {
            stepLog.Log("BoiOff",
                "BOI not configured — approved request logged for manual creation by AR.");
            return OrchestrationResult.Completed(
                $"NewCustomer request for Account {sfAccountId} ({accountName}) approved. BOI is off — AR creates customer in Sage manually, then enters the number on the Account.",
                sfAccountId);
        }

        // 3. BOI active → create customer in Sage
        stepLog.Log("BoiCreate", $"Creating customer in Sage via BOI for {accountName}");

        await UpdateRequestStatusAsync(sf, sfAccountId, "Creating", null, ct);

        var boiResult = CreateCustomerViaBoi(source, stepLog);
        if (!boiResult.IsSuccess)
        {
            await UpdateRequestStatusAsync(sf, sfAccountId, "Failed", boiResult.ErrorMessage, ct);
            stepLog.LogError("BoiCreateFailed", boiResult.ErrorMessage ?? "unknown");
            throw new InvalidOperationException(
                $"BOI customer creation failed for {sfAccountId}: {boiResult.ErrorMessage}");
        }

        var newCustomerNo = boiResult.SageKey;
        stepLog.Log("BoiSuccess", $"Sage assigned CustomerNo={newCustomerNo}");

        // 4. Write back Sage_Customer_No__c and set status to Created
        await sf.PatchAsync("Account", sfAccountId, new Dictionary<string, object?>
        {
            ["Sage_Customer_No__c"] = newCustomerNo,
            ["Sage_Customer_Request__c"] = "Created",
            ["Sage_Request_Message__c"] = $"Created in Sage as {newCustomerNo}",
            ["Sage_Migration_Source__c"] = "Sage100",
        }, ct);

        stepLog.Log("WriteBack", $"Wrote Sage_Customer_No__c={newCustomerNo} to Account {sfAccountId}");

        return OrchestrationResult.Completed(
            $"NewCustomer {sfAccountId} ({accountName}) created in Sage as {newCustomerNo}.", newCustomerNo);
    }

    private BoiWriteResult CreateCustomerViaBoi(
        Dictionary<string, object?> source, IOrchestrationLogger stepLog)
    {
        try
        {
            using var session = SageBoiSession.Connect(
                _boiConfig!.HomePath, _boiConfig.CompanyCode, _boiConfig.Username, _boiConfig.Password, _logger!);
            using var writer = new SageBoiWriter(session, _verifyConnectionString!, _logger!);

            return writer.CreateCustomer(new Dictionary<string, string?>
            {
                ["CustomerName"] = source.GetValueOrDefault("Name")?.ToString(),
                ["AddressLine1"] = source.GetValueOrDefault("BillingStreet")?.ToString(),
                ["City"] = source.GetValueOrDefault("BillingCity")?.ToString(),
                ["State"] = source.GetValueOrDefault("BillingState")?.ToString(),
                ["ZipCode"] = source.GetValueOrDefault("BillingPostalCode")?.ToString(),
                ["CountryCode"] = source.GetValueOrDefault("BillingCountry")?.ToString(),
                ["TelephoneNo"] = source.GetValueOrDefault("Phone")?.ToString(),
                ["TermsCode"] = source.GetValueOrDefault("Sage_Requested_Terms__c")?.ToString(),
                ["TaxSchedule"] = source.GetValueOrDefault("Sage_Tax_Schedule__c")?.ToString(),
                ["SalespersonNo"] = source.GetValueOrDefault("Sage_Salesperson__c")?.ToString(),
                ["PriceLevel"] = source.GetValueOrDefault("Sage_Price_Level__c")?.ToString(),
                ["DefaultWarehouseCode"] = source.GetValueOrDefault("Sage_Primary_Warehouse__c")?.ToString(),
                ["CreditLimit"] = source.GetValueOrDefault("Sage_Credit_Limit__c")?.ToString(),
                ["Comment"] = source.GetValueOrDefault("Sage_Request_Notes__c")?.ToString(),
            });
        }
        catch (Exception ex)
        {
            return BoiWriteResult.Failed($"BOI exception: {ex.Message}");
        }
    }

    private static async Task<string?> CheckDuplicateAsync(
        SalesforceClient sf, string name, string postalCode, string excludeId,
        IOrchestrationLogger stepLog, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(name)) return null;

        var escapedName = name.Replace("'", "\\'");
        var soql = $"SELECT Id, Sage_Customer_No__c FROM Account " +
                   $"WHERE Name = '{escapedName}' " +
                   $"AND BillingPostalCode = '{postalCode}' " +
                   $"AND Sage_Customer_No__c != null " +
                   $"AND Id != '{excludeId}' LIMIT 1";

        var result = await sf.QueryAsync(soql, ct);
        var records = result.GetProperty("records");
        if (records.GetArrayLength() == 0) return null;

        var matchId = records[0].GetProperty("Id").GetString();
        var matchSageNo = records[0].GetProperty("Sage_Customer_No__c").GetString();
        stepLog.LogWarning("DuplicateCheck",
            $"Found existing Account {matchId} (Sage #{matchSageNo}) with same Name+ZIP.");
        return matchId;
    }

    private static async Task UpdateRequestStatusAsync(
        SalesforceClient sf, string accountId, string status, string? message, CancellationToken ct)
    {
        var fields = new Dictionary<string, object?>
        {
            ["Sage_Customer_Request__c"] = status,
        };
        if (message is not null)
            fields["Sage_Request_Message__c"] = message;

        await sf.PatchAsync("Account", accountId, fields, ct);
    }
}
