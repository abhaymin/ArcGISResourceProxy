using System.Text.Json;

namespace ArcGISResourceProxy.Tests.Unit;

[Trait("Category", "Unit")]
public class ProxyConfigTests
{
	internal const string Xml = """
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

	[Fact]
	public void Load_XmlAndJson_ProduceTheSameSettings()
	{
		var xml = ProxyConfig.FromXml(Xml);
		var json = ProxyConfig.FromJson(Json);

		Assert.Equal(JsonSerializer.Serialize(xml), JsonSerializer.Serialize(json));
	}

	[Fact]
	public void Load_FromFile_PicksParserByExtension()
	{
		var dir = Directory.CreateTempSubdirectory().FullName;
		File.WriteAllText(Path.Combine(dir, "proxy.config.json"), Json);

		var config = ProxyConfig.Load(Path.Combine(dir, "proxy.config.json"));

		Assert.Equal(3, config.ServerUrls.Length);
	}

	[Fact]
	public void AllowedReferers_WhitespaceIsRemoved() =>
		Assert.Equal("https://app.example.com/*,*.example.org/*", ProxyConfig.FromXml(Xml).AllowedReferers);

	[Fact]
	public void ServerUrl_Defaults_RateLimitMinusOneAndPeriodSixty() =>
		Assert.True(ProxyConfig.FromXml(Xml).ServerUrls[0] is { RateLimit: -1, RateLimitPeriod: 60 });

	[Fact]
	[Trait("Category", "Regression")]
	public void MustMatch_DefaultsToFalse_AsInProxyAshx() =>
		Assert.False(ProxyConfig.FromXml("<ProxyConfig/>").MustMatch);

	[Fact]
	public void FromXml_WrongRootElement_ThrowsLikeXmlSerializer()
	{
		var ex = Assert.Throws<InvalidOperationException>(() => ProxyConfig.FromXml("<Other/>"));
		Assert.Contains("<Other> was not expected", ex.InnerException!.Message);
	}

	[Fact]
	public void Store_PrefersXmlOverJson_AndReloadsWhenTheFileChanges()
	{
		var dir = Directory.CreateTempSubdirectory().FullName;
		File.WriteAllText(Path.Combine(dir, "proxy.config.json"), """{ "mustMatch": false }""");
		var store = new ProxyConfigStore(dir);
		Assert.False(store.GetCurrentConfig()!.MustMatch);

		var xmlPath = Path.Combine(dir, "proxy.config");
		File.WriteAllText(xmlPath, """<ProxyConfig mustMatch="true"/>""");
		Assert.True(store.GetCurrentConfig()!.MustMatch);

		File.WriteAllText(xmlPath, """<ProxyConfig mustMatch="false"/>""");
		File.SetLastWriteTimeUtc(xmlPath, DateTime.UtcNow.AddMinutes(1));
		Assert.False(store.GetCurrentConfig()!.MustMatch);
	}

	[Fact]
	public void Store_ConfiguredPath_OverridesBothDefaultFiles()
	{
		var dir = Directory.CreateTempSubdirectory().FullName;
		File.WriteAllText(Path.Combine(dir, "proxy.config"), """<ProxyConfig mustMatch="false"/>""");
		File.WriteAllText(Path.Combine(dir, "elsewhere.json"), """{ "mustMatch": true }""");

		Assert.True(new ProxyConfigStore(dir, "elsewhere.json").GetCurrentConfig()!.MustMatch);
	}
}
