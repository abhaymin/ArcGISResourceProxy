# 02 · The forwarding pipeline

Code: `Proxy/ResourceProxy.cs` (flow) and `Proxy/ResourceProxy.Forwarding.cs`.
Design background: [part 02](https://www.codesspot.com/2026/11/arcgis-resource-proxy-forwarding-pipeline.html).

## Matching a serverUrl

The target URL is first canonicalised, so `.`, `..`, `%2E%2E` and default ports are resolved the way `HttpClient` will send them.
It is then split on `/` and `?` and compared part by part with each `serverUrl`, ignoring case:

| serverUrl | Matches |
| --- | --- |
| `https://gis.example.com/arcgis` with `matchAll="true"` | anything below it |
| the same with `matchAll="false"` | that exact URL only, with no query string either |
| `//tiles.example.com/arcgis` | http and https |
| no match, `mustMatch="true"` | `403` |
| no match, `mustMatch="false"` | forwarded with no credentials (an open proxy; never on a public site) |

## Choosing the method

| Incoming request | Sent upstream as |
| --- | --- |
| a body (client POST) | POST, with the client's body, `Content-Type` and `Referer` |
| a URL containing `WMSServer` or `WFSServer` | GET (the OGC KVP rule) |
| a query of exactly `f=json` | GET (ArcGIS REST expects `f=json` in the URL) |
| any other GET with a query | POST, with the query as an `application/x-www-form-urlencoded` body, which avoids URL-length limits |
| a GET without a query | GET |

## The answer

| Upstream answer | To the client |
| --- | --- |
| `Content-Encoding: gzip` | decoded; `Content-Encoding` is removed |
| text, JSON or XML | passed through after the token check (part 03) |
| an image or other binary | streamed through unchanged, with `Cache-Control: no-cache` |
| `Content-Type: application/vnd.ogc.wms_xml` | `text/xml` |
| 4xx/5xx | the same status and body |
| hop-by-hop, CORS, `Content-Length`, `Accept-Ranges` headers | dropped |

One pooled `HttpClient` is kept per credential set. It uses the system proxy and follows redirects, as `HttpWebRequest` did.
