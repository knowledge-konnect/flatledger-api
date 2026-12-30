using Asp.Versioning;
using Asp.Versioning.Builder;
using Microsoft.AspNetCore.Authorization;
using SocietyLedger.Api.Extensions;
using SocietyLedger.Application.DTOs.MaintenancePayment;
using SocietyLedger.Infrastructure.Services.Common;
using SocietyLedger.Shared;
using System.Globalization;

namespace SocietyLedger.Api.Endpoints;

/// <summary>
/// Read-only income view over the shared maintenance_payments ledger.
/// Non-maintenance receipts remain in the same receipt/reversal architecture,
/// but are exposed separately from the Maintenance screen.
/// </summary>
public static class IncomePaymentEndpoints
{
    public static void MapIncomePaymentRoutes(this RouteGroupBuilder app, string groupName, ApiVersionSet versionSet)
    {
        var version = new ApiVersion(ApiConstants.API_VERSION_1_0);

        app.MapGet("/", [Authorize]
            async (string? period, int? page, int? pageSize, string? category,
                IDapperService dapper, IUserContext userContext, HttpContext ctx) =>
            {
                var userId = ctx.GetAuthenticatedUserId();
                var societyId = await userContext.GetSocietyIdAsync(userId);
                var effectivePage = Math.Max(page ?? 1, 1);
                var effectivePageSize = Math.Clamp(pageSize ?? 50, 1, 200);

                DateTime? periodStart = null;
                DateTime? periodEnd = null;
                if (!string.IsNullOrWhiteSpace(period))
                {
                    if (!DateOnly.TryParseExact(period, "yyyy-MM", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var parsedPeriod))
                        return Results.BadRequest("Invalid period format. Use YYYY-MM");

                    periodStart = parsedPeriod.ToDateTime(TimeOnly.MinValue);
                    periodEnd = parsedPeriod.AddMonths(1).ToDateTime(TimeOnly.MinValue);
                }

                var rows = await dapper.QueryAsync<IncomePaymentRow>("""
                    SELECT mp.public_id,
                           mp.receipt_id,
                           mp.flat_id,
                           f.public_id AS flat_public_id,
                           f.flat_no,
                           mp.amount,
                           mp.payment_date,
                           mp.category::text AS category,
                           pm.display_name AS payment_mode_name,
                           mp.reference_number,
                           mp.notes,
                           mp.created_at,
                           mp.reversed_at,
                           mp.reversed_by,
                           mp.reversal_reason
                    FROM maintenance_payments mp
                    JOIN flats f ON f.id = mp.flat_id
                    LEFT JOIN payment_modes pm ON pm.id = mp.payment_mode_id
                    WHERE mp.society_id = @SocietyId
                      AND mp.is_deleted = false
                      AND mp.reversed_at IS NULL
                      AND LOWER(mp.category::text) <> 'maintenance'
                      AND (@PeriodStart::timestamp IS NULL OR (mp.payment_date >= @PeriodStart::timestamp AND mp.payment_date < @PeriodEnd::timestamp))
                      AND (@Category::text IS NULL OR LOWER(mp.category::text) = LOWER(@Category::text))
                    ORDER BY mp.payment_date DESC, mp.id DESC
                    OFFSET @Offset LIMIT @PageSize
                    """, new
                {
                    SocietyId = societyId,
                    PeriodStart = periodStart,
                    PeriodEnd = periodEnd,
                    Category = string.IsNullOrWhiteSpace(category) ? null : category,
                    Offset = (effectivePage - 1) * effectivePageSize,
                    PageSize = effectivePageSize
                });

                var response = rows.Select(row => new MaintenancePaymentResponse
                {
                    PublicId = row.public_id,
                    ReceiptId = row.receipt_id,
                    FlatPublicId = row.flat_public_id,
                    FlatNumber = row.flat_no,
                    Amount = row.amount,
                    CashReceived = row.amount,
                    PaymentDate = row.payment_date,
                    Category = row.category,
                    PaymentModeName = row.payment_mode_name,
                    ReferenceNumber = row.reference_number,
                    Notes = row.notes,
                    CreatedAt = row.created_at,
                    ReversedAt = row.reversed_at,
                    ReversedBy = row.reversed_by,
                    ReversalReason = row.reversal_reason,
                    IsReversed = row.reversed_at.HasValue
                }).ToList();

                return Results.Ok(ApiResponse<ListMaintenancePaymentsResponse>.Success(
                    new ListMaintenancePaymentsResponse(response),
                    "Income payments retrieved successfully"));
            })
            .WithTags(groupName)
            .WithApiVersionSet(versionSet)
            .HasApiVersion(version)
            .WithName("GetIncomePayments")
            .Produces<ApiResponse<ListMaintenancePaymentsResponse>>(200);
    }

    private sealed class IncomePaymentRow
    {
        public Guid public_id { get; init; }
        public Guid receipt_id { get; init; }
        public long flat_id { get; init; }
        public Guid flat_public_id { get; init; }
        public string flat_no { get; init; } = string.Empty;
        public decimal amount { get; init; }
        public DateTime payment_date { get; init; }
        public string category { get; init; } = string.Empty;
        public string? payment_mode_name { get; init; }
        public string? reference_number { get; init; }
        public string? notes { get; init; }
        public DateTime created_at { get; init; }
        public DateTime? reversed_at { get; init; }
        public long? reversed_by { get; init; }
        public string? reversal_reason { get; init; }
    }
}
