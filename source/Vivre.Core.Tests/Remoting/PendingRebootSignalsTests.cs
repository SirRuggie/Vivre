using System.Management.Automation.Language;
using System.Reflection;
using Vivre.Core.Remoting;
using Vivre.Core.Sccm;
using Vivre.Core.Vitals;
using Xunit;

namespace Vivre.Core.Tests.Remoting;

/// <summary>The monitor probe, Health check and Vitals must share one reboot-pending definition so the grid's
/// reboot column can't flip between them (Ruggie, 2026-12-16: a pending computer rename counts in all three).</summary>
public sealed class PendingRebootSignalsTests
{
    private static string PrivateConst(Type type, string name) =>
        (string)type.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    public static TheoryData<string> Scripts() => new()
    {
        PrivateConst(typeof(HostRebootProbe), "Script"),
        ConfigMgrClient.HealthScript,
        PrivateConst(typeof(VitalsProbe), "VitalsScript"),
    };

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Every_reboot_reader_embeds_the_shared_signals_and_parses(string script)
    {
        Assert.Contains(PendingRebootSignals.Fragment, script);
        Assert.Contains("$osRebootPending", script.Replace(PendingRebootSignals.Fragment, string.Empty));
        // Comments may explain the exclusion; what must never appear is a read of the Session Manager key.
        Assert.DoesNotContain(@"Control\Session Manager", script);
        Parser.ParseInput(script, out _, out ParseError[] errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void Shared_signals_cover_cbs_windows_update_and_a_pending_rename()
    {
        string f = PendingRebootSignals.Fragment;
        Assert.Contains(@"Component Based Servicing\RebootPending", f);
        Assert.Contains(@"WindowsUpdate\Auto Update\RebootRequired", f);
        Assert.Contains(@"ComputerName\ActiveComputerName", f);
        Assert.DoesNotContain("PendingFileRenameOperations", f);
    }
}
