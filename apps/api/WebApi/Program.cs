using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using BusinessOS.Application;
using BusinessOS.Infrastructure;
using BusinessOS.Infrastructure.Realtime;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Health;
using BusinessOS.WebApi.Logging;
using BusinessOS.WebApi.Middleware;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

// The default Windows host also logs to the Event Log. That provider is disposed before the host
// finishes stopping, which produced ObjectDisposedException noise on every shutdown, and nobody reads
// the Event Log for this app. Console (+ Debug in an IDE) is all we need; production collects stdout.
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();
// Development only: also write logs to logs/dev-*.log (gitignored) so they can be read from disk.
var devLogPath = builder.AddDevFileLogging();

// Background jobs (token refresh, workflow scheduler, ...) are secondary to serving requests and
// webhooks. The default, StopHost, means a single faulted job takes the whole API down. Ignore
// keeps the API up; the job base classes already catch and log every tick failure, so reaching this
// safety net means a bug, which is logged as an error by the host.
builder.Services.Configure<HostOptions>(options =>
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

// Hosting platforms (Render, Heroku, Railway): the database comes as DATABASE_URL and the port to listen
// on as PORT. Both are only fallbacks - an explicit ConnectionStrings__DefaultConnection / ASPNETCORE_URLS wins.
if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("DefaultConnection"))
    && !string.IsNullOrWhiteSpace(builder.Configuration["DATABASE_URL"]))
{
    builder.Configuration["ConnectionStrings:DefaultConnection"] = builder.Configuration["DATABASE_URL"];
}

if (int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var platformPort)
    && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{platformPort}");
}

ValidateRequiredConfiguration(builder.Configuration);

var corsOrigins = BuildCorsOrigins(builder.Configuration, builder.Environment);

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);

builder.Services
    .AddControllers(options => options.Filters.Add<PermissionAuthorizationFilter>())
    .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddCors(options => options.AddPolicy("default", policy => policy
    .WithOrigins(corsOrigins)
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));

builder.Services.AddRateLimiter(options => BusinessOS.WebApi.RateLimiting.RateLimitPolicies.Configure(options, builder.Configuration));

// Behind a reverse proxy (nginx, a load balancer, the docker-compose web container) the socket address is the
// proxy's, which would put every client into one rate-limit bucket. Opt in with TRUST_FORWARDED_HEADERS=true ONLY
// when the API is reachable exclusively through such a proxy - otherwise a client could forge X-Forwarded-For.
var trustForwardedHeaders = builder.Configuration.GetValue<bool>("TRUST_FORWARDED_HEADERS");
if (trustForwardedHeaders)
{
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                                   | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
    });
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // Otherwise short claim names like "sub"/"role" get silently remapped to legacy
        // long-form URIs, and every FindFirst("sub")/FindFirst("role") lookup returns null.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(builder.Configuration["JWT_ACCESS_SECRET"]!)),
            ClockSkew = TimeSpan.Zero,
            NameClaimType = "sub",
            RoleClaimType = "role",
        };
        options.Events = new JwtBearerEvents
        {
            // Browsers can't set an Authorization header on the WebSocket handshake, so
            // SignalR's JS client sends the token as ?access_token=... instead - standard
            // SignalR+JWT pattern, scoped to only the hub path so every other endpoint still
            // requires a real Authorization header.
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(accessToken) && context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                {
                    context.Token = accessToken;
                }
                return Task.CompletedTask;
            },
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
});

builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SupportNonNullableReferenceTypes();
    options.OperationFilter<BusinessOS.WebApi.Swagger.ErrorResponsesOperationFilter>();
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "BusinessOS API", Version = "v1" });
    options.AddSecurityDefinition("bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "bearer" } },
            []
        },
    });
});

var app = builder.Build();

// Dev-only maintenance command (rejected outside Development inside RunAsync): seeds the E2E test users and exits.
if (BusinessOS.WebApi.Seeding.E2eSeedCommand.IsRequested(args))
{
    return await BusinessOS.WebApi.Seeding.E2eSeedCommand.RunAsync(app, args);
}

// Dev-only: fills a company with demo data (or removes it with --remove) and exits.
if (BusinessOS.WebApi.Seeding.DemoSeedCommand.IsRequested(args))
{
    return await BusinessOS.WebApi.Seeding.DemoSeedCommand.RunAsync(app, args);
}

if (trustForwardedHeaders)
{
    app.UseForwardedHeaders();
}

app.UseMiddleware<ExceptionHandlingMiddleware>();

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "BusinessOS API v1");
    options.RoutePrefix = "docs";
});

if (app.Environment.IsDevelopment())
{
    // Serves files LocalDiskFileStorageService wrote to App_Data/uploads - the local stand-in
    // for a real S3 GET presigned URL. See DependencyInjection.AddInfrastructure.
    var uploadsRoot = Path.Combine(app.Environment.ContentRootPath, "App_Data", "uploads");
    Directory.CreateDirectory(uploadsRoot);
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(uploadsRoot),
        RequestPath = "/uploads",
    });
}

app.UseCors("default");

app.UseAuthentication();
// After authentication: the "ai" policy is per user. ("auth" and "webhooks" do not depend on it.)
app.UseRateLimiter();
app.UseMiddleware<TenantContextMiddleware>();
app.UseAuthorization();

// /health/live: process is up (no dependencies - use for restarts). /health: ready to serve, i.e. the
// database answers (use for uptime monitors / load balancers). Anonymous on purpose; no sensitive data.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = c => c.Tags.Contains("live"), ResponseWriter = HealthResponseWriter.WriteAsync })
    .AllowAnonymous();
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") || c.Tags.Contains("live"), ResponseWriter = HealthResponseWriter.WriteAsync })
    .AllowAnonymous();

app.MapControllers();
app.MapHub<MessagingHub>("/hubs/messaging");

if (devLogPath is not null)
{
    app.Logger.LogInformation("Development file log: {LogPath}", devLogPath);
}

// Containers / first deployments: apply pending EF migrations before serving. Off by default - on a developer machine
// the dev script (or `dotnet ef database update`) does it. EF takes a database lock, so several instances starting
// together are safe. A failure stops the start-up on purpose: serving requests against an outdated schema is worse.
if (app.Configuration.GetValue<bool>("APPLY_MIGRATIONS_ON_STARTUP"))
{
    await using var migrationScope = app.Services.CreateAsyncScope();
    var migrationDb = migrationScope.ServiceProvider.GetRequiredService<BusinessOS.Infrastructure.Data.DataContext>();
    // With DATABASE_SCHEMA the schema and its history table are created up front. EF's own check finds an old
    // "__EFMigrationsHistory" in "public" and skips both, and the tables would then land in "public".
    var dbSchema = BusinessOS.Infrastructure.Data.PostgresConnectionString.ValidateSchema(app.Configuration["DATABASE_SCHEMA"]);
    if (dbSchema is not null)
    {
        app.Logger.LogInformation("APPLY_MIGRATIONS_ON_STARTUP: using database schema {Schema}", dbSchema);
        // dbSchema is validated to [a-z0-9_], so it is safe inside a quoted identifier
#pragma warning disable EF1002, EF1003
        await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(migrationDb.Database,
            $"CREATE SCHEMA IF NOT EXISTS \"{dbSchema}\"; " +
            $"CREATE TABLE IF NOT EXISTS \"{dbSchema}\".\"__EFMigrationsHistory\" (\"MigrationId\" character varying(150) NOT NULL, \"ProductVersion\" character varying(32) NOT NULL, CONSTRAINT \"PK___EFMigrationsHistory\" PRIMARY KEY (\"MigrationId\"));");
#pragma warning restore EF1002, EF1003
        // opened through EF so the connection interceptors run, exactly as for the migrations below
        await migrationDb.Database.OpenConnectionAsync();
        await using (var probe = migrationDb.Database.GetDbConnection().CreateCommand())
        {
            probe.CommandText = "select coalesce(current_schema(), '<none>') || ' | ' || current_setting('search_path')";
            app.Logger.LogInformation("APPLY_MIGRATIONS_ON_STARTUP: current schema | search_path = {SearchPath}", await probe.ExecuteScalarAsync());
        }
        await migrationDb.Database.CloseConnectionAsync();
    }
    app.Logger.LogInformation("APPLY_MIGRATIONS_ON_STARTUP: applying pending migrations");
    await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.MigrateAsync(migrationDb.Database);
}

app.Run();
return 0;

static void ValidateRequiredConfiguration(IConfiguration configuration)
{
    var errors = new List<string>();

    void RequireMinLength(string key, int minLength)
    {
        var value = configuration[key];
        if (string.IsNullOrEmpty(value))
        {
            errors.Add($"{key} is required");
        }
        else if (value.Length < minLength)
        {
            errors.Add($"{key} must be at least {minLength} characters");
        }
    }

    if (string.IsNullOrEmpty(configuration.GetConnectionString("DefaultConnection")))
    {
        errors.Add("ConnectionStrings:DefaultConnection is required");
    }

    RequireMinLength("JWT_ACCESS_SECRET", 32);
    RequireMinLength("JWT_REFRESH_SECRET", 32);
    RequireMinLength("ENCRYPTION_KEY", 32);

    // Gmail OAuth previously failed at redirect time with Google's cryptic "Missing required
    // parameter: client_id" instead of failing here at startup - GmailClient.GetAuthUrl reads
    // these same flat keys straight from IConfiguration with no null-check of its own.
    if (string.IsNullOrEmpty(configuration["GOOGLE_CLIENT_ID"]))
    {
        errors.Add("GOOGLE_CLIENT_ID is required (set via user secrets or an environment variable) - Gmail OAuth cannot start an authorization flow without it");
    }

    if (string.IsNullOrEmpty(configuration["GOOGLE_CLIENT_SECRET"]))
    {
        errors.Add("GOOGLE_CLIENT_SECRET is required (set via user secrets or an environment variable) - Gmail OAuth cannot exchange the authorization code without it");
    }

    // PUBLIC_URL backs the OAuth redirect_uri for both Gmail and Outlook (GmailClient/OutlookClient
    // RedirectUri()) - if unset, redirect_uri is built with a null host, which Google/Microsoft
    // reject just as opaquely as a missing client_id.
    if (string.IsNullOrEmpty(configuration["PUBLIC_URL"]))
    {
        errors.Add("PUBLIC_URL is required (set via user secrets or an environment variable) - it must be a public HTTPS URL (e.g. an ngrok tunnel in local dev) since Google/Microsoft cannot redirect to localhost");
    }

    errors.AddRange(BusinessOS.WebApi.Webhooks.WebhookConfigurationValidator.Validate(configuration));

    if (errors.Count > 0)
    {
        throw new InvalidOperationException("Invalid configuration:\n" + string.Join('\n', errors));
    }
}

static string[] BuildCorsOrigins(IConfiguration configuration, IHostEnvironment environment)
{
    // CORS_ORIGIN is a comma-separated list of the FRONTEND origins (scheme + host + port, no path).
    // It is the browser origin that matters, not the API URL: the API being reachable over both
    // http://localhost:5129 and https://localhost:7129 needs no extra entries here.
    var origins = (configuration["CORS_ORIGIN"] ?? "http://localhost:5173")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(o => o.TrimEnd('/'))
        .ToList();

    if (origins.Contains("*"))
    {
        // AllowCredentials + "any origin" is rejected by the browser and would be unsafe anyway.
        throw new InvalidOperationException("CORS_ORIGIN must list explicit origins; '*' is not allowed because credentials (cookies) are enabled");
    }

    if (environment.IsDevelopment())
    {
        // Common local variants of the Next.js dev server, so switching the frontend to https or
        // opening it via 127.0.0.1 does not need a config change.
        origins.AddRange(["https://localhost:5173", "http://127.0.0.1:5173", "https://127.0.0.1:5173"]);
    }

    return origins.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}

public partial class Program;
