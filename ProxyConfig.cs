using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace ArcGISResourceProxy;

/// <summary>
/// Same model as the ProxyConfig class in Esri resource-proxy's proxy.ashx.
/// Loads from proxy.config (XML, Esri format) or proxy.config.json (same names, camelCase).
/// </summary>
public sealed class ProxyConfig
{
	string? _allowedReferers;

	public ServerUrl[] ServerUrls { get; set; } = [];
	public bool MustMatch { get; set; }
	public string? LogFile { get; set; }
	public string? LogLevel { get; set; }

	public string? AllowedReferers
	{
		get => _allowedReferers;
		set => _allowedReferers = value == null ? null : Regex.Replace(value, @"\s", "");
	}

	public string[]? GetAllowedReferersArray() => AllowedReferers?.Split(',');

	public ServerUrl GetConfigServerUrl(string uri)
	{
		//split both request and proxy.config urls and compare them
		var uriParts = uri.Split(['/', '?'], StringSplitOptions.RemoveEmptyEntries);

		foreach (var su in ServerUrls)
		{
			if (string.IsNullOrEmpty(su.Url) || uriParts.Length == 0) continue;

			//if a relative path is specified in the proxy.config, append what's in the request itself
			var url = su.Url.StartsWith("http") ? su.Url : uriParts[0] + su.Url;
			var configUriParts = url.Split(['/', '?'], StringSplitOptions.RemoveEmptyEntries);

			//if the request has less parts than the config, don't allow
			if (configUriParts.Length > uriParts.Length) continue;

			int i;
			for (i = 0; i < configUriParts.Length; i++)
				if (!configUriParts[i].Equals(uriParts[i], StringComparison.OrdinalIgnoreCase)) break;

			//if the urls don't match exactly, and the individual matchAll tag is 'false', don't allow
			if (i == configUriParts.Length && (configUriParts.Length == uriParts.Length || su.MatchAll))
				return su;
		}

		if (!MustMatch) return new ServerUrl { Url = uri };
		throw new ArgumentException("Proxy has not been set up for this URL. Make sure there is a serverUrl in the configuration file that matches: " + uri);
	}

	public static ProxyConfig Load(string fileName)
	{
		var text = File.ReadAllText(fileName);
		return fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? FromJson(text) : FromXml(text);
	}

	public static ProxyConfig FromXml(string xml)
	{
		try
		{
			var root = XDocument.Parse(xml).Root!;
			if (root.Name.LocalName != "ProxyConfig")
				throw new FormatException($"<{root.Name.LocalName}> was not expected.");

			return new ProxyConfig
			{
				AllowedReferers = (string?)root.Attribute("allowedReferers"),
				MustMatch = XBool(root, "mustMatch"),
				LogFile = (string?)root.Attribute("logFile"),
				LogLevel = (string?)root.Attribute("logLevel"),
				ServerUrls = root.Element("serverUrls")?.Elements("serverUrl").Select(e => new ServerUrl
				{
					Url = (string?)e.Attribute("url"),
					HostRedirect = (string?)e.Attribute("hostRedirect"),
					MatchAll = XBool(e, "matchAll"),
					OAuth2Endpoint = (string?)e.Attribute("oauth2Endpoint"),
					Domain = (string?)e.Attribute("domain"),
					UseAppPoolIdentity = XBool(e, "useAppPoolIdentity"),
					Username = (string?)e.Attribute("username"),
					Password = (string?)e.Attribute("password"),
					ClientId = (string?)e.Attribute("clientId"),
					ClientSecret = (string?)e.Attribute("clientSecret"),
					AccessToken = (string?)e.Attribute("accessToken"),
					TokenParamName = (string?)e.Attribute("tokenParamName"),
					RateLimit = XInt(e, "rateLimit", -1),
					RateLimitPeriod = XInt(e, "rateLimitPeriod", 60)
				}).ToArray() ?? []
			};
		}
		catch (Exception ex) when (ex is XmlException or FormatException or OverflowException)
		{
			// Same shape as XmlSerializer: the caller reports InnerException.Message
			throw new InvalidOperationException("There is an error in XML document.", ex);
		}
	}

	public static ProxyConfig FromJson(string json)
	{
		using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
		{
			CommentHandling = JsonCommentHandling.Skip,
			AllowTrailingCommas = true
		});
		var root = doc.RootElement;

		return new ProxyConfig
		{
			AllowedReferers = JReferers(Prop(root, "allowedReferers") ?? Prop(root, "allowedReferrers")),
			MustMatch = JBool(Prop(root, "mustMatch"), false),
			LogFile = JStr(Prop(root, "logFile")),
			LogLevel = JStr(Prop(root, "logLevel")),
			ServerUrls = Prop(root, "serverUrls") is { ValueKind: JsonValueKind.Array } list
				? list.EnumerateArray().Select(e => new ServerUrl
				{
					Url = JStr(Prop(e, "url")),
					HostRedirect = JStr(Prop(e, "hostRedirect")),
					MatchAll = JBool(Prop(e, "matchAll"), false),
					OAuth2Endpoint = JStr(Prop(e, "oauth2Endpoint")),
					Domain = JStr(Prop(e, "domain")),
					UseAppPoolIdentity = JBool(Prop(e, "useAppPoolIdentity"), false),
					Username = JStr(Prop(e, "username")),
					Password = JStr(Prop(e, "password")),
					ClientId = JStr(Prop(e, "clientId")),
					ClientSecret = JStr(Prop(e, "clientSecret")),
					AccessToken = JStr(Prop(e, "accessToken")),
					TokenParamName = JStr(Prop(e, "tokenParamName")),
					RateLimit = JInt(Prop(e, "rateLimit"), -1),
					RateLimitPeriod = JInt(Prop(e, "rateLimitPeriod"), 60)
				}).ToArray()
				: []
		};
	}

	static bool XBool(XElement e, string name) =>
		e.Attribute(name) is { } a && XmlConvert.ToBoolean(a.Value);

	static int XInt(XElement e, string name, int fallback) =>
		e.Attribute(name) is { Value.Length: > 0 } a ? int.Parse(a.Value) : fallback;

	static JsonElement? Prop(JsonElement e, string name)
	{
		if (e.ValueKind != JsonValueKind.Object) return null;
		foreach (var p in e.EnumerateObject())
			if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
		return null;
	}

	static string? JStr(JsonElement? e) => e switch
	{
		null or { ValueKind: JsonValueKind.Null } => null,
		{ ValueKind: JsonValueKind.String } v => v.GetString(),
		{ } v => v.GetRawText()
	};

	static bool JBool(JsonElement? e, bool fallback) => e switch
	{
		null or { ValueKind: JsonValueKind.Null } => fallback,
		{ ValueKind: JsonValueKind.True } => true,
		{ ValueKind: JsonValueKind.False } => false,
		{ ValueKind: JsonValueKind.String } v => XmlConvert.ToBoolean(v.GetString()!),
		{ } v => throw new FormatException("Expected true/false but found " + v.GetRawText())
	};

	static int JInt(JsonElement? e, int fallback) => e switch
	{
		null or { ValueKind: JsonValueKind.Null } => fallback,
		{ ValueKind: JsonValueKind.Number } v => v.GetInt32(),
		{ ValueKind: JsonValueKind.String } v => string.IsNullOrEmpty(v.GetString()) ? fallback : int.Parse(v.GetString()!),
		{ } v => throw new FormatException("Expected a number but found " + v.GetRawText())
	};

	// "a,b" or ["a","b"] — both end up as the comma-separated string proxy.ashx uses
	static string? JReferers(JsonElement? e) => e is { ValueKind: JsonValueKind.Array } arr
		? string.Join(",", arr.EnumerateArray().Select(x => x.GetString()))
		: JStr(e);
}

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

/// <summary>
/// Replaces HttpRuntime.Cache + CacheDependency: the file is re-read when it changes on disk.
/// proxy.config (XML) is used when present, otherwise proxy.config.json;
/// the "ProxyConfigFile" setting overrides both.
/// </summary>
public sealed class ProxyConfigStore(string contentRoot, string? configuredPath = null)
{
	readonly object _lock = new();
	ProxyConfig? _config;
	string? _loadedPath;
	DateTime _stamp;

	public string ConfigPath
	{
		get
		{
			if (!string.IsNullOrWhiteSpace(configuredPath)) return Path.GetFullPath(configuredPath, contentRoot);
			var xml = Path.Combine(contentRoot, "proxy.config");
			return File.Exists(xml) ? xml : Path.Combine(contentRoot, "proxy.config.json");
		}
	}

	public string ConfigDirectory => Path.GetDirectoryName(ConfigPath)!;

	public ProxyConfig? GetCurrentConfig()
	{
		var path = ConfigPath;
		if (!File.Exists(path)) return null;
		var stamp = File.GetLastWriteTimeUtc(path);
		lock (_lock)
		{
			if (_config == null || path != _loadedPath || stamp != _stamp)
			{
				_config = ProxyConfig.Load(path);
				_loadedPath = path;
				_stamp = stamp;
			}
			return _config;
		}
	}
}
