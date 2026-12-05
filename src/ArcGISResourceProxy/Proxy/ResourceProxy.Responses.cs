using System.Net;
using System.Text.Json;

namespace ArcGISResourceProxy;

public sealed partial class ResourceProxy
{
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
}
