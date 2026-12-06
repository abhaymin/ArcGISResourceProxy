# 03 · Upstream authentication

Code: `Proxy/ResourceProxy.Tokens.cs`.
Design background: [part 03](https://www.codesspot.com/2026/11/arcgis-proxy-tokens-oauth-generatetoken-iwa.html).

The config file is the credential store. Each `serverUrl` can use one of the following methods. They are checked in this order:

| serverUrl attributes | Method |
| --- | --- |
| `useAppPoolIdentity="true"` | Windows authentication (IWA) as the app pool or service account |
| `domain` + `username` + `password` | Windows authentication as that account |
| the client already sent `token=` | nothing is added; the client's token wins |
| `accessToken` | that fixed token is appended |
| `clientId` + `clientSecret` (+ `oauth2Endpoint`) | **app login**: `POST {oauth2Endpoint}token?grant_type=client_credentials` (default endpoint `https://www.arcgis.com/sharing/oauth2/`) |
| `username` + `password` | **user login**: the proxy finds the token service through `<server>/rest/info` (`tokenServicesUrl`, or `owningSystemUrl` + `/sharing/generateToken`), then posts `getToken` with a 60-minute expiry |

`tokenParamName` changes the name of the appended parameter (default `token`).

## Token store

**Cache.** A token obtained from the credentials is kept in memory per `serverUrl`, so the next request skips the token round trip. The store is cleared on restart.

**Renewal.** If a JSON answer contains `"error"` with `"code": 498` or `499`, the proxy gets a new token, retries the request once and stores the new token. An answer that is still an error after the retry is passed to the client.

**Failure.** If the token service answers with something containing `invalid`, the proxy returns `500` and stores nothing. A wrong `clientSecret` is different, as in proxy.ashx: the OAuth error has no `token` key, so the request is forwarded without a token and the client gets the server's `498`/`499`.

**Not ported.** `exchangePortalTokenForServerToken` was already disabled in the customised build this was ported from.

## Secrets

Tokens, passwords, `client_secret` and `access_token` values never reach the log. They are masked as `***`, both in URLs and in JSON.
