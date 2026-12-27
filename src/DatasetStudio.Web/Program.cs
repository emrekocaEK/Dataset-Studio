using System.Globalization;
using DatasetStudio.Application;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure;
using DatasetStudio.Infrastructure.Identity;
using DatasetStudio.Infrastructure.Persistence;
using DatasetStudio.Web.Hosting;
using DatasetStudio.Web.Hubs;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.Middleware;
using DatasetStudio.Web.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Localization;
using Serilog;
using Serilog.Events;

namespace DatasetStudio.Web;

public partial class Program
{
    private const long MaxUploadBytes = 110L * 1024 * 1024;

    public static async Task<int> Main(string[] args)
    {
        var isDevelopmentEnv = string.Equals(
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
            Environments.Development,
            StringComparison.OrdinalIgnoreCase);

        var isTestingEnv = string.Equals(
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
            "Testing",
            StringComparison.OrdinalIgnoreCase);

        var noBrowserArg = DesktopLauncher.HasNoBrowserArg(args);
        var shouldUseMutex = !isDevelopmentEnv && !isTestingEnv && !noBrowserArg;

        Mutex? singleInstanceMutex = null;
        if (shouldUseMutex && !DesktopLauncher.TryAcquireSingleInstance(out singleInstanceMutex))
        {
            await DesktopLauncher.TryOpenExistingInstanceAsync(DesktopLauncher.GetInstanceFilePath());
            return 0;
        }

        try
        {
            var dataRoot = DesktopLauncher.ResolveDataRoot();
            var logsDir = Path.Combine(dataRoot, "logs");
            Directory.CreateDirectory(logsDir);

            var options = new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = isDevelopmentEnv || isTestingEnv
                    ? Directory.GetCurrentDirectory()
                    : AppContext.BaseDirectory
            };

            var builder = WebApplication.CreateBuilder(options);

            // Re-evaluate environment using builder.Environment (supports --environment flag)
            var isDev = builder.Environment.IsDevelopment();
            var isTesting = builder.Environment.IsEnvironment("Testing");

            builder.Host.UseSerilog((ctx, services, cfg) => cfg
                .Enrich.FromLogContext()
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
                .WriteTo.Console()
                .WriteTo.File(
                    Path.Combine(logsDir, "log-.txt"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    shared: true));

            // Upload limits (110 MB)
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Limits.MaxRequestBodySize = MaxUploadBytes;
            });

            builder.Services.Configure<FormOptions>(form =>
            {
                form.MultipartBodyLengthLimit = MaxUploadBytes;
            });

            // Desktop EXE port binding when URLs are not explicitly supplied
            if (!isDev && !isTesting && !DesktopLauncher.HasExplicitUrlsArg(args, builder.Configuration))
            {
                var preferredPort = builder.Configuration.GetValue("App:PreferredPort", 5280);
                var selectedPort = PortSelector.PickPort(preferredPort);
                builder.WebHost.UseUrls($"http://127.0.0.1:{selectedPort}");
            }

            // Core Web abstractions registered BEFORE AddInfrastructure
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();
            builder.Services.AddSingleton<IResearchProgressNotifier, SignalRResearchNotifier>();

            // Application & Infrastructure layers
            builder.Services.AddApplication();
            builder.Services.AddInfrastructure(builder.Configuration);

            // Identity
            builder.Services
                .AddIdentity<AppUser, IdentityRole<Guid>>(opts =>
                {
                    opts.Password.RequiredLength = 8;
                    opts.Password.RequireNonAlphanumeric = false;
                    opts.Lockout.MaxFailedAccessAttempts = 5;
                    opts.User.RequireUniqueEmail = true;
                })
                .AddEntityFrameworkStores<AppDbContext>()
                .AddDefaultTokenProviders();

            builder.Services.ConfigureApplicationCookie(opts =>
            {
                opts.LoginPath = "/Account/Login";
                opts.AccessDeniedPath = "/Account/Login";
                opts.SlidingExpiration = true;
                opts.ExpireTimeSpan = TimeSpan.FromDays(7);
                opts.Cookie.HttpOnly = true;
                opts.Cookie.SameSite = SameSiteMode.Lax;
            });

            // Antiforgery
            builder.Services.AddAntiforgery(opts =>
            {
                opts.HeaderName = "X-CSRF-TOKEN";
            });

            // Localization (JSON embedded resources, default TR, supported TR/EN)
            builder.Services.AddSingleton<JsonStringLocalizerFactory>();
            builder.Services.AddSingleton<IStringLocalizerFactory>(sp =>
                sp.GetRequiredService<JsonStringLocalizerFactory>());
            builder.Services.AddLocalization();

            builder.Services.Configure<RequestLocalizationOptions>(opts =>
            {
                var supported = new[] { new CultureInfo("tr"), new CultureInfo("en") };
                opts.DefaultRequestCulture = new RequestCulture("tr");
                opts.SupportedCultures = supported;
                opts.SupportedUICultures = supported;
                opts.RequestCultureProviders = [new CookieRequestCultureProvider()];
            });

            // MVC & SignalR
            builder.Services.AddControllersWithViews()
                .AddJsonOptions(opts =>
                {
                    opts.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
                    opts.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
                })
                .AddViewLocalization()
                .AddDataAnnotationsLocalization(opts =>
                {
                    opts.DataAnnotationLocalizerProvider = (type, factory) =>
                        factory.Create(typeof(SharedResource));
                });

            builder.Services.AddSignalR();

            var app = builder.Build();

            // Static file provider: physical in Development, embedded manifest in Production/single-file EXE
            IFileProvider staticFileProvider =
                app.Environment.IsDevelopment() &&
                !string.IsNullOrEmpty(app.Environment.WebRootPath) &&
                Directory.Exists(app.Environment.WebRootPath)
                    ? new PhysicalFileProvider(app.Environment.WebRootPath)
                    : new ManifestEmbeddedFileProvider(typeof(Program).Assembly, "wwwroot");

            if (!app.Environment.IsDevelopment())
            {
                app.Environment.WebRootFileProvider = staticFileProvider;
                app.UseExceptionHandler("/Home/Error");
            }
            else
            {
                app.UseDeveloperExceptionPage();
            }

            app.UseRequestLocalization();
            app.UseStaticFiles(new StaticFileOptions { FileProvider = staticFileProvider });

            app.UseRouting();

            app.UseMiddleware<DatabaseGateMiddleware>();
            app.UseAuthentication();
            app.UseMiddleware<FirstRunMiddleware>();
            app.UseAuthorization();

            app.MapGet("/health", (IDatabaseState db) =>
                Results.Ok(new
                {
                    status = "ok",
                    dbReady = db.IsReady,
                    dbError = db.IsReady ? null : db.LastError
                }))
                .AllowAnonymous();

            app.MapHub<ResearchHub>("/hubs/research");

            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}");

            var shouldWriteInstance = !isDev && !isTesting;
            var launchBrowserConfig = app.Configuration.GetValue("App:LaunchBrowser", true);
            var shouldOpenBrowser = shouldWriteInstance && !noBrowserArg && launchBrowserConfig;
            var instanceFilePath = DesktopLauncher.GetInstanceFilePath();

            if (shouldWriteInstance)
            {
                app.Lifetime.ApplicationStopping.Register(() => DesktopLauncher.DeleteInstanceFile(instanceFilePath));

                try
                {
                    await app.StartAsync();
                }
                catch (IOException)
                {
                    app.Urls.Clear();
                    app.Urls.Add("http://127.0.0.1:0");
                    await app.StartAsync();
                }

                var listeningUrl = DesktopLauncher.GetListeningUrl(app.Services) ?? "http://127.0.0.1:5280";
                await DesktopLauncher.WriteInstanceFileAsync(instanceFilePath, listeningUrl);
                DesktopLauncher.PrintBanner(listeningUrl, dataRoot, shouldOpenBrowser);

                if (shouldOpenBrowser)
                {
                    DesktopLauncher.OpenBrowser(listeningUrl);
                }

                await app.WaitForShutdownAsync();
                return 0;
            }

            await app.RunAsync();
            return 0;
        }
        finally
        {
            if (singleInstanceMutex is not null)
            {
                try
                {
                    singleInstanceMutex.ReleaseMutex();
                }
                catch
                {
                    // Ignore if not owned.
                }

                singleInstanceMutex.Dispose();
            }
        }
    }
}
