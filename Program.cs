using Microsoft.EntityFrameworkCore;
using devjamin.Models;
using devjamin.Services;
using AspNetCoreRateLimit;
using devjamin.Controllers;
using Microsoft.AspNetCore.ResponseCompression;
using WebMarkupMin.AspNetCoreLatest;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllersWithViews();
// Add database context

// Purge Cloudflare's cache after a save that changes public content
builder.Services.AddSingleton<CloudflareCachePurger>();
builder.Services.AddSingleton<CachePurgeInterceptor>();

builder.Services.AddDbContext<BlogDbContext>((services, options) =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection"))
        .AddInterceptors(services.GetRequiredService<CachePurgeInterceptor>()));

// Keep the keys that sign login cookies and antiforgery tokens in a folder that
// survives restarts (a Docker volume in production). Without this they live in
// memory only, and every restart or deploy logs the admin out.
var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrEmpty(dataProtectionKeysPath))
{
    builder.Services.AddDataProtection()
        .SetApplicationName("devjamin")
        .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));
}

// Configure identity services to use Entity Framework and DbContext
builder.Services.AddDefaultIdentity<ApplicationUser>(options =>
{
    options.User.RequireUniqueEmail = true;
    options.SignIn.RequireConfirmedEmail = false;

    // Ten wrong passwords lock the account for five minutes. Kept short, because
    // anyone can trigger it; the per-visitor limit on /Admin/Login (IpRateLimiting
    // in appsettings.Production.json) stops a single visitor well before this.
    options.Lockout.MaxFailedAccessAttempts = 10;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
})
.AddEntityFrameworkStores<BlogDbContext>();

// Create admin user
builder.Services.AddHostedService<SystemInitController>();

// Cleanup service for draft posts
builder.Services.AddHostedService<DraftCleanupService>();

// Email service and settings
builder.Services.Configure<EmailService.EmailSettings>(builder.Configuration.GetSection("EmailSettings"));
builder.Services.AddSingleton<IEmailService, EmailService>();

// Configure CORS policy
builder.Services.AddCors(options =>
{
    options.AddPolicy("SameOriginPolicy",
        builder =>
        {
            builder.WithOrigins("https://www.devjamin.com")
                   .AllowAnyHeader()
                   .AllowAnyMethod();
        });
});

builder.Services.AddMemoryCache();

// Rate limiting services
builder.Services.AddMemoryCache();
builder.Services.Configure<IpRateLimitOptions>(builder.Configuration.GetSection("IpRateLimiting"));
builder.Services.AddInMemoryRateLimiting();
builder.Services.AddSingleton<IRateLimitConfiguration, RateLimitConfiguration>();

// Add compression services
if (!builder.Environment.IsDevelopment())
{
    builder.Services.AddResponseCompression(options =>
    {
        options.EnableForHttps = true;
        options.Providers.Add<BrotliCompressionProvider>();
        options.Providers.Add<GzipCompressionProvider>();
    });

    // Configure compression level
    builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
    {
        options.Level = System.IO.Compression.CompressionLevel.Optimal;
    });

    builder.Services.Configure<GzipCompressionProviderOptions>(options =>
    {
        options.Level = System.IO.Compression.CompressionLevel.Optimal;
    });
}

// Add WebMarkupMin services
if (!builder.Environment.IsDevelopment())
{
    builder.Services.AddWebMarkupMin(options =>
    {
        options.AllowMinificationInDevelopmentEnvironment = true;
        options.AllowCompressionInDevelopmentEnvironment = true;
    })
    .AddHtmlMinification(options =>
    {
        options.MinificationSettings.RemoveRedundantAttributes = true;
        options.MinificationSettings.RemoveHttpProtocolFromAttributes = true;
        options.MinificationSettings.RemoveHttpsProtocolFromAttributes = true;
        options.MinificationSettings.MinifyEmbeddedCssCode = true;
        options.MinificationSettings.MinifyInlineCssCode = true;
        options.MinificationSettings.MinifyEmbeddedJsCode = true;
        options.MinificationSettings.MinifyInlineJsCode = true;
        options.MinificationSettings.RemoveOptionalEndTags = false;
    });
}

// Add HTTP client factory
builder.Services.AddHttpClient();

var app = builder.Build();

// Add compression middleware
if (!app.Environment.IsDevelopment())
{
    app.UseResponseCompression();
}

app.UseResponseCaching();

// Use CORS policy
app.UseCors("SameOriginPolicy");

// Use rate limiting middleware
app.UseIpRateLimiting();

// Bring the database schema up to date before serving (creates it on an empty database)
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var dbContext = services.GetRequiredService<BlogDbContext>();
    dbContext.Database.Migrate();
}

app.Logger.LogInformation("Cloudflare cache purge after content changes: {State}",
    app.Services.GetRequiredService<CloudflareCachePurger>().IsConfigured ? "on" : "off (CF_ZONE_ID or CF_API_TOKEN not set)");

// Configure HTTP request pipeline
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

// Friendly error pages (e.g. 404) for public pages; API and admin responses are left untouched
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/API", StringComparison.OrdinalIgnoreCase)
        && !context.Request.Path.StartsWithSegments("/Admin", StringComparison.OrdinalIgnoreCase),
    branch => branch.UseStatusCodePagesWithReExecute("/Error/{0}"));

app.UseHttpsRedirection();

// Apply caching but only in production
if (app.Environment.IsDevelopment())
{
    app.UseStaticFiles();
}
else
{
    app.UseStaticFiles(new StaticFileOptions
    {
        OnPrepareResponse = ctx =>
        {
            const int durationInSeconds = 60 * 60 * 24 * 365; // 1 year
            ctx.Context.Response.Headers[HeaderNames.CacheControl] =
                $"public, max-age={durationInSeconds}";
        }
    });
}

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

// Add WebMarkupMin middleware in production
if (!app.Environment.IsDevelopment())
{
    app.UseWebMarkupMin();
}

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();
