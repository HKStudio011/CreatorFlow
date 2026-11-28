using CreatorFlow.Core.Platform;

namespace CreatorFlow.Test;

public class PlatformInfoTests
{
    [Fact]
    public void SetPlatform_Maui_SetsGroupAndPlatform()
    {
        PlatformInfo.SetPlatform(HostPlatform.Android);

        Assert.Equal(PlatformGroup.Maui, PlatformInfo.Group);
        Assert.Equal(HostPlatform.Android, PlatformInfo.Platform);
    }

    [Fact]
    public void ResolveRenderMode_OnMaui_ReturnsNullForEveryIntent()
    {
        PlatformInfo.SetPlatform(HostPlatform.Windows);

        Assert.Null(PlatformInfo.ResolveRenderMode(RenderMode.Server));
        Assert.Null(PlatformInfo.ResolveRenderMode(RenderMode.WebAssembly));
        Assert.Null(PlatformInfo.ResolveRenderMode(RenderMode.Auto));
    }

    [Fact]
    public void ResolveRenderMode_OnBlazorServer_PassesIntentThrough()
    {
        PlatformInfo.SetPlatform(HostPlatform.Server);

        Assert.Equal(PlatformGroup.Blazor, PlatformInfo.Group);
        Assert.Equal(RenderMode.Server, PlatformInfo.ResolveRenderMode(RenderMode.Server));
        Assert.Equal(RenderMode.Auto, PlatformInfo.ResolveRenderMode(RenderMode.Auto));
    }

    [Fact]
    public void ResolveRenderMode_OnBlazorWebAssembly_PassesIntentThrough()
    {
        PlatformInfo.SetPlatform(HostPlatform.WebAssembly);

        Assert.Equal(PlatformGroup.Blazor, PlatformInfo.Group);
        Assert.Equal(RenderMode.WebAssembly, PlatformInfo.ResolveRenderMode(RenderMode.WebAssembly));
    }

    [Fact]
    public void SetPlatform_FollowsLatestCall()
    {
        PlatformInfo.SetPlatform(HostPlatform.Server);
        PlatformInfo.SetPlatform(HostPlatform.Android);

        Assert.Equal(PlatformGroup.Maui, PlatformInfo.Group);
        Assert.Null(PlatformInfo.ResolveRenderMode(RenderMode.Auto));
    }
}
