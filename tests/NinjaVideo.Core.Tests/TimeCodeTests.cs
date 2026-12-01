using NinjaVideo.Core;
using Xunit;

namespace NinjaVideo.Core.Tests;

public class TimeCodeTests
{
    [Theory]
    [InlineData(24000, 1001, 29_429_400L)]
    [InlineData(24, 1, 29_400_000L)]
    [InlineData(25, 1, 28_224_000L)]
    [InlineData(30000, 1001, 23_543_520L)]
    [InlineData(30, 1, 23_520_000L)]
    [InlineData(50, 1, 14_112_000L)]
    [InlineData(60000, 1001, 11_771_760L)]
    [InlineData(60, 1, 11_760_000L)]
    public void StandardFrameRates_DivideFlicksPerSecondExactly(int num, int den, long expectedFlicksPerFrame)
    {
        var fps = new Rational(num, den);
        Assert.Equal(0L, (TimeCode.FlicksPerSecond * den) % num);
        Assert.Equal(expectedFlicksPerFrame, fps.FlicksPerFrame);
    }

    [Theory]
    [InlineData(44100, 16_000L)]
    [InlineData(48000, 14_700L)]
    public void StandardAudioRates_DivideFlicksPerSecondExactly(int sampleRate, long expectedFlicksPerSample)
    {
        Assert.Equal(0L, TimeCode.FlicksPerSecond % sampleRate);
        Assert.Equal(expectedFlicksPerSample, TimeCode.FlicksPerSecond / sampleRate);
    }

    [Fact]
    public void QuantizeToFrameGrid_IsExactAndIdempotent()
    {
        var fps = Rational.Fps29_97;
        for (long f = 0; f <= 1000; f += 7)
        {
            var exact = TimeCode.FromFrames(f, fps);
            Assert.Equal(f, exact.TotalFrames(fps));

            var jittered = exact + TimeCode.FromFlicks(fps.FlicksPerFrame / 3);
            var quantized = jittered.QuantizeToFrameGrid(fps);
            Assert.Equal(exact, quantized);
            Assert.Equal(quantized, quantized.QuantizeToFrameGrid(fps));
        }
    }

    [Fact]
    public void ToTimecodeString_FormatsHoursMinutesSecondsFrames()
    {
        var fps = Rational.Fps30;
        var tc = TimeCode.FromFrames(30 * 3661 + 18, fps); // 01:01:01:18
        Assert.Equal("01:01:01:18", tc.ToTimecodeString(fps));
    }
}
