using SocietyLedger.Api.Extensions;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Shared;

namespace SocietyLedger.Api.Middlewares
{
    /// <summary>
    /// The one rule for a society whose trial or plan has ended: its members can see and download
    /// everything, but cannot add or change anything until a plan is chosen.
    /// </summary>
    public class PlanMiddleware(RequestDelegate next)
    {
        // Logging in, choosing a plan, paying for it, asking for help and deleting the account always work.
        private static readonly string[] AlwaysAllowed =
            [ApiRoutes.AUTH, ApiRoutes.SUBSCRIPTIONS, ApiRoutes.PAYMENTS, ApiRoutes.CONTACT, ApiRoutes.NOTIFICATIONS, "/api/admin",
             ApiRoutes.FLATS + "/financial-summary"]; // a read sent as POST because of its long list

        public async Task InvokeAsync(HttpContext ctx, ISubscriptionService subscriptions)
        {
            if (IsChange(ctx.Request) && ctx.User.Identity?.IsAuthenticated == true && ctx.GetUserRoleCode() != "super_admin"
                && !(await subscriptions.GetSubscriptionStatusAsync(ctx.GetUserId())).AccessAllowed)
            {
                await Results.Json(
                    ErrorResponse.Create(ErrorCodes.PLAN_ENDED, "Your plan has ended. Choose a plan to add or change entries.", ctx.TraceIdentifier),
                    statusCode: 403).ExecuteAsync(ctx);
                return;
            }

            await next(ctx);
        }

        private static bool IsChange(HttpRequest request) =>
            !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method)
            && request.Path.StartsWithSegments("/api")
            && !AlwaysAllowed.Any(path => request.Path.StartsWithSegments(path))
            && !(request.Path.StartsWithSegments(ApiRoutes.SOCIETIES) && request.Path.Value!.EndsWith("/deletion"));
    }
}
