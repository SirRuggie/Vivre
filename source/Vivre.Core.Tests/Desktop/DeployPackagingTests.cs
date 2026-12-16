using Vivre.Desktop;
using Xunit;

namespace Vivre.Core.Tests.Desktop;

public class DeployPackagingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "VivreDeployPackagingTests_" + Guid.NewGuid().ToString("N"));

    public DeployPackagingTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void List_returns_folders_then_installers_sorted_and_skips_other_files()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Zeta"));
        Directory.CreateDirectory(Path.Combine(_root, "alpha"));
        File.WriteAllText(Path.Combine(_root, "setup.EXE"), "");
        File.WriteAllText(Path.Combine(_root, "agent.msi"), "");
        File.WriteAllText(Path.Combine(_root, "readme.txt"), "");
        File.WriteAllText(Path.Combine(_root, "install.ps1"), "");

        IReadOnlyList<DeployPackage> packages = PackageLibrary.List(_root);

        Assert.Equal(["alpha", "Zeta", "agent.msi", "setup.EXE"], packages.Select(p => p.Name));
        Assert.Equal([true, true, false, false], packages.Select(p => p.IsFolder));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void List_is_empty_when_the_folder_is_unset(string? folder)
    {
        Assert.Empty(PackageLibrary.List(folder));
    }

    [Fact]
    public void List_is_empty_when_the_folder_is_missing()
    {
        Assert.Empty(PackageLibrary.List(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void FromPath_tells_a_folder_from_a_file()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, "CrowdStrike")).FullName;
        string file = Path.Combine(_root, "Setup.msi");
        File.WriteAllText(file, "");

        DeployPackage fromFolder = DeployPackage.FromPath(folder);
        DeployPackage fromFile = DeployPackage.FromPath(file);

        Assert.True(fromFolder.IsFolder);
        Assert.Equal("CrowdStrike", fromFolder.Name);
        Assert.False(fromFile.IsFolder);
        Assert.Equal("Setup.msi", fromFile.Name);
    }

    [WindowsTheory]
    [InlineData(@"C:\Windows\Temp\VivrePackages", @"C:\Windows\Temp\VivrePackages\CrowdStrike")]
    [InlineData(@" C:\Windows\Temp\VivrePackages\ ", @"C:\Windows\Temp\VivrePackages\CrowdStrike")]
    [InlineData(@"D:\Stage/", @"D:\Stage\CrowdStrike")]
    public void A_folder_package_lands_in_its_own_subfolder(string stageRoot, string expected)
    {
        var package = new DeployPackage { Name = "CrowdStrike", Path = @"\\share\Packages\CrowdStrike", IsFolder = true };

        Assert.Equal(expected, PackageLibrary.ResolveStageTarget(package, stageRoot));
    }

    [WindowsFact]
    public void A_single_file_lands_directly_in_the_root()
    {
        var package = new DeployPackage { Name = "Setup.msi", Path = @"\\share\Packages\Setup.msi", IsFolder = false };

        Assert.Equal(@"C:\Windows\Temp\VivrePackages\Setup.msi",
            PackageLibrary.ResolveStageTarget(package, PackageLibrary.DefaultStageRoot));
    }
}
