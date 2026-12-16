using System.Collections.Generic;
using System.Linq;
using Vivre.Core.Models;
using Vivre.Core.Updates;
using Xunit;

namespace Vivre.Core.Tests.Updates;

/// <summary>Tests for the Patching "reboot needed" banner: it counts and selects exactly the rows that offer
/// the right-click Reboot &amp; verify item, and names the CU lane share.</summary>
public class RebootNeededBannerTests
{
    private static Computer Row(string name, string phase, bool? rebootRequired) =>
        new(name) { OsBuild = 20348, UpdatePhase = phase, RebootRequired = rebootRequired };

    [Fact]
    public void RebootNeeded_matches_the_right_click_rule_in_list_order()
    {
        var rows = new List<Computer>
        {
            Row("PENDING", "PendingReboot", true),
            Row("DONE", "Done", false),
            Row("FAILED-PENDING", "Error", true),
            Row("FAILED-UNKNOWN", "Error", null),
            Row("INSTALLING", "Installing", true),
        };

        IReadOnlyList<Computer> selected = RebootVerifyMenu.RebootNeeded(rows);

        Assert.Equal(["PENDING", "FAILED-PENDING"], selected.Select(c => c.Name));
        Assert.All(selected, c => Assert.True(RebootVerifyMenu.ShouldOfferRebootVerify(c, isUpdateMode: true)));
    }

    [Theory]
    [InlineData(1, 0, "1 machine needs a reboot.")]
    [InlineData(5, 0, "5 machines need a reboot.")]
    [InlineData(5, 1, "5 machines need a reboot (1 is CU lane).")]
    [InlineData(5, 2, "5 machines need a reboot (2 are CU lane).")]
    [InlineData(1, 1, "1 machine needs a reboot (CU lane).")]
    public void BannerText_names_the_count_and_cu_lane_share(int total, int cuLane, string expected) =>
        Assert.Equal(expected, RebootVerifyMenu.BannerText(total, cuLane));

    [Theory]
    [InlineData(0, "Reboot & verify…")]
    [InlineData(1, "Reboot & verify (1)…")]
    [InlineData(28, "Reboot & verify (28)…")]
    public void ButtonLabel_shows_the_selected_count(int selected, string expected) =>
        Assert.Equal(expected, RebootVerifyMenu.ButtonLabel(selected));
}
