using System.Management.Automation;
using Vivre.Core.PowerShell;
using Xunit;

namespace Vivre.Core.Tests.PowerShell;

/// <summary>The shared local-vs-remote dispatch every probe and row action now uses.</summary>
public sealed class RunOnHostTests
{
    [Theory]
    [InlineData("localhost")]
    [InlineData(".")]
    [InlineData("")]
    public async Task Local_names_run_in_a_local_runspace(string host)
    {
        var fake = new RecordingHost();
        await ((IPowerShellHost)fake).RunOnHostAsync(host, "x");
        Assert.Equal("local", fake.Route);
    }

    [Fact]
    public async Task Remote_names_go_over_winrm_with_credential_background_and_token()
    {
        var fake = new RecordingHost();
        var credential = new PSCredential("u", new System.Security.SecureString());
        using var cts = new CancellationTokenSource();
        await ((IPowerShellHost)fake).RunOnHostAsync("NYC-FP1", "x", credential, cts.Token, background: true);
        Assert.Equal("remote", fake.Route);
        Assert.Equal("NYC-FP1", fake.Host);
        Assert.Same(credential, fake.Credential);
        Assert.True(fake.Background);
        Assert.Equal(5985, fake.Port);
        Assert.False(fake.UseSsl);
        Assert.Equal(cts.Token, fake.Token);
    }

    private sealed class RecordingHost : IPowerShellHost
    {
        private static readonly PSExecutionResult Empty = new([], [], [], HadErrors: false);
        public string? Route, Host;
        public PSCredential? Credential;
        public bool Background, UseSsl;
        public int Port;
        public CancellationToken Token;

        public Task<PSExecutionResult> RunLocalAsync(string script, CancellationToken cancellationToken = default)
        {
            Route = "local";
            return Task.FromResult(Empty);
        }

        public Task<PSExecutionResult> RunRemoteAsync(string host, string script, PSCredential? credential = null,
            int port = 5985, bool useSsl = false, CancellationToken cancellationToken = default, bool background = false)
        {
            (Route, Host, Credential, Port, UseSsl, Token, Background) =
                ("remote", host, credential, port, useSsl, cancellationToken, background);
            return Task.FromResult(Empty);
        }

        public Task<PSExecutionResult> RunRemoteStreamingAsync(string host, string script, Action<PSObject> onOutput,
            PSCredential? credential = null, int port = 5985, bool useSsl = false,
            CancellationToken cancellationToken = default, bool background = false) =>
            throw new NotSupportedException();
    }
}
