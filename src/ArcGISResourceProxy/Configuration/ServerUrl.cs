namespace ArcGISResourceProxy;

/// <summary>One &lt;serverUrl&gt; entry: a resource the proxy may forward to, and how to authenticate to it.</summary>
public sealed class ServerUrl
{
	public string? Url { get; set; }
	public string? HostRedirect { get; set; }
	public bool MatchAll { get; set; }
	public string? OAuth2Endpoint { get; set; }
	public string? Domain { get; set; }
	public bool UseAppPoolIdentity { get; set; }
	public string? Username { get; set; }
	public string? Password { get; set; }
	public string? ClientId { get; set; }
	public string? ClientSecret { get; set; }
	public string? AccessToken { get; set; }
	public string? TokenParamName { get; set; }
	public int RateLimit { get; set; } = -1;
	public int RateLimitPeriod { get; set; } = 60;
}
