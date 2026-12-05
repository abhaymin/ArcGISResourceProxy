using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ArcGISResourceProxy;

public sealed partial class ResourceProxy
{
	// --- sending the request upstream and passing the answer back ---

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
}
