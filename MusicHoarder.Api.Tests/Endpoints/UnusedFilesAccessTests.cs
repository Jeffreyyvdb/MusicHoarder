using Microsoft.AspNetCore.Http;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>The unused files span every account, so only an admin may read or delete them.</summary>
public class UnusedFilesAccessTests
{
    [Theory]
    [InlineData("GET", "/api/unused-files")]
    [InlineData("POST", "/api/unused-files/delete")]
    public async Task A_member_and_the_demo_get_403(string method, string path)
    {
        var member = new CurrentUser(TestUsers.FriendId, "m@test.local", UserRole.Member, "M", CapabilityDefaults.All & ~Capability.Administer);

        foreach (var caller in new[] { member, TestCurrentUserAccessor.DemoUser })
        {
            Assert.Equal(StatusCodes.Status403Forbidden, (await RouteHarness.SendAsync(caller, method, path)).Status);
            Assert.True((await RouteHarness.EndpointAsync(caller, method, path)).Refused);
        }

        Assert.True((await RouteHarness.EndpointAsync(TestCurrentUserAccessor.OwnerUser, method, path)).Admitted);
    }
}
