using System.Net;
using Lumora.Auth.Core.Security;

namespace Lumora.Auth.Tests;

public class AddressRangeUnionTests
{
    [Fact]
    public void Union_coalesces_nested_ranges_at_the_top_of_the_address_space()
    {
        var spans = new[] { "::/0", "2001:db8::/32", "ffff::/16" };
        var set = new IpRangeSet(spans.Select(IpNetwork.Parse));
        Assert.Equal(1, set.Count);
        foreach (var sample in new[] { "::", "2001:db8::6", "2030::1", "ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff" })
            Assert.True(set.Contains(IPAddress.Parse(sample)));
    }
}
