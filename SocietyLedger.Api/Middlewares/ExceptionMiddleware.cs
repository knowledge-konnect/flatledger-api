using Microsoft.Extensions.Logging;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Shared;
using System.Net;
using System.Text.Json;

namespace SocietyLedger.Api.Middlewares
{
    /// <summary>
    /// Global exception middleware that converts unhandled exceptions into structured
    /// JSON error responses, mapping domain exceptions to the appropriate HTTP status codes.
    /// </summary>
    public class ExceptionMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<ExceptionMiddleware> _logger;

        public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        /// <summary>
        /// Invokes the next middleware and catches any unhandled exception,
        /// converting it to a structured error response.
        /// </summary>
        public async Task InvokeAsync(HttpContext context)
        {
            try
            {
                await _next(context);
            }
            catch (Exception ex)
            {
                var correlationId = context.Request.Headers.TryGetValue("X-Correlation-ID", out var headerCorrelationId)
                    ? (string)headerCorrelationId!
                    : context.TraceIdentifier;

                // Business / client errors are expected — log at Warning to avoid false-positive alerts.
                // True infrastructure failures remain at Error.
                var logLevel = ex is ValidationException
                    or AuthenticationException
                    or AuthorizationException
                    or NotFoundException
                    or ConflictException
                    or DuplicateException
                    or AppException
                    ? LogLevel.Warning
                    : LogLevel.Error;

                _logger.Log(logLevel, ex, "Unhandled exception {ExceptionType}. CorrelationId: {CorrelationId}",
                    ex.GetType().Name, correlationId);

                await HandleExceptionAsync(context, ex, correlationId);
            }
        }

        private static Task HandleExceptionAsync(HttpContext context, Exception exception, string correlationId)
        {
            // Map domain exceptions to HTTP status codes and structured error payloads.
            // Unrecognised exceptions fall through to 500 with a generic message to avoid leaking internals.
            var (statusCode, response) = exception switch
            {
                ValidationException vex => (
                    HttpStatusCode.BadRequest,
                    ErrorResponse.CreateWithFields(
                        vex.Code,
                        vex.Message,
                        vex.Errors.Select(e => new FieldError { Field = e.Key, Messages = e.Value }).ToList(),
                        correlationId
                    )
                ),
                AuthenticationException aex => (
                    HttpStatusCode.Unauthorized,
                    ErrorResponse.Create(aex.Code, aex.Message, correlationId)
                ),
                AuthorizationException azex => (
                    HttpStatusCode.Forbidden,
                    ErrorResponse.Create(azex.Code, azex.Message, correlationId)
                ),
                NotFoundException nex => (
                    HttpStatusCode.NotFound,
                    ErrorResponse.Create(nex.Code, nex.Message, correlationId)
                ),
                ConflictException cex => (
                    HttpStatusCode.Conflict,
                    ErrorResponse.Create(cex.Code, cex.Message, correlationId)
                ),
                PossibleDuplicateException pex => (
                    HttpStatusCode.Conflict,
                    ErrorResponse.Create(pex.Code, pex.Message, correlationId)
                ),
                DuplicateException dex => (
                    HttpStatusCode.Conflict,
                    ErrorResponse.Create(dex.Code, dex.Message, correlationId)
                ),
                AppException aex => (
                    HttpStatusCode.BadRequest,
                    ErrorResponse.Create(aex.Code, aex.Message, correlationId)
                ),
                _ => (
                    HttpStatusCode.InternalServerError,
                    ErrorResponse.Create(
                        ErrorCodes.INTERNAL_SERVER_ERROR,
                        ErrorMessages.INTERNAL_SERVER_ERROR,
                        correlationId
                    )
                )
            };

            var result = JsonSerializer.Serialize(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            context.Response.ContentType = "application/json";
            context.Response.StatusCode = (int)statusCode;
            return context.Response.WriteAsync(result);
        }
    }
}
