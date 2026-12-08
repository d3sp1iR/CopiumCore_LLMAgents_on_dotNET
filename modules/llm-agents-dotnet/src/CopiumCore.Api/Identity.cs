namespace CopiumCore.Api;

public sealed record TrustedIdentity(string UserId, IReadOnlySet<string> Roles);

public interface IIdentityContext
{
    TrustedIdentity? Get(HttpContext context);
}

public sealed class HeaderIdentityContext : IIdentityContext
{
    public TrustedIdentity? Get(HttpContext context)
    {
        var userId = context.Request.Headers["X-User-Id"].ToString();
        var role = context.Request.Headers["X-Role"].ToString();
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(role)) return null;
        return new TrustedIdentity(userId, new HashSet<string>(
            role.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase));
    }
}
