using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace ArcGISResourceProxy;

/// <summary>
/// ASP.NET Core port of a customised Esri resource-proxy DotNet proxy.ashx (based on Esri v1.1.2).
/// Flow, config, token handling, retries and responses follow the original line for line;
/// the deliberate differences are listed in README.md.
/// </summary>
public sealed class ResourceProxy(ProxyConfigStore configStore)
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

	/// <summary>
	/// Sends the request. A failure or a 4xx/5xx answer is written to the client
	/// (what the WebException catch block in proxy.ashx did) and null is returned.
	/// </summary>
	async Task<HttpResponseMessage?> ForwardOrSendError(HttpContext context, string uri, byte[] postBody, string proxyReferer, NetworkCredential? credentials, string originalUri)
	{
		HttpResponseMessage serverResponse;
		try
		{
			serverResponse = await ForwardToServer(context, uri, postBody, proxyReferer, credentials);
		}
		catch (Exception ex)
		{
			var errorMsg = ex.Message + " " + originalUri;
			Log(TraceLevel.Error, errorMsg);
			await SendErrorResponse(context.Response, null, errorMsg, HttpStatusCode.InternalServerError);
			return null;
		}

		if ((int)serverResponse.StatusCode < 400) return serverResponse;

		using (serverResponse)
		{
			Log(TraceLevel.Error, $"The remote server returned an error: ({(int)serverResponse.StatusCode}) {serverResponse.ReasonPhrase}. {originalUri}");
			CopyHeaders(serverResponse, context.Response);
			context.Response.StatusCode = (int)serverResponse.StatusCode;
			await using var responseStream = await serverResponse.Content.ReadAsStreamAsync(context.RequestAborted);
			await responseStream.CopyToAsync(context.Response.Body, context.RequestAborted);
		}
		return null;
	}

	Task<HttpResponseMessage> ForwardToServer(HttpContext context, string uri, byte[] postBody, string proxyReferer, NetworkCredential? credentials = null)
	{
		if (postBody.Length > 0)
		{
			var clientReferer = context.Request.Headers.Referer.ToString();
			return DoHttpRequest(uri, postBody, "POST", clientReferer.Length > 0 ? clientReferer : null, context.Request.ContentType, credentials);
		}

		// If this is a WMS or WFS request, always use GET (OGC KVP rule)
		if (IsWmsOrWfs(uri))
			return DoHttpRequest(uri, "GET", proxyReferer, credentials);

		return DoHttpRequest(uri, "POST", proxyReferer, credentials); //Switch to POST to avoid errors when request is large for GET.
	}

	/// <summary>Determines whether the specified URL targets an OGC WMS or WFS service.</summary>
	static bool IsWmsOrWfs(string url) =>
		url.Contains("WMSServer", StringComparison.OrdinalIgnoreCase) ||
		url.Contains("WFSServer", StringComparison.OrdinalIgnoreCase);

	static readonly HashSet<string> SkippedHeaders = new(StringComparer.OrdinalIgnoreCase)
	{
		"content-type", "transfer-encoding",
		"accept-ranges", // Prevent requests for partial content
		"access-control-allow-origin", "access-control-allow-credentials",
		"access-control-expose-headers", "access-control-max-age",
		"content-encoding",
		// set by Kestrel/IIS; the body length changes when gzip is decoded
		"content-length", "connection", "keep-alive", "upgrade", "trailer", "te", "proxy-connection"
	};

	/// <summary>Attempts to copy all headers from the server response to the client response.</summary>
	void CopyHeaders(HttpResponseMessage fromResponse, HttpResponse toResponse)
	{
		foreach (var header in fromResponse.Headers.Concat(fromResponse.Content.Headers))
			if (!SkippedHeaders.Contains(header.Key))
				toResponse.Headers.Append(header.Key, header.Value.ToArray());

		// Handle Content-Encoding: gzip specifically
		if (IsGzip(fromResponse))
		{
			toResponse.Headers.ContentEncoding = "gzip";
			Log(TraceLevel.Verbose, "Setting Content-Encoding: gzip from response");
		}

		// Reset the content-type for OGC WMS - issue #367
		var contentType = fromResponse.Content.Headers.ContentType?.ToString() ?? "";
		if (contentType.Contains("application/vnd.ogc.wms_xml"))
		{
			toResponse.ContentType = "text/xml";
			Log(TraceLevel.Verbose, "Adjusting Content-Type for WMS OGC: " + contentType);
		}
		else if (contentType.Length > 0)
		{
			toResponse.ContentType = contentType;
		}
	}

	static bool IsGzip(HttpResponseMessage r) =>
		r.Content.Headers.ContentEncoding.Any(e => e.Contains("gzip", StringComparison.OrdinalIgnoreCase));

	/// <returns>true when the server answered with a 498/499 token error (and nothing was written)</returns>
	async Task<bool> FetchAndPassBackToClient(HttpResponseMessage serverResponse, HttpResponse clientResponse, bool ignoreAuthenticationErrors)
	{
		var isGzip = IsGzip(serverResponse);
		var contentType = serverResponse.Content.Headers.ContentType?.ToString() ?? "";

		await using var byteStream = await serverResponse.Content.ReadAsStreamAsync();
		await using var responseStream = isGzip
			? new GZipStream(byteStream, CompressionMode.Decompress, leaveOpen: true)
			: byteStream;

		if (contentType.Contains("text") || contentType.Contains("json") || contentType.Contains("xml"))
		{
			using var sr = new StreamReader(responseStream);
			var strResponse = await sr.ReadToEndAsync();
			if (!ignoreAuthenticationErrors
			    && strResponse.Contains("error")
			    && Regex.IsMatch(strResponse, "\"code\"\\s*:\\s*49[89]"))
				return true;

			//Copy the header info and the content to the response to client
			CopyHeaders(serverResponse, clientResponse);
			// Remove Content-Encoding header since we decompressed the response
			clientResponse.Headers.Remove("Content-Encoding");
			await clientResponse.WriteAsync(strResponse);
		}
		else
		{
			// Binary response (image, lyr file, other binary file)
			CopyHeaders(serverResponse, clientResponse);
			clientResponse.Headers.Remove("Content-Encoding");
			// Tell client not to cache the image since it's dynamic
			clientResponse.Headers.CacheControl = "no-cache";
			await responseStream.CopyToAsync(clientResponse.Body);
		}
		return false;
	}

	async Task<string> DoHttpPostRequest(string uri, string? userName, string? password, string proxyReferer)
	{
		Log(TraceLevel.Info, "doHttpPOSTRequest - Sending request: " + uri);
		Log(TraceLevel.Info, "doHttpPOSTRequest - userName: " + userName);
		var postData = new List<KeyValuePair<string, string>>
		{
			new("f", "json"),
			new("request", "getToken"),
			new("referer", proxyReferer),
			new("expiration", "60"),
			new("username", userName ?? ""),
			new("password", password ?? "")
		};
		using var tokenResponse = await GetClient(null).PostAsync(uri, new FormUrlEncodedContent(postData));
		var result = await tokenResponse.Content.ReadAsStringAsync();
		Log(TraceLevel.Info, "doHttpPOSTRequest - result: " + result);
		return result;
	}

	Task<HttpResponseMessage> DoHttpRequest(string uri, string method, string proxyReferer, NetworkCredential? credentials = null)
	{
		byte[]? bytes = null;
		string? contentType = null;
		Log(TraceLevel.Info, "Sending " + method + " request: " + uri);

		if (method.Equals("POST"))
		{
			var actualUri = uri;
			var uriArray = uri.Split('?', 2);
			uri = uriArray[0];
			if (uriArray.Length > 1)
			{
				if (!IsWmsOrWfs(uri))
					contentType = "application/x-www-form-urlencoded";
				bytes = Encoding.UTF8.GetBytes(uriArray[1]);

				// When the uri is only query parameter is `f=json` then we switch to GET method instead of POST,
				// otherwise it will cause error for ArcGIS REST API that requires `f=json` to be a query parameter in GET request.
				if (uriArray[1].Equals("f=json", StringComparison.InvariantCultureIgnoreCase))
				{
					method = "GET";
					bytes = null;
					uri = actualUri;
				}
			}
		}

		if (bytes == null) method = "GET";

		return DoHttpRequest(uri, bytes, method, proxyReferer, contentType, credentials);
	}

	Task<HttpResponseMessage> DoHttpRequest(string uri, byte[]? bytes, string method, string? referer, string? contentType, NetworkCredential? credentials = null)
	{
		var req = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), uri);
		if (referer != null) req.Headers.TryAddWithoutValidation("Referer", referer);

		if (bytes is { Length: > 0 } || method == "POST")
		{
			req.Method = HttpMethod.Post;
			req.Content = new ByteArrayContent(bytes ?? []);
			if (!IsWmsOrWfs(uri))
				req.Content.Headers.TryAddWithoutValidation("Content-Type",
					string.IsNullOrEmpty(contentType) ? "application/x-www-form-urlencoded" : contentType);
		}
		return GetClient(credentials).SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
	}

	/// <summary>
	/// One pooled client per credential set (HttpWebRequest made a connection per call).
	/// Uses the system proxy and follows redirects, as HttpWebRequest did.
	/// </summary>
	HttpClient GetClient(NetworkCredential? credentials)
	{
		var key = credentials == null ? ""
			: ReferenceEquals(credentials, CredentialCache.DefaultNetworkCredentials) ? "\0apppool"
			: $"{credentials.Domain}\\{credentials.UserName}\\{credentials.Password}";

		return _clients.GetOrAdd(key, _ => new HttpClient(new SocketsHttpHandler
		{
			Credentials = credentials,
			UseProxy = true,
			AllowAutoRedirect = true,
			AutomaticDecompression = DecompressionMethods.None, // gzip is handled like proxy.ashx did
			PooledConnectionLifetime = TimeSpan.FromMinutes(5)
		}));
	}

	static async Task<string> ResponseToString(Task<HttpResponseMessage> pending)
	{
		using var serverResponse = await pending;
		return await serverResponse.Content.ReadAsStringAsync();
	}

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

	// --- referer checks (unchanged logic) ---

	static bool CheckWildcardSubdomain(string allowedReferer, string requestedReferer)
	{
		var allowedRefererParts = Regex.Split(allowedReferer, "(\\.)");
		var refererParts = Regex.Split(requestedReferer, "(\\.)");

		if (allowedRefererParts.Length != refererParts.Length) return false;

		for (var index = allowedRefererParts.Length - 1; index >= 0; index--)
		{
			if (allowedRefererParts[index].Equals(refererParts[index], StringComparison.OrdinalIgnoreCase)) continue;
			if (allowedRefererParts[index].Equals("*")) continue;
			return false;
		}
		return true;
	}

	static bool PathMatched(string allowedRefererPath, string refererPath)
	{
		if (refererPath.Equals(allowedRefererPath)) return true;

		//If the allowedRefererPath contain a ending star and match the begining part of referer, it is proper start with.
		return allowedRefererPath.EndsWith('*') &&
		       refererPath.StartsWith(allowedRefererPath[..^1], StringComparison.OrdinalIgnoreCase);
	}

	static bool DomainMatched(string allowedRefererDomain, string refererDomain) =>
		allowedRefererDomain.Equals(refererDomain) ||
		(allowedRefererDomain.Contains('*') && CheckWildcardSubdomain(allowedRefererDomain, refererDomain));

	static string GetDomainFromUrl(string url, string protocol)
	{
		var domain = url[(protocol.Length + 3)..];
		return domain.Contains('/') ? domain[..domain.IndexOf('/')] : domain;
	}

	internal static bool CheckReferer(string[]? allowedReferers, string referer)
	{
		if (allowedReferers is not { Length: > 0 }) return true; //when allowedReferer is null, then allow everything
		if (allowedReferers.Length == 1 && allowedReferers[0].Equals("*")) return true; //speed-up

		try
		{
			foreach (var allowedReferer in allowedReferers)
			{
				//Parse the protocol, domain and path of the referer
				var refererProtocol = referer.StartsWith("https://") ? "https" : "http";
				var refererDomain = GetDomainFromUrl(referer, refererProtocol);
				var refererPath = referer[(refererProtocol.Length + 3 + refererDomain.Length)..];

				//if allowedReferer starts with https:// or http://, then exact match is required
				//if allowedReferer starts with "//" or no protocol, we use the one from refererURL
				var allowedRefererCanonical =
					allowedReferer.StartsWith("https://") || allowedReferer.StartsWith("http://") ? allowedReferer
					: allowedReferer.StartsWith("//") ? refererProtocol + ":" + allowedReferer
					: refererProtocol + "://" + allowedReferer;

				var allowedRefererProtocol = allowedRefererCanonical.StartsWith("https://") ? "https" : "http";
				var allowedRefererDomain = GetDomainFromUrl(allowedRefererCanonical, allowedRefererProtocol);
				var allowedRefererPath = allowedRefererCanonical[(allowedRefererProtocol.Length + 3 + allowedRefererDomain.Length)..];

				//Check if both domain and path match
				if (allowedRefererProtocol.Equals(refererProtocol) &&
				    DomainMatched(allowedRefererDomain, refererDomain) &&
				    PathMatched(allowedRefererPath, refererPath))
					return true;
			}
		}
		catch (ArgumentOutOfRangeException)
		{
			// a malformed referer is not an allowed one
		}
		return false; //no-match
	}

	// --- responses ---

	static Task SendPingResponse(HttpResponse response, string version, string config, string log)
	{
		response.ContentType = "application/json";
		response.Headers.AcceptEncoding = "gzip";
		var message = "{ " +
		              "\"Proxy Version\": \"" + version + "\"" +
		              ", \"Configuration File\": \"" + config + "\"" +
		              ", \"Log File\": \"" + log + "\"" +
		              "}";
		response.StatusCode = 200;
		return response.WriteAsync(message);
	}

	static Task SendErrorResponse(HttpResponse response, string? errorDetails, string errorMessage, HttpStatusCode errorCode)
	{
		// Same shape as proxy.ashx, but escaped and served as JSON: the message echoes the
		// requested URL, and the original text/html output allowed reflected script on the proxy's origin.
		var message = "{\"error\": {\"code\": " + (int)errorCode + ",\"message\":" + JsonSerializer.Serialize(errorMessage);
		if (!string.IsNullOrEmpty(errorDetails))
			message += ",\"details\":[" + JsonSerializer.Serialize(errorDetails) + "]";
		message += "}}";

		response.StatusCode = (int)errorCode;
		response.ContentType = "application/json";
		return response.WriteAsync(message);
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

	void CleanUpRateMap()
	{
		foreach (var key in _rateMap.Keys)
			if (_rateMap.TryGetValue(key, out var rate) && rate.CanBeCleaned())
				_rateMap.TryRemove(key, out _);
	}

	// --- log file (replaces Trace + LogTraceListener) ---

	static readonly Regex SecretQueryParams = new(@"(?i)((?:^|[?&\s])(?:token|access_token|password|client_secret)=)[^&\s""]*", RegexOptions.Compiled);
	static readonly Regex SecretJsonValues = new(@"(?i)(""(?:token|access_token|password|client_secret)""\s*:\s*"")[^""]*", RegexOptions.Compiled);

	/// <summary>Tokens, passwords and client secrets never reach the log file.</summary>
	internal static string Redact(string message) =>
		SecretJsonValues.Replace(SecretQueryParams.Replace(message, "$1***"), "$1***");

	void Log(TraceLevel logLevel, string msg)
	{
		ProxyConfig? config;
		try { config = configStore.GetCurrentConfig(); }
		catch { return; }

		//Only log messages to disk if logFile has value in configuration, otherwise log nothing.
		if (config == null || string.IsNullOrEmpty(config.LogFile)) return;

		// TraceSwitch values: Off, Error, Warning, Info, Verbose (or 0-4); default Error
		var configured = Enum.TryParse<TraceLevel>(config.LogLevel, true, out var level) && Enum.IsDefined(level)
			? level
			: TraceLevel.Error;
		if (logLevel > configured) return;

		var path = config.LogFile.Replace(".\\", "").Replace("./", "");
		if (!Path.IsPathRooted(path)) path = Path.Combine(configStore.ConfigDirectory, path);

		var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {Redact(msg)}{Environment.NewLine}";
		try
		{
			lock (_logLock) File.AppendAllText(path, line);
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
	}
}

sealed class RateMeter(int rateLimit, int rateLimitPeriod)
{
	readonly double _rate = (double)rateLimit / rateLimitPeriod / 60; //internal rate is stored in requests per second
	double _count;
	DateTime _lastUpdate = DateTime.Now;

	//called when rate-limited endpoint is invoked
	public bool Click()
	{
		var ts = DateTime.Now - _lastUpdate;
		_lastUpdate = DateTime.Now;
		//assuming uniform distribution of requests over time,
		//reducing the counter according to # of seconds passed since last invocation
		_count = Math.Max(0, _count - ts.TotalSeconds * _rate);
		if (_count > rateLimit) return false;
		_count++; //good to proceed
		return true;
	}

	public bool CanBeCleaned() => _count - (DateTime.Now - _lastUpdate).TotalSeconds * _rate <= 0;
}
