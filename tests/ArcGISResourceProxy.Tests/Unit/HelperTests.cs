namespace ArcGISResourceProxy.Tests.Unit;

[Trait("Category", "Unit")]
public class RateMeterTests
{
	[Fact]
	[Trait("Category", "Regression")]
	public void Click_AllowsRateLimitPlusOne_ThenThrottles_AsInProxyAshx()
	{
		var meter = new RateMeter(2, 1);

		Assert.True(meter.Click());
		Assert.True(meter.Click());
		Assert.True(meter.Click());
		Assert.False(meter.Click());
	}

	[Fact]
	public void CanBeCleaned_FreshMeter_IsTrue() => Assert.True(new RateMeter(2, 1).CanBeCleaned());
}

[Trait("Category", "Unit")]
public class TokenParsingTests
{
	[Theory]
	[InlineData("""{"token":"abc","expires":1}""", "token", "abc")] // generateToken answer
	[InlineData("""{"access_token":"xyz","expires_in":7200}""", "token", "xyz")] // OAuth answer, matched by the original string scan
	[InlineData("""{"authInfo":{"tokenServicesUrl":"https://h/arcgis/tokens/"}}""", "tokenServicesUrl", "https://h/arcgis/tokens/")]
	[InlineData("""{"expires":1234}""", "expires", "1234")] // unquoted value
	[InlineData("""{"error":"x"}""", "token", "")] // missing key
	public void GetJsonValue_ReadsLikeTheOriginal(string json, string key, string expected) =>
		Assert.Equal(expected, ResourceProxy.GetJsonValue(json, key));
}

[Trait("Category", "Unit")]
public class RedactionTests
{
	[Theory]
	[Trait("Category", "Regression")]
	[InlineData("Sending GET request: https://h/a?f=json&token=abc", "Sending GET request: https://h/a?f=json&token=***")]
	[InlineData("x?client_id=c&client_secret=s&f=json", "x?client_id=c&client_secret=***&f=json")]
	[InlineData("x?access_token=abc", "x?access_token=***")]
	[InlineData("""result: {"token":"abc","expires":1}""", """result: {"token":"***","expires":1}""")]
	[InlineData("""{"password":"p"}""", """{"password":"***"}""")]
	[InlineData("no secrets here", "no secrets here")]
	public void Redact_MasksSecrets(string input, string expected) => Assert.Equal(expected, ResourceProxy.Redact(input));
}
