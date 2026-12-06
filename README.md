# ArcGIS Resource Proxy (.NET)

Version 2.0.0 · ASP.NET Core · .NET 10 · no NuGet packages

A drop-in replacement for the DotNet `proxy.ashx` from Esri's retired [resource-proxy](https://github.com/Esri/resource-proxy) (based on release 1.1.2).
It keeps the `proxy.ashx?<url>` contract and the `proxy.config` format, so existing ArcGIS Maps SDK apps and config files work unchanged.
It also closes the holes in the original that make it unsafe on a public domain.

**Architecture series.** The design is explained step by step on the blog:
[Designing a Secure ArcGIS Resource Proxy on .NET: Architecture Guide Series](https://www.codesspot.com/2026/11/arcgis-resource-proxy-architecture-series.html).

## Documentation

| Part | Topic | Blog |
| --- | --- | --- |
| [01](docs/01-overview-and-contract.md) | What the proxy is for, and its request contract | [read](https://www.codesspot.com/2026/11/arcgis-resource-proxy-overview-contract.html) |
| [02](docs/02-forwarding-pipeline.md) | The forwarding pipeline: matching, methods, headers, streaming | [read](https://www.codesspot.com/2026/11/arcgis-resource-proxy-forwarding-pipeline.html) |
| [03](docs/03-upstream-authentication.md) | Upstream authentication: app login, user tokens, Windows auth, token cache | [read](https://www.codesspot.com/2026/11/arcgis-proxy-tokens-oauth-generatetoken-iwa.html) |
| [04](docs/04-security.md) | Securing the proxy itself: SSRF, referers, rate limits, logging | [read](https://www.codesspot.com/2026/11/arcgis-resource-proxy-security-ssrf-rate-limit.html) |
| [05](docs/05-configuration-hosting-testing.md) | Configuration, hot reload, hosting and testing | [read](https://www.codesspot.com/2026/11/arcgis-resource-proxy-configuration-operations.html) |

## Quick start

```bash
cp src/ArcGISResourceProxy/proxy.default.config src/ArcGISResourceProxy/proxy.config   # then list your services
dotnet run --project src/ArcGISResourceProxy
curl "http://localhost:5000/proxy.ashx?ping"
```

Before you publish on a public domain, set `mustMatch="true"` and list your app URLs in `allowedReferers`. See the [checklist](docs/04-security.md#checklist-for-a-public-domain).

## Repository layout

```
ArcGISResourceProxy.sln
src/ArcGISResourceProxy/              the proxy (shared framework only)
  Program.cs                          host and endpoints (/proxy.ashx, /proxy)
  Configuration/                      ProxyConfig, ServerUrl, ProxyConfigStore (XML/JSON, hot reload)
  Proxy/ResourceProxy.cs              request flow
  Proxy/ResourceProxy.Forwarding.cs   upstream request and response handling
  Proxy/ResourceProxy.Tokens.cs       tokens from configured credentials
  Proxy/ResourceProxy.Referers.cs     allowedReferers matching
  Proxy/ResourceProxy.Responses.cs    ping and JSON error responses
  Proxy/ResourceProxy.Logging.cs      log file, with secrets masked
  Proxy/RateMeter.cs                  per-client rate limit
tests/ArcGISResourceProxy.Tests/      xUnit
  Unit/                               pure logic
  Integration/                        the real app against a fake ArcGIS server
  Live/                               opt-in end-to-end tests against a real server
  Support/                            FakeArcGisServer, ProxyHost
scripts/test.sh                       runs the build and tests in the .NET SDK container
docs/                                 parts 01 to 05
```

## Tests

```bash
scripts/test.sh                # all (unit + integration)
scripts/test.sh unit
scripts/test.sh integration
scripts/test.sh regression     # behaviours that must not change
scripts/test.sh live           # against a real secured service; needs PROXY_LIVE_* variables
```

Only Docker is needed. The proxy is built with no network, which proves it uses no packages. Only the test-package restore goes online. Details and the test-first workflow are in [part 05](docs/05-configuration-hosting-testing.md#testing).

## License

Apache License 2.0; see `LICENSE` and `NOTICE`. Derived from [Esri/resource-proxy](https://github.com/Esri/resource-proxy).
