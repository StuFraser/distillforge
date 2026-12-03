using DistillForge.Application.Ai;
using DistillForge.Application.Auth;
using DistillForge.Application.Export;
using DistillForge.Application.Services;
using DistillForge.Data;
using DistillForge.Data.Security;
using DistillForge.Web.Controllers;
using DistillForge.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

var builder = WebApplication.CreateBuilder(args);

// Reuse ignored Functions local settings during the transition; secret values stay out of source control.
var legacyLocalSettings = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "api", "local.settings.json"));
if (File.Exists(legacyLocalSettings))
{
    using var settings = System.Text.Json.JsonDocument.Parse(File.ReadAllText(legacyLocalSettings));
    if (settings.RootElement.TryGetProperty("Values", out var values))
        builder.Configuration.AddInMemoryCollection(values.EnumerateObject()
            .Where(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.String)
            .Select(p => new KeyValuePair<string, string?>(p.Name.Replace("__", ":"), p.Value.GetString())));
}

var auth = builder.Configuration.GetSection(AuthOptions.Section).Get<AuthOptions>() ?? new AuthOptions();
if (auth.Validate(builder.Environment.IsDevelopment()) is { Count: > 0 } authProblems)
    throw new InvalidOperationException("Authentication is not configured safely: " + string.Join(" ", authProblems));
if (auth.Mode == AuthMode.Dev)
    builder.Services.AddSingleton<IRequestAuthenticator, DevAuthenticator>();
else
{
    builder.Services.AddSingleton<IConfigurationManager<OpenIdConnectConfiguration>>(_ =>
        new ConfigurationManager<OpenIdConnectConfiguration>(auth.ResolvedAuthority + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever()));
    builder.Services.AddSingleton<IRequestAuthenticator, JwtAuthenticator>();
}
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.Section));
builder.Services.AddScoped<UserProvisioner>();

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings__Postgres is not configured.");
builder.Services.AddDbContext<DistillForgeDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.Configure<AiProviderOptions>(builder.Configuration.GetSection(AiProviderOptions.Section));
builder.Services.AddSingleton(new SecretProtector(builder.Configuration["Encryption:Key"] ?? builder.Configuration["Encryption__Key"]));
builder.Services.AddHttpClient();
builder.Services.AddHttpClient(AzureDevOpsTarget.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient(WebhookTarget.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => WebhookTarget.CreateHandler());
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
builder.Services.AddSingleton<QueuedExtractionWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<QueuedExtractionWorker>());
builder.Services.AddControllers();

var origins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>()
    ?? (builder.Environment.IsDevelopment() ? ["http://localhost:5189"] : []);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()));
var app = builder.Build();
app.UseCors();
app.UseMiddleware<ApiAuthenticationMiddleware>();
app.MapControllers();
app.Run();

public sealed class ApiAuthenticationMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IRequestAuthenticator authenticator, UserProvisioner users, DistillForgeDbContext db)
    {
        var result = await authenticator.AuthenticateAsync(context.Request.Headers.Authorization.ToString(), context.RequestAborted);
        if (!result.Succeeded)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return;
        }
        db.CurrentUserId = await users.EnsureUserAsync(result.User!, context.RequestAborted);
        await next(context);
    }
}

