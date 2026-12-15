using System.Collections.Concurrent;
using System.Security.Cryptography;
using KrystalPlayout.Shared;
using Microsoft.AspNetCore.Http;

namespace KrystalPlayout.API;

public sealed record OperatorSession(
    string Token,
    string UserId,
    string Username,
    string DisplayName,
    UserRole Role,
    DateTime IssuedAtUtc);

/// <summary>
/// Server-side operator session token registry for KrystalPlayout.API.
/// Prevents client-side role spoofing when Bearer session tokens are supplied.
/// </summary>
public sealed class SessionTokenService
{
    private readonly ConcurrentDictionary<string, OperatorSession> _sessions = new(StringComparer.Ordinal);

    public OperatorSession IssueSession(string userId, string username, string displayName, UserRole role)
    {
        string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        var session = new OperatorSession(token, userId, username, displayName, role, DateTime.UtcNow);
        _sessions[token] = session;
        return session;
    }

    public bool TryGetSession(HttpContext context, out OperatorSession? session)
    {
        session = null;
        string? auth = context.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;

        string token = auth[7..].Trim();
        if (string.IsNullOrWhiteSpace(token)) return false;
        return _sessions.TryGetValue(token, out session);
    }

    public UserRole ResolveEffectiveRole(HttpContext context, int? clientSuppliedRole, UserRole defaultLoopbackRole = UserRole.Administrator)
    {
        // When a verified server session token is present, ALWAYS trust the server-side role (never the client parameter)
        if (TryGetSession(context, out var session) && session != null)
            return session.Role;

        bool isLoopback = context.Connection.RemoteIpAddress == null ||
                          System.Net.IPAddress.IsLoopback(context.Connection.RemoteIpAddress);
        if (!isLoopback)
        {
            // Unauthenticated remote callers never receive elevated privileges
            return UserRole.PresenterDj;
        }

        if (clientSuppliedRole.HasValue && Enum.IsDefined(typeof(UserRole), clientSuppliedRole.Value))
            return (UserRole)clientSuppliedRole.Value;

        return defaultLoopbackRole;
    }

    /// <summary>
    /// Resolves authoritative command actor identity and role without trusting any client-supplied role claim.
    /// </summary>
    public (string Username, UserRole Role, bool IsAuthenticated) ResolveCommandActor(
        HttpContext context,
        UserRole defaultLoopbackRole = UserRole.Administrator)
    {
        if (TryGetSession(context, out var session) && session != null)
            return (session.Username, session.Role, true);

        bool isLoopback = context.Connection.RemoteIpAddress == null ||
                          System.Net.IPAddress.IsLoopback(context.Connection.RemoteIpAddress);
        return isLoopback
            ? ("STUDIO_OP", defaultLoopbackRole, false)
            : ("REMOTE_OPERATOR", UserRole.PresenterDj, false);
    }
}
