# api

> **The ASP.NET Core backend (.NET 10):** auth, sessions, the WebSocket gateway, the session event log, scenarios, and the optional AI helper.

Part of [kubernetes-learning-platform](https://github.com/kubernetes-learning-platform/docs), a live Kubernetes lab with an optional AI helper. The [docs repository](https://github.com/kubernetes-learning-platform/docs) describes the overall system.

**Owners:** Angela and Matea, by feature (the Agent library and `scenarios/`: Filip) · **Status:** in progress. Sign-in, sessions with a queue and boot stages, the session socket and the event log work on a fake sandbox, and sessions end on their own when idle or past their lifetime. Real mode asks `envmgr` for sandboxes through RabbitMQ and runs the session on the real sandbox, terminal included. Scenarios are loaded and listed, but a session doesn't run its scenario yet, and there are no tests yet.

---

## Overview

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/api-dark.svg">
  <img src="assets/api-light.svg" width="100%" alt="Inside the api process. The browser calls the controllers over REST and the socket over WebSocket. The socket hands messages to a LiveSession, which uses the Scenarios library, the Agent library and SandboxClient. Events go to EventFanout, which appends them to Postgres and then sends them back out through the socket. The Provisioner publishes start and teardown requests to RabbitMQ, the Agent calls the LLM API, and SandboxClient talks gRPC to envmgr.">
</picture>

`api` is the backend, and the only service the browser talks to. It handles sign-in, sessions, scenarios and the session event log. It doesn't run Kubernetes: each cluster runs in its own sandbox, which `envmgr` manages. `api` relays between the browser and that sandbox, and records the session as it goes.

It's one process, built from three projects:

- **`KubernetesLearning.Api`**: sign-in, sessions, the WebSocket endpoint, persistence and the work queue.
- **`KubernetesLearning.Scenarios`**: runs scenarios. It applies each step, runs the checks that decide whether the step is complete, and resets a step on request. It has no LLM dependency.
- **`KubernetesLearning.Agent`**: the optional helper. It sends the learner's request to an LLM and runs the typed tools the LLM calls. The LLM API key stays in this process.

| Component | Responsibility |
|---|---|
| **Controllers** | REST endpoints: sign in, start and end sessions, list scenarios, page through the event log |
| **Socket** | The WebSocket for one session. Takes in terminal input and chat, and sends out terminal output, cluster changes and the helper's replies |
| **LiveSession** | In-memory state for one running session: the sandbox connection, the scenario runner and, when used, the helper |
| **EventFanout** | Assigns each outgoing message the next sequence number, stores it in Postgres, then sends it to the browser |
| **Provisioner** | Asks for a sandbox, and later for its deletion, through the RabbitMQ work queue |
| **SandboxClient** | The library from `sandbox` that talks to `envmgr`. `api` uses only its `ISandboxSession` interface |

### Message flow

1. The browser sends `TerminalInput` over the socket.
2. The `LiveSession` forwards it through `SandboxClient` to the shell in the sandbox.
3. The shell's output comes back the same way.
4. `EventFanout` assigns it a sequence number, appends it to the event log, and sends it to every browser connected to the session.

Storing each message before sending it is what makes reconnecting and replay work. A browser that reconnects catches up from the log, and replay reads the same log from the beginning.

## REST controllers

| Controller | Routes | Purpose |
|---|---|---|
| `AuthController` | `GET /api/auth/methods` · `GET /api/auth/login/{provider}` · `POST /api/auth/login` · `POST /api/auth/logout` · `GET /api/auth/me` | Sign-in with GitHub or Google on the deployed site, and with a name only in local development ([Sign-in](#sign-in)). The providers' return addresses, `/api/auth/callback/github` and `/api/auth/callback/google`, belong to their handlers, not to the controller. |
| `SessionsController` | `POST /api/sessions` · `GET /api/sessions` · `GET /api/sessions/{id}` · `DELETE /api/sessions/{id}` | Start, list, inspect and end sessions. A start takes an optional `scenarioId`; without one you get a blank cluster. One active session per user, and one scenario per session. |
| `ScenariosController` | `GET /api/scenarios` · `GET /api/scenarios/{id}` | The scenario catalog for the home screen, easiest first. Goals and hint counts are included. Every scenario is `NOT_STARTED` until this account's progress is stored (api#46). Hint text arrives over the socket, and the `helper` notes and `solution` are never sent. |
| `EventsController` | `GET /api/sessions/{id}/events?afterSeq=&limit=` | Event log pages for the timeline and replay, as protobuf `EventBatch`. |

Request and response bodies are Protobuf messages from [`contracts`](https://github.com/kubernetes-learning-platform/contracts) (`rest.proto`), serialized as proto3 JSON by `ProtoJsonInputFormatter` and `ProtoJsonOutputFormatter`. Unknown fields in a request are ignored. A failed request returns `Error` from `common.proto` as its body, whether a controller, model binding, routing or an unhandled exception produced it; controllers build one with `ApiErrors.Result`. Health check: `/healthz`, which also checks the database and returns 503 while Postgres is unreachable.

### Sign-in

`Auth__Methods` picks the ways to sign in, and `GET /api/auth/methods` tells the login page which ones this environment has ([sign-in plan](https://github.com/kubernetes-learning-platform/docs/blob/main/plans/sign-in.md)).

**GitHub and Google**, for the deployed site:

1. `GET /api/auth/login/github?next=/session/…` (or `google`) sends the browser to the provider. `next` is where it lands afterwards; anything but a path on this site becomes `/`.
2. The provider sends it back to `/api/auth/callback/github` (or `google`), and `api` asks the provider for the account's email addresses.
3. Only addresses that the provider has **verified** count, and one of them must be in `Auth__AllowedEmails`. Otherwise the browser goes to `/login?error=not_allowed`, and nothing is stored.
4. `api` sets the cookie and sends the browser to `next`. A sign-in that's cancelled, forged or broken goes to `/login?error=failed`.

- **`next` survives a refusal:** it goes back to the login page as `&next=…`, so trying again still lands where the learner was headed.
- **One account per email.** The same address through GitHub and Google reaches the same account. A login that's already known keeps its account when its address changes to another listed one, unless that address has its own account, which then wins.
- **GitHub's email list is read by `api` itself** (`ExternalSignIn`), because the GitHub package takes the profile's address without checking that it's verified.
- The account's name comes from the provider at the first sign-in, cut to 40 characters.

**A name only**, for local development. `POST /api/auth/login` takes `LoginRequest{display_name}`, finds or creates the account and returns `User`. The route doesn't exist outside Development, or when `Auth__Methods` leaves out `name`.

- The name is trimmed and must be 1–40 characters with no control characters; otherwise the response is 400 with `Error{INVALID_ARGUMENT}`.
- Names match without case, so "Alice", "alice " and "ALICE" are one account. The account keeps the spelling of its first sign-in.

`Accounts` finds or creates the account for both, one sign-in at a time under a Postgres advisory lock, so two at once get the same account.

The account is kept in the `kubelab_auth` cookie: `HttpOnly`, `SameSite=Lax`, `Secure` outside Development (local dev runs on plain HTTP), with a sliding expiry of 7 days. However much it's used, it stops working 14 days after the sign-in. It's encrypted, so only `api` can read it, and it holds the user's ID, display name and email, and nothing else from the provider. Its encryption keys are stored in `data_protection_keys`, so a restart doesn't sign anyone out. `GET /api/auth/me` returns `User`, or 401 with `Error{FORBIDDEN}` when nobody is signed in. `POST /api/auth/logout` deletes the cookie and returns 204.

In local development, anyone who types a name gets that account.

### What's closed

- **Everything, unless it's marked open.** A fallback policy needs a signed-in user for every request, so a new endpoint is closed without anyone remembering, and a stranger gets 401 even for a path that doesn't exist. Open are `GET /api/auth/methods`, `GET /api/auth/login/{provider}`, the two callbacks, `/healthz`, and the name login in Development.
- **The list is checked on every request,** from the email in the cookie and with no database query. Someone taken off `Auth__AllowedEmails` gets 401 at their next request after the deploy, and their cookie is deleted. A name-only cookie counts only where the name login exists.
- **Changes come from the app's own address.** A request other than `GET`, `HEAD` or `OPTIONS` whose `Origin` isn't this host gets 403, and so does a WebSocket upgrade. `SameSite=Lax` alone would let another site under `filipnikolov.dev` through, because browsers count it as the same site. There's no CORS policy: the app and `api` share one address, and a policy would only let other sites in.
- **Sign-in attempts are limited** to 30 a minute per client address, counting the provider start and the callback, so about 15 sign-ins. An IPv6 client counts by its /64 network. Over the limit is 429 with `Retry-After`.
- **Behind a proxy,** `api` takes the client's address and `https` from `X-Forwarded-For` and `X-Forwarded-Proto`, but only when the request comes from this machine or from `Proxy__TrustedNetworks`. Without it, GitHub and Google get an `http://` return address and refuse it. `X-Forwarded-Host` is never read, because Traefik and Caddy keep the real `Host`.
- **Outside Development, api won't start** with the name login on, with no provider, or with an empty list.

### Sessions

Every `/api/sessions` route needs a signed-in user and only sees that user's sessions; anyone else's session answers 404.

- `POST /api/sessions` with no body, `{}` or no `scenario_id` starts a blank cluster and returns 201 with `Session`. With the `scenario_id` of a scenario in the catalog the session keeps that id, but still gets a blank cluster until the runner is in (api#47). An unknown one returns 404 with `Error{NOT_FOUND}`.
- A user has at most one active session (`queued`, `starting`, `live` or `reconnecting`), enforced by a partial unique index, so even simultaneous starts get one session. Another start returns 409 with `Error{CONFLICT}`. In Real mode, a start that RabbitMQ doesn't take returns 503 with `Error{UNAVAILABLE}`, retryable, and stores nothing.
- `GET /api/sessions` returns `ListSessionsResponse`, newest first. `GET /api/sessions/{id}` returns one `Session`.
- `DELETE /api/sessions/{id}` ends the session with end reason `learner` and returns it. Ending an ended session changes nothing.
- **Sessions end on their own.** `IdleReaper` checks every 30 seconds. A live session with no `TerminalInput` for `Session__IdleMinutes` (30 by default) ends with end reason `idle`, and one live for longer than `Session__MaxLifetime` (3 hours by default) ends with `max_lifetime`. Both clocks start when the session goes live; input counts even when it's refused, such as while reconnecting. The last input is saved as `last_input_at`, so a restart doesn't reset the idle clock. Every end, by the learner or on its own, tears the sandbox down.
- **Old events are deleted.** `EventCleanup` runs when api starts and every 6 hours after that. It deletes the events of sessions that ended or failed more than `Session__KeepEventsDays` ago; the session itself stays. So a session that should still replay after that, such as a recording for a demo, has to be kept somewhere else first.

`ISandboxProvisioner` gets the sandbox. With `Sandbox__Mode=Fake`, `FakeProvisioner` plays a queue and a boot:

- **The queue.** At most `Sandbox__FakeCapacity` sessions are `starting`, `live` or `reconnecting` at once; with no capacity set, every session starts at once. A session over it stays `queued`, and its `SessionStatus` carries `queue_position`, the number of `queued` sessions created before it, counted in Postgres. When a session ends, queued or not, the oldest queued sessions start until the capacity is full again, and every queued session whose place changed gets a new `SessionStatus{QUEUED}`.
- **The boot.** A session that starts gets `SessionStatus{STARTING}` with `WAITING_FOR_SANDBOX`. About two seconds later its `LiveSession` opens a `FakeSandboxSession` and sends `CONNECTING`, and each `ClusterStatus` the fake sends during its boot (about six seconds) becomes a step: `BOOTING` is `CREATING_NODES`, `NODES_UP` is `STARTING_CONTROL_PLANE`, and `CONTROL_PLANE_READY` is `JOINING_WORKERS`. At `READY` the session goes `live`, with the cluster's first snapshot already sent.
- **After a restart.** Sessions a restart left `starting` boot again, and queued sessions start as the capacity allows.

With `Sandbox__Mode=Real`, `RabbitMqProvisioner` asks `envmgr` for the sandbox through RabbitMQ, as [Starting a sandbox](#starting-a-sandbox) describes. In both modes, `SessionBoot` boots a session once it's `starting`:

- **The boot on the real sandbox.** `LiveSession` opens `Connect` to the session's `sandbox_host` through `SandboxClient`'s `SandboxSession`. The harness's `ClusterStatus` phases become the same steps as on the fake, and the session goes `live` at `READY`, once the first `TopologySnapshot` is sent.
- **A boot that fails.** `FAILED` from the harness fails the session with its message, such as "w2 did not join the cluster in time". A session that isn't live 10 minutes after `CONNECTING`, such as one whose `envmgr` never answers, fails with "Your cluster didn't start in time." That's twice the harness's own 5-minute limit, so the harness's message wins when it can send one.
- **A sandbox that's gone.** When `Connect` answers that the sandbox doesn't exist, while starting or live, or for the first socket after an api restart, the session fails with "Your cluster is gone, so this session can't go on." The browser sees `RECONNECTING` for a moment first, because `SandboxClient` reports the drop before it reports the sandbox gone.
- **After a failure.** The session moves to `failed` with the message in `failure_message`, its sandbox gets a teardown (on the fake, its place goes to the next queued session), and every socket gets `SessionStatus{FAILED}` and closes with **1000**.

## WebSocket

`GET /ws/sessions/{id}`: binary frames, each one a `ClientMessage` or `ServerMessage` from `session.proto`.

| Browser → api | api → browser (each with a per-session `seq`) |
|---|---|
| `ChatSend` · `TerminalInput` · `TerminalResize` · `ApplyManifest` · `HelperStop` · `AgentAnswer` · `ScenarioNext` · `StepReset` · `Resync{afterSeq}` | `ChatDelta` · `ChatMessage` · `ToolCallStarted` · `ToolCallFinished` · `AgentQuestion` · `HelperState` · `TopologySnapshot` · `TopologyDiff` · `ClusterEvent` · `ViewIntent` · `FaultMarked` · `FaultReverted` · `TrafficSample` · `ScenarioProgress` · `TerminalOutput` · `SessionStatus` · `Error` |

**Persist, then broadcast.** Every server message is written to the event log before it's sent, with terminal output batched (about 50 ms) first. A browser that reconnects catches up from the log, and replay reads the same log.

**The learner drives.** Terminal input and `ApplyManifest` are accepted by default and refused only while the helper is acting.

### How the socket works today

- **Upgrade.** `Origin`, when there is one, must be this host, or the upgrade gets 403. Browsers always send it, so another site's page can't use our cookie. Without a valid sign-in cookie, the upgrade gets 401. A signed-in user who isn't the session's owner is accepted and closed at once with **1008**, because a browser can't read the status of a refused upgrade.
- **First message.** Every socket starts with the session's current `SessionStatus`, with `seq` 0.
- **`seq`.** Messages for the session get its next `seq`, from 1, and every open socket of the session gets the same messages in the same order. A message with `seq` 0 is for that socket only and isn't part of the sequence: the first status, and replies such as `Error`. `seq` carries on from the event log when api restarts.
- **Heartbeat.** Every 10 seconds each socket gets a `ServerMessage` with `seq` 0 and no body. The WebSocket pings that tell api a connection is dead are invisible to a page, so this is how `web` notices the same after a network change.
- **Queued and starting.** A socket can connect while the session is queued or starting; its first status has the session's place in the queue or its current step, and the changes after that come as numbered `SessionStatus` messages. `SessionRegistry` gives a session its `LiveSession` when its boot reaches `CONNECTING`, or earlier from its first socket, and the sandbox stays attached when it goes live. A session that is already live gets its `LiveSession` from its first socket.
- **What streams.** `LiveSession` turns the sandbox's snapshots, diffs and cluster events into `TopologySnapshot`, `TopologyDiff` and `ClusterEvent` with actor `SYSTEM`, link changes into `SessionStatus{RECONNECTING}` or `SessionStatus{LIVE}`, and the terminal's output into `TerminalOutput` with actor `LEARNER`.
- **The terminal.** A session has one shell, on the workstation, shared by every socket. The first `TerminalResize` after the session goes live opens it at that size, and later ones resize it. `TerminalInput` goes to it as the browser sent it. `EventFanout` collects the shell's output for 50 ms, or up to 32 KiB, and stores and sends it as one `TerminalOutput`, so typing doesn't mean a database row per keystroke. When the shell exits, such as after `exit`, the next input or resize opens a new one at the last size. On the fake, the shell answers a few commands (`help` lists them) and says it's a fake for the rest.
- **Terminal refusals.** Input and resizes get `Error{UNAVAILABLE}`, retryable, while the session isn't live yet or is reconnecting, and input before the first resize gets `Error{NOT_FOUND}`. A refusal from the sandbox, such as a bad size, is passed on as it came.
- **Catching up.** After the first status, a socket gets the session's latest `TopologySnapshot` and everything after it from the event log, then live messages, with no gap or repeat. `TopologyCache` remembers where that snapshot is. Before the snapshot, it gets the last 200 `TerminalOutput` batches from before it, oldest first, so a reload still shows the terminal's recent output; `seq` still only goes up.
- **`Resync{afterSeq}`.** Sends every logged message after `afterSeq`, then carries on live, again with no gap or repeat. A client passes the last `seq` it applied, and should ignore any message whose `seq` isn't above that. `web` doesn't send it, because a new socket catches up by itself.
- **When the log can't be written.** That message isn't sent and doesn't use a `seq`, so the log and the sockets never have a gap. Once writes work again, `LiveSession` asks the sandbox for a fresh snapshot, so the topology catches up. If the log can't be read during a replay, the socket closes with **1011**.
- **After a restart.** A session that is still live gets a new `LiveSession` and sandbox link from its first socket. The sandbox sends a fresh snapshot, and `seq` carries on from the log.
- **From the browser.** `Resync`, `TerminalInput` and `TerminalResize` work. Every other `ClientMessage` gets `Error{UNAVAILABLE}` for now. A frame that isn't a `ClientMessage` gets `Error{INVALID_ARGUMENT}`.
- **Ending.** `DELETE /api/sessions/{id}` stops the sandbox, sends `SessionStatus{ENDED}` with actor `LEARNER`, and closes every socket with **1000**. An idle or expired session ends the same way, with its end reason and actor `SYSTEM`. A socket opened on an ended session gets that status and 1000 straight away.

| Close code | When |
|---|---|
| 1000 | The session ended, or the browser closed |
| 1001 | api is shutting down |
| 1003 | A text frame: frames are binary |
| 1008 | Not signed in, or not the session's owner |
| 1009 | A frame over 64 KiB |
| 1011 | The event log can't be read. Reconnect. |
| 1013 | The browser fell 1,024 messages behind. Reconnect. |

A ping every 20 seconds finds browsers that vanished without closing.

## Starting a sandbox

Starts arrive in bursts and capacity is limited, so requests wait in a RabbitMQ work queue ([ADR 0002](https://github.com/kubernetes-learning-platform/docs/blob/main/adr/0002-learner-driven-scenarios-and-scale-target.md)). Only start and teardown use it; everything live streams directly.

The queue names, their settings and the rules for taking a message are in the docs repo's [work-queue.md](https://github.com/kubernetes-learning-platform/docs/blob/main/plans/work-queue.md), which `envmgr` follows too.

1. `POST /api/sessions` creates a `queued` session and publishes `ProvisionRequest` to `sandbox.provision` with a publisher confirm and `mandatory`, with the session's id as `request_id`. If RabbitMQ can't be reached or doesn't confirm within 10 seconds, the session is deleted again and the request gets 503 with `Error{UNAVAILABLE}`, retryable.
2. The browser sees `SessionStatus{QUEUED}` with its place, counted from the `queued` sessions in Postgres, because RabbitMQ doesn't report it. A session that leaves the queue, by starting, failing or ending, moves the others up.
3. `ProvisionResult` on `sandbox.results` carries the sandbox id and the `envmgr` address. `api` stores them as `sandbox_id` and `sandbox_host`, the session moves to `starting`, and its boot opens `Connect` there.
4. A sandbox for a session that has ended or failed, or a second sandbox for one that has one, gets a `TeardownRequest` at once, so a session ended while it was queued is torn down as soon as its sandbox exists. The same result twice changes nothing.
5. `ProvisionResult.failed`, or a request that RabbitMQ gave up on after four deliveries (`sandbox.provision.dead`), fails a queued session: it moves to `failed` with the message in `failure_message`, and the browser gets `SessionStatus{FAILED}` with it. A teardown RabbitMQ gave up on (`sandbox.teardown.dead`) is logged, and `envmgr`'s `Sandbox__MaxLifetime` removes that sandbox.
6. Ending a session that has a sandbox publishes `TeardownRequest`. While RabbitMQ is down, api tries again every 5 seconds until it's sent; if api stops first, `envmgr`'s lifetime limit is the backstop.

- **Connecting.** api starts without RabbitMQ and tries to connect every 5 seconds until it can, because `RabbitMQ.Client` only recovers a connection that once worked. Then it declares all five queues and consumes `sandbox.results` and both dead-letter queues. After a drop, the client reconnects by itself.
- **Results aren't lost.** A result that can't be handled because Postgres is down stays unacked and is tried again every 5 seconds. A message that can't be parsed is rejected and dropped, and logged.

`ISandboxProvisioner` hides all of this, so `Sandbox__Mode=Fake` needs no broker.

## Sandbox link

`api` runs in the stack on `hetzner`, and `envmgr` runs as a systemd service on `oracle` ([ADR 0006](https://github.com/kubernetes-learning-platform/docs/blob/main/adr/0006-staging-and-infra-as-code.md)). They talk gRPC over Tailscale, and `envmgr` can restart, so the link can drop.

When the `Connect` stream for a session breaks:
1. The session goes `SessionStatus{reconnecting}`, and the browser shows it.
2. In-flight agent tool calls fail with a retryable error, so the agent can retry instead of hanging.
3. `SandboxClient` redials with backoff and jitter, because every session reconnects at once. The sandbox keeps running the whole time.
4. On reattach, `envmgr` asks the harness for a fresh `TopologySnapshot`, which replaces `TopologyCache`, and the session is live again.

Replays and the scenarios' recorded fallback sessions come from Postgres, so they still work when no sandbox can start.

## Scenarios library

`KubernetesLearning.Scenarios` runs scenarios with no LLM dependency, so everything here works with the helper off.

| Area | Classes |
|---|---|
| Catalog | `ScenarioCatalog`, `ScenarioDefinition`: load and check one folder per scenario when `api` starts ([format](scenarios/README.md)). A mistake stops `api`, with a message that names the file and the field |
| Runner (later) | `ScenarioRunner`: sends the files to the sandbox, applies steps and faults, runs checks through the harness, handles **Next** and **Reset**, and records progress |

The scenarios live in `scenarios/`, which the build copies next to `api`, also in the image. They move to a `scenarios` repo once the flow is up and working.

## Agent library

`KubernetesLearning.Agent` is the optional helper. It runs the LLM loop inside the api process, and has no ASP.NET or EF Core dependency.

| Area | Classes |
|---|---|
| Loop | `AgentRunner`, one per live session that uses the helper. A turn only starts from a learner's message or answer, and `HelperStop` ends it at the next tool boundary. |
| Seams | `IAgentEventSink` (to api), `ISandboxSession` (to the sandbox, from `SandboxClient`), `ScenarioRunner` (the step's notes, and reset) |
| LLM | `ILlmClient` + one provider (**OPEN**) |
| Tools | `ToolRegistry` with execute, observe, view, fault and interaction tools. `ask_user(question, options[])` suspends the turn until the answer arrives, and `reset_step()` acts on a "reset it" answer. |
| Budget | `TokenBudget`, a hard per-session cap, plus a global limit on concurrent turns. When the budget runs out, the helper turns off and the scenario carries on. |

## Database

Postgres via EF Core + Npgsql:

```
users           (id, display_name, email?, created_at)   UNIQUE (email), stored in lower case; name-only accounts have none
user_logins     (provider, subject, user_id, created_at)   PK (provider, subject); provider is github, google or name
sessions        (id, user_id, sandbox_id?, sandbox_host?, scenario_id?, repo_url?, status, end_reason?, failure_message?, tokens_used, created_at, started_at?, last_input_at?, ended_at?)
                UNIQUE (user_id) WHERE status IN ('queued', 'starting', 'live', 'reconnecting')
session_events  (session_id, seq, at, kind, payload bytea)   PK (session_id, seq), append-only, deleted with its session
scenario_progress (user_id, scenario_id, step_id, status, helper_demonstrated, updated_at)   PK (user_id, scenario_id, step_id)
data_protection_keys (id, friendly_name, xml)   ASP.NET Core Data Protection keys for the sign-in cookie
```

Migrations live in `Persistence/Migrations/`, which a nested `.editorconfig` marks as generated code, so EF's output passes the analyzers unchanged. Add one with `dotnet ef migrations add <Name> --project src/KubernetesLearning.Api --output-dir Persistence/Migrations`, with `ConnectionStrings__Db` set.

`payload` is the serialized `ServerMessage`, so replay shows exactly what the browser saw live. `kind` is the name of its body field, such as `topology_snapshot`. `EventStore` writes one row per message, and replays a page of 200 rows at a time.

## Layout

```
api/
├── src/
│   ├── KubernetesLearning.Api/      # Angela and Matea
│   │   ├── Abstractions/            # IAuthProvider, ISandboxProvisioner
│   │   ├── Models/                  # EF entities and their enums, SignInResult, SignInMethods, OAuthClient, Subscription, OutgoingFrame, SessionStart, DeliveryOutcome, SandboxLostEventArgs, SessionLimits
│   │   ├── Extensions/              # ClaimsPrincipalExtensions, HttpRequestExtensions
│   │   ├── Controllers/             # Auth, Sessions, Scenarios, Events
│   │   ├── Realtime/                # SessionSocketEndpoint, SocketConnection, EventFanout, TopologyCache
│   │   ├── Sessions/                # SessionService, SessionRegistry, LiveSession, SessionTerminal, IdleReaper, SessionActivity
│   │   ├── Provisioning/            # RabbitMqProvisioner, WorkQueueClient, FakeProvisioner, SessionBoot
│   │   ├── Auth/                    # SignInSetup, ExternalSignIn, Accounts, AllowedEmails, AuthCookie, NameOnlyAuthProvider
│   │   ├── Security/                # SameOriginRule, SignInRateLimit, TrustedProxy
│   │   ├── Persistence/             # AppDbContext, EventStore, Migrations/
│   │   ├── Formatting/              # proto3 JSON formatters, Error bodies
│   │   └── Errors/                  # Attempt: expected failures as values
│   ├── KubernetesLearning.Scenarios/ # Angela and Matea
│   │   ├── Models/  Exceptions/     # ScenarioDefinition, ScenarioStep, ScenarioException
│   │   └── Catalog/                 # ScenarioCatalog, ScenarioReader, YamlFields, YamlDocuments
│   └── KubernetesLearning.Agent/    # Filip
│       ├── Llm/  Tools/  Budget/
│       └── Prompts/system.md
├── scenarios/                       # a folder per scenario (Filip), until the `scenarios` repo exists; README.md has the format
├── tests/                           # later: Api.Tests, Scenarios.Tests, Agent.Tests
├── KubernetesLearning.Api.slnx
├── global.json                      # SDK 10.0
├── nuget.config                     # nuget.org, plus GitHub Packages for KubernetesLearning.*
├── Directory.Packages.props         # package versions, including KubernetesLearning.Contracts
├── Directory.Build.props            # copy from platform/lint, like .editorconfig; .lint-sync records the commit
├── compose.yaml                     # local dev only: includes platform's dev Compose (Postgres, RabbitMQ, Caddy)
├── Dockerfile                       # SDK build, chiseled ASP.NET runtime, port 8080
└── .github/                         # CODEOWNERS, workflows/: ci.yml, pr.yml, images.yml, and contracts-bump.yml, sandbox-client-bump.yml and lint-sync.yml for the update bot
```

Inside every project, interfaces go in `Abstractions/`, data types (records, enums, event args, results and EF entities) in `Models/`, exceptions in `Exceptions/` and extension-method classes in `Extensions/`, all at the project's root. Everything else lives in a feature folder, such as `Auth/`, `Sessions/` or `Realtime/`. One type per file, named after the type. A type's namespace is the project plus its feature (`KubernetesLearning.Api.Realtime`); the four kind folders never appear in a namespace, so moving a type into one changes no `using`. The EF entities keep `KubernetesLearning.Api.Persistence.Entities`, the namespace the migrations and the model snapshot refer to them by.

## Configuration

Env vars only:

| Variable | Purpose |
|---|---|
| `ConnectionStrings__Db` | Postgres connection string. Required; api won't start without it. |
| `Auth__Methods` | The ways to sign in, comma-separated: `name`, `github`, `google`. `name` in Development when it isn't set. Outside Development it needs `github` or `google`, and can't hold `name`. |
| `Auth__AllowedEmails` | The addresses that may sign in with GitHub or Google, comma-separated; case doesn't matter. Outside Development, api won't start while it's empty. |
| `Auth__GitHub__ClientId` · `Auth__GitHub__ClientSecret` | The GitHub OAuth app. Required when `Auth__Methods` has `github`; api won't start without them. |
| `Auth__Google__ClientId` · `Auth__Google__ClientSecret` | The Google OAuth client. Required when `Auth__Methods` has `google`. |
| `Proxy__TrustedNetworks` | Networks whose `X-Forwarded-*` headers api believes, comma-separated, such as `10.42.0.0/16` for the pods on k3s. This machine is always trusted. |
| `RabbitMq__Url` | The work queue in the stack, an `amqp://` or `amqps://` address with its user and password. Required with `Sandbox__Mode=Real`; api won't start without it. `envmgr`'s address comes from each `ProvisionResult`. |
| `Sandbox__Mode` | `Real` or `Fake`. Required; api won't start with anything else. `Real` asks `envmgr` for sandboxes through RabbitMQ, and `Fake` plays them inside api. |
| `Sandbox__FakeCapacity` | How many sessions the fake runs at once, a whole number above 0. Sessions over it wait as `queued`. Every session starts at once when it isn't set, and api won't start with anything else. |
| `Sandbox__FakeScript` | The scripted cluster `FakeSandboxSession` plays, `steady` by default. api won't start with a name SandboxClient doesn't know. |
| `Llm__Provider` · `Llm__ApiKey` | LLM provider and key. The key never leaves api. |
| `Agent__TokenBudget` | Per-session token cap |
| `Agent__MaxConcurrentTurns` | Global limit on concurrent helper turns |
| `Session__IdleMinutes` | Minutes without terminal input before a live session ends as idle, a whole number above 0. 30 when it isn't set, and api won't start with anything else. |
| `Session__MaxLifetime` | How long a session can stay live, as a time such as `03:00:00`. 3 hours when it isn't set, and api won't start with anything else. Keep it below `envmgr`'s `Sandbox__MaxLifetime`, which is only the backstop. |
| `Session__KeepEventsDays` | How many days a finished session's events are kept, a whole number from 1 to 36500. 90 when it isn't set, and api won't start with anything else. |

## Migrations

| Where | When pending EF Core migrations run |
|---|---|
| Development | At startup |
| Deployed | Before `api` starts: the chart's init container runs the same image, with the same settings, and the one argument `migrate` |

`migrate` applies what's pending and exits without serving: 0 when it's done or there was nothing to do, 1 on failure, which fails the deploy. Started without it outside Development, `api` never changes the database. A rollback puts the old `api` back but doesn't undo a migration, so only remove or rename something once no running version uses it ([helm-chart.md §5](https://github.com/kubernetes-learning-platform/docs/blob/main/plans/helm-chart.md#5-deploying-and-rolling-back)).

## Packages

`KubernetesLearning.Contracts` and `KubernetesLearning.SandboxClient` come from GitHub Packages, which needs a token even to read a public package. `nuget.config` maps `KubernetesLearning.*` to the organization's feed and reads the token from `GITHUB_PACKAGES_TOKEN`; everything else comes from nuget.org. Once, give the GitHub CLI the `read:packages` scope, then export the token before restoring:

```bash
gh auth refresh --hostname github.com --scopes read:packages
```

```bash
export GITHUB_PACKAGES_TOKEN="$(gh auth token)"
```

A classic personal access token with `read:packages` works too. CI passes its own `GITHUB_TOKEN`, and the image build takes the token as a build secret:

```bash
docker build --secret id=github-packages-token,env=GITHUB_PACKAGES_TOKEN --tag api .
```

Each version is pinned once, in `Directory.Packages.props` (Central Package Management), and the projects reference the packages without a version, so the update bot can bump them. It moves `api` to every `contracts` and `sandbox` release, and opens a PR instead if `api` doesn't build with one.

## Local development

Set `GITHUB_PACKAGES_TOKEN` first (see [Packages](#packages)). Build with `dotnet build -c Release` and check formatting with `dotnet format --verify-no-changes`. `dotnet run --project src/KubernetesLearning.Api` serves `/healthz` on `http://localhost:5149` (set in `Properties/launchSettings.json`, used only by `dotnet run`), and the `docker build` command under [Packages](#packages) builds the image, which listens on port 8080. There are no tests yet.

You don't need a sandbox. `docker compose up -d --wait` in this repo starts Postgres, RabbitMQ and Caddy: `compose.yaml` includes `platform`'s dev Compose, so clone `platform` next to this repo. It's the same stack `web` starts, and `docker compose down` stops it (`down -v` also deletes the database and the queues). `platform`'s README has the routes, `ConnectionStrings__Db` and `RabbitMq__Url`. Run api with `Sandbox__Mode=Fake`: `FakeSandboxSession` plays a scripted cluster, picked with `Sandbox__FakeScript`, and no broker is needed. Caddy serves `web` and `api` together on `http://localhost:8080`, with the same routes as production. To try Real mode, run api with `Sandbox__Mode=Real` and `platform`'s `RabbitMq__Url`, and stand in for `envmgr`: answer `sandbox.provision` with a `sandbox_host` that serves `EnvironmentManagerService.Connect` and sends `ClusterStatus` and a `TopologySnapshot` the way the harness does. RabbitMQ's console is on `http://localhost:15672`.

Signing in with a name needs no setup. To try GitHub and Google locally, put the five `Auth__*` variables in `.env.oauth`, which Git ignores, load it with `set -a; . ./.env.oauth; set +a` before `dotnet run`, and open the app on `http://localhost:8080`, because the OAuth apps send the browser back there.

## Ownership

`src/KubernetesLearning.Agent/` and `scenarios/` are Filip's; everything else is shared by Angela and Matea, who split the work by feature. `.github/CODEOWNERS` requests Filip's review on every PR, and Angela's and Matea's too when it changes `src/KubernetesLearning.Scenarios/`, and merging needs one approval from anyone other than the author.

**Ships:** the `api` container image (multi-arch) → GHCR. It runs in the stack on `hetzner`, behind Traefik, on the public site, with sign-in through GitHub or Google ([ADR 0007](https://github.com/kubernetes-learning-platform/docs/blob/main/adr/0007-public-app-with-provider-sign-in.md)). Each merge to `main` publishes `ghcr.io/kubernetes-learning-platform/api:<commit SHA>` for linux/amd64 and linux/arm64 (`.github/workflows/images.yml`), never `latest`, and then has `infra` deploy it to `hetzner`. The image is public (Filip, 2026-12-18), so a host pulls it without logging in.

## Further reading

- [ARCHITECTURE §4 Services](https://github.com/kubernetes-learning-platform/docs/blob/main/ARCHITECTURE.md#4-services-and-their-entry-points) (api internals)
- [ARCHITECTURE §6 Key flows](https://github.com/kubernetes-learning-platform/docs/blob/main/ARCHITECTURE.md#6-key-flows) (including control and terminal semantics)

## License

[MIT](LICENSE)
