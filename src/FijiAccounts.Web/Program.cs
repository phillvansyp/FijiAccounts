using FijiAccounts.Web.Components;
using FijiAccounts.Web;
using FijiAccounts.Domain.Fiscalisation;
using FijiAccounts.Web.Components.Account;
using FijiAccounts.Web.Api.Mobile.V1;
using FijiAccounts.Web.Authentication;
using FijiAccounts.Web.Data;
using FijiAccounts.Web.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// Console logging works for local development and is collected by the
// production container. The Windows Event Log provider can terminate requests
// when the current user does not have permission to write to the event log.
builder.Logging.ClearProviders();
builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
builder.Logging.AddConsole();
builder.Logging.AddDebug();

var mobileAuthenticationEnabled = builder.Configuration.GetValue<bool>(
    $"{MobileAuthenticationOptions.SectionName}:Enabled");

var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));
}

// Static web assets are required when the app is launched directly as well as
// through the Development launch profile.
builder.WebHost.UseStaticWebAssets();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddOpenApi(options =>
    options.AddOperationTransformer<MobileClientOpenApiTransformer>());
builder.Services.AddOptions<MobileApiOptions>()
    .Bind(builder.Configuration.GetSection(MobileApiOptions.SectionName))
    .Validate(options => Version.TryParse(options.MinimumIosVersion, out _),
        "MobileApi:MinimumIosVersion must be a valid version.")
    .Validate(options => Version.TryParse(options.MinimumAndroidVersion, out _),
        "MobileApi:MinimumAndroidVersion must be a valid version.")
    .Validate(options => options.RateLimitPermitLimit > 0,
        "MobileApi:RateLimitPermitLimit must be positive.")
    .Validate(options => options.RateLimitWindowSeconds > 0,
        "MobileApi:RateLimitWindowSeconds must be positive.")
    .ValidateOnStart();
builder.Services.AddOptions<ImmutableDocumentStorageOptions>()
    .Bind(builder.Configuration.GetSection(ImmutableDocumentStorageOptions.SectionName))
    .Validate(options => !string.IsNullOrWhiteSpace(options.Provider),
        "DocumentStorage:Provider is required.")
    .Validate(options => options.RequiredRetentionYears is >= 7 and <= 100,
        "DocumentStorage:RequiredRetentionYears must be between 7 and 100.")
    .Validate(options => options.RequireNativeRetentionLock,
        "DocumentStorage:RequireNativeRetentionLock must remain enabled for production readiness.")
    .ValidateOnStart();
var mobileApiConfiguration = builder.Configuration
    .GetSection(MobileApiOptions.SectionName)
    .Get<MobileApiOptions>() ?? new MobileApiOptions();
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy(MobileApiV1Endpoints.RateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ??
            httpContext.Connection.RemoteIpAddress?.ToString() ??
            "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = mobileApiConfiguration.RateLimitPermitLimit,
                Window = TimeSpan.FromSeconds(
                    mobileApiConfiguration.RateLimitWindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
        await Results.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            title: "Mobile API rate limit exceeded",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "rate_limit_exceeded"
            }).ExecuteAsync(context.HttpContext);
});

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    })
    .AddIdentityCookies();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlite(connectionString).UseOpenIddict());

builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.AddIdentityCore<ApplicationUser>(options =>
    {
        options.SignIn.RequireConfirmedAccount = true;
        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = AccountLockoutPolicy.MaxFailedAccessAttempts;
        options.Lockout.DefaultLockoutTimeSpan = AccountLockoutPolicy.Duration;
        options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();

builder.AddMobileAuthentication(mobileAuthenticationEnabled);

builder.Services.AddAuthorizationBuilder()
    .AddPolicy(
        PlatformAdminAccessService.PolicyName,
        policy => policy.RequireRole(PlatformAdminAccessService.RoleName));

builder.Services.AddHttpClient();
builder.Services.AddOptions<FrcsVsdcOptions>()
    .Bind(builder.Configuration.GetSection(FrcsVsdcOptions.SectionName))
    .Validate(options => options.RequestTimeoutSeconds is >= 5 and <= 120,
        "FrcsVms:RequestTimeoutSeconds must be between 5 and 120.")
    .Validate(options => options.AllowedHosts.All(host =>
            !string.IsNullOrWhiteSpace(host) &&
            !host.Contains('/') &&
            !host.Contains(':')),
        "FrcsVms:AllowedHosts must contain host names only.")
    .ValidateOnStart();
var frcsVsdcEnabled = builder.Configuration.GetValue<bool>(
    $"{FrcsVsdcOptions.SectionName}:Enabled");
builder.Services.AddSingleton<SmtpEmailDeliveryService>();
builder.Services.AddSingleton<MicrosoftGraphEmailDeliveryService>();
builder.Services.AddSingleton<IEmailDeliveryService>(services =>
{
    var configuration = services.GetRequiredService<IConfiguration>();
    return configuration["Email:Provider"]?.Trim().ToUpperInvariant() switch
    {
        "MICROSOFTGRAPH" => services.GetRequiredService<MicrosoftGraphEmailDeliveryService>(),
        "SMTP" => services.GetRequiredService<SmtpEmailDeliveryService>(),
        null or "" when services.GetRequiredService<MicrosoftGraphEmailDeliveryService>().IsConfigured =>
            services.GetRequiredService<MicrosoftGraphEmailDeliveryService>(),
        null or "" => services.GetRequiredService<SmtpEmailDeliveryService>(),
        var provider => throw new InvalidOperationException(
            $"Unsupported email delivery provider '{provider}'.")
    };
});
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<PasswordResetRequestThrottle>();
var graphEmailConfigured =
    !string.IsNullOrWhiteSpace(builder.Configuration["Email:FromAddress"]) &&
    !string.IsNullOrWhiteSpace(builder.Configuration["Email:MicrosoftGraph:TenantId"]) &&
    !string.IsNullOrWhiteSpace(builder.Configuration["Email:MicrosoftGraph:ClientId"]) &&
    !string.IsNullOrWhiteSpace(builder.Configuration["Email:MicrosoftGraph:ClientSecret"]);
var smtpEmailConfigured =
    !string.IsNullOrWhiteSpace(builder.Configuration["Email:FromAddress"]) &&
    !string.IsNullOrWhiteSpace(builder.Configuration["Email:Smtp:Host"]);
if (builder.Environment.IsDevelopment() &&
    !graphEmailConfigured &&
    !smtpEmailConfigured)
{
    builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityNoOpEmailSender>();
}
else
{
    builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityEmailSender>();
}
builder.Services.AddScoped<ILoginCodeEmailSender, LoginCodeEmailSender>();
builder.Services.AddScoped<IOrganisationInvitationEmailSender, OrganisationInvitationEmailSender>();
builder.Services.AddSingleton<SalesInvoicePdfRenderer>();
builder.Services.AddSingleton<IPdfOcrEngine, LocalPdfOcrEngine>();
builder.Services.AddSingleton<SupplierBillDocumentReader>();
builder.Services.AddScoped<SalesInvoiceEmailSender>();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments(MobileApiV1Endpoints.RoutePrefix))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (context.Request.Path.StartsWithSegments(MobileApiV1Endpoints.RoutePrefix))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
});

builder.Services.AddScoped<TenantAccessService>();
builder.Services.AddScoped<OrganisationSelectionService>();
builder.Services.AddScoped<OrganisationInvitationService>();
builder.Services.AddScoped<OrganisationPermissionProfileService>();
builder.Services.AddScoped<EnterpriseStructureService>();
builder.Services.AddScoped<OrganisationReplacementService>();
builder.Services.AddScoped<OrganisationSettingsService>();
builder.Services.AddScoped<OrganisationBrandingService>();
builder.Services.AddScoped<BusinessPartyService>();
builder.Services.AddScoped<JournalPostingService>();
builder.Services.AddHttpClient<IPayrollIslandClient, PayrollIslandHttpClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
    client.MaxResponseContentBufferSize = 5 * 1024 * 1024;
});
builder.Services.AddScoped<PayrollIslandIntegrationService>();
builder.Services.AddScoped<NzPayInboundIntegrationService>();
builder.Services.AddHostedService<PayrollIslandPayRunSyncWorker>();
builder.Services.AddScoped<PayrollGovernmentPaymentSyncService>();
builder.Services.AddHostedService<PayrollGovernmentPaymentSyncWorker>();
builder.Services.AddScoped<PayrollServiceBillingService>();
builder.Services.AddScoped<PayrollBankMatchingService>();
builder.Services.AddScoped<SalesInvoiceService>();
builder.Services.AddScoped<InvoiceCorrectionService>();
builder.Services.AddScoped<ReportTransactionService>();
builder.Services.AddScoped<FiscalisationWorkflowService>();
builder.Services.AddScoped<FiscalisationOrchestratorService>();
builder.Services.AddSingleton<FiscalisationSubmissionFactory>();
builder.Services.AddSingleton<FiscalCreditNoteSubmissionFactory>();
builder.Services.AddScoped<FiscalisationConfigurationService>();
builder.Services.AddScoped<FiscalisedSalesInvoicePostingService>();
builder.Services.AddScoped<FiscalisedSalesCreditNotePostingService>();
builder.Services.AddScoped<FiscalCreditNoteReversalSubmissionFactory>();
builder.Services.AddScoped<FiscalisedSalesCreditNoteReversalPostingService>();
builder.Services.AddScoped<FiscalSalesInvoiceVoidSubmissionFactory>();
builder.Services.AddScoped<FiscalisedSalesInvoiceVoidPostingService>();
if (frcsVsdcEnabled)
{
    builder.Services.AddScoped<IFiscalisationGateway, FrcsVsdcFiscalisationGateway>();
}
else if (builder.Environment.IsDevelopment())
{
    builder.Services.AddScoped<IFiscalisationGateway, DevelopmentFiscalisationGateway>();
}
else
{
    builder.Services.AddScoped<IFiscalisationGateway, UnconfiguredFiscalisationGateway>();
}
builder.Services.AddScoped<RecurringSalesInvoiceService>();
builder.Services.AddScoped<RecurringInvoiceAutomationSettingsService>();
builder.Services.AddHostedService<RecurringInvoiceGenerationWorker>();
builder.Services.AddHostedService<DocumentExpiryWorker>();
builder.Services.AddHostedService<OverdueInvoiceWorker>();
builder.Services.AddHostedService<OverdueSupplierBillWorker>();
builder.Services.AddHostedService<UpcomingInvoiceWorker>();
builder.Services.AddHostedService<UpcomingSupplierBillWorker>();
builder.Services.AddHostedService<VatTurnoverMonitorWorker>();
builder.Services.AddHostedService<ImmutableDocumentIntegrityWorker>();
builder.Services.AddScoped<CustomerReceiptService>();
builder.Services.AddScoped<PaymentConnectionsService>();
builder.Services.AddScoped<BusinessPartyDocumentService>();
builder.Services.AddScoped<OrganisationDocumentService>();
builder.Services.AddScoped<XeroMigrationService>();
builder.Services.AddScoped<XeroImportPreparationService>();
builder.Services.AddScoped<XeroCutoverImportService>();
builder.Services.AddScoped<XeroMigrationAssistantService>();
builder.Services.Configure<XeroApiOptions>(builder.Configuration.GetSection(XeroApiOptions.SectionName));
builder.Services.AddHttpClient<XeroApiClient>(client =>
{
    client.Timeout = TimeSpan.FromMinutes(2);
    client.MaxResponseContentBufferSize = 30 * 1024 * 1024;
});
builder.Services.AddScoped<XeroConnectionService>();
builder.Services.AddScoped<XeroReportingService>();
builder.Services.AddScoped<XeroOpenBalanceService>();
builder.Services.AddScoped<XeroReadOnlySyncService>();
builder.Services.AddHostedService<XeroReadOnlySyncWorker>();
builder.Services.AddScoped<EmployeeReceiptService>();
builder.Services.AddScoped<ReceiptBankPurchaseService>();
builder.Services.AddScoped<DatabaseImmutableDocumentStore>();
builder.Services.AddScoped<IImmutableDocumentStore>(services =>
    services.GetRequiredService<DatabaseImmutableDocumentStore>());
builder.Services.AddScoped<IImmutableDocumentProviderDiagnostics>(services =>
{
    var configured = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ImmutableDocumentStorageOptions>>().Value;
    return configured.Provider.Equals("azure-blob", StringComparison.OrdinalIgnoreCase)
        ? services.GetRequiredService<AzureBlobImmutableDocumentProvider>()
        : services.GetRequiredService<DatabaseImmutableDocumentStore>();
});
builder.Services.AddScoped<AzureBlobImmutableDocumentProvider>();
builder.Services.AddScoped<IExternalImmutableDocumentProvider>(services =>
    services.GetRequiredService<AzureBlobImmutableDocumentProvider>());
builder.Services.AddScoped<ImmutableDocumentStorageReadinessService>();
builder.Services.AddScoped<ImmutableDocumentBackfillService>();
builder.Services.AddScoped<ImmutableDocumentIntegrityService>();
builder.Services.AddSingleton<OrganisationUpdateBroker>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<CashflowForecastService>();
builder.Services.AddScoped<CashflowScenarioService>();
builder.Services.AddScoped<FinancialRiskService>();
builder.Services.AddScoped<FinancialControlService>();
builder.Services.AddScoped<FinancialIntelligenceService>();
builder.Services.AddScoped<CashRunwayService>();
builder.Services.AddScoped<VatWorkpaperService>();
builder.Services.AddScoped<FijiVatFilingService>();
builder.Services.AddScoped<FijiTaxWorkflowService>();
builder.Services.AddScoped<ExternalFiscalReceiptService>();
builder.Services.AddScoped<NewZealandGstReturnService>();
builder.Services.AddScoped<VatTurnoverMonitorService>();
builder.Services.AddScoped<PurchasingService>();
builder.Services.AddScoped<SupplierBillDraftService>();
builder.Services.AddScoped<SupplierBillAttachmentService>();
builder.Services.AddScoped<PurchaseOrderService>();
builder.Services.AddScoped<PurchaseRequisitionService>();
builder.Services.AddScoped<PurchaseApprovalPolicyService>();
builder.Services.AddScoped<PurchaseOrderMatchService>();
builder.Services.AddScoped<RecurringSupplierBillService>();
builder.Services.AddHostedService<RecurringSupplierBillDraftGenerationWorker>();
builder.Services.AddScoped<SupplierCreditNoteService>();
builder.Services.AddScoped<BankReconciliationService>();
builder.Services.AddScoped<BankTransferService>();
builder.Services.AddScoped<BudgetService>();
builder.Services.AddScoped<BudgetReportingService>();
builder.Services.AddScoped<BudgetScopeService>();
builder.Services.AddScoped<BankStatementImportService>();
builder.Services.AddScoped<AccountingPeriodService>();
builder.Services.AddScoped<YearEndReviewService>();
builder.Services.AddScoped<YearEndReviewAttachmentService>();
builder.Services.AddScoped<AccountantReviewWorklistService>();
builder.Services.AddScoped<YearEndHandoverPackService>();
builder.Services.AddScoped<SalesCreditNoteService>();
builder.Services.AddScoped<SalesQuoteService>();
builder.Services.AddScoped<ChartOfAccountsService>();
builder.Services.AddScoped<FixedAssetService>();
builder.Services.AddScoped<ProjectService>();
builder.Services.AddScoped<ProjectProfitabilityService>();
builder.Services.AddScoped<ProjectProgressClaimService>();
builder.Services.AddScoped<ProjectRevenueRecognitionService>();
builder.Services.AddScoped<ProjectWipPostingService>();
builder.Services.AddScoped<BankRuleService>();
builder.Services.AddScoped<BankCodingMemoryService>();
builder.Services.AddScoped<BankCodingAutomationService>();
builder.Services.AddScoped<BankTransactionCodingService>();
builder.Services.AddScoped<ProductCatalogService>();
builder.Services.AddScoped<InventoryService>();
builder.Services.AddScoped<FinancialReportService>();
builder.Services.AddScoped<GroupFinancialReportService>();
builder.Services.AddScoped<GroupExchangeRateService>();
builder.Services.AddScoped<TransactionCurrencyService>();
builder.Services.AddScoped<GroupEliminationService>();
builder.Services.AddScoped<GroupAccountMappingService>();
builder.Services.AddScoped<IntercompanyReconciliationService>();
builder.Services.AddScoped<BankReconciliationService>();
builder.Services.AddScoped<BankReconciliationSessionService>();
 builder.Services.AddScoped<BankLedgerRepairService>();
builder.Services.AddScoped<BankLedgerInspectionService>();
builder.Services.AddScoped<PayrollAccountSeparationService>();
builder.Services.AddScoped<BankAccountService>();
builder.Services.AddScoped<DemoDataService>();
builder.Services.AddScoped<PlatformAdminAccessService>();
builder.Services.AddScoped<PlatformAdministrationService>();
builder.Services.AddScoped<MobileApiV1Service>();
builder.Services.AddScoped<MobileIdempotencyService>();
builder.Services.AddScoped<MobileDeviceSessionService>();
builder.Services.AddScoped<MobileClientEndpointFilter>();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.UseRateLimiter();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapMobileApiV1();
PayrollServiceBillingService.Map(app);
app.MapNzPayIntegrationEndpoints();
app.MapXeroIntegrationEndpoints();

if (mobileAuthenticationEnabled)
{
    app.MapMobileAuthenticationEndpoints();
}

// Add additional endpoints required by the Identity /Account Razor components.
app.MapAdditionalIdentityEndpoints();

// Supplier bill attachment endpoint (single registration only).
app.MapSupplierBillAttachmentEndpoints();
app.MapSalesInvoiceAttachmentEndpoints();
app.MapBusinessPartyDocumentEndpoints();
app.MapGet("/api/receipts/{organisationId:guid}/{receiptId:guid}/file", async (Guid organisationId, Guid receiptId, EmployeeReceiptService receipts, System.Security.Claims.ClaimsPrincipal principal, HttpContext http) =>
{
    var user = principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
    if (user is null) return Results.Unauthorized();
    try
    {
        var result = await receipts.ReadAsync(user, organisationId, receiptId);
        if (result is null) return Results.NotFound();
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(result.Value.Content, result.Value.Receipt.ContentType, result.Value.Receipt.FileName);
    }
    catch (UnauthorizedAccessException) { return Results.NotFound(); }
}).RequireAuthorization();
app.MapGet("/api/o/{organisationId:guid}/registration-documents/{documentId:guid}",
    async (Guid organisationId, Guid documentId, OrganisationDocumentService documents, System.Security.Claims.ClaimsPrincipal principal, HttpContext http) =>
    {
        var user = principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var content = user is null ? null : await documents.ReadAsync(user, organisationId, documentId);
        if (content is null) return Results.NotFound();
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(content, "application/pdf");
    }).RequireAuthorization();
app.MapGet("/api/o/{organisationId:guid}/xero-migration/files/{fileId:guid}",
    async (Guid organisationId, Guid fileId, XeroMigrationService migrations, System.Security.Claims.ClaimsPrincipal principal, HttpContext http) =>
    {
        var user = principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var file = user is null ? null : await migrations.ReadFileAsync(user, organisationId, fileId);
        if (file is null) return Results.NotFound();
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(file.Content, file.ContentType, file.FileName);
    }).RequireAuthorization();
app.MapGet("/api/o/{organisationId:guid}/fiji-vat/{revision:long}/schedule", async (Guid organisationId, long revision,
    FijiVatFilingService filings, ClaimsPrincipal principal, HttpContext http, CancellationToken ct) =>
{
    var user = principal.FindFirstValue(ClaimTypes.NameIdentifier);
    if (user is null) return Results.Unauthorized();
    try
    {
        var content = await filings.ReadScheduleAsync(user, organisationId, revision, ct);
        if (content is null) return Results.NotFound();
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.File(content, "text/csv; charset=utf-8", $"Fiji-VAT-schedule-{revision}.csv");
    }
    catch (UnauthorizedAccessException) { return Results.NotFound(); }
}).RequireAuthorization();
app.MapBankStatementDocumentEndpoints();
app.MapYearEndHandoverPackEndpoints();
app.MapYearEndReviewAttachmentEndpoints();

app.MapGet(
        "/health/live",
        (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { status = "healthy" });
        })
    .AllowAnonymous();
app.MapGet("/health", DatabaseReadinessAsync).AllowAnonymous();
app.MapGet("/health/ready", DatabaseReadinessAsync).AllowAnonymous();

if (app.Environment.IsDevelopment() ||
    builder.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await using var migrationScope = app.Services.CreateAsyncScope();
    var database = migrationScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await database.Database.MigrateAsync();
    var backfill = migrationScope.ServiceProvider
        .GetRequiredService<ImmutableDocumentBackfillService>();
    var backfillResult = await backfill.BackfillAsync();
    if (backfillResult.Total > 0)
    {
        app.Logger.LogInformation(
            "Backfilled {Total} retained documents into immutable storage ({BusinessPartyDocuments} contact, {SupplierBillAttachments} supplier bill, {BankStatementDocuments} bank statement).",
            backfillResult.Total,
            backfillResult.BusinessPartyDocuments,
            backfillResult.SupplierBillAttachments,
            backfillResult.BankStatementDocuments);
    }
}

if (await AccountMaintenanceCommand.TryRunAsync(app, args))
{
    return;
}

await DevelopmentAccountSeeder.SeedAsync(app);
await PlatformAdminSeeder.SeedAsync(app);
await MobileAuthenticationSeeder.SeedAsync(app);

if (builder.Configuration.GetValue<bool>("DevSeed:SeedOnly"))
{
    return;
}

app.Run();

static async Task<IResult> DatabaseReadinessAsync(
    ApplicationDbContext database,
    HttpContext context,
    CancellationToken cancellationToken)
{
    context.Response.Headers.CacheControl = "no-store";
    try
    {
        if (!await database.Database.CanConnectAsync(cancellationToken))
        {
            return Results.Json(
                new { status = "unhealthy", reason = "database_unavailable" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var pending = await database.Database
            .GetPendingMigrationsAsync(cancellationToken);
        if (pending.Any())
        {
            return Results.Json(
                new { status = "unhealthy", reason = "database_migrations_pending" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Ok(new { status = "healthy" });
    }
    catch (Exception) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Json(
            new { status = "unhealthy", reason = "database_check_failed" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}

public partial class Program;
