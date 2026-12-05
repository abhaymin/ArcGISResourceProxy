using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ArcGISResourceProxy;

public sealed partial class ResourceProxy
{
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
