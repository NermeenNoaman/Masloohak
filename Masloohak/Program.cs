using Class_Library.Scraping.Amazon;
using Class_Library.Scraping.Noon;
using Hangfire;
using Masloohak.API.Mapping;
using Masloohak.Core.Configuration;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Configuration;
using Masloohak.Infrastructure.Data;
using Masloohak.Infrastructure.Jobs;
using Masloohak.Infrastructure.Repositories;
using Masloohak.Infrastructure.Scraping.Amazon;
using Masloohak.Infrastructure.Scraping.Extra;
using Masloohak.Infrastructure.Scraping.Noon;
using Masloohak.Infrastructure.Scraping.Saco;
using Masloohak.Infrastructure.Services;
using Masloohak.Jobs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Net;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// =========================================================================
// 1. DATABASE & HANGFIRE CONFIGURATION
// =========================================================================
builder.Services.AddDbContext<MasloohakDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));

// Hangfire Configuration
builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(builder.Configuration.GetConnectionString("DefaultConnection")));
builder.Services.AddHangfireServer();

// =========================================================================
// 2. IDENTITY SYSTEM CONFIGURATION
// =========================================================================
// CHANGED: AddIdentity<IdentityUser, IdentityRole> -> AddIdentity<ApplicationUser, IdentityRole>
// so the app now uses the extended user type that carries FullName.
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options => {
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 6;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireLowercase = false;

    // NEW: Lockout policy - protects Login (and password checks in general) against
    // brute-force attacks. After 5 failed attempts, the account is locked for 15 minutes.
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.AllowedForNewUsers = true;
})
.AddEntityFrameworkStores<MasloohakDbContext>()
.AddDefaultTokenProviders(); // Also powers GeneratePasswordResetTokenAsync / ResetPasswordAsync used below

// =========================================================================
// 3. AUTHENTICATION, REPOSITORIES & CORE SERVICES CONFIGURATION
// =========================================================================
var jwtSettings = builder.Configuration.GetSection("JwtSettings");
var secretKey = Encoding.UTF8.GetBytes(jwtSettings["Secret"] ?? "SuperSecretKeyThatIsVeryLongAndSecure123!");

builder.Services.AddScoped<IAuthRepository, Masloohak.Infrastructure.Repositories.AuthRepository>();

// Options Pattern for Amazon Settings
builder.Services.Configure<AmazonDiscoverySettings>(builder.Configuration.GetSection("AmazonDiscovery"));

// Named HttpClient for ZenRows
builder.Services.AddHttpClient("ZenRows", client =>
{
    client.Timeout = TimeSpan.FromSeconds(120);

    client.DefaultRequestVersion = HttpVersion.Version11;
    client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
})
.ConfigurePrimaryHttpMessageHandler(() =>
{
    return new SocketsHttpHandler
    {
        AutomaticDecompression =
            DecompressionMethods.GZip |
            DecompressionMethods.Deflate |
            DecompressionMethods.Brotli
    };
});

// Register Independent Amazon Services
builder.Services.AddScoped<AmazonDiscoveryService>();
builder.Services.AddScoped<AmazonPriceService>();
builder.Services.AddScoped<AmazonProductDetailsService>();
builder.Services.Configure<AmazonProductDetailsSettings>(
builder.Configuration.GetSection("AmazonProductDetails"));
builder.Services.Configure<NoonDiscoverySettings>(builder.Configuration.GetSection("NoonDiscovery"));
builder.Services.AddScoped<NoonDiscoveryService>();
builder.Services.AddScoped<NoonDiscoveryJob>();
builder.Services.AddScoped<NoonUpdateDetailsService>();
builder.Services.AddScoped<NoonUpdatePriceService>();
builder.Services.AddHttpClient("Saco");
builder.Services.AddScoped<SacoDiscoveryService>();
builder.Services.AddScoped<SacoUpdatePriceService>();
builder.Services.AddScoped<SacoDiscoveryJob>();
builder.Services.AddScoped<SacoUpdatePriceJob>();
builder.Services.AddHttpClient("Extra");
builder.Services.AddScoped<ExtraDiscoveryService>();
builder.Services.AddScoped<ExtraUpdatePriceService>();
builder.Services.AddScoped<ExtraDiscoveryJob>();
builder.Services.AddScoped<ExtraUpdatePriceJob>();
builder.Services.AddScoped<IProductRepository, Masloohak.Infrastructure.Repositories.ProductRepository>();
builder.Services.AddScoped<IProductService, Masloohak.Infrastructure.Services.ProductService>();
builder.Services.AddScoped<ISimilarProductService, Masloohak.Infrastructure.Services.SimilarProductService>();
// Email Settings & Services Configuration
builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("EmailSettings"));
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<IEmailTemplateBuilder, EmailTemplateBuilder>();
// Sprint 4 Repositories & Services Registration
builder.Services.AddScoped<IUserFavoriteRepository, UserFavoriteRepository>();
builder.Services.AddScoped<IUserFavoriteService, UserFavoriteService>();
builder.Services.AddScoped<IPriceAlertRepository, PriceAlertRepository>();
builder.Services.AddScoped<IPriceAlertService, PriceAlertService>();
builder.Services.AddScoped<IAffiliateRepository, AffiliateRepository>();
builder.Services.AddScoped<IAffiliateService, AffiliateService>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IArticleRepository, ArticleRepository>();
builder.Services.AddScoped<IArticleService, ArticleService>();
builder.Services.AddScoped<ICloudinaryService, CloudinaryService>();
builder.Services.Configure<CloudinarySettings>(builder.Configuration.GetSection("CloudinarySettings"));
builder.Services.AddScoped<AmazonProductFeatureBackfillService>();
builder.Services.Configure<AmazonFeatureBackfillSettings>(
    builder.Configuration.GetSection("AmazonFeatureBackfill"));
builder.Services.AddScoped<AmazonUpdateProductFeaturesJob>();


builder.Services.AddAuthentication(options => {
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})

.AddJwtBearer(options => {
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtSettings["Issuer"] ?? "MasloohakAPI",
        ValidAudience = jwtSettings["Audience"] ?? "MasloohakReactApp",
        IssuerSigningKey = new SymmetricSecurityKey(secretKey)
    };
})
.AddGoogle(options => {
    options.ClientId = builder.Configuration["Authentication:Google:ClientId"] ?? "";
    options.ClientSecret = builder.Configuration["Authentication:Google:ClientSecret"] ?? "";
});

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowReact", policy =>
    {
        policy.WithOrigins(
                "http://localhost:5173",
                "http://localhost:5174"
            )
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});
// =========================================================================
// 4. CORE ENGINE SERVICES & OPENAPI/SWAGGER JWT CONFIGURATION
// =========================================================================
builder.Services.AddControllers();
builder.Services.AddMemoryCache();
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Info.Title = "Masloohak API Engine";
        document.Info.Version = "v1";
        var requirement = new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
        {
            [new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = JwtBearerDefaults.AuthenticationScheme
                }
            }] = Array.Empty<string>()
        };
        document.SecurityRequirements.Add(requirement);
        return Task.CompletedTask;
    });
});

var app = builder.Build();

// =========================================================================
// 5. HTTP REQUEST PIPELINE (Middleware & Scheduling Configuration)
// =========================================================================
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options => {
        options.SwaggerEndpoint("/openapi/v1.json", "Masloohak API v1");
    });
}

app.UseHttpsRedirection();
app.UseHangfireDashboard();

// Schedule Independent Recurring Jobs
var recurringJobManager = app.Services.GetRequiredService<IRecurringJobManager>();

// 1) Amazon Discovery: Every TWO Weeks in Sunday at 3:00 AM
recurringJobManager.AddOrUpdate<AmazonDiscoveryJob>(
    "amazon-discovery-job",
    x => x.RunAsync(),
    "0 3 * * 0");

// 2)  Every TWO Weeks in Sunday at 6:00 AMs
recurringJobManager.AddOrUpdate<AmazonUpdateDetailsJob>(
    "amazon-update-details-job", x => x.RunAsync(), "0 6 * * 0");

// 3) Update Price: Daily at 2:00 AM
recurringJobManager.AddOrUpdate<AmazonUpdatePriceJob>(
    "amazon-update-price-job",
    x => x.RunAsync(),
    "0 2 * * *");

// 4) Noon Discovery: Every Sunday at 3:00 AM
recurringJobManager.AddOrUpdate<NoonDiscoveryJob>(
    "noon-discovery-job",
    x => x.RunAsync(),
    "0 3 * * 0");

// 5) Noon Update Details: Every Sunday at 9:00 AM
recurringJobManager.AddOrUpdate<NoonUpdateDetailsJob>(
    "noon-update-details-job",
    x => x.RunAsync(),
    "0 9 * * 0");

// 6) Noon Update Price: Daily at 1:00 AM
recurringJobManager.AddOrUpdate<NoonUpdatePriceJob>(
    "noon-update-price-job",
    x => x.RunAsync(),
    "0 1 * * *");

// 7) Saco Discovery: Every Sunday at 4:00 AM
RecurringJob.AddOrUpdate<SacoDiscoveryJob>(
    "saco-discovery-job",
    job => job.RunAsync(),
    "0 4 * * 0");

// 8) Saco Update Price: Daily at 5:00 AM
RecurringJob.AddOrUpdate<SacoUpdatePriceJob>(
    "saco-update-price-job",
    job => job.RunAsync(),
    "0 5 * * *");

// 9) Extra Discovery: Every Sunday at 2:00 AM
RecurringJob.AddOrUpdate<ExtraDiscoveryJob>(
    "extra-discovery-job",
    job => job.RunAsync(),
    "0 2 * * 0");

// 10) Extra Update Price: Daily at 3:00 AM
RecurringJob.AddOrUpdate<ExtraUpdatePriceJob>(
    "extra-update-price-job",
    job => job.RunAsync(),
    "0 3 * * *");

// 11) Schedule Price Alert Checker Job: Every Hour
recurringJobManager.AddOrUpdate<Masloohak.Infrastructure.Jobs.PriceAlertCheckJob>(
    "price-alert-check-job",
    job => job.RunAsync(),
    "0 * * * *");

// 12) Amazon Feature Backfill (ONE-TIME / MANUAL): registered but never auto-triggered.
//     Trigger manually from the Hangfire Dashboard -> Recurring Jobs -> "Trigger now".
recurringJobManager.AddOrUpdate<AmazonUpdateProductFeaturesJob>(
    "amazon-update-product-features-job",
    x => x.RunAsync(),
    Cron.Never());



app.UseCors("AllowReact");

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

// =========================================================================
// 6. DATABASE SEEDING CONFIGURATION
// =========================================================================
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    try
    {
        // CHANGED: UserManager<IdentityUser> -> UserManager<ApplicationUser>
        var userManager = services.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = services.GetRequiredService<RoleManager<IdentityRole>>();
        var configuration = services.GetRequiredService<IConfiguration>();
        Task.Run(async () =>
        {
            // CHANGED: now passes configuration so the admin bootstrap password
            // is read from AdminSettings:Password instead of being hardcoded.
            await Masloohak.Infrastructure.Data.ContextSeed.SeedRolesAndAdminAsync(userManager, roleManager, configuration);
        }).Wait();
    }
    catch (Exception ex)
    {
        var logger = services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "An unhandled error occurred during the database seeding process.");
    }
}

app.Run();