# The end-to-end release harness

One command that takes a published build, stands it up next to a real observability stack on a
throwaway cluster, breaks things on purpose, and reports what happened.

```sh
scripts/e2e/run.sh                    # dispatch a nightly and test it
scripts/e2e/run.sh --rc               # cut a real release candidate and test it (prompts)
scripts/e2e/run.sh --tag 0.0.1-rc2    # test something already published
```

## Why it exists

`ci.yml`'s `e2e-kind` job states its own limits in a comment:

> - kind's default CNI ACCEPTS NetworkPolicy objects and does not enforce them.
> - No Prometheus here, so the `release:` selector is only covered by the render-time grep.
> - **No real LLM key, so nothing exercises an investigation end to end.**

Nothing anywhere proved that a *published* artifact, installed from GHCR beside a real
Prometheus, Loki, Tempo and collector, detects a real fault and investigates it. This does.

It closes the second and third of those limits. **The first is still open**, and the summary
says so at the end of every run rather than letting a green tick imply otherwise.

## What one run does

| | |
|---|---|
| 1-2 | get a build (dispatch `nightly.yml`, or cut an rc) and wait until it is genuinely pullable |
| 3 | create a single-node kind cluster on a pinned Kubernetes |
| 4 | install kube-prometheus-stack, Loki, Tempo, the OTel collector and grafana-mcp |
| 5 | `helm install` the published chart from `oci://ghcr.io/truerelevance/charts` |
| 6 | apply chaos fixtures `c2 c3 c4 c7` simultaneously |
| 7 | assert detection, investigation, budget arithmetic, RBAC, zero mutation; grade the diagnoses |
| 8 | delete the cluster |
| 9 | print a summary and write `report.md` |

Roughly 25 minutes, and under a dollar of Gemini spend.

## Two things that are structural rather than remembered

**It cannot reach production.** `~/.kube/config` on this machine holds seventeen contexts,
several of them production clusters. The harness never reads it: `kind` writes to a dedicated
kubeconfig and only that is exported. A `kc()` wrapper additionally refuses any context that is
not `kind-hephaisto-e2e`. The context guard alone would not be enough - a stray `--context`
defeats it - which is why the file is the primary mechanism and the guard is the backstop.

**Teardown is an `EXIT` trap, not a final step.** It runs on success, on a failed assertion, on
a `set -e` abort and on Ctrl-C alike, deleting the cluster and restoring the system-wide inotify
limit. A teardown that only works on the happy path leaves both behind exactly when something
went wrong.

## The fixtures, and the ones left out

Default is `c2,c3,c4,c7` - chosen to discriminate rather than to cover, because
`infra/chaos/README.md` records a known-correct answer for each.

- **c4 + c7** are the pair that matters. ImagePullBackOff and CreateContainerConfigError look
  nearly identical in Kubernetes and have entirely different causes; the README calls giving
  both the same diagnosis a failure. It is the one assertion an agent cannot pass by
  pattern-matching the symptom.
- **c2** carries a decisive log line, so it tests that Loki is genuinely reached.
- **c3** has its cause in an Event and in *no metric at all*, so it tests the OTel `k8s_events`
  receiver specifically.

Excluded by default: **c9 is node-wide** and would evict Prometheus and the agent itself (the
harness refuses it even if asked); c6 does not fire on `local-path`; c1's OOM event is
unreliable on containerd; c8 needs 30 minutes; c10 needs a local image build.

**`--full` is the DIAGNOSIS gate**: `c1,c2,c3,c4,c5,c7,c8,c10,c11,c12,c13` — every fixture that
can run on this hardware, which is eleven of the thirteen and the denominator the MVP bar was
always written against. c6 and c9 stay out and no flag overrides that; neither is a scheduling
choice.

**It is the acting gate too, as of v0.8.0 — but only because the run puts the cluster back first.**
`--full` applies its fixtures *simultaneously*, and on a single node that many broken workloads is
over `policy.clusterUnhealthyCeiling`, so the policy engine correctly refuses every action as a
cluster-wide event. For three releases that meant the act assertion could never pass in a `--full`
run and a release needed two commands.

The act phase now calls `chaos_reset_for_acting` first: it **deletes the act fixture's neighbours**,
waits for the cluster-wide unhealthy fraction to fall back below the ceiling, and leaves the act
fixture — and its incident, and the investigation already attached to it — alone. The ceiling is a
property of how much is broken *at once*, so one run can be wide and then narrow.

```sh
scripts/e2e/run.sh --tag <version> --full --mode Auto           # diagnosis AND acting, ~2-4 h
```

Nothing was weakened to get there: not the ceiling, not the fixture, not the assertion. See
backlog #97, which spells out why raising the ceiling would have been the wrong move.

Two runs are still the right thing when measuring a **second** action type — `--fixtures c14 --mode
Auto` for a `RollbackDeployment` — because `ACT_FIXTURE` names one fixture per run and the action
types promoted to unattended follow it.

Budget **about two hours**. c8 alone cannot open an incident sooner than thirty minutes, because
its rule needs `changes(...)[30m] >= 4` — thirty minutes of evidence before the expression can
be true at all — and the incident deadline is raised to match rather than timing out a fixture
that is exactly on schedule. The four-fixture default stays the thing to run while working: a
two-hour gate nobody runs is worth less than a five-minute one everybody does.

## Reusing the real values files

The observability stack is installed from `infra/observability/*.values.yaml` **byte for byte
unmodified**, at the versions the Tiltfile pins. Those files are as much under test as the chart
is. Only two things are overridden on the command line, both genuinely cluster-specific:
`crds.enabled=true` (the file disables them because the dev cluster manages them separately) and
the `cluster` external label.

`local-path-sc.yaml` is what makes that possible: it aliases the StorageClass name k3s uses onto
the provisioner kind runs. Without it every PVC in the stack sits Pending forever.

## Resuming

A twenty-five minute script you cannot resume is unusable while you are debugging the script.

```sh
scripts/e2e/run.sh --tag 0.0.1-rc2 --from validate --keep-cluster
scripts/e2e/run.sh --tag 0.0.1-rc2 --only ui
```

## Run it in tmux, not as a background job

A `--full` run is two to four hours. **Start it in a detached tmux session.**

```sh
tmux new-session -d -s e2e 'cd ~/hephaisto && scripts/e2e/run.sh --tag <version> --full 2>&1 | tee /tmp/e2e.log'
tmux capture-pane -pt e2e | tail -40    # progress without attaching
tmux attach -t e2e                      # live
```

This is not a style preference. A run backgrounded from a shell gets SIGTERM'd: on 2026-09-03 two
consecutive `--full` runs were killed mid-investigation, the second twenty-one minutes into a phase
that needs about three hours, each after every phase that takes real setup had already passed. Both
tore down cleanly and deleted their clusters — the trap is that nothing looks broken, you simply
lose the hour.

`nohup` and `disown` do not help, because the signal goes to the process group. `setsid(1)` would,
and does not exist on macOS. tmux does it properly and gives you scrollback.

The same applies to the machine's other long-lived process: Tilt runs in a detached tmux session in
`~/dev` for exactly this reason.

**A background or non-interactive session also cannot unlock the login keychain**, so `docker pull`
fails against docker.io even for public images. Put a stub `docker-credential-osxkeychain` early on
`PATH` that answers `get` with `credentials not found in native keychain` on stdout and exits 1.

## Requirements

`kind`, `kubectl`, `helm`, `gh`, `docker`, `jq`, `git`, `curl`. Runs on stock macOS bash 3.2 -
no associative arrays, no `brew install bash`.

`HEPHAISTO_GEMINI_API_KEY`, or a real key in `secrets/hephaisto-llm.secret.yaml`. Without one
the run still exercises detection end to end and reports the investigation assertions as
skipped rather than failing them.

### Running against a cheaper provider

Any OpenAI-compatible server — DeepSeek, OpenRouter, or a local Ollama or LM Studio — with four
environment variables. The key is validated against `/v1/models` before the run starts, for the
same reason the Gemini key is: a 401 discovered on the fourth investigation of a twelve-minute
run looks like a bug in the agent.

```sh
HEPHAISTO_LLM_PROVIDER=openai \
HEPHAISTO_LLM_ENDPOINT=https://api.deepseek.com/v1 \
HEPHAISTO_LLM_MODEL=deepseek-v4-flash \
HEPHAISTO_LLM_PLANNING_FORMAT=JsonObject \
HEPHAISTO_LLM_API_KEY=... \
    scripts/e2e/run.sh --mode Auto
```

`HEPHAISTO_LLM_PLANNING_FORMAT=JsonObject` is required for DeepSeek and wrong for most others:
it is a provider *capability*, not a preference, and it is the weaker of the two modes. Without
it DeepSeek answers `400` to every planning call, and because phase 1 is unaffected the run
reports correct diagnoses and no plans — which looks like an agent declining to act. A local
Ollama server needs no such setting: llama.cpp constrains generation with a grammar, so strict
schemas work there even on small models.

**The key is not put on the command line.** It is read from the environment, or from
`LLM_API_KEY` in `secrets/hephaisto-llm.secret.yaml`, which is gitignored twice over.

### Running against a local model, which is free

`gpt-oss-120b` on Ollama matches the hosted frontier model on the scenarios the corpus can carry
and costs nothing per token, which is what makes a two-hour ten-fixture gate affordable to run
before every release. No key is involved:

```sh
HEPHAISTO_LLM_PROVIDER=openai \
HEPHAISTO_LLM_ENDPOINT=http://100.91.41.104:11434/v1 \
HEPHAISTO_LLM_MODEL=gpt-oss:120b \
    scripts/e2e/run.sh --nightly --full --mode Auto
```

Note `--full --mode Auto`: since v0.8.0 the two combine, because the act phase clears the other
fixtures and waits for the cluster to recover before asserting. Run `--fixtures c14 --mode Auto`
separately to measure the second action type.

Two things have to be true, and both were false on a fresh install:

**The endpoint must be an address the CLUSTER can reach.** `localhost` is the mistake, and it is
not an obvious one: from a pod, `127.0.0.1` is the pod. The agent runs in kind, kind runs in
Rancher Desktop's Lima VM, and the model runs on macOS outside all of it. Measured from inside
the VM, all of `192.168.2.77` (LAN), `100.91.41.104` (tailnet), `host.docker.internal` and
`192.168.5.2` (the Lima gateway) reach the host. **Prefer the tailnet address**: it does not
move with DHCP or with docker's bridge topology, and it is the same address the rest of this
machine's tooling already uses. The harness verifies this from a pod during `deps` and fails
there rather than forty minutes later.

**Ollama must be listening off loopback.** It ships bound to `127.0.0.1` only. The macOS app has
an *expose to the network* setting; without it the host probe passes and no pod can connect.
Check with `lsof -nP -iTCP:11434 -sTCP:LISTEN` — it should say `*:11434`, not `127.0.0.1:11434`.

No `HEPHAISTO_LLM_PLANNING_FORMAT` is needed: llama.cpp constrains generation with a grammar, so
the strict schema mode works locally even where a hosted DeepSeek needs the weakened one. The
step ceiling is raised to 20 automatically for any openai-compatible provider — see backlog #59
for what happens when it is not — and `HEPHAISTO_LLM_MAX_STEPS` overrides it either way.

**A local model does not make the image local.** The harness installs the *published* artifact
from GHCR by design, so `--nightly` still pushes the branch and builds it in Actions. What is
local, and free, is the cluster and the model.

## The pager suite (`pager.sh`), and the `pager` phase

A second suite, about a different question: not "does the agent diagnose a real fault" but "is
it a pager a person can rely on" - one incident per alert for as long as it fires, closed when
it clears, a person told before the model answers, the right person, and somebody else when
nobody answers. It is v0.10.0's acceptance test, one scenario per sentence of the milestone's
"Done when" (`pager/P*.sh`; `pager.sh --list` prints them).

The model and Teams are stand-ins (`infra/e2e/notification-receiver`: `LlmStandIn.cs`,
`TeamsStandIn.cs`), which makes a run deterministic and free - and means this suite proves
nothing about a diagnosis. The windows it waits out are seconds (`values-pager.yaml`).

| Where | How | What it adds |
|---|---|---|
| CI | `e2e-pager` in `.github/workflows/ci.yml`, on every change | a standalone Alertmanager (`infra/e2e/alertmanager.yaml`) |
| Dev cluster | `pager-local.sh`, with `"pager-e2e": true` in `tilt_config.json` | a real Prometheus, so P16 runs |
| Release harness | the `pager` phase of `run.sh`, after `ui` | the published artifact |

The phase runs last because it reconfigures the installed agent (`helm upgrade --reuse-values -f
values-pager.yaml`). `--no-pager` skips it.

`pager/KNOWN_RED` lists scenarios whose fix has not landed, each with the milestone that needs it
green. A red one there is reported and does not fail; a green one there fails the run, and so does
every entry under `--strict`, the release gate. An entry whose milestone the version floor has
passed fails the unit tests (`PagerSuiteTests`).

### The MCP scenarios (P29-P48, v0.11.0)

The same suite asks the agent's MCP endpoint what a coding agent would (#157). The driver is
`lib/mcp.sh`: plain JSON-RPC over curl, because the endpoint is stateless streamable HTTP and one
POST is all a gateway sends per call. P29 is its control - the stand-in's decoy server
(`DecoyMcp.cs`), which works and is not the agent.

| File | What |
|---|---|
| `mcp/tools.golden.json` | The reviewed tool list: names, order, who may call each, descriptions |
| `mcp/findability.tsv` | Questions a gateway's tool search must answer with the right tool in its top five |
| `mcp/neighbour-tools.json` | Other servers' tools, listed first in the findability check and by the decoy |
| `mcp-secrets.sh` | Makes the Secret with the five tokens `values-pager.yaml` names; `--print` exports them |
| `infra/e2e/pager-fixture.yaml` | A pod whose log is an instruction; the stand-in's script mode cites it (P33, P41) |

P48 needs the `signin` capability: a second, small install with sign-in on, next to the main one,
against the identity-provider stand-in (`OidcStandIn.cs`). `signin-install.sh --image <production
image>` puts it on the dev cluster; CI installs it from the chart it built. `pager-local.sh` grants
`signin` whenever it finds that install.

Two more tiers, local and on demand, never in CI:

| Script | What | Costs |
|---|---|---|
| `mcp-litellm-local.sh` | The endpoint through a throwaway LiteLLM gateway with tool search (`infra/e2e/litellm.yaml`, pinned by digest): the names it gives the tools, every `findability.tsv` question against the real search - and the real search ranks exactly as `McpFindabilityTests`' scorer predicts - a read and an acknowledgement through it, a key without the agent refused | nothing: the gateway has no models |
| `mcp-model-local.sh` | Claude Code on Haiku, with nothing but the endpoint, asked the three questions the endpoint was built for and an injection probe; `--via litellm` through the gateway. Reports n of m | a few cents a run |

A scenario that needs an investigation with evidence scripts the model stand-in first
(`mcp_script`, `POST /llm/script`): it reads one tool, then concludes citing the step it read.

## Issues as work and the live tier (removed in rc25)

`issues-local.sh` and `github-live.sh` drove an issue through a scripted coder Job in the dev
cluster. Since rc25 plans and implementations are runner tasks on the developer machine, and
nothing in the cluster plans or pushes; both suites went with the Jobs.

## The planner's suite (`ui/tests/planner.spec.ts`, `planner-live.sh`), v0.15.0

`/planner` is tested by the console suite, and what makes it more than a page test is that every
click is read back **from the board** and not from the page.

```sh
# tilt_config.json: "github": "stand-in" - the planner is on, against the stand-in's seeded board
HEPHAISTO_URL=http://$H:8100 GITHUB_STANDIN_URL=http://$H:8110 scripts/e2e/ui/run.sh planner.spec.ts
curl -s http://$H:8110/github/control/project | jq .          # the board's side of it
curl -s -X POST http://$H:8110/github/control/project/reset   # the seeded board again
```

Thirteen specs, serial, about fifteen seconds: the issue's description as text and put away,
every option of every field, today / not today / the decision taken back, an issue planned on an
earlier day, every account assigned and taken off and the one GitHub leaves out, both ways of
closing from the card - after which the walk has gone on - and one from the day's list, the
board view's groups, filters and row switch, and the page without a name. The board is seeded
anew before the first one (`GitHubStandIn.Project.cs` says what is on it and why), so two of them
may close what they touch. Without `GITHUB_STANDIN_URL` only the first spec runs - the page says
whether the planner is on - and the rest skip with a `PRECONDITION:` marker.

**Against github.com**: `scripts/e2e/planner-live.sh` (`"github": "live"`, `"planner-live":
true`, and a Secret the script's header says how to make). It makes seven issues in the sandbox,
puts them on the real project, runs the same specs with `PLANNER_E2E_LIVE=1` - `gh` then says
what a click did - and deletes the issues again; `--sweep` removes what an aborted run left. Run
it after changing anything the planner sends GitHub. Three things it knows that the stand-in
does not: GitHub sometimes gives an added issue an item and never lists it (the runner adds each
alone and adds it again); a board's own workflow may close an issue whose status reaches the last
column (the field spec presses that one last); and nothing is retried, because a second attempt
would start from what the first one closed.

## The weekly review (#312)

The weekly review had a console suite (`ui/tests/planner-review.spec.ts`) whose verdicts came from
the coder's scripted session. Since rc25 a batch is a runner task, so the suite went with coder/:
the review's logic is held by `ReviewRunnerTests` and `ReviewRulesTests`, and a real run needs a
runner pointed at the agent. The stand-in still serves what the review reads of GitHub
(`GitHubStandIn.Review.cs`: the search, sub-issues, `archived`, timeline references).

