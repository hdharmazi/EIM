using System.Text.Json;

namespace Loen.Integration.SageSF.Salesforce;

/// <summary>
/// Polls Salesforce for changed records using SOQL on SystemModstamp.
/// Used for SF→Sage direction.
/// </summary>
public sealed class SalesforceReader
{
    private readonly SalesforceClientFactory _sfFactory;

    public SalesforceReader(SalesforceClientFactory sfFactory) => _sfFactory = sfFactory;

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadAccountDeltaAsync(
        DateTime watermark, CancellationToken ct = default)
    {
        var soql = $"""
            SELECT Id, Name, Phone, Fax, Website,
                   BillingStreet, BillingCity, BillingState, BillingPostalCode, BillingCountry,
                   Sage_Customer_No__c, Sage_Customer_Status__c, Sage_Customer_Type__c,
                   Sage_Terms__c, Sage_Price_Level__c, Sage_Credit_Limit__c,
                   Sage_Salesperson__c, Sage_Primary_Warehouse__c, Sage_Tax_Schedule__c,
                   Sage_Email__c, Sage_Migration_Source__c,
                   SystemModstamp
            FROM Account
            WHERE SystemModstamp > {watermark:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}
              AND Sage_Customer_No__c != null
            ORDER BY SystemModstamp ASC
            """;

        return await QueryToListAsync(soql, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadContactDeltaAsync(
        DateTime watermark, CancellationToken ct = default)
    {
        var soql = $"""
            SELECT Id, FirstName, LastName, Title, Email, Phone,
                   Sage_Contact_Ext_Id__c, Sage_Contact_Code__c, Sage_Migration_Source__c,
                   Account.Sage_Customer_No__c,
                   SystemModstamp
            FROM Contact
            WHERE SystemModstamp > {watermark:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}
              AND Sage_Contact_Ext_Id__c != null
            ORDER BY SystemModstamp ASC
            """;

        return await QueryToListAsync(soql, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadProductDeltaAsync(
        DateTime watermark, CancellationToken ct = default)
    {
        var soql = $"""
            SELECT Id, Name, ProductCode, Family, IsActive,
                   Sage_Product_Id__c, Sage_Category1__c, Sage_Category2__c,
                   Sage_Category3__c, Sage_Category4__c, Sage_UOM__c,
                   Sage_Migration_Source__c,
                   SystemModstamp
            FROM Product2
            WHERE SystemModstamp > {watermark:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}
              AND Sage_Product_Id__c != null
            ORDER BY SystemModstamp ASC
            """;

        return await QueryToListAsync(soql, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadApprovedCustomerRequestsAsync(
        CancellationToken ct = default)
    {
        const string soql = """
            SELECT Id, Name, Phone, BillingStreet, BillingCity, BillingState, BillingPostalCode, BillingCountry,
                   Sage_Requested_Terms__c, Sage_Tax_Status__c, Sage_Request_Notes__c,
                   Sage_Salesperson__c, Sage_Price_Level__c, Sage_Primary_Warehouse__c,
                   Sage_Credit_Limit__c, Sage_Customer_Request__c
            FROM Account
            WHERE Sage_Customer_Request__c = 'Approved'
              AND Sage_Customer_No__c = null
            ORDER BY CreatedDate ASC
            """;

        return await QueryToListAsync(soql, ct);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadDeletedAsync(
        string objectName, DateTime since, CancellationToken ct = default)
    {
        var soql = $"""
            SELECT Id FROM {objectName}
            WHERE IsDeleted = true
              AND SystemModstamp > {since:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}
            """;

        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);
        var result = await sf.QueryAllAsync(soql, ct);
        return ParseRecords(result);
    }

    public async Task<IReadOnlyList<Dictionary<string, object?>>> ReadRawSoqlAsync(
        string soql, CancellationToken ct = default)
    {
        return await QueryToListAsync(soql, ct);
    }

    private async Task<IReadOnlyList<Dictionary<string, object?>>> QueryToListAsync(
        string soql, CancellationToken ct)
    {
        using var sf = _sfFactory.Create("DEV");
        await sf.AuthenticateAsync(ct);
        var result = await sf.QueryAsync(soql, ct);
        return ParseRecords(result);
    }

    private static IReadOnlyList<Dictionary<string, object?>> ParseRecords(JsonElement result)
    {
        var records = result.GetProperty("records");
        var list = new List<Dictionary<string, object?>>();

        foreach (var record in records.EnumerateArray())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in record.EnumerateObject())
            {
                if (prop.Name == "attributes") continue;

                if (prop.Value.ValueKind == JsonValueKind.Object && prop.Name != "attributes")
                {
                    foreach (var nested in prop.Value.EnumerateObject())
                    {
                        if (nested.Name == "attributes") continue;
                        row[$"{prop.Name}.{nested.Name}"] = JsonElementToObject(nested.Value);
                    }
                }
                else
                {
                    row[prop.Name] = JsonElementToObject(prop.Value);
                }
            }
            list.Add(row);
        }

        return list;
    }

    private static object? JsonElementToObject(JsonElement el) =>
        el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetDecimal(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => el.ToString()
        };
}
