# Changelog

What changed for people who use the gateway. Versions follow [Semantic Versioning](https://semver.org).

## [Unreleased]

## [0.3.1] - 2026-12-27

### Changed

- The Docker image is built on Microsoft's Azure Linux image without a shell, instead of Ubuntu. Security scanners reported 22 medium and low problems in Ubuntu packages that the gateway mostly doesn't use. You can't open a shell in the container any more, but the gateway's own commands work as before.

## [0.3.0] - 2026-12-27

### Added

- A "Deploy to Azure" button. It makes a web app that runs the Docker image.
- The Docker image is also on Docker Hub: `ziontechsl/zion-app-gateway`.
- `Gateway:CreateRoutesFolder` lets the gateway make the folder for the published versions at the start.

### Changed

- Newer versions of the packages used.

## [0.2.0] - 2026-12-27

### Added

- The MIT licence, and a list of the packages used with their licences. Both are in the zip and in the image.
- Every release is also a Docker image: `ghcr.io/anoj-thilina-perera/zion-app-gateway`.
- `Gateway:EditOnSharedHost` allows editing on the admin page without a host name of its own, for a trial on the Free plan. It's off by default, and the page shows a warning while it's on.
- The admin page has a light theme. It follows the computer's setting until you choose one with the button.
- A logo, and a new look for the admin page, the status page and the error page. The status page says at the top how many backends are healthy.

## [0.1.0] - 2026-12-26

The first version.

**Routing**

- One gateway for dev and QA with the same paths as production: under `/dev` and `/qa`, or on a host name for each.
- `services.json` lists every service once. The route files are for what needs more.
- Redirects, mock responses and response caching per route.
- Part of the traffic can go to a new version of an app.
- A service or route can be turned off with `"Disabled"`, in dev, QA or both. It then answers 503, and its backends get no requests.
- One docs page for all APIs, at `/gateway/docs`. Add `"OpenApi"` with the path of its document to a service. Outside Development, turn it on with `Gateway:ShowDocs`.

**Reliability**

- Requests are spread over several backends. One that doesn't answer is skipped for a while.
- Sticky sessions and health checks per app.
- A failed request gets a readable page with a reference that is also in the log.

**Security**

- Checks of sign-in tokens, and API keys with limits per client. Both are off until a route needs them.
- CORS rules per route, answered by the gateway.
- Backends with a private or local address are refused unless they're allowed.
- Only known proxies may say what the client's address is.
- A transform can name a secret, such as `{secret:ShopKey}`, instead of holding it. The value comes from the app setting `Secrets__ShopKey`.
- An optional web application firewall for Docker: Coraza with the OWASP Core Rule Set (`docker/firewall.yaml`).

**Admin page**

- `/gateway/admin` shows services, routes, API clients, traffic and versions. It needs a key and can have a host name of its own.
- Services and routes can be changed on the page: check them, publish them as a new version, and go back to an older one. That needs a host name for the page (`Gateway:AdminHost`) and a folder for the versions (`Gateway:RoutesFolder`).
- A list of the most recent requests, with filters, shows why a call failed. Queries, headers and IP addresses are never kept.
- An audit log shows who published or chose a version, when, and what is different. It's in the folder of the versions. An admin key can have a name for it, such as `Gateway__AdminKeys__anna`.
- Backups: download a published version as one file, and restore all of it or single files, with a preview of every changed line. Values that may be secrets are left out. The commands `backup-routes` and `publish-routes` do the same.

**Operations**

- The configuration is checked at the start and with every change. A bad change is refused, and the last good one stays in use.
- Routes can be published as versions, changed without a restart and rolled back.
- `/gateway/status` shows the backends, routes and the traffic of the last 15 minutes. Application Insights is supported.
- Runs on Azure App Service, also on the Free tier, or in Docker with Caddy.
- A Bicep template (`infra/main.bicep`) for the web app, its plan, its settings and the right to read a Key Vault.
