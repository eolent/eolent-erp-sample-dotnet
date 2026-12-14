#!/usr/bin/env bash
# End-to-end check of the purchase-request flow against a running host (src/Eolent.Samples.Erp) and a mail catcher.
#   EOLENT_SAMPLE_TOKENS_FILE=tokens.env BASE=http://localhost:18081 CATCHER=http://127.0.0.1:8097 scripts/e2e-purchasing.sh
# It uses: the tokens file the host writes (EOLENT_TOKEN_ANN, _BOB, _CAROL, _ERIN, _TENANT_B), the application's /api/purchasing/requests, the Approvals API, and the catcher's GET /received
# (an `items` list with `to` and the raw message). The mail subjects are the module's (Approvals.Mail.* in its i18n/en.json): a changed subject fails the step that names it.
# Titles carry a per-run tag, so mail of an earlier run in the catcher never satisfies a check.
# Covers: submit (two steps), My approvals, four-eyes refusal, approve through both steps, reject, withdraw, the e-mails to the approvers and to the requester, another tenant seeing nothing.
set -euo pipefail
BASE=${BASE:-http://localhost:18081}
CATCHER=${CATCHER:-http://127.0.0.1:8097}
TOKENS=${EOLENT_SAMPLE_TOKENS_FILE:?set EOLENT_SAMPLE_TOKENS_FILE to the tokens file of the host}
OUT=$(mktemp)
trap 'rm -f "$OUT"' EXIT
tok() { local v; v=$(grep "^EOLENT_TOKEN_$(echo "$1" | tr a-z A-Z)=" "$TOKENS" | cut -d= -f2-); [[ -n "$v" ]] || { echo "no token $1 in $TOKENS" >&2; exit 1; }; echo "$v"; }
call() { # who method path [body] -> prints "status body"
  local who=$1 method=$2 path=$3 body=${4:-}
  curl -s -o "$OUT" -w '%{http_code}' -X "$method" -H "Authorization: Bearer $(tok "$who")" -H 'Content-Type: application/json' -H "Idempotency-Key: e2e-$RANDOM-$RANDOM" ${body:+-d "$body"} "$BASE$path"; echo " $(cat "$OUT")"
}
fail() { echo "FAIL: $*" >&2; exit 1; }
status() { echo "${1:0:3}"; }
field() { python3 -c "import sys,json;d=json.loads(sys.stdin.read().split(' ',1)[1]);print(eval(sys.argv[1]))" "$1"; }
RUN=$RANDOM$RANDOM
# Polls the catcher until a message with this subject goes to this address (here-strings: a pipe into grep -q can fail under pipefail on a large history).
wait_mail() {
  local subject=$1 to=$2 m=""
  for _ in $(seq 1 40); do
    m=$(curl -sf "$CATCHER/received" || true)
    python3 -c "import sys,json;items=json.load(sys.stdin)['items'];sys.exit(0 if any(('Subject: '+sys.argv[1]) in i['raw'] and sys.argv[2] in i['to'] for i in items) else 1)" "$subject" "$to" <<<"$m" 2>/dev/null && return 0
    sleep 1
  done
  echo "no mail '$subject' to $to: ${m:0:300}" >&2; return 1
}
wait_status() { # who id expected
  local r
  for _ in $(seq 1 30); do r=$(call "$1" GET "/api/purchasing/requests/$2"); [[ "$(echo "$r" | field "d['status']")" == "$3" ]] && return 0; sleep 1; done
  fail "request $2 is not $3: $r"
}

echo "1. Ann asks for a purchase of 80 000 CZK (head of department, then finance)"
r=$(call ann POST /api/purchasing/requests '{"title":"Laptops '$RUN'","amount":80000}'); [[ $(status "$r") == 201 ]] || fail "submit: $r"
id=$(echo "$r" | field "d['id']"); approval=$(echo "$r" | field "d['approvalRequestId']")
[[ "$(echo "$r" | field "d['status']")" == "pending approval" ]] || fail "a new request waits for approval: $r"

echo "2. Bob (head of department) sees it in My approvals, Carol (finance) does not yet"
r=$(call bob GET /api/v1/approvals/inbox); grep -q "$approval" <<<"$r" || fail "inbox of bob: $r"
r=$(call carol GET /api/v1/approvals/inbox); grep -q "$approval" <<<"$r" && fail "carol sees it before the first step is decided: $r"

echo "3. Ann cannot decide her own request (four-eyes)"
r=$(call ann POST "/api/v1/approvals/requests/$approval/actions/decide" '{"step":0,"outcome":"approve"}'); [[ $(status "$r") == 403 ]] || fail "own request should be 403: $r"

echo "4. Bob approves the first step; Carol approves the second"
r=$(call bob POST "/api/v1/approvals/requests/$approval/actions/decide" '{"step":0,"outcome":"approve","comment":"Needed for the new hires"}'); [[ $(status "$r") == 200 ]] || fail "bob: $r"
r=$(call carol GET /api/v1/approvals/inbox); grep -q "$approval" <<<"$r" || fail "inbox of carol: $r"
r=$(call carol POST "/api/v1/approvals/requests/$approval/actions/decide" '{"step":1,"outcome":"approve"}'); [[ $(status "$r") == 200 ]] || fail "carol: $r"

echo "5. The purchase request becomes approved (the application follows the event)"
wait_status ann "$id" approved

echo "6. A purchase of 10 000 CZK has one step (finance is skipped); Bob rejects it with a comment"
r=$(call ann POST /api/purchasing/requests '{"title":"Chairs '$RUN'","amount":10000}'); [[ $(status "$r") == 201 ]] || fail "submit 2: $r"
id2=$(echo "$r" | field "d['id']"); approval2=$(echo "$r" | field "d['approvalRequestId']")
r=$(call bob POST "/api/v1/approvals/requests/$approval2/actions/decide" '{"step":0,"outcome":"reject","comment":"Not this quarter"}'); [[ $(status "$r") == 200 ]] || fail "reject: $r"
wait_status ann "$id2" rejected

echo "7. Ann withdraws a request while it waits"
r=$(call ann POST /api/purchasing/requests '{"title":"Cables '$RUN'","amount":500}'); [[ $(status "$r") == 201 ]] || fail "submit 3: $r"
id3=$(echo "$r" | field "d['id']"); approval3=$(echo "$r" | field "d['approvalRequestId']")
r=$(call ann POST "/api/v1/approvals/requests/$approval3/actions/withdraw"); [[ $(status "$r") =~ ^(200|204)$ ]] || fail "withdraw: $r"
wait_status ann "$id3" withdrawn

echo "8. The e-mails: the approvers are asked, the requester hears each outcome"
wait_mail "Approval needed: Laptops $RUN" bob@alpha.example || fail "no mail to Bob"
wait_mail "Approval needed: Laptops $RUN" carol@alpha.example || fail "no mail to Carol"
wait_mail "Approved: Laptops $RUN" ann@alpha.example || fail "no approval mail to Ann"
wait_mail "Rejected: Chairs $RUN" ann@alpha.example || fail "no rejection mail to Ann"
wait_mail "Withdrawn: Cables $RUN" ann@alpha.example || fail "no withdrawal mail to Ann"

echo "9. Another tenant sees none of it"
r=$(call tenant_b GET /api/purchasing/requests); [[ $(status "$r") == 200 ]] || fail "tenant b list: $r"
grep -q "$RUN" <<<"$r" && fail "tenant B sees the requests of tenant A: $r"
r=$(call tenant_b GET "/api/purchasing/requests/$id"); [[ $(status "$r") == 404 ]] || fail "tenant B reads a request of tenant A: $r"
echo "OK"
