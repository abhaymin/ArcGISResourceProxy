using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace ArcGISResourceProxy.Tests.Support;

/// <summary>The real proxy app (Program.cs), in memory, reading a config file written to a temp folder.</summary>
public sealed class ProxyHost : WebApplicationFactory<Program>
{
	public const string AppReferer = "https://app.example.com/viewer/index.html";

	public string ConfigDirectory { get; } = Directory.CreateTempSubdirectory("proxytest").FullName;
	readonly string _configPath;

	public ProxyHost(string config, string fileName = "proxy.config")
	{
		_configPath = Path.Combine(ConfigDirectory, fileName);
		File.WriteAllText(_configPath, config);
	}

	/// <summary>A typical locked-down config pointing at the fake server.</summary>
	public static string DefaultConfig(string baseUrl, string extraAttributes = "") => $"""
		<ProxyConfig allowedReferers="https://app.example.com/*" mustMatch="true" logFile="proxy_log.txt" logLevel="Verbose" {extraAttributes}>
		  <serverUrls>
		    <serverUrl url="{baseUrl}/arcgis/rest/info" matchAll="true" />
		    <serverUrl url="{baseUrl}/arcgis/rest/services/Public" matchAll="true" />
		    <serverUrl url="{baseUrl}/arcgis/services/Public" matchAll="true" />
		    <serverUrl url="{baseUrl}/arcgis/rest/services/Secure" matchAll="true" username="{FakeArcGisServer.Username}" password="{FakeArcGisServer.Password}" />
		    <serverUrl url="{baseUrl}/arcgis/rest/services/Metered" matchAll="true" rateLimit="1" rateLimitPeriod="1" />
		  </serverUrls>
		</ProxyConfig>
		""";

	/// <summary>A locked-down config with only the given serverUrl elements.</summary>
	public static string Config(string serverUrls) => $"""
		<ProxyConfig allowedReferers="https://app.example.com/*" mustMatch="true" logFile="proxy_log.txt" logLevel="Verbose">
		  <serverUrls>
		    {serverUrls}
		  </serverUrls>
		</ProxyConfig>
		""";

	public string LogText
	{
		get
		{
			var path = Path.Combine(ConfigDirectory, "proxy_log.txt");
			return File.Exists(path) ? File.ReadAllText(path) : "";
		}
	}

	protected override void ConfigureWebHost(IWebHostBuilder builder)
	{
		builder.UseSetting("ProxyConfigFile", _configPath);
		builder.ConfigureLogging(l => l.ClearProviders());
	}

	/// <summary>Sends a request through the proxy, with the app's referer unless told otherwise.</summary>
	public Task<HttpResponseMessage> SendAsync(string proxyQuery, HttpContent? body = null, string? referer = AppReferer)
	{
		var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, "/proxy.ashx?" + proxyQuery) { Content = body };
		if (referer != null) request.Headers.Referrer = new Uri(referer);
		return CreateClient().SendAsync(request);
	}
}
