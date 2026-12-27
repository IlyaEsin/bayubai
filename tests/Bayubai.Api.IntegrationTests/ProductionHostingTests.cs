using System.Net;
using System.Net.Http.Json;
using Bayubai.Api.IntegrationTests.Infrastructure;
using Bayubai.Identity.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static Bayubai.Api.IntegrationTests.Infrastructure.SignInExtensions;

namespace Bayubai.Api.IntegrationTests;

public class ProductionHostingTests(ApiFactory factory)
{
    [Fact]
    public async Task Liveness_is_served_outside_development_but_the_health_report_is_not()
    {
        var client = factory.CreateHttpsClient();

        (await client.GetAsync("/alive")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/health")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Forwarded_https_scheme_reaches_the_oauth_redirect_uri()
    {
        // The ingress talks plain http to the container and reports the original scheme in X-Forwarded-Proto.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/api/identity/external/Google/start?returnUrl={Uri.EscapeDataString(ApiFactory.ClientAppUrl + "/")}&mode=signin&language=en&timeZone=UTC");
        request.Headers.Add("X-Forwarded-Proto", "https");

        var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.Query.ShouldContain("redirect_uri=https%3A%2F%2Flocalhost%2Fapi%2Fidentity%2Fsignin-google");
    }

    [Fact]
    public async Task Data_protection_keys_are_stored_encrypted_in_the_database()
    {
        factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("payload");

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var keys = await db.DataProtectionKeys.Select(key => key.Xml!).ToListAsync();
        keys.ShouldNotBeEmpty();
        keys.ShouldAllBe(xml => xml.Contains("<EncryptedData") && !xml.Contains("<masterKey"));
    }

    [Fact]
    public async Task Another_replica_reads_the_encrypted_data_protection_keys()
    {
        var payload = factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("payload");

        await using var replica = factory.WithWebHostBuilder(_ => { });

        replica.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(payload).ShouldBe("payload");
    }

    [Fact]
    public void Request_bodies_are_limited_to_64_kilobytes()
    {
        // The test server does not enforce Kestrel's limits, so the setting itself is checked.
        factory.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MaxRequestBodySize.ShouldBe(64 * 1024);
    }

    [Fact]
    public void Host_refuses_to_start_without_a_data_protection_certificate()
    {
        using var broken = factory.WithWebHostBuilder(builder => builder.UseSetting("Identity:DataProtectionCertificate", ""));

        Should.Throw<InvalidOperationException>(() => broken.CreateClient()).Message.ShouldContain("Identity:DataProtectionCertificate");
    }

    [Fact]
    public void Host_refuses_to_start_without_an_absolute_client_app_url()
    {
        using var broken = factory.WithWebHostBuilder(builder => builder.UseSetting("Frontend:ClientAppUrl", "/app"));

        Should.Throw<OptionsValidationException>(() => broken.CreateClient());
    }

    [Fact]
    public async Task Email_start_is_limited_per_network_address()
    {
        await using var limited = factory.WithWebHostBuilder(builder => builder.UseSetting("Identity:EmailStartsPerAddressWindow", "2"));
        var client = limited.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Task<HttpResponseMessage> StartAsync() =>
            client.PostAsJsonAsync("/api/identity/email/start", new { email = NewEmail(), callbackUrl = EmailCallbackUrl, language = "en", timeZone = "UTC" });

        (await StartAsync()).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await StartAsync()).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var rejected = await StartAsync();
        await rejected.ShouldBeProblemAsync(HttpStatusCode.TooManyRequests, "rate_limited");
        // The window is ten minutes, so the client is told to wait at most that long.
        rejected.Headers.RetryAfter?.Delta.ShouldNotBeNull();
        rejected.Headers.RetryAfter!.Delta!.Value.ShouldBeInRange(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task Email_start_limit_keys_on_the_ingress_appended_address_when_the_host_enables_forwarded_headers()
    {
        // Azure sets ASPNETCORE_FORWARDEDHEADERS_ENABLED, so the host itself also processes forwarded headers.
        await using var limited = factory.WithWebHostBuilder(builder => builder
            .UseSetting("ForwardedHeaders_Enabled", "true")
            .UseSetting("Identity:EmailStartsPerAddressWindow", "2"));
        var client = limited.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Task<HttpResponseMessage> StartAsync(string forwardedFor)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/identity/email/start")
            {
                Content = JsonContent.Create(new { email = NewEmail(), callbackUrl = EmailCallbackUrl, language = "en", timeZone = "UTC" }),
            };
            request.Headers.Add("X-Forwarded-For", forwardedFor);
            return client.SendAsync(request);
        }

        // The left entries are client-supplied; the ingress appends the real address on the right.
        (await StartAsync("198.51.100.1, 203.0.113.7")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await StartAsync("198.51.100.2, 203.0.113.7")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await (await StartAsync("198.51.100.3, 203.0.113.7")).ShouldBeProblemAsync(HttpStatusCode.TooManyRequests, "rate_limited");
        (await StartAsync("203.0.113.8")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Forwarded_https_scheme_reaches_the_oauth_redirect_uri_when_the_host_enables_forwarded_headers()
    {
        await using var forwarded = factory.WithWebHostBuilder(builder => builder.UseSetting("ForwardedHeaders_Enabled", "true"));
        var client = forwarded.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/api/identity/external/Google/start?returnUrl={Uri.EscapeDataString(ApiFactory.ClientAppUrl + "/")}&mode=signin&language=en&timeZone=UTC");
        request.Headers.Add("X-Forwarded-Proto", "https");

        var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.Query.ShouldContain("redirect_uri=https%3A%2F%2Flocalhost%2Fapi%2Fidentity%2Fsignin-google");
    }
}
