using FluentAssertions;
using Xunit;

namespace HeronSourceControl.Perforce.Tests;

[Trait("Anchor", "P4/Core/README.md#environment-repair")]
public sealed class P4EnvironmentRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heron-p4-repair-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void MergingConfigPreservesUserSettingsAndLineEndings()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["P4USER"] = "sample", ["P4PORT"] = "ssl:mock.invalid:1666", ["P4CLIENT"] = "fixture"
        };
        const string text = "P4USER=old\r\nP4PORT=previous\r\nP4IGNORE=.p4ignore\r\n\r\n";
        var merged = HeronSourceControl.Perforce.Net.P4NetTransport.MergeConfigText(text, values, "\r\n");
        var lines = merged.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lines.Should().BeEquivalentTo(values.Select(pair => $"{pair.Key}={pair.Value}").Append("P4IGNORE=.p4ignore"));
        merged.Should().EndWith("\r\n");
    }

    [Fact]
    public void NonUtf8ConfigBytesSurviveLosslesslyWhenMerged()
    {
        // Simulated GBK bytes ("# Test\r\nP4USER=old\r\n") that fail strict UTF-8 decoding.
        byte[] gbkComment = [0x23, 0x20, 0xB2, 0xE2, 0xCA, 0xD4, 0x0D, 0x0A];
        var rest = System.Text.Encoding.ASCII.GetBytes("P4USER=old\r\nP4IGNORE=.p4ignore\r\n");
        var original = gbkComment.Concat(rest).ToArray();
        var (text, encoding) = HeronSourceControl.Perforce.Net.P4NetTransport.ReadConfigText(original);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["P4USER"] = "new-user" };
        var mergedBytes = encoding.GetBytes(HeronSourceControl.Perforce.Net.P4NetTransport.MergeConfigText(text, values, "\r\n"));
        mergedBytes.Take(gbkComment.Length).Should().Equal(gbkComment);
        encoding.GetString(mergedBytes).Should().Contain("P4USER=new-user\r\n").And.Contain("P4IGNORE=.p4ignore\r\n");
    }

    [Theory]
    [InlineData("invalid\nP4PORT=other", true, false, typeof(ArgumentException))]
    [InlineData("sample", false, false, typeof(IOException))]
    [InlineData("sample", true, true, typeof(IOException))]
    public async Task InvalidEnvironmentIsRejectedBeforeContactingTheServer(
        string user, bool createWorkspace, bool includeSibling, Type failure)
    {
        using var transport = new HeronSourceControl.Perforce.Net.P4NetTransport();
        var workspace = Path.Combine(_root, "workspace");
        if (createWorkspace) Directory.CreateDirectory(workspace);
        string[] dirs = includeSibling ? [Directory.CreateDirectory(Path.Combine(_root, "sibling")).FullName] : [];
        var exception = await Record.ExceptionAsync(() => transport.RepairEnvironment(
            user, "ssl:mock.invalid:1666", "fixture", workspace, dirs, CancellationToken.None, setDefault: false));
        Assert.IsAssignableFrom(failure, exception);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
