using System.Text.RegularExpressions;
using Xunit;

namespace Vivre.Core.Tests.Guards;

/// <summary>
/// Pins the per-host timeout of the long-running agent sweeps in <c>WorkspaceViewModel.cs</c> and its partial-class
/// parts (<c>WorkspaceViewModel.*.cs</c>). Install,
/// Uninstall, 2016 Install CU and 2016 Clean up must pass <c>Timeout.InfiniteTimeSpan</c> to
/// <c>RunPatchSweepAsync</c>; otherwise they fall back to the 3-hour <c>PatchOptions.PerHostTimeout</c>, which
/// stops the agent mid-operation and leaves the box's outcome unknown. Their safety net is the lane's silence
/// watchdog (<c>PatchOptions.NoResponseTimeout</c>), not a wall clock.
///
/// <para>The Desktop project isn't referenced by the test assembly, so this scans the source file. Like the
/// reboot gate it must never pass having scanned nothing: the file lookup and a found call for every pinned
/// label are asserted before the timeout assertion.</para>
/// </summary>
public class PatchSweepTimeoutGateTests
{
    private const string RepoMarker = "source/Vivre.slnx";
    private const string ViewModelPath = "source/Vivre.Desktop/ViewModels/WorkspaceViewModel.cs";

    private static readonly string[] InfiniteLabels = ["Install", "Uninstall", "Install CU", "Clean up"];

    [Fact]
    public void Long_running_agent_sweeps_pass_an_infinite_per_host_timeout()
    {
        string text = ReadViewModel();
        List<(string Label, string Call)> calls = FindSweepCalls(text);

        foreach (string label in InfiniteLabels)
        {
            Assert.True(
                calls.Any(c => c.Label == label),
                $"No RunPatchSweepAsync call labelled \"{label}\" was found in {ViewModelPath}. The scan found nothing "
                + "to check for that label; fix the scanner or this list rather than letting it pass.");
        }

        var missing = calls
            .Where(c => InfiniteLabels.Contains(c.Label) && !c.Call.Contains("InfiniteTimeSpan", StringComparison.Ordinal))
            .Select(c => $"\"{c.Label}\": {Regex.Replace(c.Call, @"\s+", " ")}")
            .ToList();

        Assert.True(
            missing.Count == 0,
            "These sweeps would fall back to the 3-hour PatchOptions.PerHostTimeout and stop the agent mid-operation:\n  - "
            + string.Join("\n  - ", missing));
    }

    [Fact]
    public void Install_cu_sweep_is_found_and_pinned()
    {
        // Named regression for the Install CU timeout: three slow 2016 boxes hit the 3-hour cap mid-DISM.
        List<(string Label, string Call)> calls = FindSweepCalls(ReadViewModel());
        var installCu = calls.Where(c => c.Label == "Install CU").ToList();

        Assert.NotEmpty(installCu);
        Assert.All(installCu, c => Assert.Contains("InfiniteTimeSpan", c.Call, StringComparison.Ordinal));
    }

    /// <summary>Each <c>RunPatchSweepAsync(...)</c> call (not the declaration), with the first sweep label
    /// string literal among its arguments.</summary>
    private static List<(string Label, string Call)> FindSweepCalls(string text)
    {
        var calls = new List<(string, string)>();
        const string token = "RunPatchSweepAsync(";
        int index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            int lineStart = text.LastIndexOf('\n', index) + 1;
            bool isDeclaration = text[lineStart..index].Contains("private async Task", StringComparison.Ordinal);
            int open = index + token.Length - 1;
            int close = MatchingParen(text, open);
            Assert.True(close > open, $"Unbalanced RunPatchSweepAsync call at offset {index} in {ViewModelPath}.");
            if (!isDeclaration)
            {
                string call = text[index..(close + 1)];
                Match label = Regex.Match(call, "\"(Install CU|Install|Uninstall|Clean up|Scan|Schedule|Reboot & verify|Verify)\"");
                if (label.Success)
                {
                    calls.Add((label.Groups[1].Value, call));
                }
            }

            index = close + 1;
        }

        return calls;
    }

    private static int MatchingParen(string text, int open)
    {
        int depth = 0;
        bool inString = false;
        for (int i = open; i < text.Length; i++)
        {
            char ch = text[i];
            if (inString)
            {
                if (ch == '\\') { i++; continue; }
                if (ch == '"') inString = false;
                continue;
            }

            if (ch == '"') { inString = true; continue; }
            if (ch == '(') depth++;
            else if (ch == ')' && --depth == 0) return i;
        }

        return -1;
    }

    private static string ReadViewModel()
    {
        string? root = null;
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, RepoMarker.Replace('/', Path.DirectorySeparatorChar))))
            {
                root = dir.FullName;
                break;
            }
        }

        Assert.False(root is null,
            $"Could not find '{RepoMarker}' walking up from '{AppContext.BaseDirectory}'; this test scanned nothing.");
        string path = Path.Combine(root!, ViewModelPath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Missing '{path}'; this test scanned nothing.");

        // WorkspaceViewModel is a partial class split by job across WorkspaceViewModel.*.cs (R10 step 1), so scan
        // the main file plus every part; the per-label "found" assertions still refuse an empty scan.
        string[] parts = Directory.GetFiles(Path.GetDirectoryName(path)!, "WorkspaceViewModel.*.cs");
        return string.Join("\n", new[] { path }.Concat(parts.Order(StringComparer.Ordinal)).Select(File.ReadAllText));
    }
}
