using SharpLabNext.Contracts;
using SharpLabNext.Gateway;

namespace SharpLabNext.IntegrationTests;

public sealed class PipelineResolutionRegistryTests
{
    [Fact]
    public void AFullRegistryDropsTheResolutionsClosestToExpiring()
    {
        var registry = new PipelineResolutionRegistry();
        var now = DateTimeOffset.UtcNow;

        for (var index = 0; index <= PipelineResolutionRegistry.MaximumResolutions; index++)
            registry.Store(Resolution($"pr_{index}", now.AddMinutes(10).AddSeconds(index)));

        Assert.Null(registry.Get("pr_0", now));
        Assert.NotNull(registry.Get($"pr_{PipelineResolutionRegistry.MaximumResolutions}", now));
    }

    // The registry reads only the ID and the expiry.
    private static ResolveSelectionResponse Resolution(string id, DateTimeOffset expiresAt) => new(null!, [], null!, id, null!, expiresAt);
}
