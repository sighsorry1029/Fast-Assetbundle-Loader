using FastAssetBundleLoader.Helpers;
using Xunit;

namespace FastAssetBundleLoader.Tests;

public sealed class VanillaBundlePathTests
{
    private static readonly string StreamingAssets = Path.GetFullPath("valheim_Data/StreamingAssets");
    private static readonly string Bundles = Path.Combine(StreamingAssets, "SoftRef", "Bundles");
    private readonly VanillaBundlePath _vanilla = new(StreamingAssets);

    [Fact]
    public void AcceptsDirectChildrenAfterPathNormalization()
    {
        Assert.True(_vanilla.Contains(Path.Combine(Bundles, "10ba9da1")));
        Assert.True(_vanilla.Contains(Path.Combine(StreamingAssets, "SoftRef/./Bundles/f9285044")));
    }

    [Fact]
    public void MatchesDirectoryCaseUsingPlatformRules()
    {
        var path = Path.Combine(StreamingAssets, "softref", "bundles", "10ba9da1");
        Assert.Equal(OperatingSystem.IsWindows(), _vanilla.Contains(path));
    }

    [Theory]
    [InlineData("SoftRef/Bundles")]
    [InlineData("SoftRef/Bundles/")]
    [InlineData("SoftRef/BundlesBackup/10ba9da1")]
    [InlineData("SoftRef/Bundles/Mod/10ba9da1")]
    [InlineData("SoftRef/Bundles/../Mod/10ba9da1")]
    [InlineData("../../BepInEx/plugins/Mod/SoftRef/Bundles/10ba9da1")]
    public void LeavesOtherPathsEligibleForCaching(string relativePath)
    {
        Assert.False(_vanilla.Contains(Path.Combine(StreamingAssets, relativePath)));
    }

    [Fact]
    public void RejectsInvalidPathsWithoutThrowing()
    {
        Assert.False(_vanilla.Contains(string.Empty));
        Assert.False(_vanilla.Contains(Path.Combine(Bundles, "invalid") + '\0'));
    }
}
