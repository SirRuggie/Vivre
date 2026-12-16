using System.DirectoryServices.Protocols;

namespace Vivre.Core.Remoting;

/// <summary>
/// Shared Active Directory LDAP plumbing for the read-only directory lookups (People, Linux labels): one filter
/// escaper and one connection setup, so a hardening change lands in both at once.
/// </summary>
public static class AdLdap
{
    /// <summary>Escapes a value for use inside an LDAP search filter (RFC 4515: <c>\ * ( ) NUL</c>).</summary>
    public static string EscapeFilterValue(string value) => value.Replace("\\", "\\5c").Replace("*", "\\2a")
        .Replace("(", "\\28").Replace(")", "\\29").Replace("\0", "\\00");

    /// <summary>Opens and binds an LDAP v3 connection to the current domain as the current Windows identity, with
    /// signing and sealing on and referral chasing off. The caller owns (disposes) the connection.</summary>
    public static LdapConnection OpenSignedSealed(TimeSpan timeout)
    {
        var connection = new LdapConnection(new LdapDirectoryIdentifier((string)null!)) { Timeout = timeout };
        try
        {
            connection.SessionOptions.ProtocolVersion = 3;
            connection.SessionOptions.Signing = true;
            connection.SessionOptions.Sealing = true;
            connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            connection.Bind(); // ambient Windows login; default joined domain
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
