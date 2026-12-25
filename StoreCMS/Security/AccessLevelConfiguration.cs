using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Treynessen.LogManagement;

namespace Treynessen.Security
{
    public class AccessLevelConfiguration
    {
        private IConfigurationSection accessConfiguration;
        private readonly ILogger logger;

        public AccessLevelConfiguration(IConfigurationSection accessConfiguration, ILoggerFactory loggerFactory = null)
        {
            this.accessConfiguration = accessConfiguration;
            logger = loggerFactory?.CreateLogger("StoreCMS.Admin");
        }

        public AccessLevel GetAccessLevelInfoTo(string pageName)
        {
            AccessLevel accessLevel;
            string value = accessConfiguration[pageName];
            // Если настройка не определена в конфигурации, то выставляем ей максимальный уровень доступа
            if (string.IsNullOrEmpty(value))
                return AccessLevel.VeryHigh;
            try
            {
                accessLevel = (AccessLevel)Convert.ToInt32(value);
            }
            catch (FormatException error)
            {
                RecordFallback(error);
                accessLevel = AccessLevel.VeryHigh;
            }
            // Если настройке присвоено неверное значение, то выставляем максимальный уровень
            if (!Enum.IsDefined(typeof(AccessLevel), accessLevel))
            {
                RecordFallback(null);
                accessLevel = AccessLevel.VeryHigh;
            }
            return accessLevel;
        }

        private void RecordFallback(Exception error) => logger.Record(LogLevel.Warning,
            new TechnicalEvent(TechnicalCode.ConfigurationFallback, Operation.ReadConfiguration, FailureStage.ConfigureAccess), error);
    }
}
