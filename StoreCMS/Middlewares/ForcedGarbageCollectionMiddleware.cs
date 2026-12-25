using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Treynessen.LogManagement;
using Treynessen.SettingsManagement;

namespace Treynessen.Middlewares
{
    public class ForcedGarbageCollectionMiddleware
    {
        private readonly RequestDelegate next;
        private readonly ILogger logger;

        public ForcedGarbageCollectionMiddleware(RequestDelegate next, ILoggerFactory loggerFactory = null)
        {
            this.next = next;
            logger = loggerFactory?.CreateLogger("StoreCMS.Startup");
        }

        public async Task InvokeAsync(HttpContext context, ConfigurationHandler config)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    int valueToRun = Convert.ToInt32(config.GetConfigValue("ForcedGarbageCollectionSettings:ValueToRun"));
                    if (valueToRun > 0 && GC.GetTotalMemory(false) / 1000000 >= valueToRun)
                    {
                        GC.Collect();
                    }
                }
                catch (FormatException error)
                {
                    logger.Record(LogLevel.Warning,
                        new TechnicalEvent(TechnicalCode.ConfigurationFallback, Operation.ReadConfiguration,
                            FailureStage.ConfigureGarbageCollection), error);
                }
            });
            await next.Invoke(context);
        }
    }
}
