using Asp.Versioning;
using Asp.Versioning.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using SocietyLedger.Api.Extensions;
using SocietyLedger.Api.Filters;
using SocietyLedger.Application.DTOs.Expense;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Shared;
using Swashbuckle.AspNetCore.Annotations;

namespace SocietyLedger.Api.Endpoints
{
    public static class ExpenseEndpoints
    {
        /// <summary>
        /// Maps expense routes: create, retrieve, update, and delete society expenses.
        /// </summary>
        public static void MapExpenseRoutes(this RouteGroupBuilder app, string groupName, ApiVersionSet versionSet)
        {
            var version_1_0 = new ApiVersion(ApiConstants.API_VERSION_1_0);

            app.MapPost("/",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Create expense",
                    Description = "Records a new expense for the society."
                )]
            async ([FromBody] CreateExpenseRequest request, IExpenseService expenseService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    
                    if (userId == 0)
                    {
                        Log.Warning("Unauthorized expense create request - invalid user ID");
                        var errorResponse = ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Invalid or missing authentication token", ctx.TraceIdentifier);
                        return Results.Json(errorResponse, statusCode: 401);
                    }

                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(ErrorResponse.Create(ErrorCodes.FORBIDDEN, "You do not have permission to perform this action.", ctx.TraceIdentifier), statusCode: 403);

                    var result = await expenseService.CreateExpenseAsync(userId, request);
                    Log.Information("Expense created successfully by user {UserId}", userId);
                    return Results.Created($"/expenses/{result.PublicId}", ApiResponse<ExpenseResponse>.Success(result, "Expense created successfully"));
                })
            .AddEndpointFilter<FluentValidationFilter<CreateExpenseRequest>>()
            .AddEndpointFilter<ViewerForbiddenFilter>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("CreateExpense")
            .Produces<ApiResponse<ExpenseResponse>>(201)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            app.MapPost("/many",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Add many expenses",
                    Description = "Saves many expenses together. Saves all of them or none."
                )]
            async ([FromBody] ManyExpensesRequest request, IExpenseService expenseService, HttpContext ctx) =>
                {
                    await expenseService.CreateManyAsync(ctx.GetUserId(), request);
                    return Results.Ok(ApiResponse<EmptyResponse>.Success(null, "Expenses saved"));
                })
            .AddEndpointFilter<ViewerForbiddenFilter>()
            .AddEndpointFilter<FluentValidationFilter<ManyExpensesRequest>>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("AddManyExpenses")
            .Produces<ApiResponse<EmptyResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(409);

            // Get all expenses for society (with optional pagination/filtering)
            app.MapGet("/",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get expenses",
                    Description = "Retrieves expenses for the society. Supports optional pagination, date range, category, and search filters. When no params are provided, returns all expenses (backward compatible)."
                )]
            async (
                IExpenseService expenseService,
                HttpContext ctx,
                [FromQuery] DateOnly? startDate,
                [FromQuery] DateOnly? endDate,
                [FromQuery] string? categoryCode,
                [FromQuery] string? search,
                [FromQuery] int? page,
                [FromQuery] int? size,
                [FromQuery] string? sortBy,
                [FromQuery] string? sortDir) =>
                {
                    var userId = ctx.GetUserId();

                    // Validate date range
                    if (startDate.HasValue && endDate.HasValue && startDate > endDate)
                        return Results.BadRequest(ErrorResponse.Create(ErrorCodes.INVALID_REQUEST, "Start date must be on or before end date.", ctx.TraceIdentifier));

                    // Validate sortBy
                    var allowedSortBy = new[] { "dateIncurred", "amount", "categoryCode" };
                    var resolvedSortBy = sortBy ?? "dateIncurred";
                    if (!allowedSortBy.Contains(resolvedSortBy, StringComparer.OrdinalIgnoreCase))
                        return Results.BadRequest(ErrorResponse.Create(ErrorCodes.INVALID_REQUEST, $"Invalid sort field '{resolvedSortBy}'. Allowed values: {string.Join(", ", allowedSortBy)}.", ctx.TraceIdentifier));

                    var resolvedSortDir = sortDir ?? "desc";
                    if (!new[] { "asc", "desc" }.Contains(resolvedSortDir, StringComparer.OrdinalIgnoreCase))
                        return Results.BadRequest(ErrorResponse.Create(ErrorCodes.INVALID_REQUEST, "Invalid sort direction. Use 'asc' or 'desc'.", ctx.TraceIdentifier));

                    // Always paginate — default page=0, size=20, max size=100.
                    var resolvedPage = page ?? 0;
                    var resolvedSize = Math.Min(size ?? 20, 100);

                    if (resolvedPage < 0)
                        return Results.BadRequest(ErrorResponse.Create(ErrorCodes.INVALID_REQUEST, "Page number must be 0 or greater.", ctx.TraceIdentifier));
                    if (resolvedSize <= 0)
                        return Results.BadRequest(ErrorResponse.Create(ErrorCodes.INVALID_REQUEST, "Page size must be greater than 0.", ctx.TraceIdentifier));

                    var result = await expenseService.GetPagedAsync(
                        userId, startDate, endDate, categoryCode, search,
                        resolvedPage, resolvedSize, resolvedSortBy, resolvedSortDir);

                    return Results.Ok(ApiResponse<PagedExpensesResponse>.Success(result, "Expenses retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetExpenses")
            .Produces<ApiResponse<PagedExpensesResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Get expense by ID
            app.MapGet("/{publicId:guid}",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get expense by ID",
                    Description = "Retrieves a specific expense by its public ID."
                )]
            async (Guid publicId, IExpenseService expenseService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    var result = await expenseService.GetExpenseAsync(publicId, userId);
                    return Results.Ok(ApiResponse<ExpenseResponse>.Success(result, "Expense retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetExpenseById")
            .Produces<ApiResponse<ExpenseResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Get expenses by date range
            app.MapGet("/range",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get expenses by date range",
                    Description = "Retrieves expenses for a specific date range."
                )]
            async ([FromQuery] DateOnly startDate, [FromQuery] DateOnly endDate, IExpenseService expenseService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    var result = await expenseService.GetExpensesByDateRangeAsync(userId, startDate, endDate);
                    return Results.Ok(ApiResponse<ListExpensesResponse>.Success(
                        new ListExpensesResponse { Expenses = result.ToList() },
                        "Expenses retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetExpensesByDateRange")
            .Produces<ApiResponse<ListExpensesResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Get expense categories
            app.MapGet("/categories",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get expense categories",
                    Description = "Retrieves all available expense categories."
                )]
            async (IExpenseService expenseService, HttpContext ctx) =>
                {
                    var result = await expenseService.GetExpenseCategoriesAsync();
                    return Results.Ok(ApiResponse<ExpenseCategoriesResponse>.Success(
                        new ExpenseCategoriesResponse { Categories = result.ToList() },
                        "Expense categories retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetExpenseCategories")
            .Produces<ApiResponse<ExpenseCategoriesResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Get expenses by category
            app.MapGet("/category/{categoryCode}",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Get expenses by category",
                    Description = "Retrieves all expenses for a specific category."
                )]
            async (string categoryCode, IExpenseService expenseService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    var result = await expenseService.GetExpensesByCategoryAsync(userId, categoryCode);
                    return Results.Ok(ApiResponse<ListExpensesResponse>.Success(
                        new ListExpensesResponse { Expenses = result.ToList() },
                        "Expenses retrieved successfully"));
                })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("GetExpensesByCategory")
            .Produces<ApiResponse<ListExpensesResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Update expense
            app.MapPut("/{publicId:guid}",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Update expense",
                    Description = "Updates an existing expense."
                )]
            async (Guid publicId, [FromBody] UpdateExpenseRequest request, IExpenseService expenseService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(ErrorResponse.Create(ErrorCodes.FORBIDDEN, "You do not have permission to perform this action.", ctx.TraceIdentifier), statusCode: 403);
                    var result = await expenseService.UpdateExpenseAsync(publicId, userId, request);
                    return Results.Ok(ApiResponse<ExpenseResponse>.Success(result, "Expense updated successfully"));
                })
            .AddEndpointFilter<FluentValidationFilter<UpdateExpenseRequest>>()
            .AddEndpointFilter<ViewerForbiddenFilter>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("UpdateExpense")
            .Produces<ApiResponse<ExpenseResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);

            // Delete expense
            app.MapDelete("/{publicId:guid}",
                [Authorize]
            [SwaggerOperation(
                    Summary = "Delete expense",
                    Description = "Deletes an expense."
                )]
            async (Guid publicId, IExpenseService expenseService, HttpContext ctx) =>
                {
                    var userId = ctx.GetUserId();
                    if (ctx.GetUserRoleCode() == RoleCodes.Viewer)
                        return Results.Json(ErrorResponse.Create(ErrorCodes.FORBIDDEN, "You do not have permission to perform this action.", ctx.TraceIdentifier), statusCode: 403);
                    await expenseService.DeleteExpenseAsync(publicId, userId);
                    return Results.Ok(ApiResponse<EmptyResponse>.Success(new EmptyResponse(), "Expense deleted successfully"));
                })
            .AddEndpointFilter<ViewerForbiddenFilter>()
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version_1_0)
            .WithName("DeleteExpense")
            .Produces<ApiResponse<EmptyResponse>>(200)
            .Produces<ErrorResponse>(400)
            .Produces<ErrorResponse>(500);
        }
    }
}
