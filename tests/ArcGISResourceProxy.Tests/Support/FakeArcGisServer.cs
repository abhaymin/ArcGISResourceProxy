using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ArcGISResourceProxy.Tests.Support;

public sealed record RecordedRequest(string Method, string Path, string Query, string Body, string? Referer, string? ContentType);

/// <summary>
/// A small stand-in for ArcGIS Server on a free loopback port: /rest/info, a token service
/// and a few services, recording every request it receives.
/// </summary>
public sealed class FakeArcGisServer : IAsyncDisposable
{
	public const string Username = "proxyuser";
	public const string Password = "s3cret-pw";
	public const string ClientId = "proxyapp";
	public const string ClientSecret = "app-s3cret";
	public const string WindowsDomain = "CORP";
	public const string WindowsUser = "winuser";
	public const string WindowsPassword = "w1n-pw";
	public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5];

	readonly WebApplication _app;
	int _tokensIssued;
	volatile string? _validToken;

	public string BaseUrl { get; private set; } = "";
	public ConcurrentQueue<RecordedRequest> Requests { get; } = new();
	public int TokensIssued => _tokensIssued;

	/// <summary>Requests (other than /rest/info and the token services) the server has received.</summary>
	public RecordedRequest[] ServiceRequests =>
		Requests.Where(r => !r.Path.EndsWith("/rest/info") && !IsTokenService(r.Path)).ToArray();

	static bool IsTokenService(string path) =>
		path is "/arcgis/tokens/" or "/portal/sharing/generateToken" or "/sharing/oauth2/token";

	/// <summary>Makes the current token invalid, as if it had expired.</summary>
	public void ExpireToken() => _validToken = null;

	FakeArcGisServer()
	{
		var builder = WebApplication.CreateSlimBuilder();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		builder.Logging.ClearProviders();
		_app = builder.Build();
		_app.Run(Handle);
	}

	public static async Task<FakeArcGisServer> StartAsync()
	{
		var server = new FakeArcGisServer();
		await server._app.StartAsync();
		server.BaseUrl = server._app.Urls.First().TrimEnd('/');
		return server;
	}

	async Task Handle(HttpContext context)
	{
		var request = context.Request;
		var body = await new StreamReader(request.Body).ReadToEndAsync();
		var path = request.Path.Value ?? "";
		Requests.Enqueue(new RecordedRequest(request.Method, path, request.QueryString.Value ?? "", body,
			request.Headers.Referer.FirstOrDefault(), request.ContentType));

		var response = context.Response;
		switch (path)
		{
			case "/arcgis/rest/info":
				await Json(response, "{\"currentVersion\":11.3,\"authInfo\":{\"isTokenBasedSecurity\":true,\"tokenServicesUrl\":\"" + BaseUrl + "/arcgis/tokens/\"}}");
				return;

			// a server federated with a portal: no token service of its own
			case "/federated/rest/info":
				await Json(response, "{\"currentVersion\":11.3,\"owningSystemUrl\":\"" + BaseUrl + "/portal\"}");
				return;

			// user login (standalone server or portal)
			case "/arcgis/tokens/" or "/portal/sharing/generateToken":
				var form = Parse(body);
				if (form.GetValueOrDefault("username") != Username || form.GetValueOrDefault("password") != Password)
				{
					await Json(response, """{"error":{"code":400,"message":"Unable to generate token.","details":["Invalid username or password."]}}""");
					return;
				}
				await IssueToken(response);
				return;

			// app login (OAuth 2.0 client credentials)
			case "/sharing/oauth2/token":
				var query = Parse(body); // the proxy moves the query string into the form body
				if (query.GetValueOrDefault("grant_type") != "client_credentials" ||
				    query.GetValueOrDefault("client_id") != ClientId || query.GetValueOrDefault("client_secret") != ClientSecret)
				{
					await Json(response, """{"error":{"code":400,"error":"invalid_client","message":"Invalid client_id"}}""");
					return;
				}
				await IssueToken(response);
				return;

			// a service behind Windows authentication; Basic stands in for NTLM/Kerberos
			case "/arcgis/rest/services/Windows/MapServer":
				var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{WindowsDomain}\\{WindowsUser}:{WindowsPassword}"));
				if (request.Headers.Authorization.ToString() != expected)
				{
					response.StatusCode = 401;
					response.Headers.WWWAuthenticate = "Basic realm=\"arcgis\"";
					return;
				}
				await Json(response, """{"windows":true}""");
				return;

			case "/arcgis/rest/services/Secure/MapServer" or "/federated/rest/services/Secure/MapServer":
				var sent = Parse(request.QueryString.Value?.TrimStart('?') ?? "").GetValueOrDefault("token")
				           ?? Parse(body).GetValueOrDefault("token");
				await Json(response, sent != null && sent == _validToken
					? """{"secure":true}"""
					: """{"error":{"code":498,"message":"Invalid token.","details":[]}}""");
				return;

			case "/arcgis/rest/services/Public/Gzip/MapServer":
				using (var ms = new MemoryStream())
				{
					await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
						await gz.WriteAsync(Encoding.UTF8.GetBytes("""{"compressed":true}"""));
					response.ContentType = "application/json; charset=utf-8";
					response.Headers.ContentEncoding = "gzip";
					await response.Body.WriteAsync(ms.ToArray());
				}
				return;

			case "/arcgis/rest/services/Public/MapServer/tile/0/0/0":
				response.ContentType = "image/png";
				await response.Body.WriteAsync(Png);
				return;

			case "/arcgis/services/Public/MapServer/WMSServer":
				response.ContentType = "application/vnd.ogc.wms_xml";
				await response.WriteAsync("<WMS_Capabilities/>");
				return;

			case "/arcgis/rest/services/Public/Missing/MapServer":
				response.StatusCode = 404;
				await Json(response, """{"error":"not here"}""");
				return;

			default:
				if (path.StartsWith("/arcgis/rest/services/"))
				{
					await Json(response, $$"""{"ok":true,"path":"{{path}}"}""");
					return;
				}
				response.StatusCode = 404;
				return;
		}
	}

	Task IssueToken(HttpResponse response)
	{
		var token = "tok" + Interlocked.Increment(ref _tokensIssued);
		_validToken = token;
		return Json(response, $$"""{"token":"{{token}}","expires":4102444800000,"ssl":false}""");
	}

	static Task Json(HttpResponse response, string json)
	{
		response.ContentType = "application/json; charset=utf-8";
		return response.WriteAsync(json);
	}

	public static Dictionary<string, string> Parse(string form) =>
		form.Split('&', StringSplitOptions.RemoveEmptyEntries)
			.Select(p => p.Split('=', 2))
			.GroupBy(p => Uri.UnescapeDataString(p[0]))
			.ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First().ElementAtOrDefault(1) ?? "").Replace('+', ' '));

	public async ValueTask DisposeAsync()
	{
		await _app.StopAsync();
		await _app.DisposeAsync();
	}
}
