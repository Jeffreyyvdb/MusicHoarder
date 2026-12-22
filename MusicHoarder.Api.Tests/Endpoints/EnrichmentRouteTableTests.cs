using Microsoft.AspNetCore.Routing;
using MusicHoarder.Api.Tests.Invariants;

namespace MusicHoarder.Api.Tests.Endpoints;

public class EnrichmentRouteTableTests
{
    [Fact]
    public void Scrape_trackers_stub_is_not_registered_and_neighboring_routes_remain()
    {
        Assert.Null(RouteTable.Resolve("POST", "/api/enrichment/scrape-trackers"));
        Assert.DoesNotContain(
            RouteTable.Routes,
            r => string.Equals(r.Pattern, "/api/enrichment/scrape-trackers", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            RouteTable.Routes,
            r => string.Equals(
                r.Endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName,
                "ScrapeTrackers",
                StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(RouteTable.Resolve("GET", "/api/enrichment/progress"));
        Assert.NotNull(RouteTable.Resolve("POST", "/api/enrichment/purge-post-fingerprint"));
    }
}
