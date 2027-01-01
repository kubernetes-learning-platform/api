# Scenarios

Each folder here is one scenario, and its name is the scenario's id. `api` loads them all when it starts. A mistake in one stops `api`, with a message that names the file and the field:

```
broken-ingress/scenario.yaml: steps[0].checks[1].http.status must be a whole number (line 20).
```

Why the format looks like this is in [ADR 0002 §4](https://github.com/kubernetes-learning-platform/docs/blob/main/adr/0002-learner-driven-scenarios-and-scale-target.md#4-scenarios-decided-a-folder-per-scenario-automatic-checks-reset-to-the-steps-start).

## `scenario.yaml`

| Field | Required | What it holds |
|---|---|---|
| `id` | Yes | The folder's name: lowercase words and numbers joined by hyphens |
| `title`, `summary` | Yes | The name, and one line for the home screen |
| `level` | Yes | `beginner`, `intermediate` or `advanced` |
| `prerequisites` | No | Ids of scenarios to finish first |
| `namespaces` | Yes | Every namespace the scenario uses. A reset deletes them, so `default` and `kube-*` aren't allowed |
| `images` | No | The container images it needs |
| `steps` | Yes | At least one step, in order |

Each step:

| Field | Required | What it holds |
|---|---|---|
| `id` | Yes | Unique in the scenario, with the same rule as the scenario's `id` |
| `goal` | Yes | What the learner should achieve |
| `optional` | No | `true` for a challenge step the learner can skip |
| `start` | Yes | A folder of manifests with the full state at the step's start |
| `enter` | No | A folder of manifests to apply when arriving from the previous step |
| `solution` | Yes | A folder of manifests that solves the step |
| `checks` | Yes | At least one check |
| `hints` | No | Hints, in the order they open |
| `helper` | No | Notes for the helper |
| `faults` | No | Only an empty list until Milestone 4 |

The `.yaml` and `.yml` files in a manifest folder are joined in the order of their names, so start a name with a number when the order matters, such as `00-namespace.yaml`.

`GET /api/scenarios/{id}` sends a step's goal, its checks' titles and how many hints it has. Hint text, `helper` and `solution` are never sent there.

## Checks

A check has a `title`, an optional `subject` (`kind`, `namespace`, `name`: where the diagram shows the result) and one of these:

| Check | Fields | Passes when |
|---|---|---|
| `resource` | `kind`, `name`, `namespace` | The resource exists |
| | also `jsonPath` and `equals` | The value at `jsonPath` is the text in `equals` |
| `http` | `url`, `status`, optional `host` | A GET from the workstation answers `status`. `host` sets the `Host` header |
| `command` | `argv`, optional `exit` and `node` | The program ends with `exit`, 0 when it isn't set. It runs on the workstation, or on `node` |

```yaml
checks:
  - title: Service web exists in namespace shop
    resource: { kind: Service, namespace: shop, name: web }
  - title: All replicas are ready
    resource: { kind: Deployment, namespace: shop, name: web, jsonPath: "{.status.readyReplicas}", equals: 2 }
  - title: The site answers 200
    subject: { kind: Ingress, namespace: shop, name: web }
    http: { url: "http://cp/", host: shop.localhost, status: 200 }
  - title: The learner can list pods
    command: { argv: [kubectl, get, pods, -n, shop] }
```
