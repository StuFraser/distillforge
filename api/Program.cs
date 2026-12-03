// Deprecated hosting entry point: new deployments should use ../web/DistillForge.Web.csproj.
using DistillForge.Application.Ai;
using DistillForge.Application.Auth;
using DistillForge.Api.Auth;
using DistillForge.Application.Export;
using DistillForge.Application.Services;
using DistillForge.Data;
using DistillForge.Data.Security;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

var builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();

// Authentication: every HTTP function requires a valid Entra ID token (default-deny), except in Auth__Mode=Dev (Development only).
var auth = builder.Configuration.GetSection(AuthOptions.Section).Get<AuthOptions>() ?? new AuthOptions();
if (auth.Validate(builder.Environment.IsDevelopment()) is { Count: > 0 } authProblems)
    throw new InvalidOperationException("Authentication is not configured safely: " + string.Join(" ", authProblems));
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.Section));
if (auth.Mode == AuthMode.Dev)
{
    builder.Services.AddSingleton<IRequestAuthenticator, DevAuthenticator>();
}
else
{
    builder.Services.AddSingleton<IConfigurationManager<OpenIdConnectConfiguration>>(_ =>
        new ConfigurationManager<OpenIdConnectConfiguration>(
            auth.ResolvedAuthority + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever()));
    builder.Services.AddSingleton<IRequestAuthenticator, JwtAuthenticator>();
}
builder.Services.AddScoped<UserProvisioner>();
builder.UseMiddleware<AuthMiddleware>();

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings__Postgres is not configured (see api/local.settings.sample.json).");
builder.Services.AddDbContext<DistillForgeDbContext>(o => o.UseNpgsql(connectionString));

// Fallback provider from config, used only when no model is configured in the database.
builder.Services.Configure<AiProviderOptions>(builder.Configuration.GetSection(AiProviderOptions.Section));
builder.Services.AddSingleton(new SecretProtector(builder.Configuration["Encryption:Key"] ?? builder.Configuration["Encryption__Key"]));
builder.Services.AddHttpClient();
// Export targets send saved tokens to user-configured URLs: never follow redirects (a redirect could carry the token elsewhere).
builder.Services.AddHttpClient(AzureDevOpsTarget.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient(WebhookTarget.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => WebhookTarget.CreateHandler());
builder.Services.AddSingleton<IExportTarget, AzureDevOpsTarget>();
builder.Services.Configure<TrelloOptions>(builder.Configuration.GetSection(TrelloOptions.Section));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TrelloOAuthClient>();
builder.Services.AddSingleton<IExportTarget, TrelloTarget>();
builder.Services.AddSingleton<IExportTarget, GitHubTarget>();
builder.Services.AddSingleton<IExportTarget, JiraTarget>();
builder.Services.Configure<PlannerOptions>(builder.Configuration.GetSection(PlannerOptions.Section));
builder.Services.AddSingleton<PlannerOAuthClient>();
builder.Services.AddSingleton<IExportTarget, PlannerTarget>();
builder.Services.AddSingleton<IExportTarget, WebhookTarget>();
builder.Services.AddScoped<AiConfigResolver>();
builder.Services.AddSingleton<ActionExtractorFactory>();

builder.Services.AddScoped<WorkspaceService>();
builder.Services.AddSingleton<SourceFileExtractor>();
builder.Services.AddScoped<ExtractionRunner>();

builder.Build().Run();
