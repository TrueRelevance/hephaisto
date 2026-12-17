# The Teams bot and the pager suite

Everything between an incident and the person who is told.

## The Teams bot, as of v0.9.0-rc4

`notifications.teamsBot`: one board in a channel, edited in place, and alerts by personal chat.
`src/Hephaisto.Agent/Notifications/TeamsBot/`. Four things to know before touching it:

- **It must never delete.** Teams leaves "This message has been deleted." behind for a channel
  post and for a reply alike. `ITeamsBotClient` has no delete and a test asserts it stays that
  way. A message goes away by being edited into something smaller.
- **An edit notifies nobody.** Anything that needs a person is a NEW message, to their personal
  chat with the bot. Do not "simplify" an alert into an edit of the board.
- **Its cards show the present, not a snapshot** - the one channel where that is true. The
  reconciler compares on a timer; there is no queue of edits. What a lock screen announces is
  kept out of the content hash, and hashing it back in edits every alert once for no reason.
- **A channel must be constructible by a singleton.** `NotificationChannelProbe` holds every
  channel for the life of the process, so a channel takes `IServiceScopeFactory`, never a
  `HephaistoDbContext` ([#121](backlog.md#121)).
- **There is exactly one inbound route from Microsoft**, and it is off by default:
  `POST /api/teams/messages` for the buttons that act (`notifications.teamsBot.actions`, #124):
  acknowledge, assign to me and reinvestigate for any member of the team; close for the Entra
  object ids in `actions.approvers`; approve and deny for the same people, and only with
  `actions.approvals.enabled`. Its own port (8082) where nothing else answers, its own
  `BotFramework` JWT scheme - never the console's - and a key endorsement check a stock validator
  skips. Do not map anything else onto that port, and do not add a verb without a handler and a
  test (`TeamsBotVerbs`).
- **A card is the same for everybody**, so a button is never hidden per person. What is drawn
  follows the configuration and the incident's state; who may press it is decided at the click,
  and each click calls the `IncidentQueries` method the console calls - never the database.

Locally: `tilt_config.json` `"teams-bot": "stand-in"` deploys `teams-stand-in` in `hephaisto-obs`
and points the agent at it; `curl http://$H:8110/teams/messages` shows what Teams would show, and
`curl -X POST http://$H:8110/teams/click -H 'content-type: application/json' -d '{"incidentId":"<id>","verb":"acknowledge","user":"oncall@example.com"}'`
signs a click the way Microsoft would and delivers it to the agent's actions port (vary `appId`,
`tenant`, `user` or `"endorse": false` to see each refusal). `"verb": "close"` takes a `"reason"`,
`"approve"` and `"deny"` an `"actionId"`, and only `oncall@example.com` is an approver there: the
stand-in derives an object id from the address (`curl http://$H:8110/teams/members` lists them),
and `values-dev-teams-bot.yaml` names that one.
The pager suite cannot make an action wait for approval (its model plans nothing), so an approval
that runs is unit-tested and has to be clicked through by hand here.
`"real"` needs `charts/hephaisto/values-dev-teams-bot.local.yaml` (ignored by git) and the Secret
`hephaisto-notification-teams-bot`, both made by hand. **Do not test against a channel people
read**: a test board cannot be removed afterwards.

## The pager suite, as of v0.10.0

`scripts/e2e/pager.sh` is how a change to anything between an alert arriving and a person being
told is accepted. **A change there is not done when its unit tests pass; it is done when its
scenarios are green here and in CI.** Nobody verifies paging by hand at every change, and before
this suite nothing could.

```sh
# tilt_config.json: "pager-e2e": true (overrides local-llm and teams-bot), then
scripts/e2e/pager-local.sh                  # every scenario, about 15 minutes
scripts/e2e/pager-local.sh --only P05,P09   # some
scripts/e2e/pager-local.sh --list           # what exists, and what is known red
```

- **The model is a stand-in** (`LlmStandIn.cs`, in the receiver's binary, Service
  `model-stand-in`): every investigation concludes at once with one ungrounded finding, so every
  incident escalates. `POST /llm/hold` makes it wait; `GET /llm/requests` is what it was asked.
- **`scripts/e2e/pager/KNOWN_RED`** lists scenarios that land before their fix. Green and still
  listed fails the run, so the fix and the removal land in one commit.
- **Windows are seconds** (`scripts/e2e/values-pager.yaml`). The suite relies on their order,
  never their size. A scenario gets its own alert names (`pager_name`), so nothing it asserts
  depends on another scenario or an earlier run.
- **The stand-in's image is a fixed tag.** After changing `infra/e2e/notification-receiver`,
  `kubectl -n hephaisto-obs rollout restart deploy/teams-stand-in`; pager-local.sh refuses a
  stand-in that predates the model.
- **Run it LAST when the chaos fixtures are up, or wait an hour after it.** Its values set
  `incidents.healedAfter` to 20 seconds, and a crash-looping `shop-api` or `catalog-api` looks
  healed between two crashes: on 2026-10-07 a fifteen-minute run opened four incidents for
  `shop-api` and five for `catalog-api`. A code-fix suite started a minute later found c15
  flap-suppressed (`Ingest:FlapThreshold` 3 in an hour) and failed with "no primary finding".
  Nothing clears that but the hour.
