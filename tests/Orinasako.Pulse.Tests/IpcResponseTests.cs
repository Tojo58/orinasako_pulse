using System.Text;
using System.Text.Json;
using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Service;

namespace Orinasako.Pulse.Tests;

public sealed class IpcResponseTests
{
    [Fact]
    public void OversizedResponseBecomesAnExplicitErrorInsteadOfASilentClose()
    {
        var oversized = PulseContractJson.Success("req-big", new string('\u00E9', 1_000_000));
        var payload = NamedPipeServer.ResponsePayload(oversized);
        Assert.True(payload.Length <= PulseProtocol.MaxFrameBytes);
        using var document = JsonDocument.Parse(payload);
        Assert.False(document.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("response.too_large", document.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("req-big", document.RootElement.GetProperty("requestId").GetString());
    }

    [Fact]
    public void NormalResponseIsSentUnchanged()
    {
        var response = PulseContractJson.Success("req-small", true);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(response, PulseContractJson.Options), NamedPipeServer.ResponsePayload(response));
    }

    [Fact]
    public void LogSelectionKeepsTheLastLinesWithinTheByteBudget()
    {
        var lines = Enumerable.Range(0, 200).Select(index => index.ToString("D3") + new string('\u00E9', 1000)).ToList();
        var selected = PulseFileLoggerProvider.SelectLines(lines, 200, 128 * 1024);
        Assert.True(selected.Sum(line => Encoding.UTF8.GetByteCount(line)) <= 128 * 1024);
        Assert.Equal(lines[^1][..1000], selected[^1]);
        Assert.True(selected.Count < 200);
    }

    [Fact]
    public void LogSelectionTruncatesLongLines()
    {
        var selected = PulseFileLoggerProvider.SelectLines(new[] { new string('a', 5000) }, 1, 128 * 1024);
        Assert.Equal(1000, selected.Single().Length);
    }
}
