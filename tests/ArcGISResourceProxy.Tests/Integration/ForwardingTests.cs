using System.Net;
using System.Text;
using ArcGISResourceProxy.Tests.Support;

namespace ArcGISResourceProxy.Tests.Integration;

/// <summary>How requests reach the upstream server: method, body, headers, and the answer passed back.</summary>
[Trait("Category", "Integration")]
public class ForwardingTests : IAsyncLifetime
{
	FakeArcGisServer _upstream = null!;
	ProxyHost _proxy = null!;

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
	public async Task Ping_ReportsVersionAndConfig()
	{
		var response = await _proxy.CreateClient().GetAsync("/proxy.ashx?ping");

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		Assert.Equal("""{ "Proxy Version": "2.0.0", "Configuration File": "OK", "Log File": "OK"}""", await response.Content.ReadAsStringAsync());
	}

	[Fact]
	public async Task SlashProxy_AlsoAnswers_WithCorsHeader()
	{
		var response = await _proxy.CreateClient().GetAsync("/proxy?ping");

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
	}

	[Fact]
	public async Task EmptyQuery_Returns400()
	{
		var response = await _proxy.CreateClient().GetAsync("/proxy.ashx");

		Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
	}

	[Fact]
	[Trait("Category", "Regression")]
	public async Task FJsonOnly_StaysAGet()
	{
		var response = await _proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Public/MapServer?f=json");

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		var sent = Assert.Single(_upstream.ServiceRequests);
		Assert.Equal(("GET", "?f=json"), (sent.Method, sent.Query));
	}

	[Fact]
	[Trait("Category", "Regression")]
	public async Task GetWithParameters_IsSentAsFormPost()
	{
		var response = await _proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Public/MapServer/0/query?where=1%3D1&outFields=*&f=json");

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		var sent = Assert.Single(_upstream.ServiceRequests);
		Assert.Equal(("POST", ""), (sent.Method, sent.Query));
		Assert.Equal("where=1%3D1&outFields=*&f=json", sent.Body);
		Assert.Equal("application/x-www-form-urlencoded", sent.ContentType);
		Assert.Equal(ProxyHost.AppReferer, sent.Referer);
	}

	[Fact]
	[Trait("Category", "Regression")]
	public async Task WmsRequest_IsAlwaysAGet_AndOgcContentTypeBecomesTextXml()
	{
		var response = await _proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/services/Public/MapServer/WMSServer?request=GetCapabilities&service=WMS");

		var sent = Assert.Single(_upstream.ServiceRequests);
		Assert.Equal(("GET", "?request=GetCapabilities&service=WMS"), (sent.Method, sent.Query));
		Assert.Equal("text/xml", response.Content.Headers.ContentType!.MediaType);
		Assert.Equal("<WMS_Capabilities/>", await response.Content.ReadAsStringAsync());
	}

	[Fact]
	[Trait("Category", "Regression")]
	public async Task ClientPost_IsForwardedWithItsBodyAndContentType()
	{
		var body = new StringContent("where=1%3D1&f=json", Encoding.UTF8, "application/x-www-form-urlencoded");

		var response = await _proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Public/MapServer/0/query", body);

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		var sent = Assert.Single(_upstream.ServiceRequests);
		Assert.Equal(("POST", "where=1%3D1&f=json"), (sent.Method, sent.Body));
		Assert.StartsWith("application/x-www-form-urlencoded", sent.ContentType);
	}

	[Fact]
	[Trait("Category", "Regression")]
	public async Task EncodedTargetUrl_IsDecoded()
	{
		var target = Uri.EscapeDataString($"{_upstream.BaseUrl}/arcgis/rest/services/Public/MapServer?f=json");

		var response = await _proxy.SendAsync(target);

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		Assert.Equal("?f=json", Assert.Single(_upstream.ServiceRequests).Query);
	}

	[Fact]
	[Trait("Category", "Regression")]
	public async Task GzipAnswer_IsDecodedForTheClient()
	{
		var response = await _proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Public/Gzip/MapServer?f=json");

		Assert.Empty(response.Content.Headers.ContentEncoding);
		Assert.Equal("""{"compressed":true}""", await response.Content.ReadAsStringAsync());
	}

	[Fact]
	[Trait("Category", "Regression")]
	public async Task BinaryAnswer_IsPassedThroughUnchanged_AndNotCached()
	{
		var response = await _proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Public/MapServer/tile/0/0/0");

		Assert.Equal(FakeArcGisServer.Png, await response.Content.ReadAsByteArrayAsync());
		Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
		Assert.True(response.Headers.CacheControl!.NoCache);
	}

	[Fact]
	[Trait("Category", "Regression")]
	public async Task UpstreamError_StatusAndBodyArePassedBack()
	{
		var response = await _proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Public/Missing/MapServer?f=json");

		Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
		Assert.Equal("""{"error":"not here"}""", await response.Content.ReadAsStringAsync());
	}

	[Fact]
	public async Task JsonConfigFile_WorksTheSameAsXml()
	{
		var json = $$"""
			// proxy.config.json
			{
			  "allowedReferers": "*",
			  "mustMatch": true,
			  "serverUrls": [ { "url": "{{_upstream.BaseUrl}}/arcgis/rest/services/Public", "matchAll": true }, ],
			}
			""";
		await using var proxy = new ProxyHost(json, "proxy.config.json");

		var allowed = await proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Public/MapServer?f=json", referer: null);
		var refused = await proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Other/MapServer?f=json", referer: null);

		Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
		Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
	}
}
