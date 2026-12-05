using System.Text.Json;

namespace ArcGISResourceProxy;

/// <summary>dotnet run -- --selfcheck : config parsing, URL matching, referers, rate limit, token parsing, log redaction.</summary>
static class SelfCheck
{
	const string Xml = """
		<?xml version="1.0" encoding="utf-8" ?>
		<ProxyConfig allowedReferers="https://app.example.com/*, *.example.org/*" mustMatch="true" logFile="proxy_log.txt" logLevel="Info">
		  <serverUrls>
		    <serverUrl url="https://gis.example.com/arcgis" matchAll="true" username="u" password="p" />
		    <serverUrl url="//tiles.example.com/arcgis/rest/services/Public" matchAll="true" rateLimit="2" rateLimitPeriod="1" />
		    <serverUrl url="https://exact.example.com/arcgis/rest/info" matchAll="false" clientId="c" clientSecret="s" tokenParamName="access_token" />
		  </serverUrls>
		</ProxyConfig>
		""";

	const string Json = """
		// comments and trailing commas are allowed
		{
		  "allowedReferers": [ "https://app.example.com/*", "*.example.org/*" ],
		  "mustMatch": true,
		  "logFile": "proxy_log.txt",
		  "logLevel": "Info",
		  "serverUrls": [
		    { "url": "https://gis.example.com/arcgis", "matchAll": true, "username": "u", "password": "p" },
		    { "url": "//tiles.example.com/arcgis/rest/services/Public", "matchAll": "true", "rateLimit": 2, "rateLimitPeriod": "1" },
		    { "url": "https://exact.example.com/arcgis/rest/info", "matchAll": false, "clientId": "c", "clientSecret": "s", "tokenParamName": "access_token" },
		  ],
		}
		""";

	public static int Run()
	{
		var failed = 0;
		void Check(string name, bool ok)
		{
			Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
			if (!ok) failed++;
		}
		string? Match(ProxyConfig c, string uri)
		{
			try { return c.GetConfigServerUrl(ResourceProxy.CanonicalForMatch(uri)).Url; }
			catch (ArgumentException) { return null; }
		}

		var xml = ProxyConfig.FromXml(Xml);
		var json = ProxyConfig.FromJson(Json);
		Check("proxy.config and proxy.config.json load the same settings",
			JsonSerializer.Serialize(xml) == JsonSerializer.Serialize(json));
		Check("allowedReferers whitespace removed", xml.AllowedReferers == "https://app.example.com/*,*.example.org/*");
		Check("rateLimit defaults to -1, rateLimitPeriod to 60", xml.ServerUrls[0] is { RateLimit: -1, RateLimitPeriod: 60 });

		var c = xml;
		Check("stem + matchAll matches", Match(c, "https://gis.example.com/arcgis/rest/services/A/MapServer?f=json") == "https://gis.example.com/arcgis");
		Check("case-insensitive match", Match(c, "https://GIS.example.com/ArcGIS/rest") == "https://gis.example.com/arcgis");
		Check("look-alike host is refused", Match(c, "https://gis.example.com.evil.com/arcgis/rest") == null);
		Check("other scheme is refused for an absolute url", Match(c, "http://gis.example.com/arcgis/rest") == null);
		Check("user-info trick is refused", Match(c, "https://gis.example.com@evil.com/arcgis/rest") == null);
		Check("//relative url matches https", Match(c, "https://tiles.example.com/arcgis/rest/services/Public/MapServer") != null);
		Check("//relative url matches http", Match(c, "http://tiles.example.com/arcgis/rest/services/Public/MapServer") != null);
		Check("../ cannot escape the configured path",
			Match(c, "https://tiles.example.com/arcgis/rest/services/Public/../Private/MapServer") == null);
		Check("%2E%2E cannot escape the configured path",
			Match(c, "https://tiles.example.com/arcgis/rest/services/Public/%2E%2E/Private/MapServer") == null);
		Check("matchAll=false: exact url matches", Match(c, "https://exact.example.com/arcgis/rest/info") != null);
		Check("matchAll=false: a query string counts as a part (as in proxy.ashx)", Match(c, "https://exact.example.com/arcgis/rest/info?f=json") == null);
		Check("matchAll=false: longer url refused", Match(c, "https://exact.example.com/arcgis/rest/info/more") == null);
		Check("unlisted url refused when mustMatch=true", Match(c, "https://elsewhere.com/arcgis") == null);

		var open = ProxyConfig.FromXml("""<ProxyConfig mustMatch="false"><serverUrls/></ProxyConfig>""");
		Check("mustMatch=false passes any url through", Match(open, "https://elsewhere.com/x") == "https://elsewhere.com/x");
		Check("mustMatch defaults to false (as in proxy.ashx)", !ProxyConfig.FromXml("<ProxyConfig/>").MustMatch);

		var refs = c.GetAllowedReferersArray();
		Check("referer: listed host, any path", ResourceProxy.CheckReferer(refs, "https://app.example.com/viewer/index.html"));
		Check("referer: other host refused", !ResourceProxy.CheckReferer(refs, "https://evil.com/"));
		Check("referer: look-alike host refused", !ResourceProxy.CheckReferer(refs, "https://app.example.com.evil.com/"));
		Check("referer: http refused for https entry", !ResourceProxy.CheckReferer(refs, "http://app.example.com/x"));
		Check("referer: wildcard subdomain", ResourceProxy.CheckReferer(refs, "https://maps.example.org/a"));
		Check("referer: wildcard is one level only", !ResourceProxy.CheckReferer(refs, "https://a.b.example.org/a"));
		Check("referer: malformed refused", !ResourceProxy.CheckReferer(refs, "https:"));
		Check("referer: * allows all", ResourceProxy.CheckReferer(["*"], "https://anything.test/"));

		var meter = new RateMeter(2, 1);
		Check("rate meter: allows rateLimit+1 then throttles (as proxy.ashx)",
			meter.Click() && meter.Click() && meter.Click() && !meter.Click());

		Check("token parse: generateToken answer", ResourceProxy.GetJsonValue("""{"token":"abc","expires":1}""", "token") == "abc");
		Check("token parse: OAuth answer", ResourceProxy.GetJsonValue("""{"access_token":"xyz","expires_in":7200}""", "token") == "xyz");
		Check("token parse: info tokenServicesUrl",
			ResourceProxy.GetJsonValue("""{"authInfo":{"tokenServicesUrl":"https://h/arcgis/tokens/"}}""", "tokenServicesUrl") == "https://h/arcgis/tokens/");

		Check("log redacts token in url", ResourceProxy.Redact("Sending GET request: https://h/a?f=json&token=abc") == "Sending GET request: https://h/a?f=json&token=***");
		Check("log redacts client_secret in url", ResourceProxy.Redact("x?client_id=c&client_secret=s&f=json") == "x?client_id=c&client_secret=***&f=json");
		Check("log redacts token in json", ResourceProxy.Redact("""result: {"token":"abc","expires":1}""") == """result: {"token":"***","expires":1}""");

		Console.WriteLine(failed == 0 ? "All checks passed." : $"{failed} check(s) failed.");
		return failed == 0 ? 0 : 1;
	}
}
