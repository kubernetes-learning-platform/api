# AGENTS.md: api

Instructions for AI coding agents working in this repository. `CLAUDE.md` is a symlink to this file, so Claude Code reads the same instructions.

## What this repo is

The ASP.NET Core backend (.NET 10) of kubernetes-learning-platform, a live Kubernetes lab with an optional AI helper. It is the only service the browser talks to. It handles auth, sessions, scenarios and the session event log, and relays between the browser and the learner's sandbox. It does not run Kubernetes.

| Project | What it is | Owner |
|---|---|---|
| `KubernetesLearning.Api` | Auth, sessions, the WebSocket gateway, persistence, the work queue | Angela and Matea, by feature |
| `KubernetesLearning.Scenarios` | Scenario catalog, runner and checks. No LLM dependency | Filip |
| `KubernetesLearning.Agent` | The optional helper: LLM loop, typed tools, token budget | Filip |

Entry points: 4 controllers (`Auth`, `Sessions`, `Scenarios`, `Events`), the WebSocket endpoint `/ws/sessions/{id}` with binary Protobuf `ClientMessage` / `ServerMessage`, and `/healthz`. Postgres through EF Core and Npgsql. RabbitMQ only for sandbox start and teardown.

- **Owners:** Angela and Matea, who split `api` and `web` by feature. Filip owns `src/KubernetesLearning.Agent/`, `src/KubernetesLearning.Scenarios/` and `scenarios/`. Say so when a change touches them.
- **Status:** in progress. Setup (api#6), name-only sign-in (api#7), sessions with `FakeProvisioner` (api#8), the session socket on `FakeSandboxSession` (api#9) and the event log with replay and `Resync` (api#10), sign-in with GitHub and Google (api#22), everything closed by default (api#23), the queue and boot stages on the fake (api#24), and the terminal relay on the fake (api#25) are in; scenarios are not. There are no tests yet.
- **Design:** `README.md` here, and ARCHITECTURE §4.1 and §6 in the `docs` repo. Where they disagree, the `docs` repo wins.

## Layout

```
api/
├── src/
│   ├── KubernetesLearning.Api/        # Abstractions/, Models/, Extensions/; Controllers/, Realtime/, Sessions/, Provisioning/, Auth/, Persistence/, Formatting/, Errors/
│   ├── KubernetesLearning.Scenarios/  # ScenarioCatalog, ScenarioDefinition, ScenarioRunner
│   └── KubernetesLearning.Agent/      # AgentRunner, Llm/, Tools/, Budget/, Prompts/
├── scenarios/                         # the first scenario, until the `scenarios` repo exists
├── tests/                             # later: Api.Tests, Scenarios.Tests, Agent.Tests
├── KubernetesLearning.Api.slnx
├── global.json                        # SDK 10.0
├── nuget.config                       # nuget.org, plus GitHub Packages for KubernetesLearning.*
├── Directory.Packages.props           # package versions, including KubernetesLearning.Contracts
├── Directory.Build.props              # copy from platform/lint, like .editorconfig; .lint-sync records the commit
├── compose.yaml                       # local dev only: includes platform's dev Compose (Postgres, RabbitMQ, Caddy)
├── Dockerfile                         # SDK build, chiseled ASP.NET runtime, port 8080
└── .github/                           # CODEOWNERS, workflows/: ci.yml, pr.yml, images.yml, and contracts-bump.yml, sandbox-client-bump.yml and lint-sync.yml for the update bot
```

Scripts, when there are any, go in `scripts/`.

## Build and check

The solution is `KubernetesLearning.Api.slnx`, with SDK 10.0 pinned in `global.json`. Project references go `Api → Scenarios`, `Api → Agent` and `Agent → Scenarios`, never the other way. There are no tests yet. Before saying a change is done, run what CI runs:

- `dotnet format --verify-no-changes`
- `dotnet build -c Release`
- `../platform/lint/sync.sh --check .`, with `platform` at the commit in `.lint-sync`

`dotnet run --project src/KubernetesLearning.Api` listens on `http://localhost:5149`, set in `Properties/launchSettings.json`, which only `dotnet run` and IDEs read. The container listens on 8080. CI (`.github/workflows/ci.yml`) reports `CI / .NET` and `pr.yml` reports `PR / Title` on PRs; the `main` ruleset requires `.NET` and `Title`. The image is built and pushed to GHCR only on merges to `main` (platform#19, not set up yet), and the deploy smoke-tests `/healthz` on the stack (platform#15). `docker build --secret id=github-packages-token,env=GITHUB_PACKAGES_TOKEN --tag api .` builds it locally; the Dockerfile copies all of `src/`, so a new project needs no Dockerfile change. Local development needs no sandbox: `docker compose up -d --wait` here starts Postgres, RabbitMQ and Caddy through `compose.yaml`, which includes `../platform/dev/docker-compose.dev.yml` (so `platform` is cloned next to this repo) and is the same stack `web` starts; it's for local dev only, not the deploy format. Run api with `Sandbox__Mode=Fake`, and open `http://localhost:8080`, where Caddy serves `web` and `api` on one origin. Restoring needs `GITHUB_PACKAGES_TOKEN`, because GitHub Packages wants a token even for public packages: `gh auth refresh --hostname github.com --scopes read:packages` once, then `export GITHUB_PACKAGES_TOKEN="$(gh auth token)"`. `nuget.config` maps `KubernetesLearning.*` to GitHub Packages and everything else to nuget.org. CI passes its `GITHUB_TOKEN`, so every workflow job that restores grants `packages: read`.

**Lint configs.** `.editorconfig`, `Directory.Build.props` and `.lint-sync` are copies from `platform/lint/`: every warning is an error, `AnalysisLevel=latest-recommended`, and code style is enforced on build and by `dotnet format`. Don't edit them here; change `platform/lint/` instead, and CI fails a hand edit. Build settings for this repo go in the `.csproj` files or a nested `Directory.Build.props` that imports the root one. They were made with `lint/sync.sh --dotnet`. Projects fresh from `dotnet new` don't pass as generated: run `dotnet format` once, because the templates ship CRLF line endings and a byte order mark, then seal the template's types and add their access modifiers.

## Code rules

- **Persist, then broadcast.** Every `ServerMessage` gets the next per-session `seq` and is written to `session_events` before it is sent. `session_events` is append-only, and each row holds the serialized `ServerMessage`, so replay sends exactly what the browser saw live. After a restart, `seq` carries on from the log. Terminal output is batched before writing.
- **`seq` 0 is for one socket.** A socket's first `SessionStatus`, and replies to that socket such as `Error`, have `seq` 0: they aren't numbered, stored or sent to other sockets. Only the socket's send loop writes to it, and only its receive loop reads from it, which is all a WebSocket allows at once.
- **Live sessions are in memory.** `SessionRegistry` holds the `LiveSession` of every active session that has had a socket or has started booting, so api runs as one instance. A session that ends while its `LiveSession` is opening is ended again, which closes what just opened.
- **A message that can't be stored isn't sent.** `EventFanout` numbers, stores and queues each message under one lock, so a failed write uses no `seq` and the log never has a gap. Replay and `Resync` read from `EventStore`, then the queue, skipping what the log already sent. A socket whose log read fails closes with 1011 rather than miss messages. After failed writes, `LiveSession` asks the sandbox for a fresh snapshot, because the sockets' topology is behind. Ending a session closes its sockets even when the last status can't be stored.
- **The learner drives.** Terminal input and `ApplyManifest` are accepted by default and refused only while the helper is acting. A helper turn only starts from a learner's message or answer.
- **The terminal.** A session has one shell, held by `LiveSession` next to the sandbox and shared by every socket. Input and resizes take `LiveSession`'s lifecycle lock, so they can't race `GoLiveAsync`, `EndAsync` or each other, and they return the `Error` to send back, or null. The shell opens on the first `TerminalResize` after the session goes live, because the browser knows the size and `OpenTerminalAsync` needs one; it reopens at the last size on the next input or resize after the shell exits. Input and resizes get a retryable `UNAVAILABLE` until the session is live, also while the cluster boots with the sandbox already attached, and while the link is reconnecting, so keystrokes aren't queued for a shell that may be gone. Output goes through a bounded channel to `EventFanout.RelayTerminalOutputAsync`, which waits 50 ms after the first chunk and stores up to 32 KiB as one `TerminalOutput` with actor `LEARNER`: the sandbox sends a chunk per echoed keystroke, and a row each would flood `session_events`. When the channel is full, reading the shell's output waits, which is the only back-pressure, so no buffer grows without limit. A batch that can't be stored is logged and dropped, and the relay carries on. A socket's catch-up starts at the latest snapshot, which can come after the terminal's recent output, so it first sends the last 200 `TerminalOutput` rows from before it (`EventStore.ReadTerminalHistoryAsync`); they're older, so `seq` still only goes up.
- **Scenarios need no LLM.** `KubernetesLearning.Scenarios` never depends on the Agent or an LLM. Checks, hints and reset work with the helper off.
- **The helper can't fake state.** The browser's topology comes only from the sandbox's snapshot and diff stream. The helper emits `ViewIntent`s, never topology.
- **Agent boundaries.** `KubernetesLearning.Agent` has no ASP.NET Core or EF Core dependency. It talks to api through `IAgentEventSink` and to the sandbox through `ISandboxSession`.
- **Secrets.** The LLM API key lives only in api config. It is never logged, returned to clients or sent to a sandbox.
- **Limits.** One active session per user, one scenario per session, a per-session token budget, a global limit on concurrent helper turns, and an idle reaper.
- **Work queue.** Publish with confirms and return "try again" when the broker is unreachable. Handle redelivered results and dead letters. Only start and teardown use the queue.
- **Sandbox link drops.** `envmgr` can restart. A dropped `Connect` stream sets `SessionStatus{reconnecting}`, fails in-flight tool calls with a retryable error, and redials with backoff and jitter. The fresh snapshot after reattach replaces `TopologyCache`.
- **Async.** No sync-over-async, `CancellationToken`s passed through, no unbounded per-connection buffers, WebSocket close handled.
- **Schema changes** come with an EF Core migration. `ConnectionStrings__Db` is required at startup. Pending migrations run at startup in Development; a deployed site runs the image with the one argument `migrate` first, in the chart's init container. The old `api` can end up on the new schema after a rollback, so only remove or rename something once no running version uses it. `dotnet ef` starts the app, so it needs the variable set too. Migrations go in `Persistence/Migrations/`, which a nested `.editorconfig` marks as generated code; don't hand-edit them. Map tables and columns to snake_case in `AppDbContext`.
- **Sign-in.** Controllers get the account from the cookie (`ClaimTypes.NameIdentifier` is the user id) and need no `[Authorize]`: a fallback policy closes every request, and answers 401 with an `Error` body. `[AllowAnonymous]` opens an endpoint, and only the sign-in plan's §7 may have it; ask Filip before adding one. A change must come from the app's own `Origin` (`UseSameOriginRule`); never add a CORS policy. Trust forwarded headers only through `AddTrustedProxy`. A cookie whose account no longer exists is signed out and answers 401. GitHub and Google go through `ExternalSignIn`, one path for both, and the name-only login through `IAuthProvider`, which is mapped only in Development. Both end in `Accounts`. Only an address the provider says is verified may count, checked by us and never taken from a profile, and it must be in `Auth__AllowedEmails`; a refusal stores nothing. The cookie holds the user's ID, name and email, never a provider token, and ends 14 days after the sign-in whatever happens (`AuthCookie.Lifetime`): the time is in its own properties, because renewing it resets `IssuedUtc`. Any new `next` or redirect target must stay on this site.
- **Sessions.** Every session query filters by the signed-in user, and someone else's session answers 404, not 403. The one-active-session rule lives in the partial unique index `ux_sessions_one_active_per_user`, not in a check before the insert, so simultaneous starts stay safe. State changes use a conditional update (`WHERE status = <expected>`), so a session ended meanwhile stays ended. Sandboxes come only through `ISandboxProvisioner`.
- **The fake queue.** `FakeProvisioner` admits sessions under one lock, so two starts or ends at once can't both take the last slot, and sends the queued sessions their places under it too, so an older place is never sent after a newer one. Places are counted in Postgres (`QueuePositions`), never kept in memory, so they're right after a restart and for sessions with no socket. `LiveSession` sends a place only when it changed. A queued session's first socket looks its place up after `SessionRegistry` has registered its `LiveSession`, so an admission meanwhile either reaches that `LiveSession` or happened before the look-up; a session admitted before it opened shows `WAITING_FOR_SANDBOX`. The starting steps come from the sandbox's `ClusterStatus` while `LiveSession` waits for `READY`, and only then does `FakeProvisioner` mark the session `live`, so Postgres moves the state and `LiveSession` only reports it. Link changes are ignored until the cluster is ready, because `RECONNECTING` and `LIVE` mean nothing while it boots. A status that can't be stored is logged and the boot carries on, as the pump does.
- **REST bodies and errors.** Controllers take and return `rest.proto` messages; `ProtoJsonInputFormatter` and `ProtoJsonOutputFormatter` in `Formatting/` handle the proto3 JSON. A failed request returns `Error` as its body: return `ApiErrors.Result(...)` from a controller, never `ProblemDetails`. Model-binding failures, empty error responses and unhandled exceptions become `Error` on their own. `/healthz` includes a database check.
- **Types and config.** Message types come from the `KubernetesLearning.Contracts` package, never hand-written DTOs. The sandbox is reached only through `ISandboxSession`. Config is env vars only; `README.md` lists them.
- **Errors.** An unhandled error in an HTTP request becomes a 500 in `ApiErrors`, so controllers and services don't catch. An error nothing handles, such as a missing setting at startup, ends `api` with exit code 1 through the handler at the top of `Program.cs`. Keep it: without it .NET aborts itself, and as a container's first process that doesn't end it on arm64, so it spins at full CPU instead of restarting. Elsewhere, a failure that's expected, such as a closed socket or a cancelled wait, goes through `Attempt` (`Errors/`), which names the exceptions it expects and hands them back as a value; anything else still throws. A `catch` is only for code that undoes something and rethrows, as in `LiveSession.OpenAsync`. `sandbox` has the same helper and rule.
- **No comments in code.** Hand-written C# has no comments, `///` doc comments included. Anything a reader needs that the names can't say, such as why a check exists, goes in this file instead, or in `README.md` when it describes behavior. Controller actions get a short `[EndpointSummary("...")]`. gRPC methods are documented by their `rpc` comments in `contracts`' `.proto` files, which the generated base classes carry. Generated code, such as the EF migrations, is left as generated.
- **Field names.** Private fields are camelCase with no `_` prefix, from the shared `.editorconfig`. Use `this.` only where a parameter has the same name.
- **Folders (Filip, 2026-12-12).** Inside every project, interfaces go in `Abstractions/`, data types (records, enums, event args, results and EF entities) in `Models/`, exceptions in `Exceptions/` and extension-method classes in `Extensions/`, all at the project's root. Everything else lives in a feature folder, such as `Auth/`, `Sessions/` or `Realtime/`. A feature class that also has an `Add…`, `Use…` or `Map…` extension method, such as `ApiErrors` or `SessionSocketEndpoint`, stays in its feature folder; `Extensions/` is for classes that only hold extension methods. One type per file, named after the type. A type's namespace is the project plus its feature (`KubernetesLearning.Api.Realtime`); the four kind folders never appear in a namespace, so moving a type into one changes no `using`. The EF entities keep `KubernetesLearning.Api.Persistence.Entities`, because the migrations and the model snapshot refer to them by that namespace. Nothing enforces it in CI, so keep to it by hand and in review.

## Releases and dependencies

- A merge to `main` publishes the `api` image to GHCR, tagged with the commit SHA: `.github/workflows/images.yml` calls `platform`'s `container-publish.yml`. The image is public, so nothing secret may end up in it; the package token reaches the build only as a build secret. Then `platform`'s `stack-updated.yml` has `infra` deploy it to `hetzner`.
- New `contracts` versions arrive as bot commits, `build: bump contracts to X.Y.Z`, from `.github/workflows/contracts-bump.yml`, which calls `platform`'s update bot on `repository_dispatch`. The bot runs `platform`'s `dotnet-ci` on the commit before it pushes to `main`. If that fails, it opens a PR here instead; fix the code in that PR.
- New lint configs arrive the same way, as `chore: sync lint configs` from `.github/workflows/lint-sync.yml` after a change to `platform/lint/`. If the new rules break the build, the bot opens a PR instead; fix the code in that PR.
- **Dependabot** (`.github/dependabot.yml`, platform#22) proposes third-party updates weekly, one grouped PR per ecosystem: GitHub Actions as `ci: bump …` and NuGet as `build: bump …`, so neither publishes a release. It ignores `KubernetesLearning.*`, which the update bot handles, and major versions of `Microsoft.*` and `Npgsql*`, which follow the .NET 10 SDK. It reads GitHub Packages through the same Manage Actions access grants as CI.
- New `SandboxClient` versions arrive the same way, as `build: bump sandbox-client to X.Y.Z` from `.github/workflows/sandbox-client-bump.yml` after every `sandbox` release.
- `KubernetesLearning.Contracts` and `KubernetesLearning.SandboxClient` are pinned once, each on one line in `Directory.Packages.props` (Central Package Management), and every project references them without a version, so the bot can find and bump them. New packages get their version there too. See `platform`'s README, Update bot.

## Commits, branches and PRs

- **Always ask the user before creating a branch, committing or pushing.** Show the commit message when you ask.
- **Commits:** Conventional Commits only, one line: `type: short description`, lowercase, no trailing period. No body. No `Co-Authored-By` or any other attribution.
- **Types:** `feat`, `fix`, `docs`, `refactor`, `perf`, `test`, `build`, `ci`, `chore`, `revert`, `style`. Add `!` for a breaking change.
- **Branches:** use the name in the `Branch:` line of the issue being worked on. Don't make one up. `gh issue develop <number> --name <branch> --checkout` creates it linked to the issue.
- **Where changes land:** every change goes through a PR from the issue's branch. README, `AGENTS.md` and other doc updates go in the PR of the feature they describe, not in separate commits. When a change in another repo makes this repo's docs wrong, fix them in a small `docs:` PR here. Only the `docs` repo commits straight to `main`.
- **PRs:** the title follows the commit format, at most 72 characters; it becomes the squash commit on `main`. The description is one or two plain sentences, plus `Closes #<number>`. Merging needs one approval from someone other than the author, and the branch must be up to date with `main`. Filip is requested as reviewer on every PR (`.github/CODEOWNERS`), and the author is assigned automatically. Only Filip merges.
- **Public repo:** everything committed is public at once. Never commit secrets, real `.env` files or personal data; push protection only catches known token formats.

## Keep docs in sync

When a change touches this repo's design, layout, commands or conventions, update `AGENTS.md`, `README.md` and `.github/copilot-instructions.md` in the same change. If it changes a design fact, update ARCHITECTURE §4.1 in the `docs` repo too, and mention it to the user.

## Writing style

Plain, professional wording in docs. No emoji, no marketing tone. Files are UTF-8 with LF line endings, following `.editorconfig`.
