# Coding agents

*New in v0.16.0. Off by default.*

Coding agents run on a developer machine - the one that also holds the development cluster -
in [agent-deck](https://github.com/asheshgoplani/agent-deck) sessions. Hephaisto does not run
them and cannot reach that machine. A small **runner** there (`runner/` in this repository) pulls:
it asks Hephaisto which issues are for an agent, starts the sessions, hands each agent the reviews
of its pull request, and reports what runs. `/agents` in the console shows it.

```
planner: "hand to an agent"  ->  label `agent` + Status In progress  (GitHub)
runner:  GET /api/runner/work  ->  agent-deck launch  ->  agent opens a pull request
reviewer (pull request reviews): one review per head, from Hephaisto's account
runner:  the review  ->  agent-deck session send  ->  agent answers, pushes  ->  reviewed again
person:  merges
```

## Handing an issue over

On the planner, **hand to an agent** puts the label `agent` (`github.agents.label`) on the issue
and moves its Status to In progress; **take back from the agent** takes the label off and, from
In progress, moves it back to Ready. The label is the record: putting it on by hand on GitHub
does the same.

With `autoStart`, a person can also say in advance that an agent may take an issue: a **Ready**
issue that carries `agent-ready` is handed over unasked, while fewer than `maxActive` issues are
with an agent, highest priority first. The runner reports the start, and Hephaisto puts the
`agent` label and In progress on it under the runner's name.

## What the runner does on each pass

1. **Starts** an agent-deck session titled `owner/repo#n` for every issue for an agent that has
   none - only where the repository is checked out on the machine, and one agent per repository
   at a time (`~/dev` holds one checkout per repository). The agent is told to branch, implement,
   verify, and open ONE pull request ready for review that says `Closes owner/repo#n` - and never
   to merge.
2. **Hands on reviews.** It finds the session's pull request by its closing keyword, reads
   Hephaisto's reviews of it (account and marker, as Hephaisto reads them), and when the agent's
   turn is over sends it the newest one it has not handed on - unless it is an approval. The
   agent answers on GitHub and pushes; the push is reviewed again, until the reviewer's last round.
3. **Reports** every session of its group - status, pull request, reviews, what it waits for.

## Configuration

```yaml
github:
  agents:
    enabled: true
    logins: [Flou21]       # the GitHub accounts a runner may act as
    label: agent
    staleAfter: "00:03:00"
    autoStart:
      enabled: false
      label: agent-ready
      maxActive: 2
```

It needs the planner (an issue is handed over on its board) and is most useful with
[pull request reviews](./pull-request-reviews) on for the same repositories.

**How a runner is known.** `/api/runner/*` is outside the console's sign-in. The runner sends the
GitHub token it already has (`gh auth token`) as a bearer token; Hephaisto asks GitHub whose it is
(`GET /user`) and accepts it only for a login in `logins`. It keeps the token's SHA-256 and the
answer for ten minutes, never the token. While agents are off the routes answer 404.

The runner's own setup is `runner/README.md`.
