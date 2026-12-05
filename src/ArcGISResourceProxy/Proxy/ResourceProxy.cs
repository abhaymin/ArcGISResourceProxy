using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Web;

namespace ArcGISResourceProxy;

/// <summary>
/// ASP.NET Core port of a customised Esri resource-proxy DotNet proxy.ashx (based on Esri v1.1.2).
/// Flow, config, token handling, retries and responses follow the original line for line;
/// the deliberate differences are listed in README.md.
/// </summary>
public sealed partial class ResourceProxy(ProxyConfigStore configStore)
{
	public const string Version = "2.0.0";
	const string DefaultProxyReferer = "http://localhost/proxy/proxy.ashx";
	const string DefaultOAuth = "https://www.arcgis.com/sharing/oauth2/";
	const int CleanRateMapAfter = 10000; //clean the rateMap every xxxx requests

	// Replaces context.Application["token_for_" + url]: the token store
	readonly ConcurrentDictionary<string, string?> _tokens = new();
	// Replaces context.Application["rateMap"]
	readonly ConcurrentDictionary<string, RateMeter> _rateMap = new();
	readonly object _rateMapLock = new();
	int _rateMapCleanupCounter;
	readonly ConcurrentDictionary<string, HttpClient> _clients = new();
	readonly object _logLock = new();

	public async Task ProcessRequest(HttpContext context)
	{
		var request = context.Request;
		var response = context.Response;
		// was <customHeaders> in the original web.config
		response.Headers.AccessControlAllowOrigin = "*";

		var query = request.QueryString.Value ?? "";
		if (query.Length <= 1)
		{
			const string errorMsg = "This proxy does not support empty parameters.";
			Log(TraceLevel.Error, errorMsg);
			await SendErrorResponse(response, null, errorMsg, HttpStatusCode.BadRequest);
			return;
		}

		var uri = query[1..];
		Log(TraceLevel.Verbose, "URI requested: " + uri);

		//if uri is ping
		if (uri.Equals("ping", StringComparison.InvariantCultureIgnoreCase))
		{
			ProxyConfig? pingConfig = null;
			try { pingConfig = configStore.GetCurrentConfig(); } catch { /* reported as Not Readable */ }

			var checkConfig = pingConfig == null ? "Not Readable" : "OK";
			string checkLog;
			if (checkConfig != "OK")
				checkLog = "Can not verify";
			else
			{
				checkLog = !string.IsNullOrEmpty(pingConfig!.LogFile) ? "OK" : "Not Exist/Readable";
				if (checkLog == "OK") Log(TraceLevel.Info, "Pinged");
			}

			await SendPingResponse(response, Version, checkConfig, checkLog);
			return;
		}

		//if url is encoded, decode it.
		if (uri.StartsWith("http%3a%2f%2f", StringComparison.InvariantCultureIgnoreCase) ||
		    uri.StartsWith("https%3a%2f%2f", StringComparison.InvariantCultureIgnoreCase))
			uri = HttpUtility.UrlDecode(uri);

		ServerUrl serverUrl;
		ProxyConfig config;
		try
		{
			config = configStore.GetCurrentConfig()
			         ?? throw new ApplicationException("The proxy configuration file cannot be found, or is not readable.");
			serverUrl = config.GetConfigServerUrl(CanonicalForMatch(uri));
		}
		//if mustMatch was set to true and URL wasn't in the list
		catch (ArgumentException ex)
		{
			var errorMsg = ex.Message + " " + uri;
			Log(TraceLevel.Error, errorMsg);
			await SendErrorResponse(response, null, errorMsg, HttpStatusCode.Forbidden);
			return;
		}
		//if the config couldn't be read or parsed
		catch (Exception ex)
		{
			var errorMsg = (ex.InnerException ?? ex).Message + " " + uri;
			Log(TraceLevel.Error, errorMsg);
			await SendErrorResponse(response, null, errorMsg, HttpStatusCode.InternalServerError);
			return;
		}

		//use actual request header instead of a placeholder, if present
		var referer = request.Headers.Referer.ToString();
		if (referer.Length == 0) referer = null;
		var proxyReferer = referer ?? DefaultProxyReferer;

		//check against the list of referers if they have been specified in the proxy.config
		var allowedReferersArray = config.GetAllowedReferersArray();
		if (allowedReferersArray is { Length: > 0 } && referer != null)
		{
			try
			{
				_ = new UriBuilder(referer.StartsWith("//") ? referer[(referer.IndexOf("//") + 2)..] : referer).Host;
			}
			catch (Exception)
			{
				Log(TraceLevel.Warning, "Proxy is being used from an invalid referer: " + referer);
				await SendErrorResponse(response, "Error verifying referer. ", "403 - Forbidden: Access is denied.", HttpStatusCode.Forbidden);
				return;
			}

			if (!CheckReferer(allowedReferersArray, referer))
			{
				Log(TraceLevel.Warning, "Proxy is being used from an unknown referer: " + referer);
				await SendErrorResponse(response, "Unsupported referer. ", "403 - Forbidden: Access is denied.", HttpStatusCode.Forbidden);
				return; // missing in proxy.ashx, which went on to proxy the request anyway
			}
		}

		//Check to see if allowed referer list is specified and reject if referer is null
		if (referer == null && allowedReferersArray != null && !allowedReferersArray[0].Equals("*"))
		{
			Log(TraceLevel.Warning, "Proxy is being called by a null referer.  Access denied.");
			await SendErrorResponse(response, "Current proxy configuration settings do not allow requests which do not include a referer header.", "403 - Forbidden: Access is denied.", HttpStatusCode.Forbidden);
			return;
		}

		//Throttling: checking the rate limit coming from particular client IP
		if (serverUrl.RateLimit > -1)
		{
			string key = "[" + serverUrl.Url + "]x[" + context.Connection.RemoteIpAddress + "]";
			bool throttled;
			lock (_rateMapLock)
			{
				var rate = _rateMap.GetOrAdd(key, _ => new RateMeter(serverUrl.RateLimit, serverUrl.RateLimitPeriod));
				throttled = !rate.Click();
				//making sure the rateMap gets periodically cleaned up so it does not grow uncontrollably
				if (!throttled && ++_rateMapCleanupCounter >= CleanRateMapAfter)
				{
					_rateMapCleanupCounter = 0;
					CleanUpRateMap();
				}
			}

			if (throttled)
			{
				Log(TraceLevel.Warning, " Pair " + key + " is throttled to " + serverUrl.RateLimit + " requests per " + serverUrl.RateLimitPeriod + " minute(s). Come back later.");
				await SendErrorResponse(response, "This is a metered resource, number of requests have exceeded the rate limit interval.", "Unable to proxy request for requested resource", (HttpStatusCode)429);
				return;
			}
		}

		//readying body (if any) of POST request
		var postBody = await ReadRequestPostBody(request);
		var post = Encoding.UTF8.GetString(postBody);

		NetworkCredential? credentials = null;
		var requestUri = uri;
		var hasClientToken = false;
		string? token = string.Empty;
		string? tokenParamName = null;
		var invalidToken = false;

		try
		{
			if (!string.IsNullOrEmpty(serverUrl.HostRedirect))
				requestUri = serverUrl.HostRedirect + new Uri(requestUri).PathAndQuery;

			if (serverUrl.UseAppPoolIdentity)
				credentials = CredentialCache.DefaultNetworkCredentials;
			else if (serverUrl.Domain != null)
				credentials = new NetworkCredential(serverUrl.Username, serverUrl.Password, serverUrl.Domain);
			else
			{
				//if token comes with client request, it takes precedence over token or credentials stored in configuration
				hasClientToken = requestUri.Contains("?token=") || requestUri.Contains("&token=") || post.Contains("?token=") || post.Contains("&token=");

				if (!hasClientToken)
				{
					// Get new token and append to the request.
					// But first, look up in the token store, maybe it's already there:
					_tokens.TryGetValue(serverUrl.Url!, out token);
					var tokenIsInStore = !string.IsNullOrEmpty(token);

					//if still no token, let's see if there is an access token or if are credentials stored in configuration which we can use to obtain new token
					if (!tokenIsInStore)
					{
						token = serverUrl.AccessToken;
						if (string.IsNullOrEmpty(token))
							token = await GetNewTokenIfCredentialsAreSpecified(serverUrl, requestUri, proxyReferer);
					}

					if (!string.IsNullOrEmpty(token) && !tokenIsInStore)
					{
						invalidToken = token.Contains("invalid", StringComparison.OrdinalIgnoreCase);
						//storing the token, to do not waste time on requesting new one untill it expires or the app is restarted.
						_tokens[serverUrl.Url!] = invalidToken ? null : token;
					}

					//name by which token parameter is passed (if url actually came from the list)
					tokenParamName = serverUrl.TokenParamName;
					if (string.IsNullOrEmpty(tokenParamName)) tokenParamName = "token";
				}
			}
		}
		catch (Exception ex)
		{
			var errorMsg = ex.Message + " " + uri;
			Log(TraceLevel.Error, errorMsg);
			await SendErrorResponse(response, null, errorMsg, HttpStatusCode.InternalServerError);
			return;
		}

		if (invalidToken)
		{
			var errorMsg = token + " " + uri;
			Log(TraceLevel.Error, errorMsg);
			await SendErrorResponse(response, null, errorMsg, HttpStatusCode.InternalServerError);
			return;
		}

		//forwarding original request
		using var serverResponse = await ForwardOrSendError(context, AddTokenToUri(requestUri, token, tokenParamName), postBody, proxyReferer, credentials, uri);
		if (serverResponse == null) return;

		if (string.IsNullOrEmpty(token) || hasClientToken)
		{
			//if token is not required or provided by the client, just fetch the response as is:
			await FetchAndPassBackToClient(serverResponse, response, true);
			return;
		}

		//credentials for secured service have come from configuration file:
		//it means that the proxy is responsible for making sure they were properly applied:

		//first attempt to send the request:
		var tokenRequired = await FetchAndPassBackToClient(serverResponse, response, false);

		//checking if previously used token has expired and needs to be renewed
		if (tokenRequired)
		{
			Log(TraceLevel.Info, "Renewing token and trying again.");
			//server returned error - potential cause: token has expired.
			//we'll do second attempt to call the server with renewed token:
			try
			{
				token = await GetNewTokenIfCredentialsAreSpecified(serverUrl, requestUri, proxyReferer);
			}
			catch (Exception ex)
			{
				var errorMsg = ex.Message + " " + uri;
				Log(TraceLevel.Error, errorMsg);
				await SendErrorResponse(response, null, errorMsg, HttpStatusCode.InternalServerError);
				return;
			}

			using var retryResponse = await ForwardOrSendError(context, AddTokenToUri(requestUri, token, tokenParamName), postBody, proxyReferer, null, uri);
			invalidToken = !string.IsNullOrEmpty(token) && token.Contains("invalid", StringComparison.OrdinalIgnoreCase);
			_tokens[serverUrl.Url!] = invalidToken ? null : token;

			if (retryResponse != null)
				await FetchAndPassBackToClient(retryResponse, response, true);
		}
	}

	/// <summary>
	/// Resolves "." / ".." segments (and their %2E forms) the same way HttpClient will before the URL
	/// is matched, so "/Public/../Private" cannot ride on the "/Public" serverUrl's credentials.
	/// </summary>
	internal static string CanonicalForMatch(string uri) =>
		Uri.TryCreate(uri, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
			? u.AbsoluteUri
			: uri;

	static async Task<byte[]> ReadRequestPostBody(HttpRequest request)
	{
		using var ms = new MemoryStream();
		await request.Body.CopyToAsync(ms);
		return ms.ToArray();
	}

	void CleanUpRateMap()
	{
		foreach (var key in _rateMap.Keys)
			if (_rateMap.TryGetValue(key, out var rate) && rate.CanBeCleaned())
				_rateMap.TryRemove(key, out _);
	}
}
