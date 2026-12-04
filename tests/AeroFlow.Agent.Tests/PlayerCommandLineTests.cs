using AeroFlow.Agent.Audio;

namespace AeroFlow.Agent.Tests;

public sealed class PlayerCommandLineTests
{
    [Fact]
    public void DefaultCommandSplitsOnSpaces() =>
        Assert.Equal(
            ["ffplay", "-nodisp", "-autoexit", "-loglevel", "error", "/var/cache/a.wav"],
            PlayerCommandLine.ForFile("ffplay -nodisp -autoexit -loglevel error {file}", "/var/cache/a.wav"));

    [Fact]
    public void QuotedProgramPathKeepsItsSpacesAndBackslashes() =>
        Assert.Equal(
            [@"C:\Program Files\ffmpeg\bin\ffplay.exe", "-nodisp", "x.wav"],
            PlayerCommandLine.ForFile(@"""C:\Program Files\ffmpeg\bin\ffplay.exe"" -nodisp {file}", "x.wav"));

    [Fact]
    public void SingleQuotesWorkToo() =>
        Assert.Equal(
            ["C:/Program Files/ffmpeg/bin/ffplay.exe", "x.wav"],
            PlayerCommandLine.ForFile("'C:/Program Files/ffmpeg/bin/ffplay.exe' {file}", "x.wav"));

    [Fact]
    public void FilePathWithSpacesStaysOneArgument() =>
        Assert.Equal(
            ["ffplay", @"C:\AeroFlow Agent\var\cache\a b.wav"],
            PlayerCommandLine.ForFile("ffplay {file}", @"C:\AeroFlow Agent\var\cache\a b.wav"));

    [Fact]
    public void QuotesJoinWithTheTextAroundThem() =>
        Assert.Equal(["--title=a b", ""], PlayerCommandLine.Split(@"--title=""a b"" """""));

    [Fact]
    public void RepeatedSpacesAndAnEmptyCommandGiveNoEmptyParts()
    {
        Assert.Equal(["aplay", "-q"], PlayerCommandLine.Split("  aplay   -q  "));
        Assert.Empty(PlayerCommandLine.Split("   "));
    }
}
