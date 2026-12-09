using System.Globalization;
using System.Security.Claims;
using BudgetApp;
using BudgetApp.Data;
using BudgetApp.Options;
using BudgetApp.Services;
using BudgetApp.ViewModels;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<BudgetOptions>(builder.Configuration.GetSection(BudgetOptions.SectionName));

builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = 209_715_200);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 209_715_200);

builder.Services.AddDbContext<BudgetDbContext>((sp, o) =>
{
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var opt = sp.GetRequiredService<IOptions<BudgetOptions>>().Value;
    var path = Path.IsPathRooted(opt.DatabasePath)
        ? opt.DatabasePath
        : Path.Combine(env.ContentRootPath, opt.DatabasePath);
    var dir = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(dir))
        Directory.CreateDirectory(dir);
    o.UseSqlite($"Data Source={path}");
});

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<CurrentUserService>();
builder.Services.AddScoped<PdfTextExtractor>();
builder.Services.AddScoped<ExpenseClassifier>();
builder.Services.AddScoped<BudgetEtlService>();
builder.Services.AddScoped<SpendingService>();
builder.Services.AddScoped<BudgetGoalService>();
builder.Services.AddScoped<LlmService>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<TotpService>();
builder.Services.Configure<ChatOptions>(builder.Configuration.GetSection(ChatOptions.SectionName));
builder.Services.AddScoped<ChatService>();
builder.Services.AddSingleton<ChatJobs>();
builder.Services.AddScoped<AiClassificationService>();
builder.Services.AddHttpClient();
builder.Services.Configure<PlaidOptions>(builder.Configuration.GetSection(PlaidOptions.SectionName));
builder.Services.AddHttpClient("Plaid", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<PlaidService>();
builder.Services.AddHostedService<PlaidSyncBackgroundService>();

// Persist data protection keys to the Data volume so cookies survive container restarts
var keysDir = Path.Combine(
    builder.Environment.ContentRootPath,
    builder.Configuration["Budget:DatabasePath"] is { } p
        ? Path.Combine(Path.GetDirectoryName(p) ?? "Data", "keys")
        : "Data/keys");
Directory.CreateDirectory(keysDir);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir))
    .SetApplicationName("BudgetApp");

var kc = builder.Configuration.GetSection("Keycloak");
// Refuse to start outside Development without real Keycloak credentials. The old placeholder values
// were published in this (public) repo, so they count as missing.
if (!builder.Environment.IsDevelopment())
{
    string[] published = ["budget-web-secret-change-me", "admin"];
    foreach (var key in new[] { "ClientSecret", "AdminPassword" })
    {
        var value = kc[key];
        if (string.IsNullOrWhiteSpace(value) || published.Contains(value))
            throw new InvalidOperationException(
                $"Keycloak:{key} is missing or still a published placeholder. Set it in .env before starting.");
    }
}
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/Account/Login";
        o.AccessDeniedPath = "/Account/AccessDenied";
        o.ExpireTimeSpan = TimeSpan.FromHours(10);
        o.SlidingExpiration = true;
    })
    .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, o =>
    {
        o.Authority = kc["Authority"];
        o.RequireHttpsMetadata = false; // Keycloak is on internal HTTP
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateAudience = false,   // Keycloak ROPC tokens don't set audience to client ID
            NameClaimType = "preferred_username",
        };
        o.Events = new JwtBearerEvents
        {
            // Audience isn't set on Keycloak password-grant tokens, so check the issuing client instead,
            // and for users with 2FA on, only accept tokens from a session that passed /api/auth/token's code check.
            OnTokenValidated = async ctx =>
            {
                string? Claim(string name) => ctx.SecurityToken switch
                {
                    JsonWebToken j when j.TryGetPayloadValue<string>(name, out var v) => v,
                    System.IdentityModel.Tokens.Jwt.JwtSecurityToken j => j.Claims.FirstOrDefault(c => c.Type == name)?.Value,
                    _ => null
                };

                if (!string.Equals(Claim("azp"), kc["ClientId"], StringComparison.Ordinal))
                {
                    ctx.Fail("Token was not issued for this app.");
                    return;
                }

                var sub = Claim("sub");
                var db  = ctx.HttpContext.RequestServices.GetRequiredService<BudgetDbContext>();
                var needsTotp = await db.BudgetUsers.AsNoTracking()
                    .AnyAsync(u => u.Id == sub && u.TotpEnabled, ctx.HttpContext.RequestAborted).ConfigureAwait(false);
                if (!needsTotp) return;

                var sid = Claim("sid");
                var verified = sid is not null && await db.ApiTotpSessions.AsNoTracking()
                    .AnyAsync(s => s.Sid == sid && s.UserId == sub, ctx.HttpContext.RequestAborted).ConfigureAwait(false);
                if (!verified)
                    ctx.Fail("Two-factor verification required.");
            }
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddControllersWithViews();

var app = builder.Build();

CultureInfo.DefaultThreadCurrentCulture = MoneyFormat.Usd;
CultureInfo.DefaultThreadCurrentUICulture = MoneyFormat.Usd;

using (var scope = app.Services.CreateScope())
{
    var env = scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>();
    var opt = scope.ServiceProvider.GetRequiredService<IOptions<BudgetOptions>>().Value;
    foreach (var rel in new[] { opt.StatementInboxPath, opt.StatementProcessedPath })
    {
        var full = Path.IsPathRooted(rel) ? rel : Path.Combine(env.ContentRootPath, rel);
        Directory.CreateDirectory(full);
    }

    var db = scope.ServiceProvider.GetRequiredService<BudgetDbContext>();
    db.Database.EnsureCreated();
    await db.EnsureSchemaAsync().ConfigureAwait(false);
}

if (args.Length > 0 && string.Equals(args[0], "etl", StringComparison.OrdinalIgnoreCase))
{
    static string? Arg(string[] a, string name)
    {
        for (var i = 0; i < a.Length - 1; i++)
            if (string.Equals(a[i], name, StringComparison.OrdinalIgnoreCase))
                return a[i + 1];
        return null;
    }

    var ym = Arg(args, "--ym") ?? MonthHelper.FormatYm(MonthHelper.ParseMonth(null));
    var month = MonthHelper.ParseMonth(ym);
    var etlUserId = Arg(args, "--user") ?? "";
    using var cliScope = app.Services.CreateScope();
    var etl = cliScope.ServiceProvider.GetRequiredService<BudgetEtlService>();
    var folder = MonthInboxFolderFactory.MonthFolderName(month);
    var run = await etl.RunAsync(month.Year, folder, etlUserId, CancellationToken.None).ConfigureAwait(false);
    Console.WriteLine(run.Success
        ? $"OK: {run.TransactionsInserted} new, {run.TransactionsSkippedDuplicate} dupes, {run.FilesSeen} PDFs."
        : "ERROR: Import failed. See server logs.");
    return;
}

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Dashboard/Index");

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
});

app.UseRouting();
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new RequestCulture(MoneyFormat.Usd),
    SupportedCultures = [MoneyFormat.Usd],
    SupportedUICultures = [MoneyFormat.Usd]
});

app.UseAuthentication();

// Redirect authenticated-but-unapproved users to /Account/Pending
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
    {
        var path = context.Request.Path.Value ?? "";
        var isPublicPath = path.StartsWith("/Account", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWith("/_", StringComparison.OrdinalIgnoreCase);

        if (!isPublicPath && context.User.FindFirstValue("budget_approved") != "true")
        {
            context.Response.Redirect("/Account/Pending");
            return;
        }
    }
    await next(context).ConfigureAwait(false);
});

app.UseAuthorization();
app.MapStaticAssets();
app.MapControllerRoute(
        name: "default",
        pattern: "{controller=Dashboard}/{action=Index}/{id?}")
    .WithStaticAssets();

app.Run();
