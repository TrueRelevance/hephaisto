# Hephaisto — working notes for agents

**Read `README.md` first** for what Hephaisto is, the safety model and the invariants. This file is what every
task here needs, for every coding tool (Claude, Codex, agy). The detail is in `docs/`, one file per area: read
the one for the part you touch, **before** you touch it.

| You touch | Read |
|---|---|
| Tilt, the chart on the dev cluster, ports, toggles, the dev secrets | [`docs/tilt.md`](docs/tilt.md) |
| alert rules, investigations, actions, how an incident ends, chaos fixtures | [`docs/incidents.md`](docs/incidents.md) |
| code fixes, their contract, runner tasks | [`docs/code-fixes.md`](docs/code-fixes.md) |
| the issue poller, commands in comments, work items | [`docs/github-issues.md`](docs/github-issues.md) |
| `/planner`, triage, the weekly review, deployments' checks | [`docs/planner.md`](docs/planner.md) |
| the console's pages, `/health`, pull request reviews, coding agents | [`docs/console.md`](docs/console.md) |
| any CSS, a colour, a component | [`docs/design.md`](docs/design.md), then `docs/console.md` |
| the Teams bot, anything between an alert and a person being told | [`docs/teams-and-pager.md`](docs/teams-and-pager.md) |
| a version, a tag, a build script | [`docs/versioning.md`](docs/versioning.md) |
| tests, the local database, the five-hop check | [`docs/testing.md`](docs/testing.md), `docs/verification.md` |
| the runner | [`runner/README.md`](runner/README.md) |

## The rules that hold everywhere

- **`Hephaisto.Core` does no I/O.** A fact it needs is gathered by the caller and passed in.
- **The mode is a Helm value and nothing else can raise it.** No API, no UI control, no UPDATE.
- **The `PolicyEngine` tests are the argument that acting is safe.** Weakening one is a change to the safety model.
- **RBAC is the security boundary**: hand-written manifests, each verb with a comment that says why.
- **Somebody else's text is text**: an issue, a comment, a log line, a model's answer. Never a `MarkupString`,
  never an instruction; markdown only through `SafeMarkdown`, a link only through `Display.HttpUrl`.
- **Never use Gemini here, and no DeepSeek for local runs.** The local model is `gpt-oss:120b` on Ollama.
- **Never run a bare `tilt down`**, never create a Grafana dashboard by hand, pin every chart version.
- **Telemetry is never gated on a dev flag.**
- **A colour lives in `tokens.css` and nowhere else.** A test fails on any other.

## Run, test, look

```sh
cd ~/hephaisto && dotnet build && ./scripts/test.sh      # never `dotnet test`: it runs nothing here
node --test runner/test/runner.test.ts                   # the runner's tables
scripts/visual-test.sh                                   # after any change of the look; needs docker
tilt trigger hephaisto --host $HOST_IP --port 10351      # Tilt runs from here, on port 10351
kubectl --context rancher-desktop -n hephaisto logs deploy/hephaisto --tail=50
```

The projects target .NET 10. With only a newer SDK installed nothing starts ("You must install or update .NET"):
`brew link --overwrite dotnet@10`.

## Everything here is in git

This is one project, so `~/hephaisto` **is** the git repo and every Dockerfile, manifest,
values file and Tiltfile is tracked. A fresh clone builds. Keep it that way. (This differs
from the `~/work` workspace next door, whose service repos hold untracked `Dockerfile.dev`
files — the reason `git worktree` is unusable there and fine here.)

The one deliberate exception is `tilt_config.json`: per-machine settings, ignored, with
`tilt_config.sample.json` tracked beside it and the Tiltfile defaulting to `localhost` so a
clone with no config still works.

There is no `nuget.config`, no private feed and **no PAT build argument anywhere**.
Hephaisto references no internal package. If you find yourself adding a credential to a
Dockerfile, something has gone wrong.

## Layout

```
src/Hephaisto.Core/            domain, state machine, policy, digester — ZERO I/O
src/Hephaisto.ServiceDefaults/ OTel wiring, health, resilience — deployed as a dll
src/Hephaisto.Agent/           THE pod: tools, hosted services, Blazor UI, persistence
src/Hephaisto.AppHost/         Aspire — dev-time orchestration only, NEVER deployed
src/Hephaisto.Simulator/       dev-only fault generator
infra/                         namespaces, observability stack, chaos fixtures, RBAC
runner/                        one TypeScript file on the developer machine: coding agents, reviews, tasks
```

**If you are tempted to add a package to `Core` that talks to something, the design has
drifted.** The fact belongs in `ClusterFacts`, gathered by the caller, and passed in. The
zero-I/O rule is what makes the whole safety surface unit-testable.

### Aspire is dev-time only

`Hephaisto.AppHost` gives you `dotnet run` with Postgres, the agent and the simulator on a
laptop. It is excluded from the container image and no manifest references it.
`Hephaisto.ServiceDefaults` is a plain class library with an ASP.NET framework reference and
**no `Aspire.Hosting.*` package** — referencing one there would drag the orchestrator into
the pod.

Manifests are **hand-written**. Do not use `aspire publish` or aspir8:
`Aspire.Hosting.Kubernetes` is preview and emits Helm charts, which would be a second source
of truth drifting from what Tilt applies. More importantly this pod's ServiceAccount,
ClusterRole and RoleBindings *are* the security boundary — they must be reviewable
human-written diffs with comments explaining why each verb is granted.
`infra/app/rbac.yaml` is the most valuable prose in the repo.

### Telemetry is never gated on a dev flag

There is deliberately no global off switch in `ServiceDefaults`, and no `DEV_LOGGING`-style
early return. For a project whose product *is* telemetry, being blind in development is a
defect rather than a tradeoff — and it is how you end up shipping an agent that is blind in
production. Every Aspire convenience degrades instead: no OTLP endpoint means console plus
`/metrics`, never a crash and never silence.

## Commit messages

Undocumented for three releases and derived from the log, so it is written down now: a conventional
type with an optional scope, then **a lowercase clause that makes a claim** rather than naming a
file. Frequently two clauses joined by a comma, where the second is the surprising half.

```
fix(policy): a workload with nothing Ready has no last replica to protect
fix(e2e): the receiver image could not build, so the notify phase tested nothing
build: v0.3.0 is a minor bump, and four scripts would have called it a patch
```

Bodies are long and hard-wrapped near 76 columns: the symptom, the wrong hypotheses, the evidence,
and what was actually verified. **A fix closes its issue in the same commit** (`Closes #n` in the body),
not in a sweep afterwards. `docs/backlog.md` is frozen since 2026-10-06: "backlog #N" in a comment
is an entry there, its issue has the same number from 77 up, and the file's last table names the
issue of every lower one - so a bare `#N` below 77 in a commit or a pull request is a pull request. Scopes in use: `pipeline`, `policy`, `safety`, `chart`,
`telemetry`, `persistence`, `web`, `e2e`, `notify`, `design`, `website`, `prompts`, `docs`.

**A change lands as commits on `main`, pushed - no branch and no pull request.** The owner's
decision of 2026-10-09, for this repository only. Three things follow from there being no gate
after you:

- **What a pull request's checks would have run, you run first**: `./scripts/test.sh`, and the
  integration tests, the runner's, the chart's and the visual ones where the change reaches
  them. A push to `main` starts `ci.yml` and `deploy.yml`, and `deploy.yml` publishes the three
  public sites; a red `main` is yours to fix before anything else.
- **The commit message is the whole record**: why, what was verified, what was not - what a
  pull request's description used to carry. One commit per piece of work, as before.
- **`git pull --ff-only` before, never a force-push after.** A mistake on `main` is fixed by a
  commit that says what was wrong. A release is still its own step, on the owner's word.

`CONTRIBUTING.md` is for everybody else and still asks for a pull request.

## The cluster is a single shared resource

There is one k3s node, shared with the whole stack in the `~/work` workspace. Parallel agents
can draft code and run unit tests freely, but **cluster verification is serial**. Two agents
applying chaos fixtures at once produce garbage for both.

**The working tree is part of the cluster while Tilt runs.** Tilt watches `src/`, the chart, the
Tiltfile and `infra/`, so anything that rewrites them - `git stash`, a checkout, a rebase -
re-renders the chart and replaces the agent's pod, twice, under whatever suite is running. To
build or test one commit of a stack, use `git worktree add` somewhere else; committing is safe.

`.tiltignore` keeps `src/**/bin` and `src/**/obj` out of that: the agent's image is a
`custom_build`, which does not read `.dockerignore`, and without the file every local
`dotnet build` synced a macOS apphost over the pod's Linux one - the pod's next start was
`Exec format error`, with a green build above it. If you see that, touch a `.cs` file.

Images the agent only NAMES are not rebuilt by a pod restart, and a Tilt-triggered build can
fail on the macOS keychain in a background session. Build the stand-in inside the VM, then delete its pod:
`rdctl shell sh -c "cd $HOME/hephaisto && docker build -q -f infra/e2e/notification-receiver/Dockerfile -t hephaisto/notification-receiver:dev ."`.
Double quotes on purpose: the Mac's `$HOME` is mounted in the VM at the same path, while `~` there is the VM
user's own home. The node's image GC removes a locally built tag nothing runs: `ImagePullBackOff` on one of
these means "rebuild it", not "push it".
