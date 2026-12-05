namespace ArcGISResourceProxy.Tests.Unit;

[Trait("Category", "Unit")]
public class RefererTests
{
	static readonly string[] Allowed = ["https://app.example.com/*", "*.example.org/*"];

	[Theory]
	[InlineData("https://app.example.com/viewer/index.html")] // listed host, any path
	[InlineData("https://maps.example.org/a")] // wildcard subdomain, https
	[InlineData("http://maps.example.org/a")] // wildcard entry without protocol takes either
	public void Allowed_Referer_Passes(string referer) => Assert.True(ResourceProxy.CheckReferer(Allowed, referer));

	[Theory]
	[InlineData("https://evil.com/")]
	[InlineData("https://app.example.com.evil.com/")] // look-alike host
	[InlineData("http://app.example.com/x")] // http for an https entry
	[InlineData("https://a.b.example.org/a")] // wildcard is one level only
	[InlineData("https:")] // malformed
	public void Other_Referer_IsRefused(string referer) => Assert.False(ResourceProxy.CheckReferer(Allowed, referer));

	[Fact]
	public void Star_AllowsEverything() => Assert.True(ResourceProxy.CheckReferer(["*"], "https://anything.test/"));

	[Fact]
	public void NoList_AllowsEverything() => Assert.True(ResourceProxy.CheckReferer(null, "https://anything.test/"));
}
