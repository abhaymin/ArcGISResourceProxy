namespace ArcGISResourceProxy;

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
