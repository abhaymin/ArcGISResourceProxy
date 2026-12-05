# 05 · Configuration, hosting and testing

Code: `Configuration/` and `Program.cs`.
Design background: [part 05](https://www.codesspot.com/2026/11/arcgis-resource-proxy-configuration-operations.html).

## Configuration file

| Order | File |
| --- | --- |
| 1 | the path in `ProxyConfigFile` (`appsettings.json` or an environment variable), if set |
| 2 | `proxy.config` next to the app: Esri's XML format, loaded unchanged |
| 3 | `proxy.config.json` next to the app: the same names, in camelCase; comments and trailing commas are allowed |

Start from `proxy.default.config` or `proxy.default.config.json`; `proxy.default.config` describes every option.

**Hot reload.** The file is re-read when its last-write time changes, so no restart is needed. Tokens already cached stay in the store.

**Logging.** `logFile` is relative to the config file. `logLevel` is `Off`, `Error` (the default), `Warning`, `Info` or `Verbose`.

## Hosting

| Host | Steps |
| --- | --- |
| IIS | install the .NET 10 Hosting Bundle, `dotnet publish src/ArcGISResourceProxy -c Release -o out`, point an application at `out/` (the included `web.config` runs it in-process), and add `proxy.config` |
| Kestrel / Linux / container | `ASPNETCORE_URLS=http://+:8080 dotnet ArcGISResourceProxy.dll`, behind an HTTPS reverse proxy |

## Testing

| Suite | What it covers | Command |
| --- | --- | --- |
| Unit | config parsing (XML/JSON), URL matching, referers, the rate meter, token parsing, log masking | `scripts/test.sh unit` |
| Integration | the real app (`WebApplicationFactory<Program>`) against `FakeArcGisServer`, a local stand-in for ArcGIS Server with `/rest/info`, a token service and test services; no internet needed | `scripts/test.sh integration` |
| Regression | every kept proxy.ashx behaviour (GET to POST, `f=json`, WMS, gzip, tokens, the 498 retry) and every fixed hole in part 04 | `scripts/test.sh regression` |
| All | everything | `scripts/test.sh` |

`scripts/test.sh` needs only Docker:

1. It builds the proxy with no network, which proves the proxy needs no NuGet packages.
2. It restores the test packages (xUnit, Microsoft.AspNetCore.Mvc.Testing). This is the only step with network access.
3. It builds and runs the tests with no network, and writes `.trx` results to `TestResults/`.

With a local .NET 10 SDK, `dotnet test` from the repository root does the same.

**Test-first workflow (TDD).** Write the failing test first: a unit test for logic, or an integration test against `FakeArcGisServer` for behaviour on the wire.
Run `scripts/test.sh unit` or `integration` and see it fail. Make the smallest change that passes. Then run `scripts/test.sh regression` before committing.
Name tests `Subject_Condition_Result` and lay them out as Arrange / Act / Assert.
Tag any test that pins down a behaviour that must not change with `[Trait("Category", "Regression")]`.
