using Vivre.Core.Updates;
using Xunit;

namespace Vivre.Core.Tests.Updates;

public class UpdateChecklistFilterTests
{
    private static SelectableUpdate Make(string kb, string title, bool uninstallable = true, bool selected = false) =>
        new(new SoftwareUpdate(title, kb, IsDownloaded: false, MinDownloadSizeBytes: 0, MaxDownloadSizeBytes: 0, IsUninstallable: uninstallable), selected);

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("5037", true)]
    [InlineData("cumulative", true)]
    [InlineData("CUMULATIVE", true)]
    [InlineData(" 5037 ", true)]
    [InlineData("defender", false)]
    public void Matches_kb_or_title_case_insensitively(string? filter, bool expected)
    {
        SelectableUpdate u = Make("5037782", "2024-05 Cumulative Update");
        Assert.Equal(expected, UpdateChecklistFilter.Matches(u, filter));
    }

    [Fact]
    public void All_with_filter_never_ticks_a_hidden_update()
    {
        SelectableUpdate shown = Make("5037782", "Cumulative");
        SelectableUpdate hidden = Make("4000001", "Defender");
        UpdateChecklistFilter.SetAll([shown, hidden], selected: true, installedScope: true, filter: "5037");

        Assert.True(shown.IsSelected);
        Assert.False(hidden.IsSelected);
    }

    [Fact]
    public void All_with_filter_leaves_an_already_ticked_hidden_update_ticked()
    {
        SelectableUpdate hidden = Make("4000001", "Defender", selected: true);
        UpdateChecklistFilter.SetAll([hidden], selected: true, installedScope: true, filter: "5037");
        Assert.True(hidden.IsSelected);
    }

    [Fact]
    public void None_clears_hidden_updates_too()
    {
        SelectableUpdate shown = Make("5037782", "Cumulative", selected: true);
        SelectableUpdate hidden = Make("4000001", "Defender", selected: true);
        UpdateChecklistFilter.SetAll([shown, hidden], selected: false, installedScope: true, filter: "5037");

        Assert.False(shown.IsSelected);
        Assert.False(hidden.IsSelected);
    }

    [Fact]
    public void All_in_installed_scope_skips_non_removable_updates()
    {
        SelectableUpdate fixedUpdate = Make("5037782", "Cumulative", uninstallable: false, selected: true);
        UpdateChecklistFilter.SetAll([fixedUpdate], selected: true, installedScope: true, filter: null);
        Assert.False(fixedUpdate.IsSelected);
    }

    [Fact]
    public void All_in_applicable_scope_skips_updates_installed_this_session()
    {
        SelectableUpdate done = Make("5037782", "Cumulative");
        done.InstalledThisSession = true;
        SelectableUpdate pending = Make("5037783", "Cumulative 2");
        UpdateChecklistFilter.SetAll([done, pending], selected: true, installedScope: false, filter: null);

        Assert.False(done.IsSelected);
        Assert.True(pending.IsSelected);
    }

    [Fact]
    public void Hidden_selected_count_reports_only_ticked_removable_hidden_updates()
    {
        SelectableUpdate[] installed =
        [
            Make("5037782", "Cumulative", selected: true),               // shown
            Make("4000001", "Defender", selected: true),                 // hidden, counted
            Make("4000002", "Defender 2", selected: false),              // hidden, not ticked
            Make("4000003", "Servicing", uninstallable: false, selected: true), // hidden, not removable
        ];

        Assert.Equal(1, UpdateChecklistFilter.HiddenSelectedUninstallable(installed, "5037"));
        Assert.Equal(0, UpdateChecklistFilter.HiddenSelectedUninstallable(installed, null));
    }
}
