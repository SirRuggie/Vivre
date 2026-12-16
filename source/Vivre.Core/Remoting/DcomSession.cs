using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;
using Vivre.Core.Credentials;

namespace Vivre.Core.Remoting;

/// <summary>
/// The one DCOM/CIM session setup every <c>Dcom*</c> reader uses: <see cref="DComSessionOptions"/> and
/// <see cref="CimOperationOptions"/> with the same timeout, the caller's cancellation token, and the ambient Windows
/// identity unless a credential is given. Synchronous like the CIM calls themselves; callers keep their own
/// <c>Task.Run</c> and their own error mapping (a reader's "unreachable is not a verdict" rule stays at the reader).
/// DcomRebootTrigger keeps its own setup: it is a reboot-gate manifest file.
/// </summary>
public sealed class DcomSession : IDisposable
{
    /// <summary>The CIM call timeout the readers share: long enough for a responsive server, short enough that a
    /// dead box fails fast.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    private readonly DComSessionOptions _sessionOptions;

    private DcomSession(DComSessionOptions sessionOptions, CimSession session, CimOperationOptions options)
    {
        _sessionOptions = sessionOptions;
        Session = session;
        Options = options;
    }

    public CimSession Session { get; }

    public CimOperationOptions Options { get; }

    /// <summary>Opens a session to <paramref name="host"/>. Throws what <see cref="CimSession.Create(string, CimSessionOptions)"/>
    /// throws; nothing is left undisposed on failure.</summary>
    public static DcomSession Open(string host, TimeSpan timeout, CancellationToken cancellationToken,
        ConnectionCredential? credential = null)
    {
        var sessionOptions = new DComSessionOptions { Timeout = timeout };
        CimSession? session = null;
        try
        {
            if (credential is not null)
            {
                sessionOptions.AddDestinationCredentials(new CimCredential(
                    PasswordAuthenticationMechanism.Default,
                    credential.Domain,
                    credential.UserName,
                    credential.Password));
            }

            session = CimSession.Create(host, sessionOptions);
            var options = new CimOperationOptions
            {
                Timeout = timeout,
                CancellationToken = cancellationToken,
            };
            return new DcomSession(sessionOptions, session, options);
        }
        catch
        {
            session?.Dispose();
            sessionOptions.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Options.Dispose();
        Session.Dispose();
        _sessionOptions.Dispose();
    }
}
