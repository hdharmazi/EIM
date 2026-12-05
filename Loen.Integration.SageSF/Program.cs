using ARM.Integration.EIM.Retry;
using Loen.Integration.SageSF.Orchestrations;
using Loen.Integration.SageSF.Resilience;
using Loen.Integration.SageSF.Sage;
using Loen.Integration.SageSF.Sage.BOI;
using Loen.Integration.SageSF.Salesforce;
using Loen.Integration.SageSF.Sync;
using Loen.Integration.SageSF.Worker;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "Loen Sage-Salesforce Integration";
});

builder.Services.AddSingleton<SyncLinkRepository>();
builder.Services.AddSingleton<HashCalculator>();
builder.Services.AddSingleton<SageReaderFactory>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<SalesforceClientFactory>();
builder.Services.AddSingleton<SalesforceReader>();
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var boiSection = config.GetSection("Sage:BOI");
    SageBoiConfig? boiConfig = null;
    string? boiVerifyConnStr = null;

    if (boiSection.Exists() && boiSection.GetValue("Mode", "off") != "off")
    {
        boiConfig = new SageBoiConfig
        {
            HomePath = boiSection["HomePath"] ?? @"C:\Sage\Sage 100 Standard\MAS90",
            CompanyCode = boiSection["CompanyCode"] ?? "TST",
            Username = boiSection["Username"] ?? "",
            Password = boiSection["Password"] ?? "",
        };
        boiVerifyConnStr = config.GetConnectionString("Sage_DEV");
    }

    return SageSFOrchestrationRegistry.Create(
        sp.GetRequiredService<SalesforceClientFactory>(),
        sp.GetRequiredService<SageReaderFactory>(),
        boiConfig, boiVerifyConnStr,
        sp.GetRequiredService<ILoggerFactory>());
});
builder.Services.AddSingleton<SageOutboundRepository>();
builder.Services.AddSingleton<SyncConflictRepository>();
builder.Services.AddSingleton<IFailureClassifier, SageSfFailureClassifier>();
builder.Services.AddSingleton<HeartbeatService>();
builder.Services.AddSingleton<AlertService>();
builder.Services.AddHostedService<SyncWorker>();
builder.Services.AddHostedService<ReconciliationWorker>();

var host = builder.Build();
host.Run();
