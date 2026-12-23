using System.Reflection;
using System.Text;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>Passkey sign-in challenges are single-use and expire on the server.</summary>
public class WebAuthnChallengeSingleUseTests
{
    [Fact]
    public async Task Passkey_sign_in_challenge_is_accepted_once_and_refused_on_replay()
    {
        using var fixture = new Fixture();
        var cookie = await fixture.BeginAsync();

        Assert.Equal(400, await fixture.CompleteAsync(cookie)); // rejected assertion, but the challenge was consumed
        Assert.Equal(1, fixture.Service.CompleteCalls);

        Assert.Equal(400, await fixture.CompleteAsync(cookie));
        Assert.Equal(1, fixture.Service.CompleteCalls);
    }

    [Fact]
    public async Task Passkey_sign_in_challenge_is_refused_after_its_server_side_lifetime()
    {
        using var fixture = new Fixture();
        var cookie = await fixture.BeginAsync();

        ((MemoryCache)fixture.Cache).Compact(1.0); // drop every cached entry, as expiry would

        Assert.Equal(400, await fixture.CompleteAsync(cookie));
        Assert.Equal(0, fixture.Service.CompleteCalls);
    }

    [Fact]
    public async Task Passkey_sign_in_reaches_the_service_for_a_fresh_challenge()
    {
        using var fixture = new Fixture();
        await fixture.CompleteAsync(await fixture.BeginAsync());
        await fixture.CompleteAsync(await fixture.BeginAsync());
        Assert.Equal(2, fixture.Service.CompleteCalls);
    }

    [Theory]
    [InlineData("https://music.example.com")]
    [InlineData("  HTTPS://music.example.com")]
    public async Task WebAuthn_challenge_cookies_are_secure_when_public_origin_is_https_even_on_plain_http_hop(string publicBaseUrl)
    {
        using var fixture = new Fixture(publicBaseUrl);

        var (authCookie, authBeginSetCookie) = await fixture.BeginAuthWithHeaderAsync();
        Assert.True(SetCookieHeaderValue.Parse(authBeginSetCookie).Secure);

        var authCompleteSetCookie = await fixture.CompleteAuthWithHeaderAsync(authCookie);
        Assert.True(SetCookieHeaderValue.Parse(authCompleteSetCookie).Secure);

        var (regCookie, regBeginSetCookie) = await fixture.BeginRegistrationWithHeaderAsync();
        Assert.True(SetCookieHeaderValue.Parse(regBeginSetCookie).Secure);

        var regCompleteSetCookie = await fixture.CompleteRegistrationWithHeaderAsync(regCookie);
        Assert.True(SetCookieHeaderValue.Parse(regCompleteSetCookie).Secure);
    }

    [Theory]
    [InlineData("http://localhost:3000")]
    [InlineData("")]
    public async Task WebAuthn_challenge_cookies_are_not_secure_when_public_origin_is_http_and_request_is_plain(string publicBaseUrl)
    {
        using var fixture = new Fixture(publicBaseUrl);

        var (authCookie, authBeginSetCookie) = await fixture.BeginAuthWithHeaderAsync();
        Assert.False(SetCookieHeaderValue.Parse(authBeginSetCookie).Secure);

        var authCompleteSetCookie = await fixture.CompleteAuthWithHeaderAsync(authCookie);
        Assert.False(SetCookieHeaderValue.Parse(authCompleteSetCookie).Secure);

        var (regCookie, regBeginSetCookie) = await fixture.BeginRegistrationWithHeaderAsync();
        Assert.False(SetCookieHeaderValue.Parse(regBeginSetCookie).Secure);

        var regCompleteSetCookie = await fixture.CompleteRegistrationWithHeaderAsync(regCookie);
        Assert.False(SetCookieHeaderValue.Parse(regCompleteSetCookie).Secure);
    }

    private sealed class FakeWebAuthn : IWebAuthnService
    {
        public int CompleteCalls;

        public AssertionOptions BeginAuthentication() =>
            new AssertionOptions { Challenge = Guid.NewGuid().ToByteArray(), RpId = "localhost" };

        public Task<PasskeySignInResult> CompleteAuthenticationAsync(
            AuthenticatorAssertionRawResponse assertion, AssertionOptions originalOptions, string? ip, string? userAgent, CancellationToken ct)
        {
            Interlocked.Increment(ref CompleteCalls);
            return Task.FromResult(PasskeySignInResult.Rejected);
        }

        public Task<CredentialCreateOptions?> BeginRegistrationAsync(Guid userId, CancellationToken ct) =>
            Task.FromResult<CredentialCreateOptions?>(new CredentialCreateOptions
            {
                Challenge = Guid.NewGuid().ToByteArray(),
                Rp = new PublicKeyCredentialRpEntity("localhost", "MusicHoarder"),
                User = new Fido2User
                {
                    Id = userId.ToByteArray(),
                    Name = "owner@test.local",
                    DisplayName = "Owner",
                },
                PubKeyCredParams = [PubKeyCredParam.ES256],
            });

        public Task<WebAuthnCredentialView> CompleteRegistrationAsync(
            Guid userId, AuthenticatorAttestationRawResponse attestation, CredentialCreateOptions originalOptions, string displayName, CancellationToken ct) =>
            Task.FromResult(new WebAuthnCredentialView(Guid.NewGuid(), displayName, Guid.Empty, DateTime.UtcNow, null));

        public Task<IReadOnlyList<WebAuthnCredentialView>> ListCredentialsAsync(Guid userId, CancellationToken ct) => throw new NotSupportedException();
        public Task<DeletePasskeyResult> DeleteCredentialAsync(Guid userId, Guid credentialId, CancellationToken ct) => throw new NotSupportedException();
        public Task<PasskeySignalInfo?> GetSignalInfoAsync(Guid userId, CancellationToken ct) => throw new NotSupportedException();
    }

    private class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http;

        public FakeWebAuthn Service { get; } = new();
        public IMemoryCache Cache { get; }

        public Fixture(string publicBaseUrl = "")
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0));
            builder.Logging.ClearProviders();
            builder.Services.AddMemoryCache();
            builder.Services.AddDataProtection();
            builder.Services.Configure<FrontendOptions>(o => o.PublicBaseUrl = publicBaseUrl);
            builder.Services.AddSingleton<IWebAuthnService>(Service);
            builder.Services.AddSingleton(DispatchProxy.Create<IAccountSwitchService, NullProxy>());
            builder.Services.AddSingleton<ICurrentUserAccessor>(new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser));
            _app = builder.Build();
            ((IEndpointRouteBuilder)_app).MapWebAuthnEndpoints();
            _app.StartAsync().GetAwaiter().GetResult();
            Cache = _app.Services.GetRequiredService<IMemoryCache>();
            var address = _app.Urls.First();
            _http = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(address) };
        }

        public async Task<string> BeginAsync() =>
            (await BeginAuthWithHeaderAsync()).CookieValue;

        public async Task<(string CookieValue, string SetCookieHeader)> BeginAuthWithHeaderAsync()
        {
            using var response = await _http.PostAsync("/api/auth/webauthn/authenticate/begin", null);
            response.EnsureSuccessStatusCode();
            var setCookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("mh_webauthn_auth="));
            return (setCookie.Split(';')[0].Split('=', 2)[1], setCookie);
        }

        public async Task<int> CompleteAsync(string cookieValue)
        {
            using var response = await SendAuthCompleteAsync(cookieValue);
            return (int)response.StatusCode;
        }

        public async Task<string> CompleteAuthWithHeaderAsync(string cookieValue)
        {
            using var response = await SendAuthCompleteAsync(cookieValue);
            return response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("mh_webauthn_auth="));
        }

        public async Task<(string CookieValue, string SetCookieHeader)> BeginRegistrationWithHeaderAsync()
        {
            using var response = await _http.PostAsync("/api/auth/webauthn/register/begin", null);
            response.EnsureSuccessStatusCode();
            var setCookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("mh_webauthn_reg="));
            return (setCookie.Split(';')[0].Split('=', 2)[1], setCookie);
        }

        public async Task<string> CompleteRegistrationWithHeaderAsync(string cookieValue)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new RegisterCompleteBody(
                new AuthenticatorAttestationRawResponse
                {
                    Id = "AQID",
                    RawId = [1, 2, 3],
                    Type = PublicKeyCredentialType.PublicKey,
                    Response = new AuthenticatorAttestationRawResponse.AttestationResponse
                    {
                        AttestationObject = [1, 2, 3],
                        ClientDataJson = [1, 2, 3],
                    },
                },
                "Test Passkey"));
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/webauthn/register/complete")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Cookie", "mh_webauthn_reg=" + cookieValue);
            using var response = await _http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("mh_webauthn_reg="));
        }

        private Task<HttpResponseMessage> SendAuthCompleteAsync(string cookieValue)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new AuthenticatorAssertionRawResponse
            {
                Id = "AQID",
                RawId = [1, 2, 3],
                Type = PublicKeyCredentialType.PublicKey,
                Response = new AuthenticatorAssertionRawResponse.AssertionResponse
                {
                    AuthenticatorData = [1, 2, 3],
                    ClientDataJson = [1, 2, 3],
                    Signature = [1, 2, 3],
                },
            });
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/webauthn/authenticate/complete")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Cookie", "mh_webauthn_auth=" + cookieValue);
            return _http.SendAsync(request);
        }

        public void Dispose()
        {
            _http.Dispose();
            _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
