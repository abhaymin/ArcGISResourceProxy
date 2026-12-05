namespace ArcGISResourceProxy.Tests.Unit;

[Trait("Category", "Unit")]
public class UrlMatchingTests
{
	static readonly ProxyConfig Config = ProxyConfig.FromXml(ProxyConfigTests.Xml);

	static string? Match(ProxyConfig c, string uri)
	{
		try { return c.GetConfigServerUrl(ResourceProxy.CanonicalForMatch(uri)).Url; }
		catch (ArgumentException) { return null; }
	}

	[Theory]
	[InlineData("https://gis.example.com/arcgis/rest/services/A/MapServer?f=json", "https://gis.example.com/arcgis")]
	[InlineData("https://GIS.example.com/ArcGIS/rest", "https://gis.example.com/arcgis")]
	[InlineData("https://tiles.example.com/arcgis/rest/services/Public/MapServer", "//tiles.example.com/arcgis/rest/services/Public")]
	[InlineData("http://tiles.example.com/arcgis/rest/services/Public/MapServer", "//tiles.example.com/arcgis/rest/services/Public")]
	[InlineData("https://exact.example.com/arcgis/rest/info", "https://exact.example.com/arcgis/rest/info")]
	public void Listed_Url_Matches(string uri, string expected) => Assert.Equal(expected, Match(Config, uri));

	[Theory]
	[InlineData("https://gis.example.com.evil.com/arcgis/rest")] // look-alike host
	[InlineData("http://gis.example.com/arcgis/rest")] // other scheme for an absolute url
	[InlineData("https://gis.example.com@evil.com/arcgis/rest")] // user-info trick
	[InlineData("https://exact.example.com/arcgis/rest/info?f=json")] // matchAll=false: a query string is a part, as in proxy.ashx
	[InlineData("https://exact.example.com/arcgis/rest/info/more")] // matchAll=false: longer url
	[InlineData("https://elsewhere.com/arcgis")] // not listed
	public void Unlisted_Url_IsRefused_WhenMustMatch(string uri) => Assert.Null(Match(Config, uri));

	[Theory]
	[Trait("Category", "Regression")]
	[InlineData("https://tiles.example.com/arcgis/rest/services/Public/../Private/MapServer")]
	[InlineData("https://tiles.example.com/arcgis/rest/services/Public/%2E%2E/Private/MapServer")]
	[InlineData("https://tiles.example.com/arcgis/rest/services/Public/./../Private/MapServer")]
	public void PathTraversal_CannotEscapeTheConfiguredPath(string uri) => Assert.Null(Match(Config, uri));

	[Fact]
	[Trait("Category", "Regression")]
	public void MustMatchFalse_PassesAnyUrlThrough()
	{
		var open = ProxyConfig.FromXml("""<ProxyConfig mustMatch="false"><serverUrls/></ProxyConfig>""");
		Assert.Equal("https://elsewhere.com/x", Match(open, "https://elsewhere.com/x"));
	}
}
