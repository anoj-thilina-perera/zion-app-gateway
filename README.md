# Zion App Gateway

A small .NET 10 reverse proxy, built on [YARP](https://learn.microsoft.com/aspnet/core/fundamentals/servers/yarp/yarp-overview), that puts several web apps and APIs behind one address. One gateway serves **both dev and QA** with **the same paths as production**, so you can test UI base paths, API addresses and CORS before a release.

The goal is a free alternative to Azure Application Gateway, API Management and Front Door. Today it covers path and host routing, redirects, mock responses, response caching and CORS rules, and it can spread requests over several backends and send part of the traffic to a new version. It can also check tokens, and API keys with limits per client. Both are off by default and set per route. In Docker, an optional [web application firewall](#web-application-firewall) blocks common attacks; on App Service there is none. On routes without a token check your backends still have to handle sign-in and access themselves.

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Fanoj-thilina-perera%2Fzion-app-gateway%2Fmain%2Finfra%2Fazuredeploy.json)

The button makes a web app in your own Azure subscription, see [Deploy with the button](#deploy-with-the-button). To look at it on your own computer first, use [the image](#only-the-image).

## How dev and QA are told apart

| Mode | Example URLs | When to use it |
| --- | --- | --- |
| **Path** (default) | `https://<gateway>/dev/shop/app/`<br>`https://<gateway>/qa/shop/app/` | Works with a single address, such as the default `azurewebsites.net` one |
| **Host** | `https://<dev host>/shop/app/`<br>`https://<qa host>/shop/app/` | Needs one DNS name per environment. Paths are then exactly the same as production |

**Limits of path mode:**

- **Base href:** each UI's base href includes the environment: `/dev/shop/app/` in dev, `/qa/shop/app/` in QA and `/shop/app/` in production. If your pipeline promotes one build to every environment, it has to rewrite `<base href>` in `index.html` at deploy time.
- **Shared origin:** dev and QA are on the same origin, so in the same browser they share **localStorage**, cookies that JavaScript sets on `/`, and cookies whose name starts with `__Host-`. Other cookies set by the backends are kept apart (see [How it behaves](#how-it-behaves)). Use a separate browser profile for each environment.

- **The admin page:** an app behind the gateway is on the same address as the [admin page](#admin-page). See [Its own host name](#its-own-host-name).

Host mode removes these limits. To keep the admin page on its own host name, see [Its own host name](#its-own-host-name). To switch, bind the two custom domains to the app, then set the app settings `Gateway__Hosts__dev` and `Gateway__Hosts__qa`, or pass `-DevHost` and `-QaHost` to `deploy.ps1`. The services and routes don't change.

## Routes

`src/Zion.AppGateway/services.json` contains two example products, `shop` and `billing`. Replace them with your own. In path mode, the gateway puts `/dev` or `/qa` in front of these paths.

| Path | Dev backend | QA backend |
| --- | --- | --- |
| `/shop/app/` | `shop-app-dev.example.com` | `shop-app-qa.example.com` |
| `/shop/api/` | `shop-api-dev.example.com` | `shop-api-qa.example.com` |
| `/billing/app/` | `billing-app-dev.example.com` | `billing-app-qa.example.com` |
| `/billing/api/` | `billing-api-dev.example.com` | `billing-api-qa.example.com` |

The services are in `src/Zion.AppGateway/services.json`. Routes that need more are in `routes.dev.json` and `routes.qa.json`. `/healthz` returns the gateway's own status.

## How it behaves

- **Prefix stripped.** `/dev/shop/api/x` reaches the shop API as `/x`. Matching ignores case.
- **UI paths redirect to a trailing slash.** `/dev/shop/app` gives a 301 to `/dev/shop/app/`, keeping the query string.
- **Host header** is the backend's own host name, as App Service requires.
- **Headers to the backend:** `X-Forwarded-For` (client IP), `X-Forwarded-Proto` (`https`), `X-Forwarded-Host` (gateway host), `X-Forwarded-Prefix` (for example `/dev/shop/api`) and, when token checks are on, `X-User-Id` from the token.
- **The client cannot pick its own user id.** `X-User-Id` is always dropped from the incoming request. On routes that require a token it is set from the token's `sub`. On all other routes the backend doesn't get one.
- **Redirects are rewritten.** `Location: /login` from a backend becomes `/dev/shop/api/login`. A redirect to a backend's own address becomes a relative path, even when the route has several backends. The query string and the part after `#` are kept. Redirects to another app behind the gateway or to another site, and paths that already start with the app's path, are left alone.
- **Cookies get the app's path.** `Path=/` becomes `Path=/dev/shop` (`/shop` in host mode), so the app's UI and API share the cookie, and dev and QA don't overwrite each other's. Any other path gets the full prefix in front, so `Path=/app` from the shop API becomes `/dev/shop/api/app`. Paths that already start with the app's path are left alone, and so are `__Host-` cookies, because browsers accept those only with `Path=/`. One side effect: different apps, such as shop and billing, can't see each other's `Path=/` cookies.
- **Failures are readable.** A failed request gets a short HTML page instead of an empty body, with the right status: 502 if the backend is down, 504 if it timed out, 413 if the upload is too large, 500 if the gateway itself fails on the request. The page shows a reference, and the gateway's log line for that request has the same reference with the full error. `/healthz` still answers OK, so App Service keeps the gateway running. If the route has [several backends](#several-backends), one that can't be reached is skipped.
- **`/gateway/status`** lists every backend with its health, all routes and redirect rules, which routes are mocked, which routes cache their answers and for how long, and which routes require a token or an API key. It also shows since when the configuration is in use, and whether the last change was refused. It needs no login, so it shows backend addresses, the [traffic](#monitoring) and [API clients](#api-keys) with their request counts only in Development. The [admin page](#admin-page) shows all of that with a key. The error text on the error page also appears only in Development. Health comes from real requests, and from [health checks](#several-backends) if a cluster has them. A backend counts as Unhealthy when more than 30% of its requests in the last minute failed, or as soon as it can't be reached if the cluster has another one. It then gets no requests for a minute, unless no other backend is healthy.
- **One log line per request:** method, path, status, duration, the client's name if it sent an [API key](#api-keys), `[cache]` for a [cached answer](#response-caching), `[split <cluster>]` for the second cluster of a [split route](#traffic-splitting), and for a failure the reference and the proxy error. The query string is left out of the log and of Application Insights, because it can carry tokens and personal data.
- **Timeout:** 240 s for every backend (`Gateway:BackendTimeout`), which leaves room for slow cold starts. App Service itself stops a request at about 230 s.
- **Uploads** up to 100 MB (`Gateway:MaxRequestBodyMB`).
- **WebSockets** work (turned on by the deploy script).

## What each app needs to change

1. **UI:** set the base href to its gateway path (path mode: `/dev/<product>/app/` or `/qa/<product>/app/`). Call the API on the same host, for example `/dev/<product>/api`.
2. **CORS:** not needed when the UI and the API are both called through the gateway, because they're on the same origin. For a page on another address, see [CORS rules](#cors-rules).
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

The example backends don't exist, so the two app URLs return a 502 until you put your own addresses in `services.json`.

To try host mode locally (Chrome and Edge send `*.localhost` to your own machine):

```powershell
dotnet run --project src/Zion.AppGateway -- --Gateway:Hosts:dev=dev.localhost --Gateway:Hosts:qa=qa.localhost
# http://dev.localhost:5080/shop/app/  and  http://qa.localhost:5080/shop/app/
```

To send one route to an API running on your machine, change that cluster's address to `http://localhost:<port>/` in your copy, and don't commit it. That works because `dotnet run` uses Development, which allows local addresses.

## Add a service

Add it to `src/Zion.AppGateway/services.json`, once for both environments:

```json
{
  "Services": {
    "orders-api": {
      "Path": "/orders/api",
      "Backends": { "dev": "https://orders-api-dev.example.com/", "qa": "https://orders-api-qa.example.com/" }
    }
  }
}
```

The gateway makes two routes from it, `dev-orders-api` and `qa-orders-api`, and two clusters with the same names. You need these names elsewhere, for example in the log or in the `Routes` of an [API client](#api-keys).

- Use the production path, without a wildcard or a last `/`. The gateway adds the environment.
- For a service that exists only in dev, leave out `qa`.
- For several backends, write a list: `"qa": [ "https://<first>/", "https://<second>/" ]`. See [Several backends](#several-backends).
- For a UI, add `"Metadata": { "RedirectBarePath": "true" }`. The next points are for `Metadata` too.
- To forward the full path without stripping the prefix (for example a sign-in server under `/auth`), add `"KeepPrefix": "true"`.
- To require an API key, add `"RequireApiKey": "true"`. See [API keys](#api-keys).
- To require a token, add `"RequireToken": "true"`. See [Token checks (optional)](#token-checks-optional).
- To allow a page on another address to call the service from a browser, add `"Cors": "<rule name>"`. See [CORS rules](#cors-rules).
- To give a fixed answer instead of calling a backend, add `"Mock": "<name>"`. See [Mock responses](#mock-responses).
- To keep a backend's answers in memory for a while, add `"CacheSeconds": "60"`. See [Response caching](#response-caching).
- To turn the service off for a while, add `"Disabled": "true"`, or `"dev"` or `"qa"` for only one of the two. See [Turn a service off](#turn-a-service-off).
- For an App Service backend, use the app's real default host name (`az webapp show --query defaultHostName`). Newer apps have names like `<name>-<hash>.<region>-01.azurewebsites.net`.
- Run `dotnet test` afterwards. It checks the files, and no test needs a change. The gateway refuses mistakes too. See [Configuration checks](#configuration-checks).

### Turn a service off

With `"Disabled"` in its `Metadata`, the gateway answers every request to a service itself with 503 and the text "This service is turned off at the gateway.". The backends get no requests. Don't remove the service instead: its requests would then go to the next route that matches, often the UI, which answers with a web page.

- **Values:** `"true"` turns it off in dev and QA, `"dev"` or `"qa"` only there, and `"false"` leaves it on. In the route files it works for single routes in the same way.
- **On the admin page** it's the field "Turned off" in the form of the service. Publish the change, and to turn the service on again, choose "No" there or go back to the version before.
- **What still works as before:** token checks, API keys, limits and CORS rules, so a request without a token still gets 401. [Health checks](#several-backends) of the backends go on.
- **It comes before** a mock response, the cache and the redirect of the bare path.
- **For another answer,** such as an own text or JSON, use a [mock response](#mock-responses) with status 503.
- **Where you see it:** `/gateway/status` and the admin page say "turned off". Its requests count as failed there, because they get 503.

### Routes that need more

Write the route and its cluster in `routes.dev.json` and `routes.qa.json` instead when you need:

- [traffic splitting](#traffic-splitting)
- [health checks or sticky sessions](#several-backends), or another timeout than `Gateway:BackendTimeout`
- a route for one call only, with an exact path or certain methods
- one route shared by dev and QA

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

- Use a different name in each file, and don't use the names that come from `services.json`.
- For one route shared by dev and QA, leave out `"Environment"`. The route then matches its path exactly as written.
- A new route can use a cluster that comes from `services.json`, for example `dev-orders-api`.
- Redirect rules, API clients, CORS rules and mock responses are in the route files too.

### Secrets in a route

Some backends want a key with every request. Name the key in the route file instead of writing it there:

```json
"Transforms": [ { "RequestHeader": "X-Backend-Key", "Set": "{secret:ShopKey}" } ]
```

Then add the real value as the app setting `Secrets__ShopKey`. On App Service, it can be a [reference to a Key Vault](#with-bicep).

- **Where it works:** in `Set` and `Append` of a transform, also inside a text, such as `Bearer {secret:ShopKey}`. Anywhere else it's refused.
- **Names** have only letters, digits and single `_`. The name of the route doesn't matter, so it may have a dash.
- **When a value is missing,** or App Service can't read it from the Key Vault, the gateway refuses the configuration and says which secret it is. At startup that means it doesn't start.
- **The admin page, versions and backups** show only the name of the secret.
- **Who can use a secret:** anyone who may publish routes can send any of these secrets to any allowed backend. `Gateway:AllowedBackends` limits where they can go.

## Several backends

A service can have several backends, and the gateway spreads the requests over them. A list in `services.json` is enough for that. For health checks and sticky sessions, write its [route and cluster in the route files](#routes-that-need-more) instead. Only `Destinations` is required:

```json
"Clusters": {
  "dev-orders-api": {
    "Destinations": {
      "d1": { "Address": "https://orders-api-1-dev.example.com/" },
      "d2": { "Address": "https://orders-api-2-dev.example.com/" }
    },
    "HealthCheck": { "Active": { "Enabled": true, "Interval": "00:00:15", "Path": "/healthz" } },
    "SessionAffinity": { "Enabled": true }
  }
}
```

- **Which backend gets a request:** of two picked at random, the one with fewer requests in progress. `LoadBalancingPolicy` changes that: `RoundRobin` (in turn), `LeastRequests`, `Random`, or `FirstAlphabetical`, where the first backend gets everything and the others are only a standby.
- **If a backend can't be reached,** the request goes to another one, and the client doesn't notice. The failed backend gets no requests for a minute, and the log has a warning with its name and the reason. When a machine is switched off, it takes about 15 seconds to find out.
- **A POST or PUT never runs twice.** Once a backend has the request, it isn't sent again, so a crash in the middle gives a 502. A GET or DELETE can be repeated when the connection breaks, as HTTP allows. A timeout gives a 504, and a backend's own errors, such as 500 or 503, are passed on.
- **Health checks** (`HealthCheck:Active`) notice a backend that is running but broken. Turn them on when a cluster has several backends. They're off by default, because they keep idle backends awake.
  - The gateway calls `Path` on every backend each `Interval` (15 seconds by default). Only a 2xx status within `Timeout` (10 seconds by default) counts as healthy, so a redirect to a login page doesn't.
  - After two failures in a row, a backend gets no requests. One good answer brings it back. To change the two, set `"Metadata": { "ConsecutiveFailuresHealthPolicy.Threshold": "3" }` on the cluster.
  - If every backend is unhealthy, the gateway uses them all, because that's better than a certain error.
- **Sticky sessions** (`SessionAffinity`) keep a browser on the same backend. You only need them when a backend keeps something in memory, such as sessions, or for SignalR.
  - The gateway sets a cookie named `sticky-<cluster>`, which also works with several gateway instances. Each cluster has its own, so an app's UI and API are balanced separately.
  - When a backend is down, its users move to another one and get a new cookie. What was only in its memory is lost.

## Traffic splitting

A route can send part of its traffic to a second cluster, so you can try a new version with a few users first. This needs the [route files](#routes-that-need-more). Add the new cluster to `Clusters` and two settings to the route:

```json
"dev-orders-api": {
  "ClusterId": "dev-orders-api",
  "Match": { "Path": "/orders/api/{**catch-all}" },
  "Metadata": { "Environment": "dev", "SplitCluster": "dev-orders-v2", "SplitPercent": "10" }
}
```

- **The share:** `SplitPercent` is a whole number from 0 to 100. To go back, set it to 0. To finish, make the new cluster the `ClusterId` and remove both settings. Changes work without a restart.
- **Every browser stays on one version.** It gets a group from 0 to 99 in the cookie `gateway-group`, which lasts 30 days. Groups below `SplitPercent` get the new version, so going from 10 to 50 moves nobody back.
- **A UI and its API:** give both routes the same percentage. They share the cookie, so a user gets the same version of both.
- **Without the cookie,** every request gets a new group. That happens with clients that don't keep cookies, and with pages on another site that call the API.
- **To test one version,** set the cookie yourself: `gateway-group=0` for the new one, `gateway-group=99` for the old one. Users can do that too, so a new version isn't secret.
- **If the new version can't be reached,** its users get the old one, and the gateway tries the new one again after a minute. That covers a backend that is down, not one that answers with errors: for that, add a [health check](#several-backends) to its cluster.
- **Limits:** it can't be used together with `CacheSeconds`, and a mocked route gives only its mock response.

## Redirect rules

Redirect rules send the browser to another address, for example after a page or site has moved. They're in the route files, in a `Redirects` section next to `ReverseProxy`, and no backend or token is involved.

```json
"Redirects": {
  "dev-old-docs": {
    "Environment": "dev",
    "Path": "/old-docs/{**catch-all}",
    "Target": "https://docs.example.com/{**catch-all}",
    "Status": "301"
  },
  "dev-home": {
    "Environment": "dev",
    "Path": "/",
    "Target": "/shop/app/"
  }
}
```

- **Path** uses the same syntax as routes. With `{**catch-all}` it also matches everything below; without it, only that exact path. The same placeholder in `Target` keeps the rest of the path: `/old-docs/guide` goes to `https://docs.example.com/guide`. Leave it out of `Target` to send everything to one page. In path mode the example answers `/dev/old-docs/...` and `/dev` or `/dev/`, and the second rule goes to `/dev/shop/app/`.
- **Target** is a path on this gateway (production path; the gateway adds the environment, like for routes) or a full address. A full address needs its host in `Gateway:AllowedRedirectHosts`, such as `["docs.example.com", "*.example.org"]`. It works like the entries of [allowed backends](#allowed-backends) but has no IP ranges. Without the setting, only paths are allowed. A change to the list needs a restart; a change to the rules doesn't.
- **Status** is 302 by default, or 301, 307 or 308. 301 and 308 are permanent: browsers remember them, so a mistake stays with your users. Try a rule with 302 first. With 301 and 302, browsers turn a POST into a GET; 307 and 308 keep the POST and its body.
- **`KeepQuery`** `"true"` passes on the query string. Off by default, because it can hold tokens that another site shouldn't see.
- **When several rules or routes match,** the most exact path wins, as with routes: `/old-docs/api/{**catch-all}` wins over `/old-docs/{**catch-all}`. Two with the same path are refused.

## Mock responses

A mock response is a fixed answer that the gateway sends itself, without calling a backend. Use it to build a UI before its API exists, or to see what the UI does when the API answers with an error. Name it in the route's `Metadata`, and put the answer in a `Mocks` section next to `ReverseProxy`:

```json
{
  "ReverseProxy": {
    "Routes": {
      "dev-orders-list": {
        "Match": { "Path": "/orders/api/list", "Methods": [ "GET" ] },
        "Metadata": { "Environment": "dev", "Mock": "orders-list" }
      }
    }
  },
  "Mocks": {
    "orders-list": {
      "Headers": { "X-Total-Count": "2" },
      "Body": [ { "id": 1, "paid": true }, { "id": 2, "paid": false } ]
    },
    "orders-down": { "Status": "503", "Body": "Down for maintenance" }
  }
}
```

- **One call or a whole API.** The example mocks one call, and the other requests to `/orders/api/` still go to the backend, because the most exact path wins. To mock everything, add `"Mock"` to the route with `{**catch-all}`.
- **To switch it off,** remove the route of the one call, or only `"Mock"` from the route of the whole API. The entry in `Mocks` can stay.
- **Status** is 200 by default, or any other from 200 to 299 and 400 to 599.
- **Body** is JSON or a text. JSON is sent as `application/json`, anything else as `text/plain`. For another type, such as HTML, set `Content-Type` in `Headers`. Outside the route files, for example in `appsettings.json`, write JSON as a text.
- **Headers** are sent as written, so in path mode a `Location` needs `/dev` or `/qa` in front. Browsers don't keep the answer (`Cache-Control: no-store`), unless you set your own.
- **The answer is always the same.** It can't return the id from the path or what was sent.
- **A route with `Mock`** needs no `ClusterId`. Token checks, API keys and CORS rules work on it as on any other, but it has its own `Metadata`: add `RequireToken`, `RequireApiKey` or `Cors` there if you need them.
- **How to tell it from a real answer:** it has the header `X-Gateway-Mock` with the name of the mock, and `/gateway/status` shows it next to the route.

## One docs page for all APIs

`/gateway/docs` shows the documentation of every API behind the gateway on one page, and lets you send test requests. It uses [Scalar](https://github.com/scalar/scalar), which comes with the gateway, so nothing is loaded from another server.

Tell the gateway where a service has its OpenAPI document, below the service's own path:

```json
"shop-api": {
  "Path":     "/shop/api",
  "Backends": { "dev": "https://shop-api-dev.example.com/" },
  "Metadata": { "OpenApi": "/swagger/v1/swagger.json" }
}
```

- **It's on only in Development.** Elsewhere, set `Gateway__ShowDocs` to `true`. The page itself has no sign-in, so everybody who can reach the gateway then sees which APIs there are.
- **Test requests go through the gateway,** because it replaces the server address in the document with its own.
- **A route that needs a token or an API key** needs it for the document too. The page can't send one for that, so it can't show such a service.
- **With a host name per environment,** each host name shows only its own services. Services that are turned off or mocked aren't in the list.
- **The document has to be JSON,** not YAML. One larger than 5 MB keeps its own server address.

## Response caching

The gateway can keep an answer in memory for a while and give it to later requests for the same address, without calling the backend. It is off by default. Use it for lists and lookup data that many users ask for and that may be a little old:

```json
"dev-orders-list": {
  "ClusterId": "dev-orders-api",
  "Match": { "Path": "/orders/api/list", "Methods": [ "GET" ] },
  "Metadata": { "Environment": "dev", "CacheSeconds": "60" }
}
```

- **Check first that the answer is the same for everybody.** The gateway leaves out requests with `Authorization`, `X-Api-Key` or a cookie. It can't see when a backend finds the user in another way, such as an own header or the IP address. Such a backend must send `Cache-Control: private` or `no-store`.
- **What is kept:** whole answers with status 200 to a GET, at most 10 MB each and 100 MB together. When the memory is full, new answers are kept only once old copies are gone.
- **How long:** `CacheSeconds` is a whole number from 1 to 86400 (a day). A shorter `max-age` or `s-maxage` from the backend wins.
- **Own copies:** requests share a copy only if the scheme, host, path, query, `Accept`, `Accept-Encoding`, `Accept-Language` and `Origin` are the same. Upper and lower case count.
- **What is never kept:** answers with `Set-Cookie`, with `Cache-Control: no-store`, `no-cache`, `private` or `max-age=0`, or with a `Vary` that names any other header, and event streams. Requests with `Range`, `Upgrade` or a body also go straight to the backend.
- **Cookies:** in path mode dev and QA share one address, so a browser may send the cookies of another app, and then the cache isn't used. If the answers don't depend on who is signed in, add `"CacheIgnoreCookies": "true"`.
- **How to see it:** a copy has an `Age` header with its age in seconds, and its log line ends with `[cache]`.
- **When it is emptied:** at a restart, and with every change of the routes that is used. You can't clear it by hand.
- **One call only:** add a route with its exact path, as in the example. The rest of the API stays as it is.
- **Limits:** it can't be used together with `RequireToken` or `RequireApiKey`. Each gateway instance has its own copies. When a copy gets too old, several requests can reach the backend at the same moment. A copy also hides that a backend is down until it is too old.

## Configuration checks

The gateway checks `services.json` and the route files before it uses them.

- **Without a deployment:** routes can also come from [published versions in a folder](#change-routes-without-a-deployment).
- **At startup,** a mistake stops the gateway, and the log lists every problem.
- **While it runs,** it watches `services.json` and both route files. A good change is used without a restart, usually within a second. A bad one is refused, and the gateway keeps the last good configuration. The log says why, and `/gateway/status` shows that a change was refused. The reasons are on that page only in Development.
- **The files count as one configuration.** While one is broken, changes in the others wait too.
- **A change that removes every route of an environment** is refused, because it's usually an accident, such as a deleted file. If you mean it, leave the file in place without routes and restart the gateway.

It refuses:

- files that are missing or not valid JSON. Only `services.json` may be missing, but not after the gateway has used one
- a service without a path or an address, with an environment other than `dev` and `qa`, or with a setting that belongs in the route files
- two routes with the same path, unless their host, method, order, headers or query differ
- a route whose cluster doesn't exist, and a cluster without backends
- a backend address that isn't a full http or https address, or isn't [allowed](#allowed-backends)
- a path without a leading `/`, with `*` as a wildcard, or with a catch-all that isn't named `{**catch-all}`
- a misspelt setting. For example, `RequiresToken` instead of `RequireToken` would leave the route open
- a text where a list or an object belongs. For example, `"Methods": "GET"` instead of `[ "GET" ]` would let every method through
- a path under `/healthz` or `/gateway`, which the gateway uses itself
- settings for [several backends](#several-backends) that wouldn't work: `SessionAffinity` or `HealthCheck` without `Enabled`, a health check path without a leading `/`, two clusters with the same `AffinityKeyName`, or a name that can't be a cookie name
- a timeout or interval of a day or more, such as `"15"`, which .NET reads as 15 days. Write `"00:00:15"`
- a `Gateway:Hosts` value that isn't a plain host name
- a `Gateway:Hosts` entry or a route with the [admin page's own host name](#its-own-host-name), also with a port
- a redirect target host that isn't on [the redirect host list](#redirect-rules), a rule that leads back to itself, a rule with the same path as a route, or a status other than 302, 301, 307 or 308
- an [API client](#api-keys) without a key, with a key instead of its hash, or with the same key as another client, a limit that isn't a whole number above 0, or a route in `Routes` that doesn't exist or needs no key
- an origin with a path or a last `/`, `*` together with `Credentials` or other origins, a route that names a rule that doesn't exist, a rule that no route uses, or the YARP setting `CorsPolicy`
- a [mock response](#mock-responses) with another status, with a body for status 204 or 205, or with a header that can't be sent or that the gateway sets itself, and a route that names a mock that doesn't exist
- a `CacheSeconds` that isn't a whole number from 1 to 86400, or a route with `CacheSeconds` and `RequireToken` or `RequireApiKey`
- a `SplitCluster` without `SplitPercent` or the other way round, a `SplitPercent` that isn't a whole number from 0 to 100, or a route with `SplitPercent` and `CacheSeconds`
- the same name in two files with different contents, for routes, clusters, redirect rules, clients, CORS rules and mocks, because one would silently replace the other

It doesn't check whether a backend answers.

`dotnet test` checks `services.json` and the route files in the repo the same way, and `deploy.ps1` runs the tests first, so a bad route stops the deploy.

On App Service:

- To see why the gateway didn't start, turn on its log with `az webapp log config -g <group> -n <app> --docker-container-logging filesystem`, then read it with `az webapp log tail -g <group> -n <app>`.
- After editing `services.json` or a route file on the server, restart the app. .NET may not notice a change on a network share, which is where App Service keeps the files. To pick up changes without a restart, set `DOTNET_USE_POLLING_FILE_WATCHER=1`, which looks for them every 4 seconds.

## Change routes without a deployment

Normally `services.json` and the route files come with the deployment. With `Gateway:RoutesFolder` the gateway takes them from a folder with published versions, so a change or a rollback needs no deployment and no restart. Any folder that all gateway instances can read works, such as `/home` on App Service, a mounted Azure Files share or a Docker volume.

To set it up on App Service:

1. Open a shell in the running app: `az webapp ssh -g <group> -n <app>`
2. Publish the deployed files as the first version:
   `cd /home/site/wwwroot && Gateway__RoutesFolder=/home/gateway-routes dotnet Zion.AppGateway.dll publish-routes . "First version"`
3. Set the app setting `Gateway__RoutesFolder` to `/home/gateway-routes`. The app restarts and uses version 0001.

**From then on, `services.json` and the route files in a deployment are ignored.** Change routes with these commands or on the [admin page](#edit-on-the-page), and set `Gateway__RoutesFolder` for the commands as in step 2:

```bash
dotnet Zion.AppGateway.dll publish-routes <folder> "<note>"   # checks services.json, routes.dev.json and routes.qa.json, and publishes them as a new version
dotnet Zion.AppGateway.dll use-routes 7                       # goes back to version 7, or forward to it
dotnet Zion.AppGateway.dll list-routes                        # lists all versions and marks the one in use
dotnet Zion.AppGateway.dll backup-routes <new file>           # saves the version in use as a backup, or another one: backup-routes <new file> 7
```

- **Checked first:** `publish-routes` and `use-routes` run the [configuration checks](#configuration-checks), and change nothing when there's a problem. They use the settings of the shell they run in, so settings such as `Gateway__AllowedBackends__0` have to be there too.
- **Files:** `publish-routes` takes a folder with `services.json`, `routes.dev.json` and `routes.qa.json`. It refuses a folder without `services.json` when the version in use has one. It also takes a [backup](#backup-and-restore).
- **How fast:** every gateway looks for another version every 10 seconds. To change that, set `Gateway:RoutesCheckSeconds` to a whole number from 1 to 3600.
- **All files change together,** and requests that are running aren't cut off.
- **A version that a gateway refuses:** it keeps the one it has. The log says why, and `/gateway/status` shows the refusal and the version in use.
- **When the storage is down,** the gateway keeps its routes and looks again. If it starts in that time, or if the published version is broken, it uses its own copy of the last version it used. The copy is in `~/.local/share/zion-app-gateway` on Linux, or in the folder in `Gateway:RoutesCopyFolder`. Without a copy, the gateway doesn't start.
- **Nothing published yet:** if the folder is empty and there's no copy, the gateway uses the deployed files. A missing folder counts as storage that is down. To let the gateway make it at the start, set `Gateway:CreateRoutesFolder` to `true`.
- **Don't edit a published version.** Publish a new one. The gateway reads a version only once, and never deletes old ones.
- **Write access:** whoever can write to the folder can change every route. The gateway itself writes to it only when somebody publishes a version on the [admin page](#edit-on-the-page).
- **App settings** still override values in the files. For an address from `services.json`, use the names of its cluster, for example `ReverseProxy__Clusters__dev-orders-api__Destinations__d1__Address`. This doesn't work on App Service, which [allows only letters, numbers, `.` and `_`](https://learn.microsoft.com/azure/app-service/configure-common) in the name of a setting. Publish a new version there instead, or give a route in the route files a name without a dash.
- **To remove all routes of an environment,** keep one, for example a [mock](#mock-responses) with status 410. Losing all of them is refused, because it's usually an accident.

## Admin page

`/gateway/admin` shows the services with their backends in dev and QA, all other routes and redirect rules, the traffic of the last 15 minutes, the [most recent requests](#recent-requests), the API clients, the [published versions](#change-routes-without-a-deployment) with their files and [backups](#backup-and-restore), and the [audit log](#audit-log). It can also change services and routes, as in [Edit on the page](#edit-on-the-page).

In Development it's open. Elsewhere it's off until you add a key:

1. Create one with `dotnet run --project src/Zion.AppGateway -- new-key`. It prints the key and its hash.
2. Add the hash to the app settings: `az webapp config appsettings set -g <group> -n <app> --settings Gateway__AdminKeys__anna=<hash>`. Use the name of the person instead of `anna`, and give everybody an own key. The [audit log](#audit-log) shows that name.
3. Open `https://<gateway>/gateway/admin` and enter the key.

- **The key** stays in the memory of the page, so you enter it again after a reload. It's never in a cookie, because in path mode the apps behind the gateway could use that.
- **It needs https,** except in Development and on the same computer. Behind another proxy, the gateway knows about https only when the proxy is in `Gateway:TrustedProxies`.
- **To take a key away,** remove its hash from the app settings. That restarts the gateway.
- **Requests, health and client counts** are those of one gateway instance since its start. With several instances, the numbers can change between two reloads.
- **What it never shows:** the API keys of clients or their hashes. The files of a published version do contain the hashes, which don't reveal the keys.

### Its own host name

In path mode the apps behind the gateway are on the same address as the page, so a hijacked app could imitate it and ask for the key. `Gateway:AdminHost` gives the page a host name of its own.

- **On the admin host,** `/gateway/admin` works as before, and so do `/gateway/status` and `/healthz`. `/` sends you to `/gateway/admin`. Every other path gives 404 and never reaches a route, a redirect rule, a mock or a backend, even with a route for every path. That's also so while the page is off.
- **On every other host,** `/gateway/admin` gives 404 with `{"error":"The admin page isn't on this host name."}`, even with the right key, and never reaches a backend. The answer doesn't name the admin host. Other paths work as before.
- **A wrong value** stops the start, and so does a `Gateway:Hosts` entry or a route with the same name. Use only the host name, without `https://`, a port or a path.
- **The "Open" links** on the page are there only for routes with a host name of their own, such as all routes in host mode.

To set it up on App Service:

1. Give the app a second host name for the admin page, for example the `azurewebsites.net` name while the apps use a custom domain.
2. Set the app setting: `az webapp config appsettings set -g <group> -n <app> --settings Gateway__AdminHost=<host name>`
3. Open `https://<host name>/`.

The app needs at least two host names. The Free plan (F1) has only one, so don't set it there, because then the apps would have no address left. A wrong name locks you out of the page, and removing the setting brings it back.

### Edit on the page

You can add, change and remove services, edit the route files as text, and go back to an older version. Your changes stay in a draft until you publish them. The view "Changes" shows every changed line first.

To turn it on, on App Service for example:

1. Give the page [its own host name](#its-own-host-name) and a key. Without the host name, a hijacked app on the same address could publish routes with your key, so editing stays off, unless you accept that risk as described below.
2. Make the folder for the versions and set `Gateway__RoutesFolder`, with the steps in [Change routes without a deployment](#change-routes-without-a-deployment). Set it only when the folder exists, because otherwise the gateway may not start. The gateway needs write access to it.

**With only one host name,** as on the Free plan (F1), you can set `Gateway__EditOnSharedHost` to `true` instead of step 1's host name. You still need the key. A hijacked app behind the gateway could then use your key to change every route, so do this only for a trial with apps you trust. The page shows a warning while it's on. Any value other than `true` or `false` stops the start.

- **Every publish is a new version,** and it's checked first. When there's a problem, nothing changes. The gateway you're on uses the new version at once, all others within about 10 seconds.
- **To go back,** choose "Use this version" in the view "Versions".
- **Two people at once:** when somebody else published after you started, your version is refused. Your draft stays, so you can copy your text, discard the draft and start from the new version.
- **Services have a form.** Routes, redirect rules, API clients, CORS rules and mock responses are edited as text. The form writes `services.json` again, so comments in it get lost. Editing it as text keeps them.
- **The draft is only in the memory of the page.** It's gone after a reload or "Lock". The page asks first.
- **App settings** still override values in the files.
- **Who did it:** every publish and every switch to another version is in the [audit log](#audit-log).

To try it on your own computer, make an empty folder, run `dotnet run --project src/Zion.AppGateway -- --Gateway:RoutesFolder=<full path>` and open `http://localhost:5080/gateway/admin`. In Development it needs no key and no host name, and without a key it works only on that computer.

### Recent requests

The view "Requests" shows the last requests of the gateway, so you can see why a call failed: the time, the path, the status, how long it took, the route, and who answered. "Details" adds the kind of error, the backend, the API client and two ids. You can filter by text, environment, status and time. Requests without a matching route are there too. A request shows up when it has ended, so an open WebSocket isn't there yet.

- **Find one request:** the gateway's error page shows a reference. Paste it into the filter. The trace ID is the same in the log of the backend and in Application Insights, when they record it.
- **What is never kept:** the query, headers, bodies, IP addresses, the names of users and the text of errors. In the path, `[hidden]` replaces parts that look like a secret or like personal data: e-mail addresses, GUIDs, long random texts, 7 or more digits in a row, and anything with `=` or `;`.
- **What it can't recognize:** a name or another word, as in `/customers/anna`. If your paths have such data, turn the list off. The gateway's log has whole paths in any case.
- **How long:** the last 1000 requests of the last 60 minutes, only in memory. A restart or "Clear list" empties it. Everybody with an admin key can see and clear the list, and the log says who cleared it.
- **To change the number,** set `Gateway:RecentRequests` to a whole number from 0 to 5000. 0 turns the list off.
- **One instance only:** with several gateway instances you see the requests of the one that answers. For all of them together, use Application Insights, see [Monitoring](#monitoring).
- **What isn't in it:** the gateway's own pages, such as the admin page and `/healthz`, and everything on the [admin page's own host name](#its-own-host-name).

### Audit log

The view "Audit log" shows who published a version or switched to another one, when, the note, and which services and routes were added, changed or removed. "Show lines" compares the files line by line. It works on every admin page as soon as `Gateway:RoutesFolder` is set, also when editing is off.

- **Who:** the name of the admin key in the settings, such as `anna` for `Gateway__AdminKeys__anna`. For the commands it's the user name and the name of the computer. If two people share a key, the log can't tell them apart.
- **What is recorded:** only changes of the version in use. Checks, refused versions and views aren't.
- **Where:** one small file per change in the folder `audit` next to the versions. When it can't be written, nothing is published. The gateway never deletes or changes these files.
- **What isn't covered:** whoever can write to the folder can also change the records, or replace files there without a record. Changes of app settings, such as a new admin key, aren't in it either. For a second copy outside of the folder, keep the gateway's own log: it has a line for every change made on the page.
- **Older changes:** versions that were published before this feature are in the view "Versions" only.

### Backup and restore

A backup is one JSON file with a published version: `services.json` and both route files, with their comments. Keep it outside the gateway's storage, or use it to move a configuration to another gateway.

- **To save one,** choose "Download backup" in the view "Versions", or run [`backup-routes`](#change-routes-without-a-deployment). It needs published versions (`Gateway:RoutesFolder`).
- **To restore it on the page,** open the view "Changes" and choose the file. You see which files are different and pick the ones you want. They go into your draft, where you look at every changed line, check them and publish them as a new version. It needs what [editing](#edit-on-the-page) needs.
- **To restore it without the page,** run `publish-routes <backup file>`. That works on the Free plan (F1) too.
- **Values that may be secrets aren't in it:** passwords, tokens and keys, for example a key that a transform adds for a backend. The backup says where they were, and the gateway refuses the files until you type them again. To have nothing missing, [name the secret](#secrets-in-a-route) in the route instead of writing it there.
- **What it can't recognize:** a secret under a harmless name, such as a short password in a mock response. Treat a backup like your configuration, and don't put it in a public place.
- **What isn't in it:** app settings, such as the admin keys and `Gateway:AllowedBackends`, older versions, and the audit log. The hashes of API keys are in it, so the clients' keys work after a restore.
- **Who did it:** a download is in the gateway's log. A restore is a new version, so it's in the audit log, and its note names the backup.

## Monitoring

The gateway counts the requests of every route and measures how long they take. `/gateway/status` shows the last 15 minutes.

- **Answered by** says who gave the answer: the cluster that was called, `cache`, `mock`, or `gateway` for the gateway itself. A route with [traffic splitting](#traffic-splitting) has one row per version, so you can compare them.
- **401/403 and 429** in the row `gateway` are refused tokens and keys, and clients over their limit. The log names the client.
- **p50, p95 and p99:** a p95 of 120 ms means that 95 of 100 requests took 120 ms or less. The times are estimates, up to about 12% off. WebSockets and event streams count as requests, but they have no time, because they stay open.
- **Who can see it:** the page needs no login, so the table shows only in Development. Set `Gateway:ShowTraffic` to `true` to show it anywhere.
- **One instance only:** every gateway instance counts for itself, and a restart starts at zero.

To see single requests, use the view [Requests](#recent-requests) on the admin page.

For all instances together and for a longer time, use Application Insights: add the app setting `APPLICATIONINSIGHTS_CONNECTION_STRING`. Then split the metric `http.server.request.duration` by `gateway.route` or `gateway.answered_by`.

## Deploy to Azure App Service

You need the .NET 10 SDK, PowerShell, the Azure CLI and an existing Linux App Service plan. Use Basic or higher for real traffic. [The Free tier](#the-free-tier) is enough for a trial.

```powershell
az login
.\deploy.ps1 -Subscription <subscription> -ResourceGroup <group> -AppName <app> -PlanName <plan>
```

The script runs the tests and publishes a Release build. If they don't exist, it creates the resource group and the web app on your plan. Every `az` call names the subscription, so your CLI's default subscription isn't used. It's safe to run again. It then sets Always On (not on the Free tier), WebSockets, HTTP/2, HTTPS only, TLS 1.2, FTPS off and `/healthz` as the health check path. Finally it zip-deploys the build and checks `/healthz`.

- If the plan is in another resource group, add `-PlanResourceGroup`.
- The default region is `southeastasia`. Change it with `-Location`.
- To send telemetry to Application Insights, see [Monitoring](#monitoring).

### Deploy with the button

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Fanoj-thilina-perera%2Fzion-app-gateway%2Fmain%2Finfra%2Fazuredeploy.json)

It opens the Azure portal with a short form, and makes a Linux App Service plan and a web app that runs the [image](#only-the-image). You don't need the .NET SDK or this repo.

1. For the [admin page](#admin-page), make a key first, for example in the Azure Cloud Shell. Keep the key, and put only the hash into the form:

   ```bash
   key=$(openssl rand -hex 32); echo "Key:  $key"; echo "Hash: $(printf %s "$key" | sha256sum | cut -d' ' -f1)"
   ```

2. Choose the size of the plan. F1 is free but [only for a trial](#the-free-tier). B1 and higher cost money, also while nobody uses them.
3. To change routes on the admin page, set "Allow Editing" to true. Do this only for a trial with apps you trust, see [Edit on the page](#edit-on-the-page).
4. After the deployment, "Outputs" shows the addresses. The first start can take a few minutes, because Azure downloads the image.

- **Your routes** are in `/home/gateway-routes`, which stays when the app restarts or gets a new version. It starts with the example services of this repo, until you publish your own on the admin page.
- **Updates:** with the version `latest`, a restart can bring a newer gateway. To decide yourself, enter a version such as `0.3.0`.
- **"SubscriptionIsOverQuotaForSku":** your subscription has no room for this size in that region. Try another region or size.
- **To remove everything,** delete the web app and its plan, or the whole resource group if you made it only for this.

### The Free tier

On a Free plan (F1), the script leaves Always On off, because Azure doesn't offer it there. That changes how the gateway behaves:

- **It stops after 20 minutes without requests.** The next request has to wait until it has started again. The traffic table, cached answers and the counters for limits start from zero.
- **It gets 60 minutes of processor time a day,** and at most 3 in any 5 minutes. After that, Azure answers every request with a 403 until the limit resets. For the daily limit, that's midnight UTC.
- **At most 165 MB of outgoing data a day and 5 WebSocket connections** at a time.
- **No custom domains,** so only path mode (`/dev/...`, `/qa/...`) works.

To move to Basic later, change the plan's tier and run the script again, so it turns on Always On. The [limits of every tier](https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/azure-subscription-service-limits) are in Microsoft's docs.

### With Bicep

`infra/main.bicep` describes the same web app as code, so you can keep it in a repo and see every change before it happens. It makes a new Linux plan too, unless you give it one. Copy `infra/main.bicepparam` to `infra/my-gateway.bicepparam`, put in your own names, then:

```bash
az deployment group what-if -g <group> --parameters infra/my-gateway.bicepparam   # only shows what would change
az deployment group create -g <group> --parameters infra/my-gateway.bicepparam
```

The resource group has to exist. The template makes only the app. Deploy the code afterwards with `deploy.ps1` and the same app and plan name. A new plan is called `<app>-plan`.

- **Every deployment replaces all app settings.** Put all of them in `settings`, or the app loses the ones that are missing. That includes the host names that `deploy.ps1` sets.
- **Costs:** a new B1 plan costs money, also while nobody uses it. F1 is free but only for a trial, see [The Free tier](#the-free-tier).
- **To use your own plan,** set `planId` to its resource ID. Set `alwaysOn` to `false` when it's a Free or Shared plan.
- **Secrets** belong in a Key Vault: set `keyVaultName` to a vault in the same resource group, and write `@Microsoft.KeyVault(SecretUri=<address of the secret>)` as the value of a setting, such as `Secrets__ShopKey` for a [secret in a route](#secrets-in-a-route). The app gets the right to read the secrets of this vault. The vault has to use Azure role-based access control, and you need the right to assign roles in it. The new right can take a few minutes. If the portal still can't read a secret after that, restart the app.

## Run it in Docker

Instead of App Service you can use any computer with Docker. [Caddy](https://caddyserver.com) runs in front of the gateway, gets the https certificates and renews them by itself.

You need Docker with Compose 2.24 or newer, a DNS name that points to the computer, and ports 80 and 443 open to the internet.

1. Write the name into a new file `docker/.env`: `DOMAIN=gateway.example.com`. Several names work too, for example for host mode: `DOMAIN=dev.example.com, qa.example.com`.
2. Start both: `docker compose -f docker/compose.yaml up -d --build`
3. Open `https://gateway.example.com/healthz`.

- **Settings:** write them into a new file `docker/gateway.env`, one per line, for example `Gateway__AdminKeys__anna=<hash>` for the [admin page](#admin-page). Then run the start command again. Git ignores both files.
- **Your own services:** the image holds the services and routes of this repo. To change them without a new image, publish a folder with the three files, as in [Change routes without a deployment](#change-routes-without-a-deployment). The setting `Gateway__RoutesFolder` is already there, and `use-routes` and `list-routes` work the same way:

  ```bash
  docker compose -f docker/compose.yaml run --rm -v /path/to/folder:/new:ro gateway publish-routes /new "First version"
  ```

- **Backends in other containers:** connect them to the network `zion-app-gateway_gateway`, and add their names to the [allowed backends](#allowed-backends), because their addresses are private.
- **To update,** run `git pull` and then the start command. Requests fail for a few seconds while the gateway restarts.
- **Back up** the volume `zion-app-gateway_gateway-data`, which has the published versions, and the two files with your settings.
- **Don't publish the gateway's own port 8080.** It speaks only http, so keys and tokens would be readable on the way.

### Only the image

Every release is also an image, in GitHub's registry and on [Docker Hub](https://hub.docker.com/r/ziontechsl/zion-app-gateway) as `ziontechsl/zion-app-gateway`. Both are the same. To have a quick look, without https:

```bash
docker run --rm -p 127.0.0.1:8080:8080 ghcr.io/anoj-thilina-perera/zion-app-gateway:latest
```

Then open `http://localhost:8080/healthz`. It holds the example services of this repo. For real use, put a proxy with https in front of it, as the Compose file above does, and use a version such as `:0.3.0` instead of `:latest`, so an update comes only when you want it.

### Web application firewall

A firewall between Caddy and the gateway blocks common attacks, such as SQL injection and scripts in a request, before they reach a backend. It's [Coraza](https://coraza.io) with the rules of the [OWASP Core Rule Set](https://coreruleset.org). It's optional, and only for Docker: a gateway on App Service doesn't have it.

Start everything with the second file:

```bash
docker compose -f docker/compose.yaml -f docker/firewall.yaml up -d --build
```

**Use both files in every command from then on.** The start command without the second one takes the firewall out again.

- **Try it before it blocks.** The rules also stop some harmless requests. Write `CORAZA_RULE_ENGINE=DetectionOnly` into a new file `docker/firewall.env` and run the start command again. The firewall then only logs what it would block.
- **What was blocked** is in `docker compose -f docker/compose.yaml -f docker/firewall.yaml logs firewall`, with the number of the rule. A blocked request gets a 403 and never reaches the gateway, so it isn't on the admin page. The log can show the part of a request that looked like an attack, so keep it private.
- **To allow a harmless request,** turn off that one rule for that one path, in a new file `docker/firewall-rules/my-rules.conf`. Then restart the firewall. Every entry needs its own `id`, from 1001 to 99999:

  ```
  SecRule REQUEST_FILENAME "@beginsWith /dev/shop/api/articles" \
      "id:1001,phase:1,pass,nolog,ctl:ruleRemoveById=941100"
  ```

- **Other settings** are in `docker/firewall.defaults.env`. Write your own values into `docker/firewall.env`.
- **Uploads** are kept in the firewall while it checks them, up to 100 MB each. With a different `Gateway__MaxRequestBodyMB`, change `CORAZA_REQ_BODY_LIMIT` too.
- **The admin page's data** isn't checked, because route files look like an attack.
- **To update the rules,** change the version of the image in `docker/firewall.yaml`.

## Token checks (optional)

Add `"RequireToken": "true"` to a route's metadata, and the gateway checks the bearer token before the request reaches the backend. Setting the sign-in address alone protects nothing.

The gateway only checks tokens. A sign-in service issues them, such as Microsoft Entra ID, which the examples here use. One pair of settings covers everything: `Gateway:Auth:Authority` (the address of the sign-in service) and `Gateway:Auth:Audience` (the API that the tokens are meant for).

```json
"Gateway": {
  "Auth": {
    "Authority": "https://login.microsoftonline.com/<tenant id>/v2.0",
    "Audience": "<client ID of the API>"
  }
}
```

When the dev and QA APIs have their own app registrations, set a pair for each:

```json
"Gateway": {
  "Auth": {
    "dev": {
      "Authority": "https://login.microsoftonline.com/<tenant id>/v2.0",
      "Audience": "<client ID of the dev API>"
    },
    "qa": {
      "Authority": "https://login.microsoftonline.com/<tenant id>/v2.0",
      "Audience": "<client ID of the QA API>"
    }
  }
}
```

An environment's pair replaces the shared one, so a dev token can't open QA. With only a shared pair, a token works in both.

- As App Service settings: `Gateway__Auth__dev__Authority` and so on.
- Tokens are checked against the sign-in service's keys and issuer, the audience and the expiry. Five minutes of clock difference are allowed. The `WWW-Authenticate` header of a 401 says why a token was refused.
- **Set up the API in Entra ID first.** Create an app registration for the API, and set `requestedAccessTokenVersion` to `2` in its manifest. By default it gets [version 1.0 tokens](https://learn.microsoft.com/en-us/entra/identity-platform/access-tokens), which have another issuer, so every call would get a 401.
- Other services that support OpenID Connect and issue signed JWT access tokens work the same way. For Keycloak, the authority is `https://<host>/realms/<realm>`, and the client needs an [Audience mapper](https://www.keycloak.org/docs/latest/server_admin/index.html#audience-support).
- Wrong settings stop the gateway at startup, and the log says which setting is wrong: an authority without an audience or the other way round, or an address that isn't https. http works only in Development.
- A route that requires a token but has no settings answers 401 to everything. The status page shows this.
- Routes without `RequireToken` don't look at tokens at all, so they keep working when the sign-in service is down.
- Browser preflight requests (OPTIONS) go to the backend without a token, because browsers never send one. The backend has to answer them, unless the route has a [CORS rule](#cors-rules).
- Roles and scopes aren't checked, so the backend has to check what a user or program is allowed to do.

Two limits with `RequireToken`:

- **WebSockets:** browsers can't send a token header when they open one, so don't use it on a route that serves WebSockets (SignalR).
- **A UI on another address,** such as a local one: add a [CORS rule](#cors-rules) to the route, or the gateway's own 401 has no CORS headers and the browser reports a network error instead of a 401.

## API keys

An API key tells the gateway which program is calling, so you can limit each one or shut it out. Add `"RequireApiKey": "true"` to a route's `Metadata`, and only requests with a valid key in the `X-Api-Key` header reach its backend. List the clients in the route files, in a `Clients` section next to `ReverseProxy`:

```json
"Clients": {
  "dev-mobile": {
    "Environment": "dev",
    "Routes": [ "dev-orders-api" ],
    "Keys": [ "<hash of the key>" ],
    "RequestsPerMinute": "60",
    "RequestsPerDay": "10000"
  }
}
```

- **Create a key** with `dotnet run --project src/Zion.AppGateway -- new-key`, or `dotnet Zion.AppGateway.dll new-key` on the server. It prints the key, which you give to the client, and its hash, which goes into `Keys`. The key isn't stored anywhere, so a lost one can only be replaced.
- **To change a key,** add the new hash next to the old one, let the client switch, then remove the old hash.
- **To block a client,** remove its hash or the whole client. Then look at `/gateway/status`: if the change was refused because of a mistake elsewhere in the files, the old key still works.
- **Which routes a client can use:** only those of its `Environment`, and only the ones in `Routes`. Leave out either one to drop that limit.
- **Limits** are optional. All keys of a client count together, per clock minute and per day (UTC). Refused requests don't count, and changing the configuration doesn't reset the counts.
- **Answers:** 401 without a valid key, 403 when the client can't use this route, and 429 over the limit, with the seconds to wait in `Retry-After`. Browser preflights pass without a key and aren't counted.
- **The backend** gets the client's name in `X-Gateway-Client`, and never the key. The gateway drops that header when a caller sends it. On routes without `RequireApiKey`, `X-Api-Key` is passed on, because it can belong to the backend.
- **With `RequireToken`** on the same route, a request needs both, and the token is checked first.

What it doesn't do:

- **Count across instances.** Each gateway instance counts on its own, so with two of them a client gets twice the limit. A restart starts at zero. Don't bill by these numbers.
- **Stop an attack.** Requests without a valid key are refused, but nothing slows them down.
- **Protect a web page's API.** Every visitor can read a key that's in a web page. Use `RequireToken` there.

## CORS rules

You need this only when a page on another address calls the gateway from a browser, for example a UI you run locally against the dev API. Add `"Cors": "<rule name>"` to the route's `Metadata` and put the rule in a `Cors` section next to `ReverseProxy`; a UI served through the gateway and programs don't need it, because only browsers check it.

```json
"Cors": {
  "dev-local-ui": {
    "Origins": [ "http://localhost:5173", "https://*.example.com" ],
    "Credentials": "true",
    "ExposedHeaders": [ "X-Total-Count" ]
  }
}
```

- **Origins** (required) are the pages that may call the route: scheme, host and port, written exactly as the browser sends them, with no path, no last `/` and no default port. `"https://*.example.com"` allows every name below `example.com` and not `example.com` itself. Don't use that for a domain you share with others, such as `*.azurewebsites.net`: anyone can put an app there. `"*"` allows every page and can't be combined with `Credentials`.
- **Credentials** (`"true"` or `"false"`, off by default) lets the browser send cookies. The backend must set them with `SameSite=None; Secure`.
- **ExposedHeaders** are response headers the page's code may read. `Retry-After` and `WWW-Authenticate` are always added, so a page can read why the gateway refused a request and how long to wait.
- **Preflights** are answered by the gateway itself, before the token and key checks. The backend doesn't get them. Every method and request header is allowed, and browsers remember the answer for 10 minutes.
- **All answers** of the route get the CORS headers, also the gateway's own 401, 403, 429, 502 and 504. Those that the backend sends are removed, because browsers refuse an answer with two of them.
- **It doesn't protect the API.** CORS only tells browsers which pages may read the answers. Use `RequireToken` or `RequireApiKey` to protect a route.
- An address that no route matches has no rule, so a page sees a network error there instead of the 404.

## Trusted proxies

`X-Forwarded-For` is only believed when it comes from a trusted sender:

```json
"Gateway": { "TrustedProxies": ["10.0.0.0/8", "203.0.113.7"] }
```

- On App Service and in Development/Test the setting can be left out: the front end is trusted.
- **Anywhere else the setting is required.** Without it the forwarded headers are ignored, so a client cannot fake its IP. Use `"*"` to trust every sender.
- **With several proxies in a row,** list all of them. The gateway goes back from the last one and stops at the first address that isn't on the list. That one is the client.
- **Cloudflare in front of App Service:** list only [Cloudflare's ranges](https://www.cloudflare.com/ips/). App Service's own front end is trusted anyway. Without the list, backends get Cloudflare's address instead of the user's. App Service settings work too: `Gateway__TrustedProxies__0`, `__1`, and so on.

## Allowed backends

This stops a route from sending requests to an internal address by mistake, or to a cloud metadata address, which can hand out the gateway's own credentials.

**Without a setting,** public addresses are allowed. Private and local ones are refused: `10.x`, `172.16.x` to `172.31.x`, `192.168.x`, `127.x`, `localhost`, names without a dot, and names under `.local` or `.internal`. Development and Test allow them.

**With a list,** only the backends on it are allowed, in every environment. Public ones must be on it too:

```json
"Gateway": { "AllowedBackends": ["*.example.com", "orders-api", "10.1.0.0/16"] }
```

- An entry is a host name, `*.domain` (every name below it, but not the domain itself), an IP address or a CIDR range, without `https://`, port or path. A wrong entry stops the gateway at startup.
- Put the list in `appsettings.json`, so the tests before a deploy use it too. It holds no secrets. App Service settings also work: `Gateway__AllowedBackends__0`, `__1`, and so on. A change needs a restart.
- Metadata addresses (`169.254.x.x` and similar) are always refused, unless that exact IP address is on the list.
- The address is checked again when the gateway connects, because a normal looking name can point to an internal address. The request then gets a 502, and its log line says what to add to the list.
- **Private endpoints:** a name like `x.azurewebsites.net` then points to a private address, so it needs to be on the list.

## Release a version

1. In `CHANGELOG.md`, move what is under `Unreleased` to a new version with today's date.
2. Set the same version in `src/Zion.AppGateway/Zion.AppGateway.csproj`.
3. When both are in `main`, add the tag there and push it:

   ```bash
   git tag v0.4.0
   git push origin v0.4.0
   ```

GitHub then checks that the three versions match, runs the tests and creates a release with a zip of the built gateway. After that it publishes the same version as a [Docker image](#only-the-image). To run the zip, unpack it and start `dotnet Zion.AppGateway.dll`. A version such as `v0.4.0-beta.1` becomes a pre-release.

For Docker Hub, the repo needs the secret `DOCKERHUB_TOKEN`: an access token of the account in `release.yml`, with the permission to read and write. Without it, that step is skipped with a warning.

## Before you use it in production

- **Lock down the backends.** Anyone who knows a backend's address can still call it directly. Use VNet integration on the gateway and access restrictions on the backends. Outbound IP rules aren't enough, because every app on the same App Service plan shares the same outbound IPs. Then add the private ones to the [allowed backends](#allowed-backends).
- **Set `Gateway:TrustedProxies`** if the gateway runs somewhere other than App Service (see above).

## Licence

[MIT](LICENSE). You may use, change and share the gateway, also commercially, as long as the licence text stays with it. It comes without a warranty.
