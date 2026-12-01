using NinjaVideo.Core;
using NinjaVideo.Media;
using Xunit;

namespace NinjaVideo.Media.Tests;

public class FfprobeTests : IDisposable
{
    private readonly string _tempDir;

    public FfprobeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NinjaVideoMediaProbeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ParseJson_SwapsDisplayDimensions_For90DegreeRotatedPhoneVideo()
    {
        string json = """
        {
          "streams": [
            {
              "codec_type": "video",
              "codec_name": "h264",
              "width": 1920,
              "height": 1080,
              "avg_frame_rate": "30000/1001",
              "r_frame_rate": "30000/1001",
              "duration": "12.5",
              "color_space": "bt709",
              "color_primaries": "bt709",
              "color_transfer": "bt709",
              "side_data_list": [
                { "side_data_type": "Display Matrix", "rotation": -90 }
              ]
            },
            {
              "codec_type": "audio",
              "codec_name": "aac",
              "sample_rate": "48000",
              "channels": 2
            }
          ],
          "format": {
            "format_name": "mov,mp4,m4a,3gp,3g2,mj2",
            "duration": "12.5",
            "bit_rate": "8000000"
          }
        }
        """;

        var result = FfprobeService.ParseJson("C:\\phone\\vertical.mp4", "100-200", Guid.NewGuid(), json);
        Assert.Equal(MediaKind.Video, result.Asset.Kind);
        Assert.Equal(270, result.Asset.RotationDegrees);
        Assert.Equal(1080, result.Asset.Width);
        Assert.Equal(1920, result.Asset.Height);
        Assert.Equal("bt709", result.Asset.ColorMatrix);
        Assert.True(result.Asset.HasAudio);
        Assert.False(result.IsVfr);
    }

    [Fact]
    public void ParseJson_DetectsVfr_AndRejectsAbsurdDimensions()
    {
        string vfrJson = """
        {
          "streams": [
            {
              "codec_type": "video",
              "codec_name": "hevc",
              "width": 3840,
              "height": 2160,
              "avg_frame_rate": "29870/1000",
              "r_frame_rate": "60000/1001",
              "duration": "5.0"
            }
          ],
          "format": { "format_name": "mov,mp4", "duration": "5.0" }
        }
        """;

        var vfrResult = FfprobeService.ParseJson("C:\\phone\\vfr.mp4", "1-2", Guid.NewGuid(), vfrJson);
        Assert.True(vfrResult.IsVfr);
        Assert.Equal(Rational.Fps29_97, vfrResult.RecommendedProxyFps);

        string absurdJson = vfrJson.Replace("3840", "20000").Replace("2160", "20000");
        Assert.Throws<InvalidDataException>(() =>
            FfprobeService.ParseJson("C:\\bad\\huge.mp4", "1-2", Guid.NewGuid(), absurdJson));
    }

    [Fact]
    public async Task HostileCorpus_NeverCrashesOrHangs_QuarantinesAllInvalidFiles()
    {
        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "appdata"));
        using var service = new MediaImportService(appPaths);
        Assert.True(service.IsFfmpegAvailable);

        string zeroByte = Path.Combine(_tempDir, "zero.mp4");
        File.WriteAllBytes(zeroByte, Array.Empty<byte>());

        string wrongExt = Path.Combine(_tempDir, "text_as_video.mp4");
        File.WriteAllText(wrongExt, "definitely not a real mp4 file");

        string headerOnly = Path.Combine(_tempDir, "header_only.mp4");
        File.WriteAllBytes(headerOnly, [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2']);

        string randomGarbage = Path.Combine(_tempDir, "corrupt.mkv");
        byte[] garbage = new byte[4096];
        new Random(99).NextBytes(garbage);
        File.WriteAllBytes(randomGarbage, garbage);

        var session = new ProjectSession(appPaths);
        service.ImportFiles([zeroByte, wrongExt, headerOnly, randomGarbage], session);

        // Wait for all probe + retry attempts to complete (bounded watchdog)
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (service.PendingImports.Count == 4 &&
                service.PendingImports.All(a => a.State == AssetState.Quarantined))
            {
                break;
            }
            await Task.Delay(50);
        }

        Assert.Empty(session.Document.Assets);
        Assert.Equal(4, service.PendingImports.Count);
        foreach (var item in service.PendingImports)
        {
            Assert.Equal(AssetState.Quarantined, item.State);
            Assert.False(string.IsNullOrWhiteSpace(item.ErrorSummary));
        }
    }
}
