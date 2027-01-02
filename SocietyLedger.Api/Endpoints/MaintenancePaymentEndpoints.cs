using Asp.Versioning;
using Asp.Versioning.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using SocietyLedger.Api.Extensions;
using SocietyLedger.Api.Filters;
using SocietyLedger.Application.DTOs.MaintenancePayment;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Shared;
using Swashbuckle.AspNetCore.Annotations;
using System.Text.RegularExpressions;

namespace SocietyLedger.Api.Endpoints
{
    public static class MaintenancePaymentEndpoints
    {
        /// <summary>
        /// Maps maintenance payment routes: payment processing (current month first), CRUD operations,
        /// flat-level payment history, and per-period collection summary.
        /// </summary>
        public static void MapMaintenancePaymentRoutes(this RouteGroupBuilder app, string groupName, ApiVersionSet versionSet)
        {
            var version_1_0 = new ApiVersion(ApiConstants.API_VERSION_1_0);

            app.MapPost("/",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Create maintenance payment",
                    Description = """
                        Records a maintenance payment and allocates it to the outstanding bills for the flat. Idempotency is enforced via the Idempotency-Key header (checked in maintenance_payments). Duplicate keys return the original result without writing new data. Entire allocation is transaction-safe. Any unallocated amount is reported as remainingAdvance. Historical dates are supported for correction and audit; future dates remain invalid.
                        """
                )]
            async ([FromBody] MaintenancePaymentRequest request, IMaintenancePaymentService paymentService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    if (userId == 0)
                    {
                        Log.Warning("Unauthorized maintenance payment create request - invalid user ID");
                        var errorResponse = ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 401);
                    }

                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(new { error = "Forbidden", message = "You do not have permission to perform this action." }, statusCode: 403);

                    if (request == null)
                    {
                        var errorResponse = ErrorResponse.Create(ErrorCodes.VALIDATION_FAILED, "Request body is required", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 400);
                    }
                    if (request.Amount <= 0)
                    {
                        var errorResponse = ErrorResponse.Create(ErrorCodes.VALIDATION_FAILED, "Amount must be positive", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 400);
                    }

                    // Resolve idempotency key: header → body → auto-generated
                    var idempotencyKey =
                        ctx.Request.Headers["Idempotency-Key"].FirstOrDefault()
                        ?? request.IdempotencyKey
                        ?? Guid.NewGuid().ToString();

                    var effectiveRequest = request with { IdempotencyKey = idempotencyKey };
                    try
                    {
                        var result = await paymentService.ProcessPaymentAsync(effectiveRequest, userId);
                        Log.Information(
                            "Maintenance payment processed: userId={UserId} flat={FlatId} totalPaid={TotalPaid} advance={Advance}",
                            userId, request.FlatPublicId, result.TotalPaid, result.RemainingAdvance);
                        return Results.Ok(ApiResponse<MaintenancePaymentResponse>.Success(result, "Maintenance payment processed successfully"));
                    }
                    catch (NotFoundException ex)
                    {
                        Log.Warning(ex, "Maintenance payment error: not found");
                        var errorResponse = ErrorResponse.Create(ErrorCodes.RESOURCE_NOT_FOUND, ex.Message, ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 404);
                    }
                    catch (ValidationException ex)
                    {
                        Log.Warning(ex, "Maintenance payment validation error");
                        var errorResponse = ErrorResponse.Create(ErrorCodes.VALIDATION_FAILED, ex.Message, ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 400);
                    }
                    catch (ConflictException ex)
                    {
                        Log.Warning(ex, "Maintenance payment conflict");
                        var errorResponse = ErrorResponse.Create(ErrorCodes.RESOURCE_CONFLICT, ex.Message, ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 409);
                    }
                    catch (PossibleDuplicateException)
                    {
                        throw; // answered as 409 POSSIBLE_DUPLICATE by the exception middleware
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Maintenance payment processing failed");
                        var errorResponse = ErrorResponse.Create(ErrorCodes.INTERNAL_SERVER_ERROR, "An error occurred while processing the payment", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 500);
                    }
                })
            .AddEndpointFilter<FluentValidationFilter<MaintenancePaymentRequest>>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("ProcessMaintenancePayment")
            .Produces<ApiResponse<MaintenancePaymentResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(404)
            .Produces<ErrorResponse>(500);

            app.MapPost("/many",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Add payments of many flats",
                    Description = "Saves the maintenance of many flats, paid on the same day in the same way. Saves all of them or none. Sending the same Idempotency-Key again does not save them twice."
                )]
            async ([FromBody] ManyPaymentsRequest request, IMaintenancePaymentService paymentService, HttpContext ctx) =>
                {
                    var key = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? request.IdempotencyKey;
                    var result = await paymentService.ProcessManyAsync(request with { IdempotencyKey = key }, ctx.GetUserId());
                    return Results.Ok(ApiResponse<IReadOnlyList<MaintenancePaymentResponse>>.Success(result, "Payments saved"));
                })
            .AddEndpointFilter<ViewerForbiddenFilter>()
            .AddEndpointFilter<FluentValidationFilter<ManyPaymentsRequest>>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("AddManyMaintenancePayments")
            .Produces<ApiResponse<IReadOnlyList<MaintenancePaymentResponse>>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(409);

            app.MapPost("/many/undo",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Undo many payments",
                    Description = "Removes many receipts together, so the flats owe that money again."
                )]
            async ([FromBody] UndoManyPaymentsRequest request, IMaintenancePaymentService paymentService, HttpContext ctx) =>
                {
                    await paymentService.UndoManyAsync(request, ctx.GetUserId());
                    return Results.Ok(ApiResponse<EmptyResponse>.Success(null, "Payments removed"));
                })
            .AddEndpointFilter<ViewerForbiddenFilter>()
            .AddEndpointFilter<FluentValidationFilter<UndoManyPaymentsRequest>>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("UndoManyMaintenancePayments")
            .Produces<ApiResponse<EmptyResponse>>(200)
            .Produces<ErrorResponse>(400);

            // Get all maintenance payments for society
            app.MapGet("/",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get maintenance payments",
                    Description = "Retrieves all maintenance payments for the society. Optionally filter by period (YYYY-MM)."
                )]
            async (IMaintenancePaymentService paymentService,
                    HttpContext ctx,
                    [FromQuery] string? period = null,
                    [FromQuery] int page = 1,
                    [FromQuery] int pageSize = 50) =>
                {
                    var userId = ctx.GetUserId();
                    if (!string.IsNullOrEmpty(period))
                    {
                        if (!Regex.IsMatch(period, @"^\d{4}-\d{2}$"))
                        {
                            return Results.BadRequest("Invalid period format. Use YYYY-MM");
                        }
                    }

                    var result = await paymentService.GetMaintenancePaymentsBySocietyAsync(userId, period, page, pageSize);

                    return Results.Ok(ApiResponse<ListMaintenancePaymentsResponse>.Success(
                        new ListMaintenancePaymentsResponse(result.ToList()),
                        "Maintenance payments retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetMaintenancePayments")
            .Produces<ApiResponse<ListMaintenancePaymentsResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // One month: totals and where every flat stands
            app.MapGet("/month",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get one month of maintenance",
                    Description = "Billed, received, and for every flat: paid, old dues, still to pay and last receipt. Period is YYYY-MM; the current month in India when left out."
                )]
            async (IMaintenancePaymentService paymentService, HttpContext ctx, [FromQuery] string? period = null) =>
                {
                    var result = await paymentService.GetMonthAsync(ctx.GetUserId(), period);
                    return Results.Ok(ApiResponse<MaintenanceMonthResponse>.Success(result, "Month retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetMaintenanceMonth")
            .Produces<ApiResponse<MaintenanceMonthResponse>>(200)
            .Produces<ErrorResponse>(400);

            // One receipt with its parts added up
            app.MapGet("/receipts/{receiptId:guid}",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get a receipt",
                    Description = "Everything needed to show or share one receipt. Use the receiptId returned when a payment is saved."
                )]
            async (Guid receiptId, IMaintenancePaymentService paymentService, HttpContext ctx) =>
                {
                    var result = await paymentService.GetReceiptAsync(receiptId, ctx.GetUserId());
                    return Results.Ok(ApiResponse<ReceiptResponse>.Success(result, "Receipt retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetReceipt")
            .Produces<ApiResponse<ReceiptResponse>>(200)
            .Produces<ErrorResponse>(404);

            // Get maintenance payment by ID
            app.MapGet("/{publicId:guid}",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get maintenance payment by ID",
                    Description = "Retrieves a specific maintenance payment by its public ID."
                )]
            async (Guid publicId, IMaintenancePaymentService paymentService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    var result = await paymentService.GetMaintenancePaymentAsync(publicId, userId);
                    return Results.Ok(ApiResponse<MaintenancePaymentResponse>.Success(result, "Maintenance payment retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetMaintenancePaymentById")
            .Produces<ApiResponse<MaintenancePaymentResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Get maintenance payments by flat
            app.MapGet("/flat/{flatPublicId:guid}",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get maintenance payments by flat",
                    Description = "Retrieves all maintenance payments for a specific flat."
                )]
            async (Guid flatPublicId, IMaintenancePaymentService paymentService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    var result = await paymentService.GetMaintenancePaymentsByFlatAsync(flatPublicId, userId);
                    return Results.Ok(ApiResponse<ListMaintenancePaymentsResponse>.Success(
                        new ListMaintenancePaymentsResponse(result.ToList()),
                        "Maintenance payments retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetMaintenancePaymentsByFlat")
            .Produces<ApiResponse<ListMaintenancePaymentsResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Update maintenance payment
            app.MapPut("/{publicId:guid}",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Update maintenance payment",
                    Description = "Updates an existing maintenance payment. Historical dates are allowed when they are not earlier than the society onboarding date."
                )]
            async (Guid publicId, [FromBody] UpdateMaintenancePaymentRequest request, IMaintenancePaymentService paymentService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(new { error = "Forbidden", message = "You do not have permission to perform this action." }, statusCode: 403);

                    var result = await paymentService.UpdateMaintenancePaymentAsync(publicId, userId, request);
                    return Results.Ok(ApiResponse<MaintenancePaymentResponse>.Success(result, "Maintenance payment updated successfully"));
                })
            .AddEndpointFilter<FluentValidationFilter<UpdateMaintenancePaymentRequest>>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("UpdateMaintenancePayment")
            .Produces<ApiResponse<MaintenancePaymentResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Delete maintenance payment
            app.MapDelete("/{publicId:guid}",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Delete maintenance payment",
                    Description = "Removes a whole receipt, so the flat owes that money again. Accepts the receipt id or the id of any payment in it."
                )]
            async (Guid publicId, IMaintenancePaymentService paymentService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(new { error = "Forbidden", message = "You do not have permission to perform this action." }, statusCode: 403);
                    await paymentService.DeleteMaintenancePaymentAsync(publicId, userId);
                    return Results.Ok(ApiResponse<EmptyResponse>.Success(null, "Maintenance payment deleted successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("DeleteMaintenancePayment")
            .Produces<ApiResponse<EmptyResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Get maintenance summary for period
            app.MapGet("/summary",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get maintenance summary",
                    Description = "Retrieves maintenance charges and collection summary for a given period."
                )]
            async ([FromQuery] string period, IMaintenancePaymentService paymentService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();

                    if (userId == 0)
                    {
                        var errorResponse = ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 401);
                    }

                    if (string.IsNullOrEmpty(period))
                    {
                        var errorResponse = ErrorResponse.Create(ErrorCodes.VALIDATION_FAILED, "Period parameter is required (format: yyyy-MM)", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 400);
                    }

                    var summary = await paymentService.GetMaintenanceSummaryAsync(userId, period);
                    return Results.Ok(ApiResponse<MaintenanceSummaryResponse>.Success(summary, "Maintenance summary retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetMaintenanceSummary")
            .Produces<ApiResponse<MaintenanceSummaryResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(500);
        }
    }
}
