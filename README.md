# ArcGIS Resource Proxy (.NET)

Version 2.0.0.

An ASP.NET Core port of a customised `proxy.ashx` from Esri's open-source
[resource-proxy](https://github.com/Esri/resource-proxy) DotNet proxy (Esri release 1.1.2), with these changes
(POST for long GETs, `f=json` stays GET, WMS/WFS always GET, gzip decoding).

It needs no database and uses only the .NET 10 shared framework, with no NuGet packages.

## Endpoints

Same as `proxy.ashx`:

| Request | Result |
| --- | --- |
| `/proxy.ashx?<url>` (also `/proxy?<url>`) | forwards `<url>`, adding credentials from the config |
| `/proxy.ashx?ping` | `{ "Proxy Version": "2.0.0", "Configuration File": "OK", "Log File": "OK" }` |

In the ArcGIS Maps SDK for JavaScript: `esriConfig.request.proxyUrl = "https://<host>/<app>/proxy.ashx"`,
or add `urlUtils.addProxyRule({ urlPrefix, proxyUrl })` for each server.

## Configuration: the credential store

The proxy reads its settings, including the credentials it uses, from one file next to the app:

1. `proxy.config`: Esri's XML format. Existing `proxy.config` files work unchanged.
2. `proxy.config.json`: the same settings and names in JSON; comments and trailing commas are allowed.
   It is used only when there is no `proxy.config`.

`ProxyConfigFile` in `appsettings.json` (or the `ProxyConfigFile` environment variable) can point to a
file somewhere else, for example outside the web root. The file is re-read when it changes; no restart is needed.

Start from `proxy.default.config` or `proxy.default.config.json`. Every option is described in `proxy.default.config`:
`allowedReferers`, `mustMatch`, `logFile`, `logLevel`, and per `serverUrl` `url`, `matchAll`,
`username`/`password`, `clientId`/`clientSecret`/`oauth2Endpoint`, `accessToken`, `domain`,
`useAppPoolIdentity`, `tokenParamName`, `hostRedirect`, `rateLimit`, `rateLimitPeriod`.

Tokens obtained with those credentials are kept in memory per `serverUrl`, as `proxy.ashx` did. Each token is
renewed when the server answers 498/499, and the request is retried once.

### Before you publish on a public domain

- Set `mustMatch="true"`. If it is missing it defaults to `false`, as in `proxy.ashx`, and the proxy then forwards anything (an open proxy).
- Set `allowedReferers` to your application URLs. `*` is for development only.
- List each secured service by its own URL (`.../rest/services/Folder/Service`) rather than the whole server, so the stored credentials only reach what the app needs.
- Use `rateLimit` on anything metered (ArcGIS Online credits).
- Keep the config file readable only by the app pool or service account, or move it out of the web root with `ProxyConfigFile`.
- Behind a load balancer, add ASP.NET Core forwarded headers if `rateLimit` should see the real client IP.

## Differences from proxy.ashx

Behaviour is the same except where the original was unsafe on a public site:

| proxy.ashx | Here |
| --- | --- |
| An unknown referer was logged but **the request was still proxied** (missing `return`) | refused with 403 |
| `/Public/../Private` matched the `/Public` serverUrl, and the request then reached `/Private` with its credentials | URLs are matched after `.`/`..` are resolved |
| Tokens, passwords and client secrets were written to the log | redacted (`token=***`) |
| Error responses echoed the URL as `text/html` without escaping (reflected XSS) | escaped JSON, `application/json` |
| The 4xx/5xx body copy wrote a fixed 32 KB buffer | the real body is copied |
| `PROXY_REFERER` was a static shared by all requests | per request |
| A relative `//host` serverUrl was rewritten to the scheme of the first request | matched per request |
| `Access-Control-Allow-Origin: *` came from web.config | set by the app, so it also applies outside IIS |

Not ported: `exchangePortalTokenForServerToken`, which the customised build this was ported from had already disabled.

## Build, check, run

```bash
dotnet build -c Release
dotnet bin/Release/net10.0/ArcGISResourceProxy.dll --selfcheck   # config, matching, referers, rate limit, redaction
dotnet publish -c Release -o out
```

- **IIS:** install the .NET 10 Hosting Bundle, point an application at `out/` (the included `web.config` runs it in-process), and add `proxy.config`.
  `useAppPoolIdentity` and `domain` work as before (Windows authentication).
- **Kestrel / Linux / container:** `ASPNETCORE_URLS=http://+:8080 dotnet ArcGISResourceProxy.dll`, behind your HTTPS reverse proxy.

## License

Apache License 2.0; see `LICENSE` and `NOTICE`. Derived from [Esri/resource-proxy](https://github.com/Esri/resource-proxy).
