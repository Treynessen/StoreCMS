using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Treynessen.LogManagement;

namespace Treynessen.TemplatesManagement;

internal sealed class RazorResultDiagnostics : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var result = await next();
        if (context.Result is ViewResult && result.Exception != null && !result.ExceptionHandled)
            TechnicalLog.Mark(result.Exception, Operation.RenderTemplate, FailureStage.ExecuteView);
    }
}
