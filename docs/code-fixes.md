# Code fixes

Since v0.17.0-rc25 (2026-12-12) nothing runs in an in-cluster Job. What did - a code fix's plan and
implementation, triage, reviews, investigations - is a task or an ask the runner on the developer machine takes
(`runner/README.md`). Where an identifier or an older sentence here still says *Job*, that is what it means.

## The stage, as of v0.9.0

A second, separately gated stage: an escalation whose grounded primary finding points at code, on a workload
mapped in `codeFix.repositories`, gets a plan from a Claude session on the developer machine. Plan
automatically, implement only after a human approves, and only a person merges. Things to know before touching it:

- **Its own mode, and silence is Off.** `CodeFixMode {Off, Plan, Pr}` - env `CodeFix__Mode` plus the
  `codeFixMode` key of `hephaisto-switches`, most restrictive wins, and the agent's kill switch (Off, emergency
  stop, runaway latch) overrides it *by arm*. `AgentMode.Observe` does not refuse; that is the point.
- **The contract is vendored.** `dev-context/schemas` (TrueRelevance/dev-context) is the source of truth;
  `scripts/sync-schemas.sh` copies it into `src/Hephaisto.Agent/CodeFix/Contract/schemas` with a
  `SCHEMAS.lock`. Never edit the copy; a parity test fails on a hand edit.
- **A task waits until a runner takes it** (`RunnerTasks`, `GET /api/runner/work`), then has its phase's
  deadline. A restart of Hephaisto forgets it and the attempt fails.
- **The session only commits.** The runner checks the branch, a clean tree and that no protected path changed
  (`.github/**`, `.claude/**`, `Dockerfile*`, ...), asks Hephaisto whether the task is still open, pushes that
  one branch and opens the pull request, ready for review.
- **Hephaisto creates no Job anywhere.** `RbacSelfCheck` refuses to boot if it could, cluster-wide.

Locally: `"coder": true` and `"local-llm": true` in `tilt_config.json` ([tilt.md](tilt.md)) - never Gemini.
