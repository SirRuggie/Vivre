using System.Management.Automation;

namespace Vivre.Core.PowerShell;

/// <summary>
/// Hosts a PowerShell engine for the app: runs a script locally or on a remote host over
/// WinRM, capturing the output plus the error/warning streams. The single place remoting
/// happens. Exercise <see cref="RunRemoteAsync"/> ad-hoc with the <c>tools/RemoteRun</c> runner.
/// </summary>
public interface IPowerShellHost
{
    /// <summary>
    /// Runs <paramref name="script"/> in a local runspace and returns its output
    /// plus the captured error/warning streams. Pipeline failures (e.g. a cmdlet
    /// writing to the error stream) are reported in the result, not thrown; only
    /// cancellation throws <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<PSExecutionResult> RunLocalAsync(string script, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="script"/> in a local runspace and delivers each output object as it
    /// arrives. Hosts without a native streaming implementation retain compatibility by replaying
    /// the captured output after <see cref="RunLocalAsync(string,CancellationToken)"/> completes.
    /// </summary>
    async Task<PSExecutionResult> RunLocalStreamingAsync(
        string script,
        Action<PSObject> onOutput,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onOutput);
        PSExecutionResult result = await RunLocalAsync(script, cancellationToken).ConfigureAwait(false);
        foreach (PSObject row in result.Output)
        {
            onOutput(row);
        }

        return result;
    }

    /// <summary>
    /// Runs <paramref name="script"/> in a local runspace, binding <paramref name="arguments"/> to the
    /// script's <c>param()</c> block — so a typed value (e.g. a <see cref="PSCredential"/> or a
    /// <c>string[]</c>) is passed as a real parameter rather than interpolated into the script text
    /// (no quoting hazards, nothing sensitive to leak if the script is logged). Same result shape as
    /// <see cref="RunLocalAsync(string,CancellationToken)"/>. Optional capability: hosts that don't
    /// implement it throw <see cref="NotSupportedException"/>.
    /// </summary>
    Task<PSExecutionResult> RunLocalAsync(
        string script,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This host does not support parameterized local runs.");

    /// <summary>
    /// Runs <paramref name="script"/> on <paramref name="host"/> over WinRM and returns
    /// the same shape of result as <see cref="RunLocalAsync"/>.
    /// </summary>
    /// <param name="credential">
    /// Account to authenticate as; <see langword="null"/> uses the current Windows
    /// identity (Negotiate/Kerberos). For NTLM/by-IP/workgroup targets the client may
    /// need the host in WinRM <c>TrustedHosts</c>, or use <paramref name="useSsl"/>.
    /// </param>
    /// <param name="port">WinRM port (5985 HTTP / 5986 HTTPS).</param>
    /// <param name="useSsl">Connect over HTTPS.</param>
    /// <param name="background">
    /// A low-priority background probe (e.g. the monitor's reboot-pending poll); operator-initiated
    /// ops leave it <see langword="false"/> so they take priority on the per-host shell gate.
    /// </param>
    Task<PSExecutionResult> RunRemoteAsync(
        string host,
        string script,
        PSCredential? credential = null,
        int port = 5985,
        bool useSsl = false,
        CancellationToken cancellationToken = default,
        bool background = false);

    /// <summary>
    /// The one local-vs-remote dispatch: runs <paramref name="script"/> in a local runspace when
    /// <paramref name="host"/> is this machine (<see cref="HostName.IsLocal"/>), otherwise over WinRM with the
    /// default port/SSL. Callers that need another port, SSL or a streaming/capture variant call those directly.
    /// </summary>
    Task<PSExecutionResult> RunOnHostAsync(
        string host,
        string script,
        PSCredential? credential = null,
        CancellationToken cancellationToken = default,
        bool background = false) =>
        HostName.IsLocal(host)
            ? RunLocalAsync(script, cancellationToken)
            : RunRemoteAsync(host, script, credential, cancellationToken: cancellationToken, background: background);

    /// <summary>
    /// Runs <paramref name="script"/> on <paramref name="host"/> over WinRM and invokes
    /// <paramref name="onOutput"/> for each <see cref="PSObject"/> emitted by the script
    /// as it arrives — not buffered until completion. The caller uses this for live
    /// progress streams (the install/uninstall controller tails a per-update log on the
    /// target and re-emits each new line). Errors/warnings are still aggregated into the
    /// returned <see cref="PSExecutionResult"/>; only the output stream is delivered live.
    /// </summary>
    /// <remarks>
    /// Backed by <see cref="PSDataCollection{T}.DataAdded"/> on a pre-allocated output
    /// collection. The script is responsible for ending; if the consumer cancels via
    /// <paramref name="cancellationToken"/>, the pipeline is stopped (<c>ps.Stop()</c>)
    /// which lets any server-side <c>finally</c> block run (so the streaming controller
    /// can unregister the SYSTEM task even on a client-side cancel).
    /// </remarks>
    /// <param name="background">
    /// A low-priority background probe (e.g. the monitor's reboot-pending poll); operator-initiated
    /// ops leave it <see langword="false"/> so they take priority on the per-host shell gate.
    /// </param>
    Task<PSExecutionResult> RunRemoteStreamingAsync(
        string host,
        string script,
        Action<PSObject> onOutput,
        PSCredential? credential = null,
        int port = 5985,
        bool useSsl = false,
        CancellationToken cancellationToken = default,
        bool background = false);

    /// <summary>Runs an operator script with bounded, presentation-ready capture of every PowerShell stream.</summary>
    Task<PSScriptCaptureResult> RunRemoteScriptCaptureAsync(
        string host,
        string script,
        PSScriptCaptureLimits limits,
        PSCredential? credential = null,
        int port = 5985,
        bool useSsl = false,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This host does not support bounded script capture.");

    Task<PSScriptCaptureResult> RunLocalScriptCaptureAsync(
        string script,
        PSScriptCaptureLimits limits,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This host does not support bounded local script capture.");
}
