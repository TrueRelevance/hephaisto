# Testing and verifying

How a change is checked here, and why the test command is not `dotnet test`.

## Verifying a change

Prefer the running cluster over reasoning about it.

```sh
cd ~/hephaisto && dotnet build && ./scripts/test.sh
tilt trigger hephaisto --host $HOST_IP --port 10351
kubectl -n hephaisto logs deploy/hephaisto --tail=50
curl -s http://$H:8100/healthz

# RBAC is actually bounded: first three must be "no", the last "yes"
kubectl auth can-i delete secrets             --as=system:serviceaccount:hephaisto:hephaisto -A
kubectl auth can-i delete pods -n kube-system --as=system:serviceaccount:hephaisto:hephaisto
kubectl auth can-i create clusterrolebindings --as=system:serviceaccount:hephaisto:hephaisto
kubectl auth can-i delete pods -n hephaisto-chaos --as=system:serviceaccount:hephaisto:hephaisto
```

The **five-hop correlation test** is the acceptance test for the whole observability stack —
exemplar → trace → logs → metrics → service graph. It is written out in
`docs/verification.md`; if all five hops work, the traces, exemplar, OTLP metrics, OTLP logs
and both Grafana correlation configs are simultaneously proven.

## Testing

### Run tests with `./scripts/test.sh`, not `dotnet test`

`dotnet test` **cannot run this suite** on the current toolchain. Without a `global.json`
`test.runner` entry it hard-errors; with one it starts the test executable in
`--server dotnettestcli` mode and exits in ~200 ms reporting *"Zero tests ran"*.

This was checked against xunit.v3 3.2.2 and 4.0.0, with and without the VSTest adapter, and
with and without central transitive pinning — identical every time, so it is xunit.v3's
server-mode support rather than anything in this repo. A xunit.v3 test project is an
executable, and running it directly works: every test discovers and runs, and the exit code
is honest (0 on pass, non-zero otherwise), so CI is safe.

There is deliberately **no `global.json` in this repo.** Adding one turns a loud, actionable
error into a quiet *"Zero tests ran"* — and in a repo whose tests are the safety argument,
the loud failure is worth more. Revisit after a xunit.v3 bump.

Assertions are **AwesomeAssertions**, the Apache-2.0 community fork of FluentAssertions,
API- and namespace-compatible. FluentAssertions 8.x moved to a paid Xceed licence for
commercial use, so bumping to it is a procurement decision rather than a dependency bump.

The tests covering `PolicyEngine` are not routine coverage — **they are the argument that L3
is safe.** Treat a change that weakens them as a change to the safety model.

### Local database

`./scripts/dev-db.sh up` starts a throwaway Postgres 17 + pgvector on port **5433** and
applies the migrations; `down` removes it. It is a plain container, not the cluster's
database, so it cannot disturb anything in k3s. `tests/Hephaisto.IntegrationTests` reads
`ConnectionStrings__hephaisto` and **throws** if it is unset, rather than skipping silently.

If the pull fails with *"keychain cannot be accessed"*, docker's credential helper cannot
reach the macOS keychain from a non-interactive shell — run the script from a normal
terminal, or unlock the keychain once with
`security -v unlock-keychain ~/Library/Keychains/login.keychain-db`.

**The agent does not start without a database.** `Program.cs` awaits
`MigrateHephaistoDatabaseAsync()` before `RunAsync()`, and `AddHephaistoPersistence` throws at
registration when there is no connection string. That is deliberate — an agent that cannot
persist must not pretend to be healthy, because "no audit, no action" is only enforceable if
the audit store is known to be there.
