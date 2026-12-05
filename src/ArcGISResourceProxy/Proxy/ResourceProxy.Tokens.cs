using System.Diagnostics;

namespace ArcGISResourceProxy;

public sealed partial class ResourceProxy
{
	// --- tokens obtained with the credentials in the config file ---

	async Task<string> GetNewTokenIfCredentialsAreSpecified(ServerUrl su, string reqUrl, string proxyReferer)
	{
		var token = "";
		var infoUrl = "";

		var isUserLogin = !string.IsNullOrEmpty(su.Username) && !string.IsNullOrEmpty(su.Password);
		var isAppLogin = !string.IsNullOrEmpty(su.ClientId) && !string.IsNullOrEmpty(su.ClientSecret);
		if (!isUserLogin && !isAppLogin) return token;

		Log(TraceLevel.Info, "Matching credentials found in configuration file. OAuth 2.0 mode: " + isAppLogin);
		if (isAppLogin)
		{
			//OAuth 2.0 mode authentication
			//"App Login" - authenticating using client_id and client_secret stored in config
			var oauth2Endpoint = string.IsNullOrEmpty(su.OAuth2Endpoint) ? DefaultOAuth : su.OAuth2Endpoint;
			if (!oauth2Endpoint.EndsWith('/')) oauth2Endpoint += "/";
			Log(TraceLevel.Info, "Service is secured by " + oauth2Endpoint + ": getting new token...");
			var uri = oauth2Endpoint + "token?client_id=" + su.ClientId + "&client_secret=" + su.ClientSecret + "&grant_type=client_credentials&f=json";
			var tokenResponse = await ResponseToString(DoHttpRequest(uri, "POST", proxyReferer));
			return ExtractToken(tokenResponse, "token");
		}

		//standalone ArcGIS Server/ArcGIS Online token-based authentication

		//if a request is already being made to generate a token, just let it go
		if (reqUrl.Contains("/generatetoken", StringComparison.OrdinalIgnoreCase))
		{
			var tokenResponse = await ResponseToString(DoHttpRequest(reqUrl, "POST", proxyReferer));
			return ExtractToken(tokenResponse, "token");
		}

		//lets look for '/rest/' in the requested URL (could be 'rest/services', 'rest/community'...)
		if (reqUrl.Contains("/rest/", StringComparison.OrdinalIgnoreCase))
			infoUrl = reqUrl[..reqUrl.IndexOf("/rest/", StringComparison.OrdinalIgnoreCase)];
		//if we don't find 'rest', lets look for the portal specific 'sharing' instead
		else if (reqUrl.Contains("/sharing/", StringComparison.OrdinalIgnoreCase))
			infoUrl = reqUrl[..reqUrl.IndexOf("/sharing/", StringComparison.OrdinalIgnoreCase)] + "/sharing";
		else if (reqUrl.Contains("/services/", StringComparison.OrdinalIgnoreCase))
			infoUrl = reqUrl[..reqUrl.IndexOf("/services/", StringComparison.OrdinalIgnoreCase)];
		else
			throw new ApplicationException("Unable to determine the correct URL to request a token to access private resources.");

		if (infoUrl != "")
		{
			Log(TraceLevel.Info, " Querying security endpoint...");
			infoUrl += "/rest/info?f=json";
			//lets send a request to try and determine the URL of a token generator
			var infoResponse = await ResponseToString(DoHttpRequest(infoUrl, "GET", proxyReferer));
			var tokenServiceUri = GetJsonValue(infoResponse, "tokenServicesUrl");
			if (string.IsNullOrEmpty(tokenServiceUri))
			{
				var owningSystemUrl = GetJsonValue(infoResponse, "owningSystemUrl");
				if (!string.IsNullOrEmpty(owningSystemUrl))
					tokenServiceUri = owningSystemUrl + "/sharing/generateToken";
			}

			if (tokenServiceUri != "")
			{
				Log(TraceLevel.Info, " Service is secured by " + tokenServiceUri + ": getting new token...");
				var tokenResponse = await DoHttpPostRequest(tokenServiceUri, su.Username, su.Password, proxyReferer);
				token = ExtractToken(tokenResponse, "token");
			}
		}
		return token;
	}

	static string AddTokenToUri(string uri, string? token, string? tokenParamName)
	{
		if (!string.IsNullOrEmpty(token))
			uri += (uri.Contains('?') ? "&" : "?") + tokenParamName + "=" + token;
		return uri;
	}

	string ExtractToken(string tokenResponse, string key)
	{
		var token = GetJsonValue(tokenResponse, key);
		if (string.IsNullOrEmpty(token))
			Log(TraceLevel.Error, " Token cannot be obtained: " + tokenResponse);
		else
			Log(TraceLevel.Info, " Token obtained."); // the original wrote the token itself to the log
		return token;
	}

	/// <summary>The original string scan (not a JSON parser), kept so token parsing behaves identically.</summary>
	internal static string GetJsonValue(string text, string key)
	{
		var i = text.IndexOf(key, StringComparison.Ordinal);
		if (i < 0) return "";

		var value = text[(text.IndexOf(':', i) + 1)..].Trim();
		return value.Length > 0 && value[0] == '"'
			// Get the rest of a quoted string
			? value.Substring(1, Math.Max(0, value.IndexOf('"', 1) - 1))
			// Get a string up to the closest comma, bracket, or brace
			: value[..Math.Min(value.Length, Math.Min(IndexOfHighFlag(value, ","), Math.Min(IndexOfHighFlag(value, "]"), IndexOfHighFlag(value, "}"))))];
	}

	static int IndexOfHighFlag(string text, string key)
	{
		var i = text.IndexOf(key, StringComparison.Ordinal);
		return i < 0 ? int.MaxValue : i;
	}
}
