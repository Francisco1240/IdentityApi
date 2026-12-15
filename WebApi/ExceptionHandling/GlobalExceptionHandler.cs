using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using WebApi.Observability;

namespace WebApi.ExceptionHandling
{
    public sealed class GlobalExceptionHandler : IExceptionHandler
    {
        internal const string ServerErrorTitle = "Internal Server Error";
        internal const string ServerErrorDetail = "An unexpected error occurred.";

        private readonly ILogger<GlobalExceptionHandler> _logger;
        private readonly IProblemDetailsService _problemDetailsService;

        public GlobalExceptionHandler(
            ILogger<GlobalExceptionHandler> logger,
            IProblemDetailsService problemDetailsService)
        {
            _logger = logger;
            _problemDetailsService = problemDetailsService;
        }

        public async ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken)
        {
            // Override the raw RequestPath inherited from the ASP.NET Core logging scope.
            _logger.LogError(
                "Unhandled {ExceptionType} on {RequestPath} for request {RequestId}.",
                exception.GetType().Name, LoggingConfiguration.GetRouteTemplate(httpContext), httpContext.TraceIdentifier);

            httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;

            var problemDetails = new ProblemDetails
            {
                Title = ServerErrorTitle,
                Status = StatusCodes.Status500InternalServerError,
                Detail = ServerErrorDetail
            };
            problemDetails.Extensions["traceId"] = httpContext.TraceIdentifier;

            var written = await _problemDetailsService.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails = problemDetails
            });

            if (!written)
            {
                await httpContext.Response.WriteAsJsonAsync(
                    problemDetails,
                    options: null,
                    contentType: "application/problem+json",
                    cancellationToken: cancellationToken);
            }

            return true;
        }
    }
}
