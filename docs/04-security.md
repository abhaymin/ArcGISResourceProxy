# 04 · Securing the proxy itself

Code: `Proxy/ResourceProxy.cs`, `Proxy/ResourceProxy.Referers.cs`, `Proxy/RateMeter.cs` and `Proxy/ResourceProxy.Logging.cs`.
Design background: [part 04](https://www.codesspot.com/2026/11/arcgis-resource-proxy-security-ssrf-rate-limit.html).

A proxy holding credentials is a server-side request forgery (SSRF) target. These are the controls:

| Control | Behaviour |
| --- | --- |
| `mustMatch="true"` | only listed `serverUrl`s are forwarded; anything else gets `403` |
| Path canonicalisation | `/Public/../Private` is resolved before matching, so it cannot use `/Public`'s credentials |
| `allowedReferers` | the `Referer` must match an entry; a missing `Referer` is refused unless the list is `*` |
| `rateLimit` / `rateLimitPeriod` | requests per client IP per `serverUrl`, in minutes; over the limit gives `429` |
| Error output | escaped JSON (`application/json`), never HTML |
| Log | secrets are masked; the log goes next to the config file, not to a served folder |
| Static files | none are served, so `proxy.config`, the log and `appsettings.json` give `404` |

`allowedReferers` entries:

| Entry | Allows |
| --- | --- |
| `https://app.example.com/*` | that host over https, any path |
| `*.example.com/*` | any one-level subdomain, http or https |
| `https://app.example.com/viewer/index.html` | that page only |
| `*` | everything (development only) |

## Fixed from proxy.ashx

Behaviour is kept, apart from these holes:

| proxy.ashx | Here |
| --- | --- |
| An unknown referer was logged, but the request was still forwarded (a missing `return`) | refused with `403` |
| `/Public/../Private` matched `/Public` and reached `/Private` with its credentials | URLs are matched after `..` is resolved |
| Tokens, passwords and client secrets were written to the log | masked as `***` |
| Error responses echoed the URL as `text/html` without escaping (reflected XSS) | escaped JSON |
| The 4xx/5xx body copy wrote a fixed 32 KB buffer | the real body is copied |
| `PROXY_REFERER` was a static shared by all requests | per request |
| A relative `//host` serverUrl was rewritten to the scheme of the first request | matched per request |

Each row has a regression test (part 05).

## Checklist for a public domain

- [ ] `mustMatch="true"`. It defaults to `false`, as in proxy.ashx.
- [ ] `allowedReferers` lists your app URLs, not `*`.
- [ ] Each secured service is listed by its own URL (`.../rest/services/Folder/Service`), not the whole server.
- [ ] `rateLimit` is set on anything metered, such as ArcGIS Online credits.
- [ ] The config file is readable only by the app's account, or is outside the web root (`ProxyConfigFile`).
- [ ] Behind a load balancer, ASP.NET Core forwarded headers are configured, so `rateLimit` sees the real client IP.
