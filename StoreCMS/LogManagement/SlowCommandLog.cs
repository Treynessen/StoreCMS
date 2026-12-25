using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Treynessen.LogManagement;

internal sealed class SlowCommandLog(ILoggerFactory factory) : DbCommandInterceptor
{
    private readonly ILogger logger = factory.CreateLogger("StoreCMS.Database");

    private T Observe<T>(CommandExecutedEventData data, T result)
    {
        if (data.Duration.TotalMilliseconds >= 500)
            logger.Record(LogLevel.Warning, new TechnicalEvent(TechnicalCode.SlowDatabaseCommand,
                Operation.ExecuteCommand, DurationMs: (long)data.Duration.TotalMilliseconds));
        return result;
    }

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData data, DbDataReader result) => Observe(data, result);
    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData data, int result) => Observe(data, result);
    public override object ScalarExecuted(DbCommand command, CommandExecutedEventData data, object result) => Observe(data, result);

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData data,
        DbDataReader result, CancellationToken cancellationToken = default) => new(Observe(data, result));
    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData data,
        int result, CancellationToken cancellationToken = default) => new(Observe(data, result));
    public override ValueTask<object> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData data,
        object result, CancellationToken cancellationToken = default) => new(Observe(data, result));
}
