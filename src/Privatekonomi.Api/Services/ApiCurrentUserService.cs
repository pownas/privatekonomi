using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Privatekonomi.Core.Models;
using Privatekonomi.Core.Services;

namespace Privatekonomi.Api.Services;

/// <summary>
/// API implementation of ICurrentUserService.
/// </summary>
public class ApiCurrentUserService(
    IHttpContextAccessor httpContextAccessor,
    SignInManager<ApplicationUser> signInManager,
    UserManager<ApplicationUser> users) : ICurrentUserService
{
    /// <summary>
    /// Returns the current user ID from authentication claims.
    /// Returns null if user is not authenticated.
    /// </summary>
    public string? UserId
    {
        get
        {
            var user = httpContextAccessor.HttpContext?.User;
            var ids = user?.FindAll(ClaimTypes.NameIdentifier).ToArray();
            return user?.Identity?.IsAuthenticated == true && ids is { Length: 1 } &&
                !string.IsNullOrWhiteSpace(ids[0].Value) ? ids[0].Value : null;
        }
    }

    public bool IsAuthenticated => UserId is not null;

    /// <summary>Revalidates the authenticated principal against the current Identity account.</summary>
    public async Task<ApplicationUser?> GetValidatedUserAsync()
    {
        var context = httpContextAccessor.HttpContext;
        if (context?.Request.IsHttps != true || UserId is not { } userId)
            return null;

        var user = await signInManager.ValidateSecurityStampAsync(context.User);
        return user is not null && string.Equals(user.Id, userId, StringComparison.Ordinal) &&
            await signInManager.CanSignInAsync(user) && !await users.IsLockedOutAsync(user) &&
            !await users.GetTwoFactorEnabledAsync(user) ? user : null;
    }
}
