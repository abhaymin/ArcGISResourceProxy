using ArcGISResourceProxy.Tests.Support;

namespace ArcGISResourceProxy.Tests.Integration;

/// <summary>Each upstream authentication method in part 03, against the fake server.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "Regression")]
public class AuthenticationTests : IAsyncLifetime
{
	FakeArcGisServer _upstream = null!;

	public async Task InitializeAsync() => _upstream = await FakeArcGisServer.StartAsync();
	public async Task DisposeAsync() => await _upstream.DisposeAsync();

	string Base => _upstream.BaseUrl;
	string SecureService => $"{Base}/arcgis/rest/services/Secure";

	string ForwardedToken(string name = "token") =>
		FakeArcGisServer.Parse(Assert.Single(_upstream.ServiceRequests).Body)[name];

	[Fact]
	public async Task AppLogin_GetsATokenWithClientCredentials()
	{
		await using var proxy = new ProxyHost(ProxyHost.Config($"""
			<serverUrl url="{SecureService}" matchAll="true" clientId="{FakeArcGisServer.ClientId}" clientSecret="{FakeArcGisServer.ClientSecret}" oauth2Endpoint="{Base}/sharing/oauth2" />
			"""));

		var response = await proxy.SendAsync($"{SecureService}/MapServer?f=json");

		Assert.Equal("""{"secure":true}""", await response.Content.ReadAsStringAsync());
		Assert.Equal("tok1", ForwardedToken());
		Assert.DoesNotContain(FakeArcGisServer.ClientSecret, proxy.LogText);
	}

	[Fact]
	public async Task AppLogin_WithAWrongSecret_ForwardsWithoutAToken_AndPassesTheServerErrorBack()
	{
		// as in proxy.ashx: an OAuth error has no "token" key, so the request goes on without one
		await using var proxy = new ProxyHost(ProxyHost.Config($"""
			<serverUrl url="{SecureService}" matchAll="true" clientId="{FakeArcGisServer.ClientId}" clientSecret="wrong" oauth2Endpoint="{Base}/sharing/oauth2/" />
			"""));

		var response = await proxy.SendAsync($"{SecureService}/MapServer?f=json");

		Assert.Contains("498", await response.Content.ReadAsStringAsync());
		Assert.Equal(0, _upstream.TokensIssued);
		Assert.Empty(Assert.Single(_upstream.ServiceRequests).Body);
	}

	[Fact]
	public async Task UserLogin_WithAWrongPassword_Returns500_AndStoresNoToken()
	{
		await using var proxy = new ProxyHost(ProxyHost.Config($"""
			<serverUrl url="{Base}/arcgis/rest/info" matchAll="true" />
			<serverUrl url="{SecureService}" matchAll="true" username="{FakeArcGisServer.Username}" password="wrong" />
			"""));

		var first = await proxy.SendAsync($"{SecureService}/MapServer?f=json");
		var second = await proxy.SendAsync($"{SecureService}/MapServer?f=json");

		Assert.Equal(500, (int)first.StatusCode);
		Assert.Equal(500, (int)second.StatusCode);
		Assert.Empty(_upstream.ServiceRequests);
		Assert.Equal(2, _upstream.Requests.Count(r => r.Path == "/arcgis/tokens/")); // asked again: nothing was cached
	}

	[Fact]
	public async Task FederatedServer_GetsItsTokenFromTheOwningPortal()
	{
		var service = $"{Base}/federated/rest/services/Secure";
		await using var proxy = new ProxyHost(ProxyHost.Config($"""
			<serverUrl url="{service}" matchAll="true" username="{FakeArcGisServer.Username}" password="{FakeArcGisServer.Password}" />
			"""));

		var response = await proxy.SendAsync($"{service}/MapServer?f=json");

		Assert.Equal("""{"secure":true}""", await response.Content.ReadAsStringAsync());
		Assert.Contains(_upstream.Requests, r => r.Path == "/portal/sharing/generateToken");
		Assert.Equal("tok1", ForwardedToken());
	}

	[Fact]
	public async Task AccessToken_IsAppended_WithoutCallingATokenService()
	{
		await using var proxy = new ProxyHost(ProxyHost.Config($"""
			<serverUrl url="{Base}/arcgis/rest/services/Public" matchAll="true" accessToken="fixed-token" />
			"""));

		await proxy.SendAsync($"{Base}/arcgis/rest/services/Public/MapServer?f=json");

		Assert.Equal("fixed-token", ForwardedToken());
		Assert.Equal(0, _upstream.TokensIssued);
		Assert.DoesNotContain("fixed-token", proxy.LogText);
	}

	[Fact]
	public async Task TokenParamName_RenamesTheAppendedParameter()
	{
		await using var proxy = new ProxyHost(ProxyHost.Config($"""
			<serverUrl url="{Base}/arcgis/rest/services/Public" matchAll="true" accessToken="fixed-token" tokenParamName="access_token" />
			"""));

		await proxy.SendAsync($"{Base}/arcgis/rest/services/Public/MapServer?f=json");

		Assert.Equal("fixed-token", ForwardedToken("access_token"));
		Assert.DoesNotContain("token=", Assert.Single(_upstream.ServiceRequests).Body.Replace("access_token=", ""));
	}

	[Fact]
	public async Task WindowsCredentials_AreSentToTheServer_AndNoTokenIsFetched()
	{
		var service = $"{Base}/arcgis/rest/services/Windows";
		await using var proxy = new ProxyHost(ProxyHost.Config($"""
			<serverUrl url="{service}" matchAll="true" domain="{FakeArcGisServer.WindowsDomain}" username="{FakeArcGisServer.WindowsUser}" password="{FakeArcGisServer.WindowsPassword}" />
			"""));

		var response = await proxy.SendAsync($"{service}/MapServer?f=json");

		Assert.Equal("""{"windows":true}""", await response.Content.ReadAsStringAsync());
		Assert.Equal(0, _upstream.TokensIssued);
		Assert.DoesNotContain(FakeArcGisServer.WindowsPassword, proxy.LogText);
	}

	[Fact]
	public async Task AppPoolIdentity_WinsOverUsernameAndPassword()
	{
		await using var proxy = new ProxyHost(ProxyHost.Config($"""
			<serverUrl url="{Base}/arcgis/rest/info" matchAll="true" />
			<serverUrl url="{SecureService}" matchAll="true" useAppPoolIdentity="true" username="{FakeArcGisServer.Username}" password="{FakeArcGisServer.Password}" />
			"""));

		await proxy.SendAsync($"{SecureService}/MapServer?f=json");

		Assert.Equal(0, _upstream.TokensIssued);
		Assert.DoesNotContain("token", Assert.Single(_upstream.ServiceRequests).Body);
	}
}
