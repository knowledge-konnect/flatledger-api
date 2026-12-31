using Asp.Versioning;
using SocietyLedger.Application.DTOs;
using SocietyLedger.Application.DTOs.Society;
using Asp.Versioning.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using SocietyLedger.Api.Extensions;
using SocietyLedger.Api.Filters;
using SocietyLedger.Application.DTOs.MaintenanceConfig;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Infrastructure.Services.Common;
using SocietyLedger.Shared;
using Swashbuckle.AspNetCore.Annotations;

namespace SocietyLedger.Api.Endpoints
{
    public static class SocietyRoutes
    {
        /// <summary>
        /// Maps society routes: get and save the maintenance billing configuration.
        /// Requires Admin or Treasurer role.
        /// </summary>
        public static void MapSocietyRoutes(this RouteGroupBuilder app, string groupName, ApiVersionSet versionSet)
        {
            var version_1_0 = new ApiVersion(ApiConstants.API_VERSION_1_0);

            // GET /societies — authenticated user's own society profile.
            app.MapGet("/",
                [Authorize]
                async (ISocietyRepository societyRepository, IAccountDeletionService deletion, IUserContext userContext, HttpContext ctx) =>
                {
                    var userId = ctx.GetAuthenticatedUserId();
                    var societyId = await userContext.GetSocietyIdAsync(userId);
                    var society = await societyRepository.GetByIdAsync(societyId);
                    if (society is null)
                        return Results.NotFound();

                    return Results.Ok(ApiResponse<object>.Success(new
                    {
                        publicId = society.PublicId,
                        name = society.Name,
                        address = society.Address,
                        city = society.City,
                        state = society.State,
                        country = society.Country,
                        pincode = society.Pincode,
                        onboardingDate = society.OnboardingDate,
                        canChangeStartDate = !await societyRepository.HasStartedAsync(societyId),
                        deletionDate = await deletion.GetDateAsync(societyId),
                        createdAt = society.CreatedAt,
                        updatedAt = society.UpdatedAt
                    }, "Society retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetOwnSociety")
            .Produces<ApiResponse<object>>(200)
            .Produces(404);

            // GET /societies/{societyPublicId} — profile endpoint used by Settings.
            app.MapGet("/{societyPublicId:guid}", [Authorize]
                async (Guid societyPublicId, ISocietyRepository societyRepository, IAccountDeletionService deletion, IUserContext userContext, HttpContext ctx) =>
                {
                    var userId = ctx.GetAuthenticatedUserId();
                    var societyId = await userContext.GetSocietyIdAsync(userId);
                    var society = await societyRepository.GetByPublicIdAsync(societyPublicId);
                    if (society is null || society.Id != societyId) return Results.NotFound();
                    return Results.Ok(ApiResponse<object>.Success(new
                    {
                        publicId = society.PublicId, name = society.Name, address = society.Address,
                        city = society.City, state = society.State, country = society.Country,
                        pincode = society.Pincode, onboardingDate = society.OnboardingDate,
                        deletionDate = await deletion.GetDateAsync(societyId),
                        createdAt = society.CreatedAt, updatedAt = society.UpdatedAt
                    }, "Society retrieved successfully"));
                })
                .WithTags(groupName).WithApiVersionSet(versionSet).HasApiVersion(version_1_0)
                .WithName("GetSocietyById").Produces<ApiResponse<object>>(200).Produces(404);

            // PUT /societies/{societyPublicId} — profile update used by Settings.
            app.MapPut("/{societyPublicId:guid}", [Authorize]
                async (Guid societyPublicId, [FromBody] UpdateSocietyRequest request,
                    ISocietyRepository societyRepository, IUserContext userContext, HttpContext ctx) =>
                {
                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(new { error = "Forbidden", message = "You do not have permission to perform this action." }, statusCode: 403);
                    var userId = ctx.GetAuthenticatedUserId();
                    var societyId = await userContext.GetSocietyIdAsync(userId);
                    var current = await societyRepository.GetByPublicIdAsync(societyPublicId);
                    if (current is null || current.Id != societyId) return Results.NotFound();
                    try
                    {
                        var updated = await societyRepository.UpdateProfileAsync(societyPublicId, request.Name,
                            request.Address, request.City, request.State, request.Country, request.Pincode);
                        if (updated is null) return Results.NotFound();
                        return Results.Ok(ApiResponse<object>.Success(new
                        {
                            publicId = updated.PublicId, name = updated.Name, address = updated.Address,
                            city = updated.City, state = updated.State, country = updated.Country,
                            pincode = updated.Pincode, onboardingDate = updated.OnboardingDate,
                            createdAt = updated.CreatedAt, updatedAt = updated.UpdatedAt
                        }, "Society updated successfully"));
                    }
                    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
                })
                .AddEndpointFilter<FluentValidationFilter<UpdateSocietyRequest>>()
                .WithTags(groupName).WithApiVersionSet(versionSet).HasApiVersion(version_1_0)
                .WithName("UpdateSociety").Produces<ApiResponse<object>>(200).Produces(400).Produces(403).Produces(404);

            // PUT /societies/{societyPublicId}/start-date — asked once during setup.
            app.MapPut("/{societyPublicId:guid}/start-date", [Authorize]
                async (Guid societyPublicId, [FromBody] SetStartDateRequest request, ISocietyService societyService, HttpContext ctx) =>
                {
                    await societyService.SetStartDateAsync(societyPublicId, request.StartDate, ctx.GetUserId());
                    return Results.Ok(ApiResponse<EmptyResponse>.Success(null, "Start date saved"));
                })
                .AddEndpointFilter<ViewerForbiddenFilter>()
                .WithTags(groupName).WithApiVersionSet(versionSet).HasApiVersion(version_1_0)
                .WithName("SetSocietyStartDate").Produces<ApiResponse<EmptyResponse>>(200)
                .Produces<ErrorResponse>(400).Produces<ErrorResponse>(403).Produces<ErrorResponse>(409);

            // POST /societies/{societyPublicId}/deletion — everything is deleted after 30 days.
            app.MapPost("/{societyPublicId:guid}/deletion", [Authorize]
                async (Guid societyPublicId, [FromBody] RequestDeletionRequest request, IAccountDeletionService deletion, HttpContext ctx) =>
                {
                    var date = await deletion.RequestAsync(societyPublicId, request.Password, ctx.GetUserId());
                    return Results.Ok(ApiResponse<object>.Success(new { deletionDate = date }, "The account will be deleted"));
                })
                .AddEndpointFilter<ViewerForbiddenFilter>()
                .WithTags(groupName).WithApiVersionSet(versionSet).HasApiVersion(version_1_0)
                .WithName("RequestSocietyDeletion").Produces<ApiResponse<object>>(200)
                .Produces<ErrorResponse>(400).Produces<ErrorResponse>(403).Produces<ErrorResponse>(404);

            // DELETE /societies/{societyPublicId}/deletion — any admin can stop it within the 30 days.
            app.MapDelete("/{societyPublicId:guid}/deletion", [Authorize]
                async (Guid societyPublicId, IAccountDeletionService deletion, HttpContext ctx) =>
                {
                    await deletion.CancelAsync(societyPublicId, ctx.GetUserId());
                    return Results.Ok(ApiResponse<EmptyResponse>.Success(null, "The account is kept"));
                })
                .AddEndpointFilter<ViewerForbiddenFilter>()
                .WithTags(groupName).WithApiVersionSet(versionSet).HasApiVersion(version_1_0)
                .WithName("CancelSocietyDeletion").Produces<ApiResponse<EmptyResponse>>(200)
                .Produces<ErrorResponse>(403).Produces<ErrorResponse>(404);

            // GET /societies/{societyPublicId}/maintenance-config
            app.MapGet("/{societyPublicId:guid}/maintenance-config",
                [Authorize]
                [SwaggerOperation(
                    Summary = "Get maintenance configuration",
                    Description = "Fetches the default maintenance billing configuration for a society. Admin or Treasurer role required."
                )]
                async (
                    Guid societyPublicId,
                    IMaintenanceConfigService configService,
                    HttpContext ctx) =>
                {
                    var userId = ctx.GetAuthenticatedUserId();
                    if (userId == 0)
                    {
                        Log.Warning("Unauthorized maintenance config get request - invalid user ID");
                        var err = ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, ErrorMessages.UNAUTHORIZED, ctx.TraceIdentifier);
                        return Results.Json(err, statusCode: 401);
                    }

                    var config = await configService.GetAsync(societyPublicId, userId);
                    Log.Information("Maintenance config retrieved for society {SocietyPublicId} by user {UserId}", societyPublicId, userId);
                    return Results.Ok(ApiResponse<MaintenanceConfigResponse>.Success(config, "Maintenance configuration retrieved"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetMaintenanceConfig")
            .Produces<ApiResponse<MaintenanceConfigResponse>>(200)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(403)
            .Produces<ErrorResponse>(404)
            .Produces<ErrorResponse>(500);

            // PUT /societies/{societyPublicId}/maintenance-config
            app.MapPut("/{societyPublicId:guid}/maintenance-config",
                [Authorize]
                [SwaggerOperation(
                    Summary = "Save maintenance configuration",
                    Description = "Creates or updates the maintenance billing configuration for a society (upsert). Admin or Treasurer role required."
                )]
                async (
                    Guid societyPublicId,
                    [FromBody] SaveMaintenanceConfigRequest request,
                    IMaintenanceConfigService configService,
                    HttpContext ctx) =>
                {
                    var userId = ctx.GetAuthenticatedUserId();
                    if (userId == 0)
                    {
                        Log.Warning("Unauthorized maintenance config save request - invalid user ID");
                        var err = ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, ErrorMessages.UNAUTHORIZED, ctx.TraceIdentifier);
                        return Results.Json(err, statusCode: 401);
                    }

                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(new { error = "Forbidden", message = "You do not have permission to perform this action." }, statusCode: 403);

                    var config = await configService.SaveAsync(societyPublicId, request, userId);
                    Log.Information("Maintenance config saved for society {SocietyPublicId} by user {UserId}", societyPublicId, userId);
                    return Results.Ok(ApiResponse<MaintenanceConfigResponse>.Success(config, "Maintenance configuration saved successfully"));
                })
            .AddEndpointFilter<FluentValidationFilter<SaveMaintenanceConfigRequest>>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("SaveMaintenanceConfig")
            .Produces<ApiResponse<MaintenanceConfigResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(401)
            .Produces<ErrorResponse>(403)
            .Produces<ErrorResponse>(404)
            .Produces<ErrorResponse>(500);
        }
    }

}
