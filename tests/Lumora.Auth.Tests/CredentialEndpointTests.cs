using Lumora.Shared;

namespace Lumora.Auth.Tests;

public class CredentialEndpointTests
{
    [Theory]
    [InlineData("https://site.example/base", "site.example")]
    [InlineData("http://127.0.0.1:8080", "127.0.0.1")]
    [InlineData("http://localhost:9090", "localhost")]
    public void Deployment_profiles_accept_tls_or_local_development(string address, string host) =>
        Assert.Equal(host, CredentialEndpoint.Parse(address).Host);

    [Theory]
    [InlineData("http://site.example")]
    [InlineData("relative")]
    [InlineData("https://site.example/settings?theme=dark")]
    public void Invalid_configuration_is_rejected_offline(string address) =>
        Assert.Throws<InvalidOperationException>(() => CredentialEndpoint.Parse(address));
}
