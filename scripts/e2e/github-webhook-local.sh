#!/usr/bin/env bash
#
# GitHub's webhook (#250) against the LOCAL Tilt stack: the agent's webhook port (Tilt forwards
# 8186 -> 8086) and the GitHub stand-in (8110), both on the tailnet host in tilt_config.json.
#
#   scripts/e2e/github-webhook-local.sh
#
# Prerequisites (tilt_config.json): "github": "stand-in". The stand-in's Secret
# hephaisto-github-webhook-stand-in holds the secret signed with below; it is not a credential.
#
# What it proves, through the real ports:
#   W1  the port answers POST /github/webhook and nothing else; the console is not behind it
#   W2  an unsigned, a wrongly signed and an altered delivery are refused (401)
#   W3  a ping is answered (200), an event it does not wake on is accepted (202)
#   W4  a signed projects_v2_item delivery makes the agent read the board within seconds - twice,
#       the second right after the first read, when the next read on the interval is two minutes off
set -Eeuo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
H="$(jq -r '.host // "localhost"' "$REPO/tilt_config.json")"
HOOK="http://$H:8186/github/webhook"
STANDIN="http://$H:8110/github/control"
SECRET="stand-in-github-webhook-secret-0001"

# Within this many seconds of a delivery the board must have been read: minGap (3 s in
# values-dev-github.yaml) plus a board read on the stand-in.
WITHIN=20

PASS=0
FAIL=0
ok() { printf '  ok    %s\n' "$1"; PASS=$((PASS + 1)); }
no() { printf '  FAIL  %s\n' "$1"; FAIL=$((FAIL + 1)); }

sign() { printf '%s' "$1" | openssl dgst -sha256 -hmac "$SECRET" | awk '{print "sha256=" $NF}'; }

# deliver <event> <body> [signature]: prints the status code. An empty signature sends none.
deliver() {
    local event="$1" body="$2" sig="${3-$(sign "$2")}"
    local args=(-s -o /dev/null -w '%{http_code}' -m 10 -X POST "$HOOK"
        -H 'Content-Type: application/json' -H "X-GitHub-Event: $event"
        -H "X-GitHub-Delivery: $(uuidgen)" --data-binary "$body")
    [ -n "$sig" ] && args+=(-H "X-Hub-Signature-256: $sig")
    curl "${args[@]}" || true
}

expect() { # expect <what> <want> <got>
    if [ "$2" = "$3" ]; then ok "$1 ($3)"; else no "$1: wanted $2, got $3"; fi
}

# The stand-in's request numbers of GraphQL queries - board reads - after <seq>.
board_reads_since() {
    curl -s -m 10 "$STANDIN/requests" \
        | jq --argjson since "$1" '[.[] | select(.seq > $since and .path == "/graphql" and .operation == "query")] | length'
}

last_seq() { curl -s -m 10 "$STANDIN/requests" | jq '[.[].seq] | max // 0'; }

# wait_for_board_read <since> <seconds>: true once a board read after <since> was seen.
wait_for_board_read() {
    local since="$1" deadline=$((SECONDS + $2))
    while [ "$SECONDS" -lt "$deadline" ]; do
        [ "$(board_reads_since "$since")" -gt 0 ] && return 0
        sleep 1
    done
    return 1
}

curl -sf -m 5 -o /dev/null "$STANDIN/requests" || { echo "the GitHub stand-in does not answer at $STANDIN: is \"github\": \"stand-in\" set?" >&2; exit 2; }
[ "$(curl -s -o /dev/null -w '%{http_code}' -m 5 -X POST "$HOOK")" != "000" ] || { echo "nothing answers at $HOOK: is the agent's webhook on (values-dev-github.yaml)?" >&2; exit 2; }

echo "W1 the port answers the one route"
expect "GET on the route" 404 "$(curl -s -o /dev/null -w '%{http_code}' -m 10 "$HOOK")"
expect "the console's API on the webhook port" 404 "$(curl -s -o /dev/null -w '%{http_code}' -m 10 "http://$H:8186/api/version")"
expect "Alertmanager's webhook on the webhook port" 404 "$(curl -s -o /dev/null -w '%{http_code}' -m 10 -X POST "http://$H:8186/webhooks/alertmanager")"

echo "W2 only a signed delivery is believed"
expect "no signature" 401 "$(deliver issues '{}' '')"
expect "a wrong secret" 401 "$(deliver issues '{}' "$(printf '{}' | openssl dgst -sha256 -hmac wrong-secret | awk '{print "sha256=" $NF}')")"
expect "a body changed after signing" 401 "$(deliver issues '{"action":"edited!"}' "$(sign '{"action":"edited"}')")"

echo "W3 ping and other events"
expect "ping" 200 "$(deliver ping '{"zen":"Design for failure."}')"
expect "an event it does not wake on" 202 "$(deliver star '{"action":"created"}')"

echo "W4 a delivery makes the board be read now"
for round in 1 2; do
    since="$(last_seq)"
    start=$SECONDS
    expect "projects_v2_item, round $round" 202 "$(deliver projects_v2_item '{"action":"edited"}')"

    if wait_for_board_read "$since" "$WITHIN"; then
        ok "the board was read $((SECONDS - start)) s after round $round's delivery"
    else
        no "no board read within $WITHIN s of round $round's delivery"
    fi
done

echo
printf '%d passed, %d failed\n' "$PASS" "$FAIL"
[ "$FAIL" -eq 0 ]
