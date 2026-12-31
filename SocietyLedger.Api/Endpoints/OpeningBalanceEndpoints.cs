using Asp.Versioning;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Application.DTOs.Billing;
using Asp.Versioning.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using SocietyLedger.Api.Extensions;
using SocietyLedger.Api.Filters;
using SocietyLedger.Application.DTOs.OpeningBalance;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Infrastructure.Services.Common;
using SocietyLedger.Shared;
using Swashbuckle.AspNetCore.Annotations;

namespace SocietyLedger.Api.Endpoints
{
    public static class OpeningBalanceEndpoints
    {
        /// <summary>
        /// Maps opening balance routes: check status and bulk-upload pre-system dues per flat.
        /// Opening balances are cleared FIFO when maintenance payments are processed.
        /// </summary>
        public static void MapOpeningBalanceRoutes(this RouteGroupBuilder app, string groupName, ApiVersionSet versionSet)
        {
            var version_1_0 = new ApiVersion(ApiConstants.API_VERSION_1_0);

            // Get opening balance status
            app.MapGet("/status",
                [Authorize("ActiveSubscription")]
            [SwaggerOperation(
                    Summary = "Get opening balance status",
                    Description = "Checks if opening balance has been applied for the society and returns details."
                )]
            async (IOpeningBalanceService openingBalanceService,
                   IUserContext userContext,
                   HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    var societyId = await userContext.GetSocietyIdAsync(userId);
                    var status = await openingBalanceService.GetStatusAsync(societyId);
                    return Results.Ok(ApiResponse<OpeningBalanceStatusResponse>.Success(status, "Opening balance status retrieved"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetOpeningBalanceStatus")
            .Produces<ApiResponse<OpeningBalanceStatusResponse>>(200)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(500);

            app.MapPost("/confirm-none", [Authorize]
            async (IOpeningBalanceService openingBalanceService, IUserRepository userRepository, IBillingService billingService, HttpContext ctx) =>
            {
                var userId = ctx.GetUserId();
                if (userId == 0)
                    return Results.Json(ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier), statusCode: 401);
                if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                    return Results.Json(new { error = "Forbidden", message = "You do not have permission to perform this action." }, statusCode: 403);

                var user = await userRepository.GetByIdAsync(userId);
                if (user == null || !user.IsActive)
                    return Results.Json(ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "User not found or inactive", ctx.TraceIdentifier), statusCode: 401);

                await openingBalanceService.ConfirmNoBalancesAsync(user.SocietyId);
                await MakeFirstBillsAsync(billingService, userId);
                return Results.Ok(ApiResponse<EmptyResponse>.Success(new EmptyResponse(), "No opening balances confirmed"));
            })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("ConfirmNoOpeningBalances")
            .Produces<ApiResponse<EmptyResponse>>(200)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(403)
            .Produces<ErrorResponse>(409);

            app.MapDelete("/confirm-none", [Authorize]
            async (IOpeningBalanceService openingBalanceService, IUserRepository userRepository, HttpContext ctx) =>
            {
                var userId = ctx.GetUserId();
                if (userId == 0)
                    return Results.Json(ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier), statusCode: 401);
                if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                    return Results.Json(new { error = "Forbidden", message = "You do not have permission to perform this action." }, statusCode: 403);

                var user = await userRepository.GetByIdAsync(userId);
                if (user == null || !user.IsActive)
                    return Results.Json(ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "User not found or inactive", ctx.TraceIdentifier), statusCode: 401);

                await openingBalanceService.UndoNoBalancesConfirmationAsync(user.SocietyId);
                return Results.Ok(ApiResponse<EmptyResponse>.Success(new EmptyResponse(), "No-balances confirmation removed"));
            })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("UndoNoOpeningBalancesConfirmation")
            .Produces<ApiResponse<EmptyResponse>>(200)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(403);

            // Get opening balance summary
            app.MapGet("/summary",
                [Authorize("ActiveSubscription")]
            [SwaggerOperation(
                    Summary = "Get opening balance summary",
                    Description = "Returns applied opening balance summary for a society."
                )]
            async (IOpeningBalanceService openingBalanceService,
                   IUserContext userContext,
                   HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    var societyId = await userContext.GetSocietyIdAsync(userId);
                    var summary = await openingBalanceService.GetSummaryAsync(societyId);
                    if (summary == null)
                    {
                        var errorResponse = ErrorResponse.Create(ErrorCodes.RESOURCE_NOT_FOUND, "Opening balance not applied for this society", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 404);
                    }
                    return Results.Ok(ApiResponse<OpeningBalanceSummaryResponse>.Success(summary, "Opening balance summary retrieved"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetOpeningBalanceSummary")
            .Produces<ApiResponse<OpeningBalanceSummaryResponse>>(200)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(404)
            .Produces<ErrorResponse>(500);

            // Apply opening balance
            app.MapPost("/",
                [Authorize("ActiveSubscription")]
            [SwaggerOperation(
                    Summary = "Apply opening balance",
                    Description = "Applies opening balance for a society. Can only be executed once per society. Restricted to Society Admin role."
                )]
            async ([FromBody] OpeningBalanceRequest request,
                   IOpeningBalanceService openingBalanceService,
                   IUserContext userContext,
                   IUserRepository userRepository,
                   IBillingService billingService,
                   HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    
                    if (userId == 0)
                    {
                        Log.Warning("Unauthorized opening balance request - invalid user ID");
                        var errorResponse = ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 401);
                    }

                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(ErrorResponse.Create(ErrorCodes.FORBIDDEN, "You do not have permission to perform this action.", ctx.TraceIdentifier), statusCode: 403);

                    // Get user to extract societyId
                    var user = await userRepository.GetByIdAsync(userId);
                    if (user == null || !user.IsActive)
                    {
                        Log.Warning("Opening balance request by inactive or non-existent user {UserId}", userId);
                        var errorResponse = ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "User not found or inactive", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 401);
                    }

                    var societyId = user.SocietyId;

                    await openingBalanceService.ApplyOpeningBalanceAsync(request, societyId, userId);
                    await MakeFirstBillsAsync(billingService, userId);
                    Log.Information("Opening balance applied successfully for society {SocietyId} by user {UserId}", societyId, userId);
                    return Results.Ok(ApiResponse<EmptyResponse>.Success(new EmptyResponse(), "Opening balance applied successfully"));
                })
            .AddEndpointFilter<FluentValidationFilter<OpeningBalanceRequest>>()
            .AddEndpointFilter<SubscriptionActiveFilter>()
            .AddEndpointFilter<ViewerForbiddenFilter>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("ApplyOpeningBalance")
            .Produces<ApiResponse<EmptyResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(403)
            .Produces<ErrorResponse>(500);
        }

        /// <summary>Setup is finished, so this month's bills can be made. If it fails, they can still be made from the Maintenance page.</summary>
        private static async Task MakeFirstBillsAsync(IBillingService billingService, long userId)
        {
            try
            {
                await billingService.GenerateBillsAsync(userId, BillingPeriodPolicy.GetCurrentPeriod());
            }
            catch (ValidationException)
            {
                // The society starts in the middle of this month, so its first bills are next month.
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "First bills were not made for user {UserId}", userId);
            }
        }
    }
}
