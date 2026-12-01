using NinjaVideo.Compositing;
using NinjaVideo.Core;
using Xunit;

namespace NinjaVideo.GoldenTests;

public class CompositorContractTests
{
    [Fact]
    public void NullFrameResolver_ReturnsNullWithoutThrowing()
    {
        var frame = NullFrameResolver.Instance.ResolveFrame(Guid.NewGuid(), TimeCode.Zero, allowStale: true);
        Assert.Null(frame);
    }
}
