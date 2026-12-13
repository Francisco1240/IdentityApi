using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using WebApi.ExceptionHandling;

namespace WebApi.Abstractions
{
    [ApiController]
    public abstract class ApiController : ControllerBase
    {
        protected readonly ISender Sender;

        protected ApiController(ISender sender) => Sender = sender;

        protected IActionResult HandleFailure(Result result)
        {
            if (result.IsSuccess)
            {
                throw new InvalidOperationException();
            }

            // Only known client errors may expose their code, message and validation details.
            return result.Error.Type switch
            {
                ErrorType.Validation => ClientError(StatusCodes.Status400BadRequest, "Validation Error"),
                ErrorType.NotFound => ClientError(StatusCodes.Status404NotFound, "Not Found"),
                ErrorType.Conflict => ClientError(StatusCodes.Status409Conflict, "Conflict"),
                ErrorType.Unauthorized => ClientError(StatusCodes.Status401Unauthorized, "Unauthorized"),
                ErrorType.Forbidden => ClientError(StatusCodes.Status403Forbidden, "Forbidden"),
                _ => Problem(
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: GlobalExceptionHandler.ServerErrorTitle,
                    detail: GlobalExceptionHandler.ServerErrorDetail)
            };

            IActionResult ClientError(int status, string title)
            {
                var errors = (result as IValidationResult)?.Errors;
                return StatusCode(status, new ProblemDetails
                {
                    Title = title,
                    Type = result.Error.Code,
                    Detail = result.Error.Message,
                    Status = status,
                    Extensions = { ["errors"] = errors }
                });
            }
        }
    }
}
