using System.Security.Claims;

namespace PolskiYol.Features;

public static class CurrentUserClaimsExtensions
{
    public static CurrentUser? ResolveCurrentUser(this ClaimsPrincipal principal)
    {
        var identities = principal.Identities.Where(identity => identity.IsAuthenticated).ToArray();
        var identifiers = identities.SelectMany(identity => identity.FindAll(ClaimTypes.NameIdentifier))
            .Select(claim => claim.Value).Distinct(StringComparer.Ordinal).Take(2).ToArray();

        if (identifiers.Length != 1 || !Guid.TryParse(identifiers[0], out var userId) || userId == Guid.Empty)
            return null;

        var roles = identities.SelectMany(identity => identity.FindAll(identity.RoleClaimType))
            .Select(claim => claim.Value).Distinct(StringComparer.Ordinal).Take(2).ToArray();

        var role = roles.Length == 1 ? roles[0] switch
        {
            "Teacher" => UserRole.Teacher,
            "Student" => UserRole.Student,
            "Admin" => UserRole.Admin,
            _ => UserRole.None
        } : UserRole.None;

        return role == UserRole.None ? null : new CurrentUser(userId, role);
    }
}
