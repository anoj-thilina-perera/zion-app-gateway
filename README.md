# Zion App Gateway

A small .NET 10 reverse proxy, built on [YARP](https://learn.microsoft.com/aspnet/core/fundamentals/servers/yarp/yarp-overview), that puts several web apps and APIs behind one address. One gateway serves **both dev and QA** with **the same paths as production**, so you can test UI base paths, API addresses and CORS before a release.

The goal is a free alternative to Azure Application Gateway, API Management and Front Door. Today it covers path and host routing. It doesn't check tokens, limit requests, cache responses or include a web application firewall yet, so your backends still have to handle sign-in and access themselves.

## How dev and QA are told apart

| Mode | Example URLs | When to use it |
| --- | --- | --- |
| **Path** (default) | `https://<gateway>/dev/shop/app/`<br>`https://<gateway>/qa/shop/app/` | Works with a single address, such as the default `azurewebsites.net` one |
| **Host** | `https://<dev host>/shop/app/`<br>`https://<qa host>/shop/app/` | Needs one DNS name per environment. Paths are then exactly the same as production |

**Limits of path mode:**

- **Base href:** each UI's base href includes the environment: `/dev/shop/app/` in dev, `/qa/shop/app/` in QA and `/shop/app/` in production. If your pipeline promotes one build to every environment, it has to rewrite `<base href>` in `index.html` at deploy time.
- **Shared origin:** dev and QA are on the same origin, so in the same browser they share **localStorage**, cookies that JavaScript sets on `/`, and cookies whose name starts with `__Host-`. Other cookies set by the backends are kept apart (see [How it behaves](#how-it-behaves)). Use a separate browser profile for each environment.

Host mode removes both limits. To switch, bind the two custom domains to the app, then set the app settings `Gateway__Hosts__dev` and `Gateway__Hosts__qa`, or pass `-DevHost` and `-QaHost` to `deploy.ps1`. The route files don't change.

## Routes

The route files contain two example products, `shop` and `billing`. Replace them with your own. In path mode, the gateway puts `/dev` or `/qa` in front of these paths.

| Path | Dev backend | QA backend |
| --- | --- | --- |
| `/shop/app/` | `shop-app-dev.example.com` | `shop-app-qa.example.com` |
| `/shop/api/` | `shop-api-dev.example.com` | `shop-api-qa.example.com` |
| `/billing/app/` | `billing-app-dev.example.com` | `billing-app-qa.example.com` |
| `/billing/api/` | `billing-api-dev.example.com` | `billing-api-qa.example.com` |

The routes are in `src/Zion.AppGateway/routes.dev.json` and `routes.qa.json`. `/healthz` returns the gateway's own status.

## How it behaves

- **Prefix stripped.** `/dev/shop/api/x` reaches the shop API as `/x`. Matching ignores case.
- **UI paths redirect to a trailing slash.** `/dev/shop/app` gives a 301 to `/dev/shop/app/`, keeping the query string.
- **Host header** is the backend's own host name, as App Service requires.
- **Headers to the backend:** `X-Forwarded-For` (client IP), `X-Forwarded-Proto` (`https`), `X-Forwarded-Host` (gateway host), `X-Forwarded-Prefix` (for example `/dev/shop/api`) and, when token checks are on, `X-User-Id` from the token.
- **The client cannot pick its own user id.** `X-User-Id` is always dropped from the incoming request. With token checks on it is set from the validated token's `sub`; with them off it stays empty, so a backend must not trust a user id it receives.
- **Redirects are rewritten.** `Location: /login` from a backend becomes `/dev/shop/api/login`. A redirect to a backend's own address becomes a relative path, even when the route has several backends. The query string and the part after `#` are kept. Redirects to another app behind the gateway or to another site, and paths that already start with the app's path, are left alone.
- **Cookies get the app's path.** `Path=/` becomes `Path=/dev/shop` (`/shop` in host mode), so the app's UI and API share the cookie, and dev and QA don't overwrite each other's. Any other path gets the full prefix in front, so `Path=/app` from the shop API becomes `/dev/shop/api/app`. Paths that already start with the app's path are left alone, and so are `__Host-` cookies, because browsers accept those only with `Path=/`. One side effect: different apps, such as shop and billing, can't see each other's `Path=/` cookies.
- **Failures are readable.** A failed request gets a short HTML page instead of an empty body, with the right status: 502 if the backend is down, 504 if it timed out, 413 if the upload is too large. The page shows a reference, and the gateway's log line for that request has the same reference with the full error. `/healthz` still answers OK, so App Service keeps the gateway running.
- **`/gateway/status`** lists every backend with its health, and all routes. It needs no login, so it shows backend addresses only in Development. The same goes for the error text on the error page. Health comes from real requests, not probes, so idle dev and QA apps stay asleep. A backend counts as Unhealthy when more than 30% of its requests in the last minute failed. It then gets no requests for a minute, unless the route has no other healthy backend.
- **One log line per request:** method, path, status, duration, and for a failure the reference and the proxy error. The query string is left out of the log and of Application Insights, because it can carry tokens and personal data.
- **Timeout:** 240 s for every backend (`Gateway:BackendTimeout`), which leaves room for slow cold starts. App Service itself stops a request at about 230 s.
- **Uploads** up to 100 MB (`Gateway:MaxRequestBodyMB`).
- **WebSockets** work (turned on by the deploy script).

## What each app needs to change

1. **UI:** set the base href to its gateway path (path mode: `/dev/<product>/app/` or `/qa/<product>/app/`). Call the API on the same host, for example `/dev/<product>/api`.
2. **CORS:** not needed when the UI and the API are both called through the gateway, because they're on the same origin.
3. **.NET APIs** that build links, redirects or Swagger URLs: read the forwarded headers. This code trusts them from any caller, so first make sure the API can only be reached through the gateway.

   ```csharp
   builder.Services.Configure<ForwardedHeadersOptions>(o =>
   {
       o.ForwardedHeaders = ForwardedHeaders.All;
       o.KnownIPNetworks.Clear();
       o.KnownProxies.Clear();
   });
   app.UseForwardedHeaders();
   app.Use((ctx, next) =>
   {
       if (ctx.Request.Headers.TryGetValue("X-Forwarded-Prefix", out var prefix))
           ctx.Request.PathBase = prefix.ToString();
       return next();
   });
   ```

4. **Identity provider:** add the gateway URLs to the allowed redirect URIs.
5. **Cookies:** leave out the `Domain` attribute. The browser is on the gateway's address, so it refuses a cookie that names the backend's host.

## Run it locally

```powershell
dotnet run --project src/Zion.AppGateway
# http://localhost:5080/healthz
# http://localhost:5080/dev/shop/app/  and  http://localhost:5080/qa/shop/app/
```

The example backends don't exist, so the two app URLs return a 502 until you put your own addresses in the route files.

To try host mode locally (Chrome and Edge send `*.localhost` to your own machine):

```powershell
dotnet run --project src/Zion.AppGateway -- --Gateway:Hosts:dev=dev.localhost --Gateway:Hosts:qa=qa.localhost
# http://dev.localhost:5080/shop/app/  and  http://qa.localhost:5080/shop/app/
```

To send one route to an API running on your machine, change that cluster's address to `http://localhost:<port>/` in your copy, and don't commit it.

## Add a route

Add a route and a cluster to **both** `routes.dev.json` and `routes.qa.json`. Use the production path; the gateway adds the environment.

```json
"Routes": {
  "dev-orders-api": {
    "ClusterId": "dev-orders-api",
    "Match": { "Path": "/orders/api/{**catch-all}" },
    "Metadata": { "Environment": "dev" }
  }
},
"Clusters": {
  "dev-orders-api": { "Destinations": { "d1": { "Address": "https://<app host>/" } } }
}
```

- For a UI route, add `"RedirectBarePath": "true"` to `Metadata`.
- To forward the full path without stripping the prefix (for example Keycloak under `/auth`), add `"KeepPrefix": "true"`.
- For one route shared by dev and QA, leave out `"Environment"`. The route then matches its path exactly as written.
- For an App Service backend, use the app's real default host name (`az webapp show --query defaultHostName`). Newer apps have names like `<name>-<hash>.<region>-01.azurewebsites.net`.
- Update `ProductionPrefixes` in the tests, then run `dotnet test`. The tests also expect each address to contain `-dev.` or `-qa.`, so change that check if your host names look different.

## Deploy to Azure App Service

You need an existing Linux App Service plan, Basic or higher, because the script turns on Always On.

```powershell
az login
.\deploy.ps1 -Subscription <subscription> -ResourceGroup <group> -AppName <app> -PlanName <plan>
```

The script runs the tests and publishes a Release build. If they don't exist, it creates the resource group and the web app on your plan. Every `az` call names the subscription, so your CLI's default subscription isn't used. It's safe to run again. It then sets Always On, WebSockets, HTTP/2, HTTPS only, TLS 1.2, FTPS off and `/healthz` as the health check path. Finally it zip-deploys the build and checks `/healthz`.

- If the plan is in another resource group, add `-PlanResourceGroup`.
- The default region is `southeastasia`. Change it with `-Location`.
- To send telemetry to Application Insights, add the app setting `APPLICATIONINSIGHTS_CONNECTION_STRING`.

## Token checks (optional)

Routes with `"RequireToken": "true"` in their metadata get the `gateway-token` authorization policy: the gateway validates the bearer token before the request reaches the backend. Off by default.

```json
"Gateway": {
  "Auth": {
    "Authority": "https://<keycloak host>/realms/<realm>",
    "Audience": "<client id or audience>"
  }
}
```

- Both settings are App Service app settings: `Gateway__Auth__Authority` and `Gateway__Auth__Audience`.
- Tokens are validated against the realm's keys, issuer, audience and expiry. The gateway sets `X-User-Id` from the token's `sub` and always removes any value the client sent.
- With no `Authority` set, any route that still asks for a token answers **401** rather than passing the request through.
- The policy doesn't check roles or scopes. Add that per route if an API needs it.

## Trusted proxies

`X-Forwarded-For` is only believed when it comes from a trusted sender:

```json
"Gateway": { "TrustedProxies": ["10.0.0.0/8", "203.0.113.7"] }
```

- On App Service and in Development/Test the setting can be left out: the front end is trusted.
- **Anywhere else the setting is required.** Without it the forwarded headers are ignored, so a client cannot fake its IP. Use `"*"` to trust every sender.
- Set it (`Gateway__TrustedProxies__0`, `__1`, ...) before adding IP rules, rate limits or Cloudflare in front.

## Before you use it in production

- **Lock down the backends.** Anyone who knows a backend's address can still call it directly. Use VNet integration on the gateway and access restrictions on the backends. Outbound IP rules aren't enough, because every app on the same App Service plan shares the same outbound IPs.
- **Set `Gateway:TrustedProxies`** if the gateway runs somewhere other than App Service (see above).
