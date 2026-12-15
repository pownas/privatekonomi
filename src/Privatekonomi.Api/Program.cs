using Microsoft.AspNetCore.Identity;

using Privatekonomi.Core.Data;
using Privatekonomi.Core.Services;
using Privatekonomi.Api.Middleware;
using Privatekonomi.Api.Services;
using Privatekonomi.Core.Configuration;
using Privatekonomi.Core.Models;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

if (builder.Environment.IsDevelopment() || string.Equals(builder.Environment.EnvironmentName, "Local", StringComparison.OrdinalIgnoreCase))
{
    builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);
    builder.Configuration.AddUserSecrets(typeof(Program).Assembly, optional: true);
}
builder.Configuration.AddEnvironmentVariables("PRIVATEKONOMI_ASPIRE_");

// API owns the effective data source. Apply an Aspire/startup profile before
// EF DbContextFactory and storage services are registered.
ApiSeedPolicy.ApplyDataProfile(builder.Configuration, builder.Environment);

// LAN access configuration - ensure we listen on all network interfaces
var isRaspberryPi = Environment.GetEnvironmentVariable("PRIVATEKONOMI_RASPBERRY_PI") == "true";
var isLanAccessEnabled = Environment.GetEnvironmentVariable("PRIVATEKONOMI_LAN_ACCESS") == "true";
if (isRaspberryPi || isLanAccessEnabled)
{
    // When running under Aspire, it manages the ports via WithHttpEndpoint
    // But Aspire binds to localhost by default, so we need to override this
    // We configure Kestrel AFTER AddServiceDefaults to ensure our binding takes precedence
    builder.WebHost.ConfigureKestrel(serverOptions =>
    {
        // Listen on all network interfaces (0.0.0.0) for LAN access
        // Get port from Aspire's PORT env var, or fall back to configuration, or default to 5277
        var port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var p) ? p : 5277;
        serverOptions.ListenAnyIP(port);
    });
}

// Add Aspire service defaults
builder.AddServiceDefaults();
builder.AddPersistentFileLogging("api");

// Add services to the container.
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });

// Configure ProblemDetails
builder.Services.AddProblemDetails();

// Register global exception handler
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

// Legacy [Authorize] endpoints must not accept personal API tokens.
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = ApiAuthentication.LegacyDenyScheme;
    options.DefaultChallengeScheme = ApiAuthentication.LegacyDenyScheme;
    options.DefaultForbidScheme = ApiAuthentication.LegacyDenyScheme;
})
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, LegacyDenyAuthenticationHandler>(
        ApiAuthentication.LegacyDenyScheme, _ => { })
    .AddBearerToken(ApiAuthentication.Scheme);
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder(ApiAuthentication.LegacyDenyScheme)
        .RequireAuthenticatedUser()
        .Build());
builder.Services.AddIdentityCore<ApplicationUser>(options =>
{
    options.SignIn.RequireConfirmedAccount = builder.Configuration.GetValue<bool?>("Authentication:RequireConfirmedAccount")
        ?? (builder.Environment.IsProduction()
            && !string.IsNullOrWhiteSpace(builder.Configuration["Email:SmtpHost"])
            && !string.IsNullOrWhiteSpace(builder.Configuration["Email:PublicBaseUrl"]));
    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
})
    .AddEntityFrameworkStores<PrivatekonomyContext>()
    .AddSignInManager();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("api-login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Configure storage based on appsettings
builder.Services.Configure<IdentityOptions>(options => options.Stores.SchemaVersion = IdentitySchemaVersions.Version3);
builder.Services.AddPrivatekonomyStorage(builder.Configuration);

// Register services
builder.Services.AddScoped<ITransactionService, TransactionService>();
builder.Services.AddScoped<ICategoryService, CategoryService>();
builder.Services.AddScoped<ICategoryRuleService, CategoryRuleService>();
builder.Services.AddScoped<ICsvImportService, CsvImportService>();
builder.Services.AddScoped<ILoanService, LoanService>();
builder.Services.AddScoped<IDebtStrategyService, DebtStrategyService>();
builder.Services.AddScoped<IInvestmentService, InvestmentService>();
builder.Services.AddScoped<IAssetService, AssetService>();
builder.Services.AddScoped<IBudgetService, BudgetService>();
builder.Services.AddScoped<IBudgetSuggestionService, BudgetSuggestionService>();
builder.Services.AddScoped<IBudgetAlertService, BudgetAlertService>();
builder.Services.AddScoped<IBankSourceService, BankSourceService>();
builder.Services.AddScoped<IHouseholdService, HouseholdService>();
builder.Services.AddScoped<IRbacService, RbacService>();
builder.Services.AddScoped<IChildAllowanceService, ChildAllowanceService>();
builder.Services.AddScoped<IAuditLogService, AuditLogService>();
builder.Services.AddScoped<IGoalMilestoneService, GoalMilestoneService>();
builder.Services.AddScoped<IGoalService, GoalService>();
builder.Services.AddScoped<IRoundUpService, RoundUpService>();
builder.Services.AddScoped<IPocketService, PocketService>();
builder.Services.AddScoped<IExportService, ExportService>();
builder.Services.AddScoped<IDataImportService, DataImportService>();
builder.Services.AddScoped<Privatekonomi.Core.Services.DataMigration.IDataMigrationService,
    Privatekonomi.Core.Services.DataMigration.DataMigrationService>();
builder.Services.AddScoped<IReportService, ReportService>();
builder.Services.AddScoped<ISalaryHistoryService, SalaryHistoryService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<INotificationPreferenceService, NotificationPreferenceService>();
builder.Services.AddScoped<IBillService, BillService>();
builder.Services.AddScoped<IDashboardLayoutService, DashboardLayoutService>();
builder.Services.AddScoped<IDashboardService, DashboardService>();
builder.Services.AddScoped<ISavingsChallengeService, SavingsChallengeService>();
builder.Services.AddScoped<IBankConnectionService, BankConnectionService>();
builder.Services.AddSingleton<IOAuthStateService, OAuthStateService>();

// HTTP context accessor for current user service
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ApiCurrentUserService>();
builder.Services.AddScoped<ICurrentUserService>(services => services.GetRequiredService<ApiCurrentUserService>());

// Register bank API services and dependencies
builder.Services.AddBankApiServices(builder.Configuration);

// Configure CORS for Blazor Web
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowBlazorWeb", policy =>
    {
        policy.WithOrigins("https://localhost:5001", "http://localhost:5000")
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

var app = builder.Build();

// Initialize database
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var storageSettings = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<StorageSettings>>().Value;
    var context = scope.ServiceProvider.GetRequiredService<PrivatekonomyContext>();

    ApiSeedPolicy.ValidateDemoInitialization(
        context, app.Environment.IsDevelopment(), app.Configuration.GetValue<bool>("DemoUser:Enabled"));
    using var initializationLock = SqliteInitializationLock.Acquire(context);

    // For SQLite, ensure database is created
    bool databaseCreated;
    if (storageSettings.Provider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
    {
        logger.LogInformation("Using SQLite storage, ensuring database is created...");
        databaseCreated = context.Database.EnsureCreated();
    }
    else
    {
        databaseCreated = context.Database.EnsureCreated();
    }

    ApiSeedPolicy.ValidateTestDataInitialization(context, storageSettings.Provider,
        app.Environment.IsDevelopment(), app.Configuration.GetValue<bool>("DemoUser:Enabled"),
        storageSettings.SeedTestData, databaseCreated);

    await MissingTableSchemaInitializer.EnsureTablesAsync(context);
    
    await IdentitySchemaInitializer.EnsureColumnsAsync(context);
    await BalanceSheetSchemaInitializer.EnsureColumnsAsync(context);
    await PasskeySchemaInitializer.EnsurePasskeyTableAsync(context);

    if (storageSettings.Provider.Equals("JsonFile", StringComparison.OrdinalIgnoreCase))
    {
        await scope.ServiceProvider.GetRequiredService<Privatekonomi.Core.Services.Persistence.JsonIdentityPersistenceService>()
            .LoadAsync(context);
        var persistence = scope.ServiceProvider.GetRequiredService<Privatekonomi.Core.Services.Persistence.IDataPersistenceService>();
        if (persistence.Exists())
            await persistence.LoadAsync(context);
    }

    await StandardCategoryInitializer.EnsureCategoriesAsync(context);

    if (ApiSeedPolicy.CanSeedReferenceData(context))
        TestDataSeeder.SeedProductionReferenceData(context);
    else
        logger.LogWarning("Skipping API reference data initialization for shared relational storage; it is not coordinated across processes.");

    await DevelopmentDataInitializer.InitializeAsync(
        context, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
        app.Environment, app.Configuration);

    logger.LogInformation("Database initialized with provider: {Provider}", storageSettings.Provider);
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Add exception handler middleware
app.UseExceptionHandler();
app.UseStatusCodePages();

app.UseHttpsRedirection();
app.UseCors("AllowBlazorWeb");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// Map Aspire default endpoints (health checks, etc.)
app.MapDefaultEndpoints(allowAnonymous: true);
app.MapGet("/internal/health", (HttpContext context) =>
    context.Connection.RemoteIpAddress is { } address && System.Net.IPAddress.IsLoopback(address)
        ? Results.Ok()
        : Results.NotFound()).AllowAnonymous();

app.MapControllers();

app.Run();

// Make the implicit Program class public for testing
public partial class Program { }
