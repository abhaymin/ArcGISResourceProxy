# 01 · What the proxy is for, and its request contract

A resource proxy sits between a browser app and ArcGIS Server, ArcGIS Enterprise or ArcGIS Online.
It keeps service credentials on the server and attaches tokens to requests. It also works around CORS,
and it keeps clients that hold no credentials away from secured services.

Esri's original proxy, [Esri/resource-proxy](https://github.com/Esri/resource-proxy) (ASP.NET, Java and PHP; last release 1.1.2), is retired.
This project is a drop-in ASP.NET Core replacement for its DotNet `proxy.ashx`. Existing clients and existing `proxy.config` files keep working.

Design background: [Designing a Secure ArcGIS Resource Proxy on .NET, part 01](https://www.codesspot.com/2026/11/arcgis-resource-proxy-overview-contract.html).

## Request contract

| Request | Result |
| --- | --- |
| `GET or POST /proxy.ashx?<url>` | forwards `<url>`, adding credentials from the config |
| `/proxy?<url>` | same as `/proxy.ashx` |
| `/proxy.ashx?http%3a%2f%2f...` | an encoded `<url>` is decoded first |
| `/proxy.ashx?ping` | `{ "Proxy Version": "2.0.0", "Configuration File": "OK", "Log File": "OK" }` |
| `/proxy.ashx` with no query | `400`, JSON error |

Every response carries `Access-Control-Allow-Origin: *`. Errors raised by the proxy itself use one JSON shape:

```json
{"error": {"code": 403, "message": "...", "details": ["..."]}}
```

## Client setup

ArcGIS Maps SDK for JavaScript:

```js
esriConfig.request.proxyUrl = "https://maps.example.com/proxy/proxy.ashx";
// or only for some servers:
urlUtils.addProxyRule({ urlPrefix: "https://gis.example.com/arcgis", proxyUrl: "https://maps.example.com/proxy/proxy.ashx" });
```

## Request flow

```mermaid
flowchart LR
  A[Browser app] -->|/proxy.ashx?url| B[Contract check<br/>ping, empty, decode]
  B --> C[Match serverUrl<br/>after resolving ..]
  C --> D[Referer check]
  D --> E[Rate limit]
  E --> F[Credentials<br/>token store / IWA]
  F --> G[Forward<br/>GET, POST, WMS rule]
  G --> H[ArcGIS Server / Portal / AGOL]
  H -->|498/499| F
  H --> I[Answer to client<br/>gzip decoded]
```

Each box maps to one part of `Proxy/ResourceProxy.cs`. Parts 02 to 04 describe them.
