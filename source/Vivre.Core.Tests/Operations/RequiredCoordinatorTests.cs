using Vivre.Core.Deploy;
using Vivre.Core.Operations;
using Vivre.Core.PowerShell;
using Vivre.Core.Updates;
using Xunit;

namespace Vivre.Core.Tests.Operations;

/// <summary>The app-wide coordinator and staging registry must be passed in, never silently replaced by a private
/// copy: a private coordinator would let two lanes work the same host at once.</summary>
public sealed class RequiredCoordinatorTests
{
    [Fact]
    public void Patch_service_refuses_a_missing_coordinator() =>
        Assert.Throws<ArgumentNullException>(() => new PatchService(null!, null!));

    [Fact]
    public void Deployment_service_refuses_a_missing_coordinator_or_registry()
    {
        Assert.Throws<ArgumentNullException>(() => new DeploymentService(null!, null!, new ProtectedStagingPathRegistry(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json"))));
        Assert.Throws<ArgumentNullException>(() => new DeploymentService(null!, new HostOperationCoordinator(), null!));
    }
}
