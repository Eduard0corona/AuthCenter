# Landing and SDK Hosting Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** Serve a customer landing page at `/`, a developer page at `/desarrolladores` and both SDK packages from AuthCenter.

**Architecture:** Static files in `wwwroot`, two routes, and one generated document (the NuGet service index). Package files are committed once per version.

**Tech Stack:** ASP.NET Core 10, plain HTML/CSS/JS, xUnit, Playwright.

**Spec:** docs/superpowers/specs/2026-12-26-landing-and-sdk-hosting-design.md

## Global Constraints

- Copy in Spanish; only features that exist; contact `hola@eduardocorona.org`.
- CSP `default-src 'self'`: no inline script or style, no external host.
- A published package file never changes.

## Review Focus

- NuGet lowercases IDs: the flat container path must be lowercase.
- `.nupkg` has no default MIME type: the static file middleware answers 404 without one.
- `HEAD` and unknown versions: 404, never the landing page.
- A signed-in application redirecting to `/` after logout must still get a page.
- Without JavaScript the page keeps its content, and shows no dead buttons.

### Task 1: Host the packages

**Files:** `src/AuthCenter.Api/Extensions/SdkFeed.cs`, `Program.cs`, `wwwroot/sdk/**`, `scripts/release-sdk.sh`, `.gitignore`, SDK READMEs; test `tests/AuthCenter.IntegrationTests/PublicSiteTests.cs`

**Produces:** `/sdk/nuget/index.json`, `/sdk/nuget/flat/authcenter.client/{index.json,<v>/authcenter.client.<v>.nupkg}`, `/sdk/npm/authcenter-client-<v>.tgz`; `SdkFeed.MapSdkFeed(IEndpointRouteBuilder, string publicOrigin)`, `SdkFeed.ContentTypes`, `SdkFeed.CacheControl(PathString)`

- [ ] Failing tests: the index names an absolute `PackageBaseAddress/3.0.0`; every listed version downloads with its immutable cache header; an unknown version is 404
- [ ] Update the SDK READMEs (they travel in the packages), then the release script; build 1.1.0 with it
- [ ] Implement, run the tests, commit

### Task 2: Pages

**Files:** `wwwroot/{index,desarrolladores}.html`, `wwwroot/assets/site.{css,js}`, `wwwroot/assets/fonts/`, `wwwroot/assets/site/`, `Program.cs`

- [ ] Failing tests: both pages are HTML with the CSP; the hashes, sizes and version on the developer page match the hosted files
- [ ] Implement, take the product captures, check at 390, 768 and 1440 px, commit

### Task 3: End to end, deployment and documentation

**Files:** `tests/AuthCenter.HostedUi.Tests/e2e/site.spec.mjs`, `.github/workflows/ci.yml`, `README.md`, `docs/integration-quickstarts.md`, `docs/operations/OWNER-ACTIONS.md`, `REMEDIACION-INTEGRACION-FEDERACION.md`, `OKTA-LEVEL-ROADMAP.md`

- [ ] e2e: doors open and close, copy buttons, no-JS, no horizontal scroll, axe, and a real `dotnet restore` and `npm install` with the commands of the page
- [ ] The deployment checks the pages and compares every package with the published file
- [ ] Documentation gives the commands that work; OPS-14 is postponed
- [ ] Full suites, commit, pull request
