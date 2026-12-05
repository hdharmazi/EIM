using ARM.Integration.Dashboard.API.Auth;
using ARM.Integration.Dashboard.API.Middleware;
using ARM.Integration.Dashboard.API.Services;
using ARM.Integration.EIM.Routing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Identity.Web;

var builder = WebApplication.CreateBuilder(args);

// Simulation is off unless Simulation:Enabled is true: the controller is removed (every /api/simulation/* route
// returns 404) and its services are not registered. Production deploys Simulation__Enabled=false.
var simulationEnabled = SimulationFeature.IsEnabled(builder.Configuration);
builder.Services.AddControllers()
    .ConfigureApplicationPartManager(manager =>
        manager.FeatureProviders.Add(new SimulationControllerFeatureProvider(builder.Configuration)));
builder.Services.AddScoped<MessageQueueRepository>();
builder.Services.AddScoped<EnvironmentRepository>();
builder.Services.AddScoped<ConfigurationRepository>();
builder.Services.AddScoped<UserRepository>();
if (simulationEnabled)
{
    builder.Services.AddScoped<SimulationService>();
    builder.Services.AddScoped<SalesOrderExcelParser>();
}
builder.Services.AddScoped<RouteRepository>();
builder.Services.AddScoped<StatusRepository>();
builder.Services.AddScoped<GatewayConsumerRepository>();
builder.Services.AddScoped<IGatewayConsumerRepository>(sp => sp.GetRequiredService<GatewayConsumerRepository>());
builder.Services.AddScoped<GatewayPermissionRepository>();
builder.Services.AddScoped<D365EntityCatalog>();

// Named client so the handler is pooled rather than rebuilt per request, and so the probe cannot
// inherit a redirect that would send a function key to somewhere other than the gateway.
builder.Services.AddHttpClient(nameof(GatewayKeyVerifier))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });

builder.Services.AddScoped(sp => new GatewayKeyVerifier(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(GatewayKeyVerifier)),
    builder.Configuration.GetSection("Gateway").Get<GatewayKeyVerifierOptions>() ?? new(),
    sp.GetService<ILogger<GatewayKeyVerifier>>()));

// Singleton so pause and resume can invalidate the cache the API itself reads through.
builder.Services.AddSingleton<IRouteRepository>(_ => new SqlRouteRepository(
    builder.Configuration.GetConnectionString("EIMDB")
    ?? throw new InvalidOperationException("ConnectionStrings:EIMDB is not configured.")));
builder.Services.AddSingleton<IRouteResolver>(sp => new CachingRouteResolver(
    sp.GetRequiredService<IRouteRepository>(),
    logger: sp.GetService<ILogger<CachingRouteResolver>>()));

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

// Authentication: Windows (Negotiate) is the default for on-premises access on LOEN-TS.
// When hosted InProcess behind IIS with Windows Auth enabled, IIS handles the handshake
// and AddNegotiate() must NOT be called (it throws). Use Auth:Mode = "IIS" for that case.
// Entra JWT bearer remains available for future remote access outside VPN.
var authMode = builder.Configuration.GetValue("Auth:Mode", "Negotiate");

var authBuilder = builder.Services.AddAuthentication(authMode switch
{
    "IIS" => Microsoft.AspNetCore.Server.IISIntegration.IISDefaults.AuthenticationScheme,
    "Negotiate" => NegotiateDefaults.AuthenticationScheme,
    _ => JwtBearerDefaults.AuthenticationScheme,
});

if (authMode == "Negotiate")
    authBuilder.AddNegotiate();

if (builder.Configuration.GetSection("AzureAd").Exists())
{
    authBuilder.AddMicrosoftIdentityWebApi(builder.Configuration, "AzureAd");
}

// Resolves the bearer caller to a dashboard user (role + DbUserValidated).
builder.Services.AddScoped<IClaimsTransformation, DbUserClaimsTransformation>();

builder.Services.AddAuthorization(options =>
{
    // Every request must be authenticated and resolve to an active dashboard user.
    var dashboardUser = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireClaim("DbUserValidated", "true")
        .Build();

    options.FallbackPolicy = dashboardUser;
    options.AddPolicy(AuthorizationPolicies.DashboardUser, dashboardUser);

    // DefaultPolicy stays authentication-only so GET /api/me remains reachable for a
    // caller who is not DB-validated; the SPA reads it to show the access-denied view.
});

var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();

app.UseExceptionHandler();
app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapFallbackToFile("index.html");

app.Run();
