using ARM.Integration.EIM.Orchestration;
using Loen.Integration.SageSF.Sage;
using Loen.Integration.SageSF.Sage.BOI;
using Loen.Integration.SageSF.Salesforce;
using Microsoft.Extensions.Logging;

namespace Loen.Integration.SageSF.Orchestrations;

/// <summary>
/// Registry of Sage↔Salesforce orchestrations, keyed by message Type.
/// Merged with Wilson's registry when the dashboard reprocesses messages.
/// </summary>
public static class SageSFOrchestrationRegistry
{
    public static IReadOnlyDictionary<string, IOrchestration> Create(
        SalesforceClientFactory sfFactory, SageReaderFactory sageReaderFactory,
        SageBoiConfig? boiConfig = null, string? boiVerifyConnectionString = null,
        ILoggerFactory? loggerFactory = null)
    {
        var dict = new Dictionary<string, IOrchestration>(StringComparer.OrdinalIgnoreCase)
        {
            ["Customer_To_Salesforce"] = new Customer_To_Salesforce(sfFactory),
            ["Contact_To_Salesforce"] = new Contact_To_Salesforce(sfFactory),
            ["Item_To_Salesforce"] = new Item_To_Salesforce(sfFactory),
            ["Order_To_Salesforce"] = new Order_To_Salesforce(sfFactory, sageReaderFactory),
            ["ShipTo_To_Salesforce"] = new ShipTo_To_Salesforce(sfFactory),
            ["Invoice_To_Salesforce"] = new Invoice_To_Salesforce(sfFactory),
            ["Item_To_Sage"] = new Item_To_Sage(),
        };

        if (boiConfig is not null && boiVerifyConnectionString is not null && loggerFactory is not null)
        {
            dict["Account_To_Sage"] = new Account_To_Sage(
                boiConfig, boiVerifyConnectionString, loggerFactory.CreateLogger<Account_To_Sage>());
            dict["Contact_To_Sage"] = new Contact_To_Sage(
                boiConfig, boiVerifyConnectionString, loggerFactory.CreateLogger<Contact_To_Sage>());
            dict["NewCustomer_To_Sage"] = new NewCustomer_To_Sage(
                sfFactory, boiConfig, boiVerifyConnectionString, loggerFactory.CreateLogger<NewCustomer_To_Sage>());
        }
        else
        {
            dict["Account_To_Sage"] = new Account_To_Sage();
            dict["Contact_To_Sage"] = new Contact_To_Sage();
            dict["NewCustomer_To_Sage"] = new NewCustomer_To_Sage(sfFactory);
        }

        return dict;
    }
}
