#!/usr/bin/env bash
# End-to-end check of the sales story against a running host (src/Eolent.Samples.Erp): a lead is converted into a person, a company and a deal, the deal is won, and the won deal ends in a draft invoice.
#   EOLENT_SAMPLE_TOKENS_FILE=tokens.env BASE=http://localhost:18081 scripts/e2e-crm.sh
# It uses: the tokens file the host writes (EOLENT_TOKEN_TENANT_A, _TENANT_B), the CRM API (/api/v1/crm), Parties and Invoicing (/api/v1/companies, /api/v1/invoices). The invoice is made by the host's own subscriber
# (Sales.cs) when the event of the stage change is delivered, so the script polls for it. Names carry a per-run tag, so records of an earlier run never satisfy a check.
# Covers: the data the host seeds (a lead, a converted lead, a won deal with its invoice), convert, win, the draft invoice (customer, line, amount), winning again makes no second invoice, another tenant seeing nothing.
set -euo pipefail
BASE=${BASE:-http://localhost:18081}
TOKENS=${EOLENT_SAMPLE_TOKENS_FILE:?set EOLENT_SAMPLE_TOKENS_FILE to the tokens file of the host}
OUT=$(mktemp)
HEADERS=$(mktemp)
trap 'rm -f "$OUT" "$HEADERS"' EXIT
tok() { local v; v=$(grep "^EOLENT_TOKEN_$(echo "$1" | tr a-z A-Z)=" "$TOKENS" | cut -d= -f2-); [[ -n "$v" ]] || { echo "no token $1 in $TOKENS" >&2; exit 1; }; echo "$v"; }
# who method path [body] [if-match] -> prints "status body"
call() {
  local who=$1 method=$2 path=$3 body=${4:-} match=${5:-}
  curl -g -s -D "$HEADERS" -o "$OUT" -w '%{http_code}' -X "$method" -H "Authorization: Bearer $(tok "$who")" -H 'Content-Type: application/json' -H "Idempotency-Key: e2e-$RANDOM-$RANDOM" ${match:+-H "If-Match: $match"} ${body:+-d "$body"} "$BASE$path"; echo " $(cat "$OUT")"
}
fail() { echo "FAIL: $*" >&2; exit 1; }
status() { echo "${1:0:3}"; }
field() { python3 -c "import sys,json;d=json.loads(sys.stdin.read().split(' ',1)[1]);print(eval(sys.argv[1]))" "$1"; }
RUN=$RANDOM$RANDOM

echo "1. The host's own data: three leads, and the won deal of the seed names an invoice of its company"
# The list of leads shows the open ones; a converted lead is history and is asked for by its status.
r=$(call tenant_a GET "/api/v1/crm/leads?limit=100"); [[ $(status "$r") == 200 ]] || fail "leads: $r"
grep -q '"name":"Ada Lovelace"' <<<"$r" || fail "the open lead Ada Lovelace is missing: $r"
r=$(call tenant_a GET "/api/v1/crm/leads?limit=100&filter[status]=converted"); [[ $(status "$r") == 200 ]] || fail "converted leads: $r"
for name in "Alan Turing" "Grace Hopper"; do grep -q "\"name\":\"$name\"" <<<"$r" || fail "the converted lead $name is missing: $r"; done
r=$(call tenant_a GET "/api/v1/crm/opportunities?limit=100&filter[state]=won"); [[ $(status "$r") == 200 ]] || fail "won deals: $r"
seeded=$(echo "$r" | field "[i['id'] for i in d['items'] if i['name'] == 'Compiler Works: annual licence'][0]") || fail "the seeded won deal is missing: $r"
r=$(call tenant_a GET "/api/v1/crm/opportunities/$seeded"); [[ $(status "$r") == 200 ]] || fail "seeded deal: $r"
[[ "$(echo "$r" | field "[x['module'] + '/' + x['entityType'] for x in d['documents']]")" == "['invoicing/Invoice']" ]] || fail "the seeded won deal does not name its invoice: $r"

echo "2. A lead of this run is converted into a person, a company and a deal in the proposal stage"
r=$(call tenant_a POST /api/v1/crm/leads '{"name":"Edsger Dijkstra","email":"edsger.'$RUN'@semaphore.example","companyName":"Semaphore '$RUN' s.r.o.","country":"CZ","source":"web"}'); [[ $(status "$r") == 201 ]] || fail "create lead: $r"
lead=$(echo "$r" | field "d['id']"); etag=$(echo "$r" | field "d['version']")
r=$(call tenant_a GET /api/v1/crm/pipelines); [[ $(status "$r") == 200 ]] || fail "pipelines: $r"
proposal=$(echo "$r" | field "[s['id'] for s in d['items'][0]['stages'] if s['name'] == 'proposal'][0]")
won=$(echo "$r" | field "[s['id'] for s in d['items'][0]['stages'] if s['kind'] == 'won'][0]")
open_stage=$(echo "$r" | field "[s['id'] for s in d['items'][0]['stages'] if s['name'] == 'negotiation'][0]")
r=$(call tenant_a POST "/api/v1/crm/leads/$lead/actions/convert" '{"person":{"confirmDistinct":true},"company":{},"opportunity":{"name":"Semaphore '$RUN': licence","stageId":"'$proposal'","value":90000,"currency":"CZK"}}' "\"$etag\""); [[ $(status "$r") == 200 ]] || fail "convert: $r"
[[ "$(echo "$r" | field "d['status']")" == "converted" ]] || fail "the lead is not converted: $r"
company=$(echo "$r" | field "d['convertedCompanyId']"); person=$(echo "$r" | field "d['convertedPersonId']"); deal=$(echo "$r" | field "d['convertedOpportunityId']")
r=$(call tenant_a GET "/api/v1/companies/$company"); [[ $(status "$r") == 200 ]] || fail "the company is in Parties: $r"
grep -q "Semaphore $RUN" <<<"$r" || fail "the company has the lead's company name: $r"
r=$(call tenant_a GET "/api/v1/people/$person"); [[ $(status "$r") == 200 ]] || fail "the person is in Parties: $r"
r=$(call tenant_a GET "/api/v1/crm/opportunities/$deal"); [[ $(status "$r") == 200 ]] || fail "deal: $r"
[[ "$(echo "$r" | field "len(d['documents'])")" == "0" ]] || fail "an open deal names no invoice: $r"

echo "3. The deal is won: a draft invoice for the company appears and the deal names it"
etag=$(echo "$r" | field "d['version']")
r=$(call tenant_a POST "/api/v1/crm/opportunities/$deal/actions/set-stage" '{"stageId":"'$won'"}' "\"$etag\""); [[ $(status "$r") =~ ^(200|204)$ ]] || fail "win: $r"
invoice=""
for _ in $(seq 1 40); do
  r=$(call tenant_a GET "/api/v1/crm/opportunities/$deal")
  invoice=$(echo "$r" | field "([x['entityId'] for x in d['documents'] if x['module'] == 'invoicing' and x['entityType'] == 'Invoice'] or [''])[0]")
  [[ -n "$invoice" ]] && break
  sleep 1
done
[[ -n "$invoice" ]] || fail "the won deal does not name an invoice after 40 seconds: $r"
r=$(call tenant_a GET "/api/v1/invoices/$invoice"); [[ $(status "$r") == 200 ]] || fail "invoice: $r"
[[ "$(echo "$r" | field "d['status']")" == "draft" ]] || fail "the invoice is a draft until a person confirms it: $r"
[[ "$(echo "$r" | field "d['customerCompanyId']")" == "$company" ]] || fail "the invoice is not for the company of the deal: $r"
[[ "$(echo "$r" | field "[(l['narration'], l['quantity'], l['unitPrice']) for l in d['lines']]")" == "[('Semaphore $RUN: licence', 1.0, 90000.0)]" ]] || fail "the invoice has one line of the deal's value: $r"

echo "4. The deal is reopened and won again: still one invoice"
etag=$(call tenant_a GET "/api/v1/crm/opportunities/$deal" | field "d['version']")
r=$(call tenant_a POST "/api/v1/crm/opportunities/$deal/actions/set-stage" '{"stageId":"'$open_stage'"}' "\"$etag\""); [[ $(status "$r") =~ ^(200|204)$ ]] || fail "reopen: $r"
etag=$(call tenant_a GET "/api/v1/crm/opportunities/$deal" | field "d['version']")
r=$(call tenant_a POST "/api/v1/crm/opportunities/$deal/actions/set-stage" '{"stageId":"'$won'"}' "\"$etag\""); [[ $(status "$r") =~ ^(200|204)$ ]] || fail "win again: $r"
# The event of the second win is delivered within the outbox's poll interval (a few seconds); the wait is a time, not a signal, so this step can only fail when the handler is wrong, never prove it right alone: the handler's check is read in Sales.cs.
sleep 8
r=$(call tenant_a GET "/api/v1/crm/opportunities/$deal")
[[ "$(echo "$r" | field "len([x for x in d['documents'] if x['module'] == 'invoicing'])")" == "1" ]] || fail "winning again must not make a second invoice: $r"
r=$(call tenant_a GET "/api/v1/invoices?limit=100"); [[ $(status "$r") == 200 ]] || fail "invoices: $r"
[[ "$(echo "$r" | field "len([i for i in d['items'] if i['customerCompanyId'] == '$company'])")" == "1" ]] || fail "one invoice for the company of the deal: $r"

echo "5. Another tenant sees none of it"
r=$(call tenant_b GET "/api/v1/crm/opportunities?limit=100"); [[ $(status "$r") == 200 ]] || fail "tenant b deals: $r"
grep -q "$RUN" <<<"$r" && fail "tenant B sees the deals of tenant A: $r"
r=$(call tenant_b GET "/api/v1/crm/leads/$lead"); [[ $(status "$r") == 404 ]] || fail "tenant B reads a lead of tenant A: $r"
r=$(call tenant_b GET "/api/v1/invoices/$invoice"); [[ $(status "$r") == 404 ]] || fail "tenant B reads an invoice of tenant A: $r"
echo "OK"
