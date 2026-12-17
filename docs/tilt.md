# Tilt on the dev cluster

How Hephaisto runs on this machine: the chart, the ports, the toggles, and what went wrong before.

## Tilt deploys the chart, not the manifests

`tilt up` renders `charts/hephaisto` with `values-dev.yaml` and applies that. Every start is
therefore a render test of the chart a consumer installs, and dev and prod cannot drift into
two sources of truth. `infra/app/*.yaml` is kept as the reference for what this cluster ran
before the chart existed; it is no longer applied.

Two consequences that cost an afternoon to find:

- **Moving an object between Tilt resources needs a RESTART, not a re-evaluation.** Tilt
  re-evaluated the switch to the chart happily and reported everything ok - then garbage
  collected the ServiceAccount, ConfigMaps and NetworkPolicies a second after applying them,
  because the *previous* Tiltfile's `uncategorized` resource still owned them and they were no
  longer in its set. The symptom was `serviceaccount "hephaisto" not found` on a pod that
  could not start. Stop Tilt and `tilt up` again; never `tilt down`.
- **`values-dev.yaml` sets `securityContext.readOnlyRootFilesystem: false` and a 3Gi limit,
  and both are load-bearing.** Tilt runs the DEV image, whose entrypoint is `dotnet watch` - a
  compiler. With a read-only root it dies at startup with `Read-only file system:
  '/app/src/Hephaisto.Core/obj/Debug'`, which reads like a permissions bug and is a design
  mismatch; at 1Gi it is OOM-killed about ninety seconds after every hot reload. The chart's
  defaults (read-only, 1Gi) are correct for the published image and wrong for this one.

## Tilt is the inner loop, on port 10351

**Run Tilt from `~/hephaisto`.** It coexists with the `~/work` instance already running
detached on 10350; the two share a cluster but no ports.

```sh
cd ~/hephaisto && tilt up --host $HOST_IP --port 10351

# every other tilt CLI call needs the same two flags, because the client
# defaults to localhost:10350 and the server is no longer there
tilt logs   -f hephaisto        --host $HOST_IP --port 10351
tilt trigger  hephaisto         --host $HOST_IP --port 10351
```

`$HOST_IP` is the `host-ip` value from `tilt_config.json`. **`--host` is not optional.** The
port-forwards in the Tiltfile bind to that interface because each one passes `host=`
explicitly, but Tilt's own web UI is a separate server that defaults to `127.0.0.1` — so
without the flag every service below is reachable from another machine and the Tilt UI alone
is not, which reads as a network problem rather than a missing flag.

Because the forwards bind to that interface, **use that hostname, not `localhost`** — not
even from a shell on this machine. Throughout the docs it is `$H`:

```fish
set -x H (jq -r '.host // "localhost"' ~/hephaisto/tilt_config.json)
```

| What | Port | |
|---|---|---|
| Hephaisto UI | 8100 |
| Prometheus | 9090 |
| Grafana | 3030 |
| Alertmanager | 9093 |
| Loki | 3100 |
| Tempo | 3200 |
| OTel Collector (OTLP grpc / http) | 4317 / 4318 |
| grafana-mcp | 8200 |
| Aspire Dashboard | 18888 |
| Postgres | 5433 |
| Tilt UI | 10351 | (needs `--host`, see above) |

### The Gemini key

`scripts/bootstrap-secrets.sh` creates every secret except this one, which it skips unless
`HEPHAISTO_GEMINI_API_KEY` is exported. The alternative, and the easier one:

```sh
$EDITOR secrets/hephaisto-llm.secret.yaml     # replace the placeholder
kubectl apply -f secrets/hephaisto-llm.secret.yaml
kubectl -n hephaisto rollout restart deploy/hephaisto
```

It uses `stringData`, so the key goes in verbatim — no base64. The file is gitignored twice
(`secrets/` and `*.secret.yaml`) and is the only place in the repo allowed to hold a live
credential.

**A wrong key is quiet.** The agent does not crash without a valid one: the model call fails,
the incident escalates with the error, and detection, dedup, correlation and the UI carry on.
So confirm it took, rather than assuming — the chat span in Tempo carries
`gen_ai.usage.input_tokens` once a call actually succeeds:

```sh
curl -s -G "http://$H:3200/api/search" --data-urlencode 'q={name=~"chat.*"}' | jq '.traces | length'
```

### Never run a bare `tilt down`

It runs `helm uninstall` on the observability stack and takes the Grafana PVC with it. Every
dashboard and datasource here is declarative precisely so that losing the PVC costs nothing —
**do not create dashboards by hand in the Grafana UI**, they will not survive and they will
not be in git.

### Chaos fixtures never start on their own

`infra/chaos/` breaks the cluster in ten documented ways. Each scenario is
`auto_init=False, trigger_mode=TRIGGER_MODE_MANUAL`, so `tilt up` never brings up a
deliberately broken cluster by accident. `c9-memhog` causes node-level memory pressure —
**run it alone and deliberately.**

`infra/chaos/README.md` maps each scenario to the alert, PromQL, LogQL and Kubernetes event
it should produce. That table is the agent's regression suite; keep it accurate.

### Pin every chart version

A `helm_resource` without an explicit `--version` resolves "latest", which will silently
major-upgrade Prometheus on some future `tilt up`.

### Code fixes on the dev cluster

Three `tilt_config.json` toggles, all off in the sample:

| Toggle | Default | Effect |
|---|---|---|
| `coder` | `false` | `codeFix.enabled`, layers `values-dev-coder.yaml` |
| `coder-mode` | `plan` | `codeFix.mode`: `off`, `plan` or `pr` |
| `local-llm` | = `coder` | the agent investigates with Ollama at `host-ip:11434` (`gpt-oss:120b`) instead of Gemini |

Nothing in the cluster plans or pushes: a runner pointed at this dev Hephaisto takes the task. Without one it waits.

### A new agent pod first runs the build its image was made with

For the seconds until Tilt has synced the tree and `dotnet watch` has rebuilt. A suite that restarts the agent
runs that old code against everything it replays. Before a gate run, rebuild the image under the tag the
Deployment names, inside the VM:
`rdctl shell sh -c "cd $HOME/hephaisto && docker build -q -t <the Deployment's image> -f Dockerfile.dev ."`,
then delete the pod.

If a Tilt image build fails with "keychain cannot be accessed", pre-pull its base image with a stub
`docker-credential-osxkeychain` on PATH and `tilt trigger` it; never `kubectl apply` a Tilt-built manifest by
hand - it replaces the image.
