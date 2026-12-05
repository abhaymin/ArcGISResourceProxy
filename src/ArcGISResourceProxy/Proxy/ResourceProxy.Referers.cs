using System.Text.RegularExpressions;

namespace ArcGISResourceProxy;

public sealed partial class ResourceProxy
{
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
}
