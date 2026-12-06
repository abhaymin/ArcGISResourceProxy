using System.Security;
using ArcGISResourceProxy.Tests.Support;

namespace ArcGISResourceProxy.Tests.Live;

/// <summary>
/// End-to-end against a real secured ArcGIS Server, Portal or ArcGIS Online service.
/// Skipped unless these environment variables are set (see part 05):
///   PROXY_LIVE_SERVICE_URL   a secured service, e.g. https://host/arcgis/rest/services/Folder/Name/MapServer
///   PROXY_LIVE_USERNAME + PROXY_LIVE_PASSWORD             user login, or
///   PROXY_LIVE_CLIENT_ID + PROXY_LIVE_CLIENT_SECRET       app login
///   PROXY_LIVE_OAUTH2_ENDPOINT (optional)                 for a Portal's /sharing/oauth2/
/// </summary>
[Trait("Category", "Live")]
public class LiveServerTests
{
	static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
	static string ServiceUrl => Env("PROXY_LIVE_SERVICE_URL")!.TrimEnd('/');
	static string Attr(string name, string? value) => value == null ? "" : $" {name}=\"{SecurityElement.Escape(value)}\"";

	static ProxyHost CreateProxy() => new(ProxyHost.Config(
		$"""<serverUrl url="{SecurityElement.Escape(ServiceUrl)}" matchAll="true" """ +
		Attr("username", Env("PROXY_LIVE_USERNAME")) + Attr("password", Env("PROXY_LIVE_PASSWORD")) +
		Attr("clientId", Env("PROXY_LIVE_CLIENT_ID")) + Attr("clientSecret", Env("PROXY_LIVE_CLIENT_SECRET")) +
		Attr("oauth2Endpoint", Env("PROXY_LIVE_OAUTH2_ENDPOINT")) + " />"));

	[LiveFact]
	public async Task Service_IsReallySecured_WithoutTheProxy()
	{
		using var client = new HttpClient();
		var body = await client.GetStringAsync(ServiceUrl + "?f=json");

		Assert.Contains("\"error\"", body); // otherwise the other live tests prove nothing
	}

	[LiveFact]
	public async Task Service_AnswersThroughTheProxy_WithATokenFromTheConfig()
	{
		await using var proxy = CreateProxy();

		var response = await proxy.SendAsync(ServiceUrl + "?f=json");
		var body = await response.Content.ReadAsStringAsync();

		Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}");
		Assert.DoesNotContain("\"error\"", body);
	}

	[LiveFact]
	public async Task SecondRequest_UsesTheCachedToken_AndSecretsStayOutOfTheLog()
	{
		await using var proxy = CreateProxy();

		await proxy.SendAsync(ServiceUrl + "?f=json");
		var second = await proxy.SendAsync(ServiceUrl + "?f=json");

		Assert.DoesNotContain("\"error\"", await second.Content.ReadAsStringAsync());
		Assert.Equal(1, CountOccurrences(proxy.LogText, "Token obtained."));
		foreach (var secret in new[] { Env("PROXY_LIVE_PASSWORD"), Env("PROXY_LIVE_CLIENT_SECRET") })
			if (secret != null && secret != Env("PROXY_LIVE_USERNAME")) // the username may be logged
				Assert.DoesNotContain(secret, proxy.LogText);
	}

	static int CountOccurrences(string text, string value) => text.Split(value).Length - 1;
}

/// <summary>A fact that is skipped unless the live-server environment variables are set.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
	public LiveFactAttribute()
	{
		static bool Set(string name) => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name));
		if (!Set("PROXY_LIVE_SERVICE_URL") ||
		    !(Set("PROXY_LIVE_USERNAME") && Set("PROXY_LIVE_PASSWORD") || Set("PROXY_LIVE_CLIENT_ID") && Set("PROXY_LIVE_CLIENT_SECRET")))
			Skip = "Set PROXY_LIVE_SERVICE_URL and a username/password or clientId/clientSecret to run.";
	}
}
