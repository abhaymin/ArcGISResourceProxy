using System.Net;
using System.Text.Json;
using ArcGISResourceProxy.Tests.Support;

namespace ArcGISResourceProxy.Tests.Integration;

/// <summary>The holes fixed for public hosting, and the access rules kept from proxy.ashx.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "Regression")]
public class SecurityTests : IAsyncLifetime
{
	FakeArcGisServer _upstream = null!;
	ProxyHost _proxy = null!;
	string PublicUrl => $"{_upstream.BaseUrl}/arcgis/rest/services/Public/MapServer?f=json";

	public async Task InitializeAsync()
	{
		_upstream = await FakeArcGisServer.StartAsync();
		_proxy = new ProxyHost(ProxyHost.DefaultConfig(_upstream.BaseUrl));
	}

	public async Task DisposeAsync()
	{
		await _proxy.DisposeAsync();
		await _upstream.DisposeAsync();
	}

	[Fact]
	public async Task UnknownReferer_IsRefused_AndNothingIsForwarded()
	{
		// proxy.ashx logged this and then forwarded the request anyway (missing return)
		var response = await _proxy.SendAsync(PublicUrl, referer: "https://evil.example.net/page");

		Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
		Assert.Empty(_upstream.Requests);
	}

	[Fact]
	public async Task MissingReferer_IsRefused_WhenReferersAreListed()
	{
		var response = await _proxy.SendAsync(PublicUrl, referer: null);

		Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
		Assert.Empty(_upstream.Requests);
	}

	[Fact]
	public async Task UnlistedUrl_IsRefused()
	{
		var response = await _proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Private/MapServer?f=json");

		Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
		Assert.Empty(_upstream.Requests);
	}

	[Theory]
	[InlineData("/arcgis/rest/services/Public/../Private/MapServer?f=json")]
	[InlineData("/arcgis/rest/services/Public/%2E%2E/Private/MapServer?f=json")]
	public async Task PathTraversal_CannotReachAnUnlistedService(string path)
	{
		var response = await _proxy.SendAsync(_upstream.BaseUrl + path);

		Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
		Assert.Empty(_upstream.Requests);
	}

	[Fact]
	public async Task ErrorResponse_IsEscapedJson_NotHtml()
	{
		var response = await _proxy.SendAsync("https://unlisted.example.net/x?\"><script>alert(1)</script>");

		Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
		var body = await response.Content.ReadAsStringAsync();
		Assert.DoesNotContain("<script>", body);
		Assert.Equal(403, JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetInt32());
	}

	[Fact]
	public async Task RateLimit_Returns429_OnceExceeded()
	{
		var url = $"{_upstream.BaseUrl}/arcgis/rest/services/Metered/MapServer?f=json";

		var statuses = new List<HttpStatusCode>();
		for (var i = 0; i < 3; i++) statuses.Add((await _proxy.SendAsync(url)).StatusCode);

		// rateLimit="1": like proxy.ashx it lets rateLimit + 1 through
		Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, (HttpStatusCode)429], statuses);
	}

	[Theory]
	[InlineData("/proxy.config")]
	[InlineData("/proxy.config.json")]
	[InlineData("/proxy_log.txt")]
	[InlineData("/appsettings.json")]
	public async Task ConfigAndLogFiles_AreNotServed(string path)
	{
		var response = await _proxy.CreateClient().GetAsync(path);

		Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
	}
}
