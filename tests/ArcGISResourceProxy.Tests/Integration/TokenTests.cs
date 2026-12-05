using ArcGISResourceProxy.Tests.Support;

namespace ArcGISResourceProxy.Tests.Integration;

/// <summary>Credentials from the config file: token fetch, the in-memory token store, and renewal on 498.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "Regression")]
public class TokenTests : IAsyncLifetime
{
	FakeArcGisServer _upstream = null!;
	ProxyHost _proxy = null!;
	string SecureUrl => $"{_upstream.BaseUrl}/arcgis/rest/services/Secure/MapServer?f=json";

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
	public async Task SecuredService_GetsATokenFromTheConfiguredCredentials()
	{
		var response = await _proxy.SendAsync(SecureUrl);

		Assert.Equal("""{"secure":true}""", await response.Content.ReadAsStringAsync());
		Assert.Equal(1, _upstream.TokensIssued);
		Assert.Equal("tok1", FakeArcGisServer.Parse(Assert.Single(_upstream.ServiceRequests).Body)["token"]);
	}

	[Fact]
	public async Task Token_IsCachedPerServerUrl()
	{
		await _proxy.SendAsync(SecureUrl);
		var second = await _proxy.SendAsync(SecureUrl);

		Assert.Equal("""{"secure":true}""", await second.Content.ReadAsStringAsync());
		Assert.Equal(1, _upstream.TokensIssued);
	}

	[Fact]
	public async Task ExpiredToken_IsRenewed_AndTheRequestRetriedOnce()
	{
		await _proxy.SendAsync(SecureUrl);
		_upstream.ExpireToken();

		var response = await _proxy.SendAsync(SecureUrl);

		Assert.Equal("""{"secure":true}""", await response.Content.ReadAsStringAsync());
		Assert.Equal(2, _upstream.TokensIssued);
		Assert.Equal(3, _upstream.ServiceRequests.Length); // first call, rejected call, retry
	}

	[Fact]
	public async Task ClientToken_TakesPrecedence_AndNoTokenIsFetched()
	{
		var response = await _proxy.SendAsync(SecureUrl + "&token=clientToken");

		// passed back as the server answered, with no renewal attempt
		Assert.Contains("498", await response.Content.ReadAsStringAsync());
		Assert.Equal(0, _upstream.TokensIssued);
		Assert.Equal("clientToken", FakeArcGisServer.Parse(Assert.Single(_upstream.ServiceRequests).Body)["token"]);
	}

	[Fact]
	public async Task Log_NeverContainsTokensOrPasswords()
	{
		await _proxy.SendAsync(SecureUrl);

		var log = _proxy.LogText;
		Assert.Contains("token=***", log);
		Assert.DoesNotContain("tok1", log);
		Assert.DoesNotContain(FakeArcGisServer.Password, log);
	}

	[Fact]
	public async Task PublicService_GetsNoToken()
	{
		await _proxy.SendAsync($"{_upstream.BaseUrl}/arcgis/rest/services/Public/MapServer/0/query?where=1%3D1&f=json");

		Assert.Equal(0, _upstream.TokensIssued);
		Assert.DoesNotContain("token", Assert.Single(_upstream.ServiceRequests).Body);
	}
}
