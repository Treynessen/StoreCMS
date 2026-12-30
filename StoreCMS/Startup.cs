using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Treynessen;
using Treynessen.Translit;
using Treynessen.Security;
using Treynessen.Extensions;
using Treynessen.Middlewares;
using Treynessen.Localization;
using Treynessen.LogManagement;
using Treynessen.Database.Context;
using Treynessen.Database.Backup;
using Treynessen.ImagesManagement;
using Treynessen.RequestManagement;
using Treynessen.SettingsManagement;
using Treynessen.Hosting;
using Treynessen.TemplatesManagement.PublicTemplates;
using Treynessen.Feeds;

public class Startup
{
    private readonly IConfiguration configuration;

    public Startup(IConfiguration configuration) => this.configuration = configuration;

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddSingleton<DatabaseMaintenance>();
        services.AddSingleton<PublicTemplateCatalog>();
        services.AddSingleton<FeedStorage>();
        services.AddSingleton<BackupUploadSlot>();
        services.AddSingleton(provider => new DatabaseRestoreService(
            provider.GetRequiredService<DatabaseMaintenance>(), provider.GetRequiredService<EngineRestart>(),
            provider.GetRequiredService<IWebHostEnvironment>().ContentRootPath, () =>
            {
                using var scope = provider.CreateScope();
                return scope.ServiceProvider.GetRequiredService<ConfigurationHandler>().DbConfiguration["ConnectionString"];
            }, provider.GetRequiredService<IHostApplicationLifetime>()));

        services.AddScoped(provider =>
        {
            IWebHostEnvironment env = provider.GetRequiredService<IWebHostEnvironment>();
            return new ConfigurationHandler(System.IO.Path.Combine(env.ContentRootPath, "Settings", "config.json"));
        });
        services.AddSingleton(provider =>
        {
            using var scope = provider.CreateScope();
            try
            {
                var handler = scope.ServiceProvider.GetRequiredService<ConfigurationHandler>();
                return new AdminPanelAddress(handler.ReadAdminPanelSettings().RelativePath);
            }
            catch (System.IO.InvalidDataException error) { throw new CmsStartupException("AdminPanelPathInvalid", error); }
        });

        bool slowSql = bool.TryParse(configuration["TechnicalLogging:SlowSqlEnabled"], out bool enabled) && enabled;
        if (slowSql) services.AddSingleton<SlowCommandLog>();
        services.AddDbContext<CMSDatabase>((provider, options) =>
        {
            ConfigurationHandler configHandler = provider.GetRequiredService<ConfigurationHandler>();
            options.UseNpgsql(configHandler.DbConfiguration["ConnectionString"]);
            if (slowSql) options.AddInterceptors(provider.GetRequiredService<SlowCommandLog>());
        });

        services.AddSingleton(provider => new DatabaseBackupValidator(
            provider.GetRequiredService<IWebHostEnvironment>().ContentRootPath));

        services.AddScoped(provider => new DatabaseBackupExporter(
            provider.GetRequiredService<ConfigurationHandler>().DbConfiguration["ConnectionString"],
            provider.GetRequiredService<IWebHostEnvironment>().ContentRootPath,
            provider.GetRequiredService<ILogger<DatabaseBackupExporter>>()));

        services.AddTransient(provider =>
        {
            ConfigurationHandler configHandler = provider.GetRequiredService<ConfigurationHandler>();
            return new AccessLevelConfiguration(configHandler.AccessConfiguration, provider.GetService<ILoggerFactory>());
        });

        services.AddSingleton<EnRuTranslit>();

        services.AddTransient<ILoginFormLocalization>(provider => new RuLoginFormLocalization());
        services.AddTransient<IAdminPanelPageLocalization>(provider => new RuAdminPanelPageLocalization());
        services.AddTransient<IMainPageLocalization>(provider => new RuMainPageLocalization());
        services.AddTransient<IVisitorsLocalization>(provider => new RuVisitorsLocalization());
        services.AddTransient<IPagesLocalization>(provider => new RuPagesLocalization());
        services.AddTransient<ICategoriesAndProductsLocalization>(provider => new RuCategoriesAndProductsLocalization());
        services.AddTransient<IRedirectionsLocalization>(provider => new RuRedirectionsLocalization());
        services.AddTransient<ITemplatesLocalization>(provider => new RuTemplatesLocalization());
        services.AddTransient<IFileManagerLocalization>(provider => new RuFileManagerLocalization());
        services.AddTransient<IUsersLocalization>(provider => new RuUsersLocalization());
        services.AddTransient<IUserActionsLocalization>(provider => new RuUserActionsLocalization());
        services.AddTransient<IUserTypesLocalization>(provider => new RuUserTypesLocalization());
        services.AddTransient<ISynonymsForStringsLocalization>(provider => new RuSynonymsForStringsLocalization());
        services.AddTransient<IUserProfileLocalization>(provider => new RuUserProfileLocalization());
        services.AddTransient<ISettingsLocalization>(provider => new RuSettingsLocalization());

        services.AddTransient<IAdminPanelLogLocalization>(provider => new RuAdminPanelLogLocalization());

        services.AddSingleton(provider => new TimedHostedService(provider.GetRequiredService<IServiceScopeFactory>(),
            System.TimeProvider.System, provider.GetRequiredService<DatabaseMaintenance>()));
        services.AddHostedService(provider => provider.GetRequiredService<TimedHostedService>());

        AdminAntiforgery.Configure(services);
        services.AddMvc(options =>
        {
            options.EnableEndpointRouting = false;
            options.Filters.Add(new Treynessen.TemplatesManagement.RazorResultDiagnostics());
        });

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.None;
            if (!configuration.GetValue<bool>("ReverseProxy:TrustLocalNginx"))
                return;

            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            options.KnownProxies.Add(IPAddress.Loopback);
            options.ForwardLimit = 1;
        });
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment env, AdminPanelAddress adminAddress)
    {
        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        app.UseForwardedHeaders();
        app.UseMiddleware<TechnicalHttp>();
        app.UseMiddleware<DatabaseMaintenanceMiddleware>();
        app.MapWhen(FeedHttp.IsRequest, feeds =>
        {
            feeds.UseMiddleware<FeedHttp>();
            feeds.UseMvc(routes => routes.MapRoute(
                name: "feed_not_found",
                template: "{*requestString}",
                defaults: new { controller = "Page", action = "PageNotFound" }));
        });
        app.UseMiddleware<DatabaseBackupHttp>();
        app.Map("/" + ProductDeletionFiles.StagingDirectoryName,
            staging => staging.Run(context =>
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return System.Threading.Tasks.Task.CompletedTask;
            }));
        app.UseSitemap();
        app.UseForcedGarbageCollection();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = sfr =>
            {
                sfr.Context.Features.Set(TechnicalHttp.StaticResponse.Instance);
                sfr.Context.Response.Headers.Add("Cache-Control", "private, max-age=604800");
            }
        });
        app.UseMvc(routeBuilder =>
        {
            routeBuilder.MapRoute(
                name: "search_page",
                template: "~/search",
                defaults: new { controller = "Page", action = "SearchPage" }
            );
            routeBuilder.MapRoute(
                name: "admin_panel",
                template: "~/" + adminAddress.RelativePath,
                defaults: new { controller = "AdminPanel", action = "AdminPanel" }
            );
            routeBuilder.MapRoute(
                name: "some_page",
                template: "{*requestString}",
                defaults: new { controller = "Page", action = "RequestHandler" },
                constraints: new { requestString = new RequestConstraint() }
            );
            routeBuilder.MapRoute(
                name: "page_not_found",
                template: "{*requestString}",
                defaults: new { controller = "Page", action = "PageNotFound" }
            );
        });
    }
}
