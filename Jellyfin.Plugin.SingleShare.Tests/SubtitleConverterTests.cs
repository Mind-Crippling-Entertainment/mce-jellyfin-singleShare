using Jellyfin.Plugin.SingleShare.Services;
using Xunit;

namespace Jellyfin.Plugin.SingleShare.Tests;

public class SubtitleConverterTests
{
    [Fact]
    public void ConvertSrtToVtt_ConvertsTimestampsAndAddsHeader()
    {
        const string srt = "\uFEFF1\r\n00:00:01,500 --> 00:00:04,250\r\nHello, world!\r\n\r\n2\r\n00:00:05,000 --> 00:00:07,000\r\nSecond line.\r\n";

        var vtt = SubtitleConverter.ConvertSrtToVtt(srt);

        Assert.StartsWith("WEBVTT", vtt);
        Assert.Contains("00:00:01.500 --> 00:00:04.250", vtt);
        Assert.Contains("00:00:05.000 --> 00:00:07.000", vtt);
        Assert.Contains("Hello, world!", vtt);
    }

    [Fact]
    public void ConvertSrtToVtt_PreservesExistingWebVtt()
    {
        const string existingVtt = "WEBVTT\n\n00:00:01.000 --> 00:00:02.000\nAlready VTT\n";

        var result = SubtitleConverter.ConvertSrtToVtt(existingVtt);

        Assert.Equal(existingVtt, result);
    }
}
