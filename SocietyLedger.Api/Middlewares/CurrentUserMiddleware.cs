using System.Security.Claims;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Services.Common;
using SocietyLedger.Shared;

namespace SocietyLedger.Api.Middlewares
{
    /// <summary>
    /// Uses the member's role as it is now, not as it was when they logged in.
    /// Without this, a removed admin could keep editing until the login token ends.
    /// </summary>
    public class CurrentUserMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext ctx, IUserContext userContext)
        {
            if (ctx.User.Identity is ClaimsIdentity { IsAuthenticated: true } identity
                && identity.FindFirst("role") is { } role && role.Value != "super_admin"
                && long.TryParse(identity.FindFirst("sub")?.Value, out var userId))
            {
                try
                {
                    var (user, _) = await userContext.GetUserContextAsync(userId);
                    if (!user.IsActive)
                        throw new NotFoundException("User");

                    identity.RemoveClaim(role);
                    identity.AddClaim(new Claim(role.Type, user.Role?.Code ?? string.Empty));
                }
                catch (NotFoundException)
                {
                    await Results.Json(
                        ErrorResponse.Create(ErrorCodes.UNAUTHORIZED, "Please log in again.", ctx.TraceIdentifier),
                        statusCode: 401).ExecuteAsync(ctx);
                    return;
                }
            }

            await next(ctx);
        }
    }
}
