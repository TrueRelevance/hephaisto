# Incidents: alerts, investigations, actions

From an alert to the end of its incident, and what cost time on the way.

## Alert rules must declare a `hephaisto_kind` that is a real `SignalKind`

Every `PrometheusRule` carries a `hephaisto_kind` label whose value has to be a member name of
`Hephaisto.Core.Domain.SignalKind`. That label is how an alert selects the runbook the model
is given.

`Enum.TryParse` fails **silently** on anything else, and the classifier then falls back to
guessing from the alertname — which for a name like `KubeContainerWaiting` yields `Unknown`
and the default runbook instead of the image-pull one. Nothing about that is visible from
either side: the YAML looks well-labelled and the classifier looks correct.

`ShippedAlertRulesTests` reads the real files in `charts/hephaisto/files/alerts/` and fails if
any alert declares a kind that does not parse, or classifies as `Unknown`. If you add a rule
whose failure mode has no matching `SignalKind`, add the member **and its runbook** rather
than inventing a label value.

## Investigating on the developer machine, as of v0.12.0

`investigation.job`: the investigation's model loop runs as Claude Code in a read-only session on the
developer machine, and Hephaisto still serves the tools (`src/Hephaisto.Agent/Investigation/Job/`). Four
things to know:

- **Only the model loop moves.** `InvestigationRunner` asks `IInvestigationJobLoop` whether the developer
  machine takes the run and, if so, hands it the SAME wrapped tools; grounding, planning and persistence do
  not know the difference. Never let a session report its own steps or evidence - that is what keeps
  grounding honest. Its answer is the arguments of `conclude` and `propose_plan`, applied through those tools.
- **Its own axis, silence in-process.** `InvestigationExecutor {InProcess, Job}`, where `Job` means the
  developer machine: env `Investigation__Job__Executor` plus the `investigationExecutor` key of
  `hephaisto-switches`, most restrictive wins; not enabled, a typo, the emergency stop and the latch are all
  in-process.
- **No fallback once that path is chosen.** A run no runner takes within `pickUpWithin`, or whose session
  misses `runnerDeadline`, ends without a conclusion and escalates. At most `maxOnRunner` are with the runner.
- **A list of its own.** The run is in `RunnerInvestigations` (`AgentWork.Investigations`), never an
  `AgentWorkItem`, or an old runner would start an agent for it. The session calls the tools through
  `POST /api/runner/investigations/<attempt>/call`.

## The agent can act, as of v0.2.0

It ships unable to: `policy.actionableNamespaces` empty, `policy.autoEnabledActionTypes` empty,
`mode: Observe`. On **this** cluster `values-dev.yaml` sets `hephaisto-chaos`, pre-approves
`RestartPod`, and leaves `mode: DryRun` — so the whole flow runs, every Kubernetes call carries
`dryRun=All`, and nothing changes. Flipping `mode` to `Auto` in that file is the single line
that turns autonomy on, and it is deliberately the only thing left to change.

**The mode is a Helm value and nothing else can raise it.** There is no API and no UI control
that sets it; the database arm carries the runaway latch and is otherwise silent. If you find
yourself writing an UPDATE against `agent_mode` to make the agent act, the thing to change is
`values-dev.yaml`.

Two traps worth knowing before you test acting:

- **Every actionable namespace must also carry
  `hephaisto.dev/destructive-actions-allowed: "true"`.** `infra/namespaces.yaml` sets it on
  `hephaisto-chaos`. Without it the policy engine denies, and the reason says so — but only on
  the action row, so it reads as a mysterious refusal if you are watching the pod logs.
- **`c11-transient` remembers.** Its generation counter lives on a PVC, so deleting only the
  Deployment leaves it at 2 and the fixture comes back healthy — which looks exactly like the
  agent fixing something it never touched. Delete the PVC to reset it.

## How an incident ends by itself, as of v0.13.0

- **An alert's incident** closes when Alertmanager resolves its last firing alert.
- **A watcher's incident** closes when its workload has run cleanly for `incidents.healedAfter`
  (`KubernetesWatcherService.ReportHealedAsync`, `SignalMapper.HealedWorkload`). The watcher asks
  the DATABASE what it has open; do not move that to in-memory state, a restart would orphan
  every incident it opened before. Three things keep a closed incident closed, and removing any
  of them reopens it: an old OOMKill in `lastState` is not a signal once the container has run
  cleanly, events older than the quiet period are dropped, and a healed pod produces no signal.
- **Everything else** - a deleted workload, a failed Job - is the sweeper's (`incidents.sweep`,
  off by default), which expires and never closes.

The pager install sets `healedAfter` to 20 seconds (P49). Do not copy that anywhere a crash loop
is real: its back-off reaches five minutes, and a container between two crashes looks healed.

## Pod logs: Loki first, as of v0.13.0

`grafanaMcp.podLogSelector` puts a LogQL selector on the model's environment card and tells it
to read pod logs in Loki before `get_pod_logs`. The label names are the log shipper's, which is
why it is a value and not a default: this stack's collector writes `k8s_namespace_name` and
`k8s_pod_name`, promtail writes `namespace` and `pod`. A runbook that needs logs should say
"the previous container's logs" and name both sources, never `get_pod_logs` alone.

## Two things about the chaos fixtures

- **Do not delete the chaos fixtures between two runs.** A fixture that is deleted and brought up again is a new incident
  each time, and the fourth within the hour is flapping (`Ingest:FlapThreshold` 3, quarantined
  for `FlapCooldown`, four hours): suppressed, not investigated.
- **One fixture is up to three incidents.** The watcher's, under the Deployment; the alert's that
  names the pod (`KubePodCrashLooping`), under that pod, by design; and - when an incident of the
  workload was closed by a person in the last 24 hours - that closed one, reopened by the
  Deployment-level alert although one is already open (alerts reopen by fingerprint before they
  correlate; watcher signals never reopen). Each is investigated.
