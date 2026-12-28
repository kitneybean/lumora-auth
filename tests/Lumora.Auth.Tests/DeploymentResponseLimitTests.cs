using System.Net;
using Lumora.Auth.Web.Deployments;

namespace Lumora.Auth.Tests;

public sealed class DeploymentResponseLimitTests
{
    private sealed class LengthlessContent(byte[] payload) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(payload, 0, payload.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task Bounded_reader_deserializes_a_small_response()
    {
        using var content = new StringContent("{\"value\":\"ok\"}");

        var result = await DeploymentService.ReadJsonLimitedAsync<Dictionary<string, string>>(
            content, 128, CancellationToken.None);

        Assert.Equal("ok", result!["value"]);
    }

    [Fact]
    public async Task Bounded_reader_rejects_large_declared_content_length()
    {
        using var content = new StringContent("{\"value\":\"too large\"}");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DeploymentService.ReadJsonLimitedAsync<Dictionary<string, string>>(content, 4, CancellationToken.None));
    }

    [Fact]
    public async Task Bounded_reader_rejects_large_chunked_response()
    {
        using var content = new LengthlessContent("{\"value\":\"too large\"}"u8.ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DeploymentService.ReadJsonLimitedAsync<Dictionary<string, string>>(content, 4, CancellationToken.None));
    }
}
