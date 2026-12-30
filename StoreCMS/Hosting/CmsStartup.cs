using System;
using System.IO;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Treynessen.Security.Installation.Automatic;
using Treynessen.Security.Installation.Bootstrap;
using Treynessen.SettingsManagement;
using Treynessen.LogManagement;
using Treynessen.Database.Context;
using Treynessen.Extensions;
using Treynessen.Feeds;
using Treynessen.TemplatesManagement.PublicTemplates;

namespace Treynessen.Hosting;

public sealed class CmsStartupException : Exception
{
    public string Code { get; }
    internal CmsStartupException(string code, Exception inner = null) : base(code, inner) => Code = code;
}

public static class CmsStartup
{
    public static IHostBuilder CreateHostBuilder(string[] args) => CreateHostBuilder(args, null);

    internal static IHostBuilder CreateHostBuilder(string[] args, TechnicalJournal journal, bool supervised = false) => Host.CreateDefaultBuilder(args)
        .ConfigureLogging((context, logging) =>
        {
            logging.ClearProviders();
            logging.AddFilter<TechnicalLoggerProvider>((_, level) => level >= LogLevel.Information);
            journal?.Attach(context.HostingEnvironment.ContentRootPath);
            logging.Services.AddSingleton<ILoggerProvider>(_ =>
            {
                var active = journal ?? new TechnicalJournal();
                active.Attach(context.HostingEnvironment.ContentRootPath);
                return new TechnicalLoggerProvider(active, ownsJournal: journal == null);
            });
        })
        .ConfigureServices((context, services) =>
        {
            services.AddSingleton(provider =>
                new EngineRestart(supervised, provider.GetRequiredService<IHostApplicationLifetime>()));
            services.AddDataProtection()
                .PersistKeysToFileSystem(new System.IO.DirectoryInfo(Path.Combine(context.HostingEnvironment.ContentRootPath,
                    "App_Data", "DataProtection")));
        })
        .ConfigureWebHostDefaults(web => web.UseWebRoot("Storage")
            .UseSetting(WebHostDefaults.ApplicationKey, typeof(Startup).Assembly.GetName().Name)
            .UseSetting(WebHostDefaults.PreventHostingStartupKey, "true")
            .UseStartup<Startup>());

    public static async Task InitializeAsync(IServiceProvider services, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var scope = services.CreateScope();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("StoreCMS.Startup");
        ConfigurationHandler configuration;
        try { configuration = scope.ServiceProvider.GetRequiredService<ConfigurationHandler>(); }
        catch (Exception error)
        {
            TechnicalLog.Mark(error, Operation.ReadConfiguration, FailureStage.Read);
            throw new CmsStartupException("ConfigurationUnavailable", error);
        }
        string connectionString = ValidateConfiguration(configuration);
        var address = services.GetRequiredService<AdminPanelAddress>();
        var environment = services.GetRequiredService<IWebHostEnvironment>();
        if (AdminPanelAddress.IsSystemOrStoragePath(environment, address.RelativePath))
            throw new CmsStartupException("AdminPanelPathConflict");
        string language = configuration.GetConfigValue("LanguageSettings:CurrentLanguage");
        if (language != null)
        {
            try
            {
                var culture = new CultureInfo(language);
                CultureInfo.CurrentCulture = culture;
                CultureInfo.DefaultThreadCurrentCulture = culture;
            }
            catch (CultureNotFoundException error)
            {
                logger.Record(LogLevel.Warning, new TechnicalEvent(TechnicalCode.ConfigurationFallback,
                    Operation.ReadConfiguration, FailureStage.ConfigureCulture), error);
            }
        }
        await InitializeDatabaseAsync(connectionString, logger, environment, token);
        try { await services.GetRequiredService<PublicTemplateCatalog>().LoadAsync(connectionString, token); }
        catch (PublicTemplateSourceException error)
        {
            Console.Error.WriteLine($"StoreCMS: ошибка исходника DSL — {error.Location}.");
            throw new CmsStartupException("PublicTemplateSnapshotUnavailable", error);
        }
        catch (Exception error) when (error is PublicTemplateException or NpgsqlException or InvalidOperationException)
        {
            throw new CmsStartupException("PublicTemplateSnapshotUnavailable", error);
        }
        token.ThrowIfCancellationRequested();
        try
        {
            services.GetRequiredService<FeedStorage>().Initialize(services.GetRequiredService<PublicTemplateCatalog>().Current);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new CmsStartupException("FeedStorageUnavailable", error);
        }
        var database = scope.ServiceProvider.GetRequiredService<CMSDatabase>();
        if (AdminPanelAddress.IsUsedByPublicContent(database, address.RelativePath))
            throw new CmsStartupException("AdminPanelPathConflict");
        if (AdminPanelAddress.HasExistingFeedConflict(database, environment))
            logger.Record(LogLevel.Warning, new TechnicalEvent(TechnicalCode.FeedPathConflict, Operation.StartHost, FailureStage.Validate));
        configuration.ResetAdminPathRecommendation(address.RelativePath);
    }

    private static async Task InitializeDatabaseAsync(string connectionString, ILogger logger, IWebHostEnvironment environment, CancellationToken token)
    {
        // [Комментарий ИИ-агента]: Согласованная автоматическая установка использует прежние receipt/marker и не восстанавливает завершённую установку.
        var result = await AutomaticPostgreSqlInstallation.RunAsync(connectionString,
            InitialInstallationPermission.AllowInitialInstallation, token,
            initialPassword: Environment.GetEnvironmentVariable("STORECMS_INITIAL_ADMIN_PASSWORD"),
            readLegacyProductBlock: () =>
            {
                string path = environment.GetProductBlockTemplateFullPath();
                try { return File.ReadAllText(path); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
            });
        token.ThrowIfCancellationRequested();
        if (!result.CanStart)
        {
            var failure = new CmsStartupException(result.Code + (result.DiagnosticCode == null ? "" : "/" + result.DiagnosticCode), result.Failure);
            TechnicalLog.Mark(failure, Operation.Install, FailureStage.Validate, result.CommitOutcome);
            throw failure;
        }
        logger.Record(LogLevel.Information, new TechnicalEvent(result.Code == "InstallationCompleted"
            ? TechnicalCode.InstallationCompleted : TechnicalCode.InstallationPreserved, Operation.Install,
            CommitOutcome: result.Code == "InstallationCompleted" ? CommitOutcome.Committed : CommitOutcome.Unspecified));
    }

    public static string ValidateConfiguration(ConfigurationHandler configuration)
    {
        if (!string.Equals(configuration.DbConfiguration["Database"], "PostgreSQL", StringComparison.OrdinalIgnoreCase))
            throw InvalidConfiguration("PostgreSqlProviderRequired");
        string value = configuration.DbConfiguration["ConnectionString"];
        if (string.IsNullOrWhiteSpace(value)) throw InvalidConfiguration("ConnectionStringRequired");
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(value);
            if (!IPAddress.TryParse(settings.Host, out _) || string.IsNullOrWhiteSpace(settings.Username)
                || !Regex.IsMatch(settings.Database ?? "", "^[a-zA-Z_][a-zA-Z0-9_]{0,62}$")
                || settings.Database is "postgres" or "template0" or "template1")
                throw InvalidConfiguration("ExplicitTargetRequired");
        }
        catch (CmsStartupException) { throw; }
        catch (Exception error) { throw InvalidConfiguration("InvalidConnectionConfiguration", error); }
        return value;
    }

    private static CmsStartupException InvalidConfiguration(string code, Exception error = null)
    {
        var failure = new CmsStartupException(code, error);
        TechnicalLog.Mark(failure, Operation.ValidateConnection, FailureStage.Validate);
        return failure;
    }
}
