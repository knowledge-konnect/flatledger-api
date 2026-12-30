using Asp.Versioning;
using Asp.Versioning.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using SocietyLedger.Api.Extensions;
using SocietyLedger.Api.Filters;
using SocietyLedger.Application.DTOs.Billing;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Shared;
using Swashbuckle.AspNetCore.Annotations;
using System.Globalization;

namespace SocietyLedger.Api.Endpoints
{
    public static class BillingEndpoints
    {
        /// <summary>
        /// Maps billing routes: get billing status and manually trigger monthly bill generation.
        /// </summary>
        public static void MapBillingRoutes(this RouteGroupBuilder app, string groupName, ApiVersionSet versionSet)
        {
            var version_1_0 = new ApiVersion(ApiConstants.API_VERSION_1_0);

            // GET /billing/status
            app.MapGet("/status",
                [Authorize]
                [SwaggerOperation(
                    Summary     = "Get billing status",
                    Description = "Returns whether bills have been generated for the requested month (YYYY-MM), defaulting to the current India month."
                )]
                async (IBillingService billingService, HttpContext ctx, [FromQuery] string? period) =>
                {
                    if (period is not null && !DateOnly.TryParseExact(
                            $"{period}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out _))
                    {
                        return Results.BadRequest(ApiResponse<object>.Fail("Billing period must use YYYY-MM format."));
                    }

                    var userId = ctx.GetUserId();

                    if (userId == 0)
                    {
                        Log.Warning("Unauthorized billing status request - invalid user ID");
                        var errorResponse = ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 401);
                    }

                    var result = await billingService.GetBillingStatusAsync(userId, period);
                    return Results.Ok(ApiResponse<BillingStatusResponse>.Success(result, "Billing status retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetBillingStatus")
            .Produces<ApiResponse<BillingStatusResponse>>(200)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(500);

            // POST /billing/generate-monthly
            // Society admin manually triggers billing for their own society.
            // Defaults to the current India month when BillingMonth is omitted.
            // The Hangfire background job also calls GenerateBillsAsync per-society
            // internally, so logic is never duplicated.
            app.MapPost("/generate-monthly",
                [Authorize]
                [SwaggerOperation(
                    Summary     = "Generate monthly maintenance bills (society admin)",
                    Description = "Generates maintenance bills for all active flats in the calling user's society " +
                                  "for the specified month (YYYY-MM). Defaults to current India month when omitted. " +
                                  "Existing bills are skipped so retries safely reconcile missing flats."
                )]
                async ([FromBody] GenerateMonthlyBillsRequest request, IBillingService billingService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();

                    if (userId == 0)
                    {
                        Log.Warning("Unauthorized /billing/generate-monthly request - invalid user ID");
                        return Results.Json(
                            ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier),
                            statusCode: 401);
                    }

                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(new { error = "Forbidden", message = "You do not have permission to perform this action." }, statusCode: 403);

                    var billingMonthDate = request.GetBillingMonthDate();
                    var period           = billingMonthDate.ToString("yyyy-MM");

                    Log.Information(
                        "Manual billing trigger. UserId={UserId}, Period={Period}, TraceId={TraceId}",
                        userId, period, ctx.TraceIdentifier);

                    var result = await billingService.GenerateBillsAsync(userId, period);

                    Log.Information(
                        "Manual billing completed. UserId={UserId}, Period={Period}, BillsCreated={BillsCreated}",
                        userId, period, result.BillsCreated);

                    return Results.Ok(ApiResponse<GenerateBillsResponse>.Success(
                        result, $"Bills generated successfully for period {period}"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GenerateMonthlyBills")
            .Produces<ApiResponse<GenerateBillsResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(409)
            .Produces<ErrorResponse>(500);

            // POST /billing/trigger-monthly-job-now
            // Admin-only endpoint: manually triggers the same all-societies monthly billing logic used by the background service.
            app.MapPost("/trigger-monthly-job-now",
                [Authorize("SuperAdmin")]
                [SwaggerOperation(
                    Summary     = "Trigger monthly billing job now (SuperAdmin only)",
                    Description = "Runs the monthly billing background logic immediately for the current UTC month across societies. " +
                                  "Intended for verification/recovery; safe to re-run because existing bills are skipped. SuperAdmin access required."
                )]
                async (IBillingService billingService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    if (userId == 0)
                        return Results.Json(
                            ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier),
                            statusCode: 401);

                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(
                            new { error = "Forbidden", message = "You do not have permission to perform this action." },
                            statusCode: 403);

                    var period = SocietyLedger.Infrastructure.Services.BillingService.GetCurrentIndiaPeriod();
                    var billingMonth = DateTime.ParseExact(period, "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
                    var result = await billingService.GenerateMonthlyBillsAsync(billingMonth);

                    return Results.Ok(ApiResponse<BillingResult>.Success(
                        result,
                        $"Monthly billing job triggered for {billingMonth:yyyy-MM}. Created={result.BillsCreated}, Skipped={result.BillsSkipped}."));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("TriggerMonthlyBillingJobNow")
            .Produces<ApiResponse<BillingResult>>(200)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(500);

            // POST /billing/generate-for-flat
            // Corrects one bill; amount 0 cancels it.
            app.MapPut("/bills/{billPublicId:guid}",
                [Authorize("ActiveSubscription")]
                [SwaggerOperation(
                    Summary     = "Correct or cancel a bill",
                    Description = "Changes the amount of one bill and keeps the old amount and the reason. Amount 0 cancels the bill. Not allowed below what is already paid."
                )]
                async (Guid billPublicId, [FromBody] CorrectBillRequest request, IBillingService billingService, HttpContext ctx) =>
                {
                    await billingService.CorrectBillAsync(billPublicId, ctx.GetUserId(), request);
                    return Results.Ok(ApiResponse<EmptyResponse>.Success(null, request.Amount == 0 ? "Bill cancelled" : "Bill corrected"));
                })
            .AddEndpointFilter<ViewerForbiddenFilter>()
            .AddEndpointFilter<FluentValidationFilter<CorrectBillRequest>>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("CorrectBill")
            .Produces<ApiResponse<EmptyResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(403)
            .Produces<ErrorResponse>(404)
            .Produces<ErrorResponse>(409);

            // Generates a bill for a specific flat for the current month (idempotent).
            app.MapPost("/generate-for-flat",
                [Authorize]
                [SwaggerOperation(
                    Summary     = "Generate bill for a flat",
                    Description = "Generates a bill for a specific flat in a society for the current month. Idempotent: does nothing if bill already exists."
                )]
                async ([FromBody] GenerateBillForFlatRequest request, IBillingService billingService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    if (userId == 0)
                        return Results.Json(ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier), statusCode: 401);

                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(new { error = "Forbidden", message = "You do not have permission to perform this action." }, statusCode: 403);

                    var billingMonth = BillingPeriodPolicy.Today().ToDateTime(TimeOnly.MinValue);
                    await billingService.GenerateBillForFlatAsync(request.FlatPublicId, userId, billingMonth);
                    return Results.Ok(ApiResponse<string>.Success(null, $"Bill generated for flat {request.FlatPublicId} for {billingMonth:yyyy-MM} (if not already present)."));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GenerateBillForFlat")
            .Produces<ApiResponse<string>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(500);
        }
    }
}
