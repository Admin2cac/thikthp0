#!/usr/bin/env bash
set -Eeuo pipefail
API_URL="${API_URL:-http://127.0.0.1:5080}"
RABBITMQ_URL="${RABBITMQ_URL:-http://127.0.0.1:15672}"
RABBITMQ_USER="${RABBITMQ_USER:-notifyapp}"
RABBITMQ_PASS="${RABBITMQ_PASS:-notifyapp-dev-only-change-me}"
BODY_FILE="$(mktemp)"
BODY_FILE_2="$(mktemp)"
PASS_COUNT=0
cleanup() { rm -f "$BODY_FILE" "$BODY_FILE_2" /tmp/e2e-start-1.code /tmp/e2e-start-2.code /tmp/e2e-recipient-1.code /tmp/e2e-recipient-2.code /tmp/e2e-retry-1.code /tmp/e2e-retry-2.code /tmp/e2e-start-queue-1.code /tmp/e2e-start-queue-2.code /tmp/e2e-retry-queue-1.code /tmp/e2e-retry-queue-2.code; }
trap cleanup EXIT
fail() { echo "FAIL: $1"; echo "Response body:"; cat "$BODY_FILE" 2>/dev/null || true; exit 1; }
assert_status() {
  local expected="$1" actual="$2" description="$3"
  [[ "$actual" == "$expected" ]] || fail "$description — expected HTTP $expected, got HTTP $actual"
  PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: $description (HTTP $actual)"
}
request() {
  local method="$1" path="$2" payload="${3:-}"
  if [[ -n "$payload" ]]; then
    curl --silent --show-error --max-time 30 -o "$BODY_FILE" -w '%{http_code}' -X "$method" "$API_URL$path" -H 'Content-Type: application/json' --data "$payload"
  else
    curl --silent --show-error --max-time 30 -o "$BODY_FILE" -w '%{http_code}' -X "$method" "$API_URL$path"
  fi
}
wait_for_campaign() {
  local campaign_id="$1" expected_terminal="$2" attempts="${3:-50}"
  local i status pending
  for ((i=1; i<=attempts; i++)); do
    curl --silent --show-error --max-time 10 "$API_URL/campaigns/$campaign_id" -o "$BODY_FILE" || true
    status="$(jq -r '.status // empty' "$BODY_FILE" 2>/dev/null || true)"
    pending="$(jq -r '.pendingCount // -1' "$BODY_FILE" 2>/dev/null || true)"
    if [[ "$pending" == "0" && ( "$status" == "Completed" || "$status" == "CompletedWithErrors" ) ]]; then
      [[ "$status" == "$expected_terminal" ]] || fail "Campaign $campaign_id expected $expected_terminal but was $status"
      return 0
    fi
    sleep 1
  done
  fail "Campaign $campaign_id did not reach terminal state $expected_terminal"
}
queue_messages() {
  local queue="$1"
  curl --silent --show-error --max-time 10 -u "$RABBITMQ_USER:$RABBITMQ_PASS" "$RABBITMQ_URL/api/queues/%2F/$queue" | jq -r '.messages // 0'
}

echo "=== E2E: API / PostgreSQL / RabbitMQ health ==="
for i in {1..60}; do
  if curl --silent --fail "$API_URL/health" -o "$BODY_FILE" && jq -e '.status == "Healthy" and .database == "Connected" and .rabbitmq == "Connected"' "$BODY_FILE" >/dev/null; then break; fi
  [[ "$i" != "60" ]] || fail "API health did not report PostgreSQL and RabbitMQ connected"
  sleep 2
done
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: API, PostgreSQL and RabbitMQ healthy"

echo "=== E2E: recipient validation ==="
HTTP="$(request POST /recipients '{"fullName":"E2E Recipient","email":"e2e-recipient-unique@example.test","phoneNumber":"+84901234567"}')"
assert_status 201 "$HTTP" "Create valid recipient"
HTTP="$(request POST /recipients '{"fullName":"Duplicate Recipient","email":"E2E-RECIPIENT-UNIQUE@example.test","phoneNumber":"0901234567"}')"
assert_status 409 "$HTTP" "Reject duplicate recipient email case-insensitively"
LONG_NAME="$(python3 -c 'print("N"*151)')"
PAYLOAD="$(jq -n --arg name "$LONG_NAME" '{fullName:$name,email:"long-name@example.test",phoneNumber:"0901234567"}')"
HTTP="$(request POST /recipients "$PAYLOAD")"
assert_status 400 "$HTTP" "Reject FullName over 150 characters"
LONG_EMAIL="$(python3 -c 'print("a"*190 + "@example.test")')"
PAYLOAD="$(jq -n --arg email "$LONG_EMAIL" '{fullName:"Long Email",email:$email,phoneNumber:"0901234567"}')"
HTTP="$(request POST /recipients "$PAYLOAD")"
assert_status 400 "$HTTP" "Reject Email over 200 characters"
LONG_PHONE="$(python3 -c 'print("1"*31)')"
PAYLOAD="$(jq -n --arg phone "$LONG_PHONE" '{fullName:"Long Phone",email:"long-phone@example.test",phoneNumber:$phone}')"
HTTP="$(request POST /recipients "$PAYLOAD")"
assert_status 400 "$HTTP" "Reject PhoneNumber over 30 characters"
HTTP="$(request POST /recipients '{"fullName":"Bad Email","email":"not-an-email","phoneNumber":"0901234567"}')"
assert_status 400 "$HTTP" "Reject malformed recipient email"

echo "=== E2E: concurrent duplicate recipient creation ==="
RACE_EMAIL="e2e-recipient-race@example.test"
curl --silent --show-error --max-time 30 -o "$BODY_FILE" -w '%{http_code}' -X POST "$API_URL/recipients" -H 'Content-Type: application/json' --data "{\"fullName\":\"Race One\",\"email\":\"$RACE_EMAIL\",\"phoneNumber\":\"0901234567\"}" > /tmp/e2e-recipient-1.code &
RP1=$!
curl --silent --show-error --max-time 30 -o "$BODY_FILE_2" -w '%{http_code}' -X POST "$API_URL/recipients" -H 'Content-Type: application/json' --data "{\"fullName\":\"Race Two\",\"email\":\"$RACE_EMAIL\",\"phoneNumber\":\"0901234568\"}" > /tmp/e2e-recipient-2.code &
RP2=$!
wait "$RP1"; wait "$RP2"
RS1="$(cat /tmp/e2e-recipient-1.code)"; RS2="$(cat /tmp/e2e-recipient-2.code)"
if [[ ! ( "$RS1" == "201" && "$RS2" == "409" ) && ! ( "$RS1" == "409" && "$RS2" == "201" ) ]]; then fail "Concurrent duplicate recipient requests must return one 201 and one 409, got $RS1 and $RS2"; fi
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: concurrent duplicate recipient creation serialized (HTTP $RS1, $RS2)"

echo "=== E2E: campaign validation ==="
LONG_TITLE="$(python3 -c 'print("T"*201)')"
PAYLOAD="$(jq -n --arg title "$LONG_TITLE" '{title:$title,message:"body",channel:"Email",recipients:[{name:"N",address:"valid@example.test"}]}')"
HTTP="$(request POST /campaigns "$PAYLOAD")"
assert_status 400 "$HTTP" "Reject campaign Title over 200 characters"
LONG_MESSAGE="$(python3 -c 'print("M"*2001)')"
PAYLOAD="$(jq -n --arg message "$LONG_MESSAGE" '{title:"Title",message:$message,channel:"Email",recipients:[{name:"N",address:"valid@example.test"}]}')"
HTTP="$(request POST /campaigns "$PAYLOAD")"
assert_status 400 "$HTTP" "Reject campaign Message over 2,000 characters"
HTTP="$(request POST /campaigns '{"title":"Bad email destination","message":"body","channel":"Email","recipients":[{"name":"Bad","address":"not-an-email"}]}')"
assert_status 400 "$HTTP" "Reject malformed Email destination"
HTTP="$(request POST /campaigns '{"title":"Wrong SMS destination","message":"body","channel":"Sms","recipients":[{"name":"Wrong","address":"person@example.test"}]}')"
assert_status 400 "$HTTP" "Reject email destination for Sms channel"
HTTP="$(request POST /campaigns '{"title":"Null recipient item","message":"body","channel":"Email","recipients":[null]}')"
assert_status 400 "$HTTP" "Reject null item in Recipients without HTTP 500"
HTTP="$(request POST /campaigns '{"title":"Missing recipient ID","message":"body","channel":"Email","recipientIds":[99999999]}')"
assert_status 400 "$HTTP" "Reject unknown RecipientIds"
HTTP="$(request POST /campaigns '{"title":"Duplicate targets","message":"body","channel":"Email","recipients":[{"name":"First","address":"same@example.test"},{"name":"Second","address":"SAME@example.test"}]}')"
assert_status 201 "$HTTP" "Create campaign with duplicate destination input"
DUPLICATE_CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
DUPLICATE_TOTAL="$(jq -r '.totalRecipients' "$BODY_FILE")"
[[ "$DUPLICATE_TOTAL" == "1" ]] || fail "Duplicate destinations should produce one delivery, got $DUPLICATE_TOTAL"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: duplicate destinations produce one Delivery"
HTTP="$(request GET "/campaigns/$DUPLICATE_CAMPAIGN_ID/deliveries?status=Bogus")"
assert_status 400 "$HTTP" "Reject unknown delivery status filter"

echo "=== E2E: Idempotency-Key contract probe ==="
IDEMPOTENCY_KEY="e2e-key-$(date +%s)"
IDEMPOTENCY_PAYLOAD='{"title":"Idempotency probe","message":"same key twice","channel":"Email","recipients":[{"name":"Probe","address":"idempotency-probe@example.test"}]}'
HTTP="$(curl --silent --show-error --max-time 30 -o "$BODY_FILE" -w '%{http_code}' -X POST "$API_URL/campaigns" -H 'Content-Type: application/json' -H "Idempotency-Key: $IDEMPOTENCY_KEY" --data "$IDEMPOTENCY_PAYLOAD")"
assert_status 201 "$HTTP" "First campaign request with Idempotency-Key"
IDEMPOTENCY_ID_1="$(jq -r '.id' "$BODY_FILE")"
HTTP="$(curl --silent --show-error --max-time 30 -o "$BODY_FILE" -w '%{http_code}' -X POST "$API_URL/campaigns" -H 'Content-Type: application/json' -H "Idempotency-Key: $IDEMPOTENCY_KEY" --data "$IDEMPOTENCY_PAYLOAD")"
assert_status 201 "$HTTP" "Repeated campaign request with same Idempotency-Key"
IDEMPOTENCY_ID_2="$(jq -r '.id' "$BODY_FILE")"
if [[ "$IDEMPOTENCY_ID_1" != "$IDEMPOTENCY_ID_2" ]]; then
  echo "FINDING: BUG-30 — Idempotency-Key is ignored; repeated POST /campaigns created two campaign IDs."
else
  PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: Idempotency-Key prevented duplicate campaign creation"
fi

echo "=== E2E: unauthenticated recipient data exposure ==="
HTTP="$(request GET /recipients)"
assert_status 200 "$HTTP" "GET /recipients without authentication"
SEEDED_PRIVATE_DATA="$(jq '[.[] | select(.email=="an.nguyen@example.com" and .phoneNumber=="0901000001")] | length' "$BODY_FILE")"
if [[ "$SEEDED_PRIVATE_DATA" -gt 0 ]]; then
  echo "FINDING: SEC-01 — unauthenticated GET /recipients exposes recipient email and phone number."
else
  echo "NOTE: seeded PII probe did not match; authorization still needs code review."
fi

echo "=== E2E: SQL injection-shaped input ==="
SQL_TITLE="E2E'; DROP TABLE Recipients;--"
PAYLOAD="$(jq -n --arg title "$SQL_TITLE" '{title:$title,message:"parameterization probe",channel:"Email",recipients:[{name:"SQL probe",address:"sql-probe@example.test"}]}')"
HTTP="$(request POST /campaigns "$PAYLOAD")"
assert_status 201 "$HTTP" "Accept SQL injection-shaped text as ordinary campaign data"
HTTP="$(request GET /recipients)"
assert_status 200 "$HTTP" "Recipient table remains queryable after SQL injection-shaped input"

echo "=== E2E: concurrent start and successful delivery ==="
PAYLOAD='{"title":"E2E concurrent start","message":"end-to-end test","channel":"Email","recipients":[{"name":"One","address":"one-e2e@example.test"},{"name":"Two","address":"two-e2e@example.test"}]}'
HTTP="$(request POST /campaigns "$PAYLOAD")"
assert_status 201 "$HTTP" "Create two-recipient campaign"
CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
curl --silent --show-error --max-time 30 -o "$BODY_FILE" -w '%{http_code}' -X POST "$API_URL/campaigns/$CAMPAIGN_ID/start" > /tmp/e2e-start-1.code &
P1=$!
curl --silent --show-error --max-time 30 -o "$BODY_FILE_2" -w '%{http_code}' -X POST "$API_URL/campaigns/$CAMPAIGN_ID/start" > /tmp/e2e-start-2.code &
P2=$!
wait "$P1"; wait "$P2"
S1="$(cat /tmp/e2e-start-1.code)"; S2="$(cat /tmp/e2e-start-2.code)"
[[ "$S1" == "202" || "$S1" == "409" ]] || fail "First concurrent start returned HTTP $S1"
[[ "$S2" == "202" || "$S2" == "409" ]] || fail "Second concurrent start returned HTTP $S2"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: concurrent start returned accepted/conflict (HTTP $S1, $S2)"
wait_for_campaign "$CAMPAIGN_ID" "Completed"
curl --silent --show-error "$API_URL/campaigns/$CAMPAIGN_ID/deliveries" -o "$BODY_FILE"
SENT="$(jq '[.[] | select(.status=="Sent")] | length' "$BODY_FILE")"
ATTEMPTS="$(jq '[.[].attemptCount] | max' "$BODY_FILE")"
[[ "$SENT" == "2" ]] || fail "Expected two Sent deliveries, got $SENT"
[[ "$ATTEMPTS" == "1" ]] || fail "Duplicate start caused repeat attempt; max AttemptCount=$ATTEMPTS"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: two deliveries sent once despite concurrent /start"

echo "=== E2E: valid SMS delivery ==="
HTTP="$(request POST /campaigns '{"title":"E2E SMS","message":"SMS channel happy path","channel":"Sms","recipients":[{"name":"SMS receiver","address":"+84901234567"}]}')"
assert_status 201 "$HTTP" "Create valid SMS campaign"
SMS_CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
HTTP="$(request POST "/campaigns/$SMS_CAMPAIGN_ID/start")"
assert_status 202 "$HTTP" "Start valid SMS campaign"
wait_for_campaign "$SMS_CAMPAIGN_ID" "Completed"
curl --silent --show-error "$API_URL/campaigns/$SMS_CAMPAIGN_ID/deliveries" -o "$BODY_FILE"
SMS_SENT="$(jq '[.[] | select(.status=="Sent")] | length' "$BODY_FILE")"
[[ "$SMS_SENT" == "1" ]] || fail "Expected valid SMS destination to be sent, got $SMS_SENT"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: valid SMS channel delivery completed"

echo "=== E2E: 50-recipient throughput ==="
PAYLOAD="$(python3 -c 'import json; print(json.dumps({"title":"E2E batch 50","message":"batch load test","channel":"Email","recipients":[{"name":f"Load {i}","address":f"load-{i}@example.test"} for i in range(50)]}))')"
HTTP="$(request POST /campaigns "$PAYLOAD")"
assert_status 201 "$HTTP" "Create 50-recipient campaign"
BATCH_CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
BATCH_TOTAL="$(jq -r '.totalRecipients' "$BODY_FILE")"
[[ "$BATCH_TOTAL" == "50" ]] || fail "Expected 50 campaign deliveries, got $BATCH_TOTAL"
HTTP="$(request POST "/campaigns/$BATCH_CAMPAIGN_ID/start")"
assert_status 202 "$HTTP" "Start 50-recipient campaign"
wait_for_campaign "$BATCH_CAMPAIGN_ID" "Completed" 90
curl --silent --show-error "$API_URL/campaigns/$BATCH_CAMPAIGN_ID/deliveries" -o "$BODY_FILE"
BATCH_SENT="$(jq '[.[] | select(.status=="Sent")] | length' "$BODY_FILE")"
BATCH_ATTEMPTS="$(jq '[.[].attemptCount] | max' "$BODY_FILE")"
[[ "$BATCH_SENT" == "50" ]] || fail "Expected 50 Sent deliveries, got $BATCH_SENT"
[[ "$BATCH_ATTEMPTS" == "1" ]] || fail "Expected one attempt per batch delivery, max AttemptCount=$BATCH_ATTEMPTS"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: all 50 deliveries completed with one attempt each"

echo "=== E2E: deterministic retry limit ==="
HTTP="$(request POST /campaigns '{"title":"E2E retry cap","message":"must fail","channel":"Email","recipients":[{"name":"Always fail","address":"always-fail@example.test"}]}')"
assert_status 201 "$HTTP" "Create deterministic-failure campaign"
RETRY_CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
HTTP="$(request POST "/campaigns/$RETRY_CAMPAIGN_ID/start")"
assert_status 202 "$HTTP" "Start deterministic-failure campaign"
wait_for_campaign "$RETRY_CAMPAIGN_ID" "CompletedWithErrors"
for expected_attempt in 2 3; do
  HTTP="$(request POST "/campaigns/$RETRY_CAMPAIGN_ID/retry-failed")"
  assert_status 202 "$HTTP" "Retry failed delivery (attempt $expected_attempt)"
  wait_for_campaign "$RETRY_CAMPAIGN_ID" "CompletedWithErrors"
done
HTTP="$(request POST "/campaigns/$RETRY_CAMPAIGN_ID/retry-failed")"
assert_status 200 "$HTTP" "Stop retries at MaxDeliveryAttempts"
SKIPPED="$(jq -r '.skippedMaxRetryCount' "$BODY_FILE")"
[[ "$SKIPPED" == "1" ]] || fail "Expected one delivery skipped at retry cap, got $SKIPPED"
curl --silent --show-error "$API_URL/campaigns/$RETRY_CAMPAIGN_ID/deliveries" -o "$BODY_FILE"
ATTEMPT_COUNT="$(jq -r '.[0].attemptCount' "$BODY_FILE")"
[[ "$ATTEMPT_COUNT" == "3" ]] || fail "Expected three attempts, got $ATTEMPT_COUNT"
DELIVERY_ID="$(jq -r '.[0].id' "$BODY_FILE")"
HTTP="$(request POST "/deliveries/$DELIVERY_ID/retry")"
assert_status 400 "$HTTP" "Reject single-delivery retry beyond retry cap"

echo "=== E2E: recover single-delivery retry after RabbitMQ outage ==="
HTTP="$(request POST /campaigns '{"title":"E2E single retry broker recovery","message":"must fail first attempt","channel":"Email","recipients":[{"name":"Single retry recovery","address":"single-retry-recovery-fail@example.test"}]}')"
assert_status 201 "$HTTP" "Create single-retry recovery campaign"
SINGLE_RETRY_CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
HTTP="$(request POST "/campaigns/$SINGLE_RETRY_CAMPAIGN_ID/start")"
assert_status 202 "$HTTP" "Start single-retry recovery campaign"
wait_for_campaign "$SINGLE_RETRY_CAMPAIGN_ID" "CompletedWithErrors"
curl --silent --show-error "$API_URL/campaigns/$SINGLE_RETRY_CAMPAIGN_ID/deliveries" -o "$BODY_FILE"
SINGLE_RETRY_DELIVERY_ID="$(jq -r '.[0].id' "$BODY_FILE")"
docker compose stop rabbitmq >/dev/null
sleep 2
HTTP="$(request POST "/deliveries/$SINGLE_RETRY_DELIVERY_ID/retry")"
assert_status 503 "$HTTP" "Single-delivery retry reports broker outage"
docker compose start rabbitmq >/dev/null
for i in {1..40}; do
  if docker compose exec -T rabbitmq rabbitmq-diagnostics -q ping >/dev/null 2>&1; then break; fi
  [[ "$i" != "40" ]] || fail "RabbitMQ did not restart for single-retry recovery"
  sleep 1
done
for i in {1..40}; do
  if curl --silent --fail "$API_URL/health" -o "$BODY_FILE" && jq -e '.status == "Healthy"' "$BODY_FILE" >/dev/null; then break; fi
  [[ "$i" != "40" ]] || fail "API did not recover after single-retry broker restart"
  sleep 1
done
HTTP="$(request POST "/campaigns/$SINGLE_RETRY_CAMPAIGN_ID/retry-failed")"
assert_status 202 "$HTTP" "Retry pending delivery after single-retry broker recovery"
wait_for_campaign "$SINGLE_RETRY_CAMPAIGN_ID" "CompletedWithErrors"
curl --silent --show-error "$API_URL/campaigns/$SINGLE_RETRY_CAMPAIGN_ID/deliveries" -o "$BODY_FILE"
SINGLE_RETRY_ATTEMPTS="$(jq -r '.[0].attemptCount' "$BODY_FILE")"
[[ "$SINGLE_RETRY_ATTEMPTS" == "2" ]] || fail "Expected second attempt after broker recovery, got $SINGLE_RETRY_ATTEMPTS"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: failed single-delivery retry can resume after RabbitMQ recovery"

echo "=== E2E: concurrent retry requests ==="
HTTP="$(request POST /campaigns '{"title":"E2E concurrent retry","message":"must fail","channel":"Email","recipients":[{"name":"Retry race","address":"retry-race-fail@example.test"}]}')"
assert_status 201 "$HTTP" "Create concurrent-retry campaign"
CONCURRENT_RETRY_ID="$(jq -r '.id' "$BODY_FILE")"
HTTP="$(request POST "/campaigns/$CONCURRENT_RETRY_ID/start")"
assert_status 202 "$HTTP" "Start concurrent-retry campaign"
wait_for_campaign "$CONCURRENT_RETRY_ID" "CompletedWithErrors"
curl --silent --show-error --max-time 30 -o "$BODY_FILE" -w '%{http_code}' -X POST "$API_URL/campaigns/$CONCURRENT_RETRY_ID/retry-failed" > /tmp/e2e-retry-1.code &
CR1=$!
curl --silent --show-error --max-time 30 -o "$BODY_FILE_2" -w '%{http_code}' -X POST "$API_URL/campaigns/$CONCURRENT_RETRY_ID/retry-failed" > /tmp/e2e-retry-2.code &
CR2=$!
wait "$CR1"; wait "$CR2"
CRS1="$(cat /tmp/e2e-retry-1.code)"; CRS2="$(cat /tmp/e2e-retry-2.code)"
rm -f /tmp/e2e-retry-1.code /tmp/e2e-retry-2.code
if [[ ! ( "$CRS1" == "202" && "$CRS2" == "409" ) && ! ( "$CRS1" == "409" && "$CRS2" == "202" ) ]]; then
  fail "Concurrent retry requests must produce one 202 and one 409, got $CRS1/$CRS2"
fi
wait_for_campaign "$CONCURRENT_RETRY_ID" "CompletedWithErrors"
curl --silent --show-error "$API_URL/campaigns/$CONCURRENT_RETRY_ID/deliveries" -o "$BODY_FILE"
CONCURRENT_ATTEMPTS="$(jq -r '.[0].attemptCount' "$BODY_FILE")"
[[ "$CONCURRENT_ATTEMPTS" == "2" ]] || fail "Concurrent duplicate retry consumed more than one extra attempt; AttemptCount=$CONCURRENT_ATTEMPTS"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: simultaneous retry requests caused one additional send attempt"

echo "=== E2E: inspect duplicate queue publication under concurrent /start ==="
QUEUE_BASE=0
for i in {1..30}; do
  QUEUE_BASE="$(queue_messages notification.jobs)"
  [[ "$QUEUE_BASE" == "0" ]] && break
  sleep 1
done
[[ "$QUEUE_BASE" == "0" ]] || fail "Jobs queue was not empty before concurrent start probe"
docker compose stop notification-worker-1 notification-worker-2 >/dev/null
for worker_container in notify-worker-1 notify-worker-2; do
  worker_state="$(docker inspect -f '{{.State.Status}}' "$worker_container")"
  [[ "$worker_state" == "exited" ]] || fail "Worker $worker_container did not stop (state=$worker_state)"
done
sleep 2
QUEUE_AFTER_STOP="$(queue_messages notification.jobs)"
[[ "$QUEUE_AFTER_STOP" == "0" ]] || fail "Queue was not empty after both Workers stopped; messages=$QUEUE_AFTER_STOP"
HTTP="$(request POST /campaigns '{"title":"E2E start queue duplication","message":"probe duplicate publishes","channel":"Email","recipients":[{"name":"Queue one","address":"queue-one@example.test"},{"name":"Queue two","address":"queue-two@example.test"}]}')"
assert_status 201 "$HTTP" "Create concurrent-start queue probe campaign"
START_QUEUE_CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
curl --silent --show-error --max-time 30 -o "$BODY_FILE" -w '%{http_code}' -X POST "$API_URL/campaigns/$START_QUEUE_CAMPAIGN_ID/start" > /tmp/e2e-start-queue-1.code &
SQ1=$!
curl --silent --show-error --max-time 30 -o "$BODY_FILE_2" -w '%{http_code}' -X POST "$API_URL/campaigns/$START_QUEUE_CAMPAIGN_ID/start" > /tmp/e2e-start-queue-2.code &
SQ2=$!
wait "$SQ1"; wait "$SQ2"
SQS1="$(cat /tmp/e2e-start-queue-1.code)"; SQS2="$(cat /tmp/e2e-start-queue-2.code)"
rm -f /tmp/e2e-start-queue-1.code /tmp/e2e-start-queue-2.code
if [[ ! ( "$SQS1" == "202" && "$SQS2" == "409" ) && ! ( "$SQS1" == "409" && "$SQS2" == "202" ) ]]; then
  fail "Concurrent start queue probe must produce one 202 and one 409, got $SQS1/$SQS2"
fi
for worker_container in notify-worker-1 notify-worker-2; do
  worker_state="$(docker inspect -f '{{.State.Status}}' "$worker_container")"
  [[ "$worker_state" == "exited" ]] || fail "Worker $worker_container restarted during queue probe (state=$worker_state)"
done
QUEUE_AFTER_START=0
for i in {1..10}; do
  QUEUE_AFTER_START="$(queue_messages notification.jobs)"
  [[ "$QUEUE_AFTER_START" -gt 0 ]] && break
  sleep 1
done
if [[ "$QUEUE_AFTER_START" -gt 2 ]]; then
  echo "FINDING: BUG-31 — concurrent /start published $QUEUE_AFTER_START messages for only 2 Pending deliveries; duplicate queue messages are masked by Worker idempotency."
elif [[ "$QUEUE_AFTER_START" == "2" ]]; then
  PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: concurrent /start produced exactly two queue messages"
else
  fail "Expected two queued messages after concurrent /start, got $QUEUE_AFTER_START"
fi
docker compose start notification-worker-1 >/dev/null
wait_for_campaign "$START_QUEUE_CAMPAIGN_ID" "Completed" 60
docker compose start notification-worker-2 >/dev/null

echo "=== E2E: inspect duplicate queue publication under concurrent retry ==="
HTTP="$(request POST /campaigns '{"title":"E2E retry queue duplication","message":"must fail","channel":"Email","recipients":[{"name":"Retry queue","address":"retry-queue-fail@example.test"}]}')"
assert_status 201 "$HTTP" "Create concurrent-retry queue probe campaign"
RETRY_QUEUE_CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
HTTP="$(request POST "/campaigns/$RETRY_QUEUE_CAMPAIGN_ID/start")"
assert_status 202 "$HTTP" "Start concurrent-retry queue probe campaign"
wait_for_campaign "$RETRY_QUEUE_CAMPAIGN_ID" "CompletedWithErrors"
QUEUE_BASE=0
for i in {1..30}; do
  QUEUE_BASE="$(queue_messages notification.jobs)"
  [[ "$QUEUE_BASE" == "0" ]] && break
  sleep 1
done
[[ "$QUEUE_BASE" == "0" ]] || fail "Jobs queue was not empty before concurrent retry probe"
docker compose stop notification-worker-1 notification-worker-2 >/dev/null
for worker_container in notify-worker-1 notify-worker-2; do
  worker_state="$(docker inspect -f '{{.State.Status}}' "$worker_container")"
  [[ "$worker_state" == "exited" ]] || fail "Worker $worker_container did not stop for retry probe (state=$worker_state)"
done
sleep 2
QUEUE_AFTER_STOP="$(queue_messages notification.jobs)"
[[ "$QUEUE_AFTER_STOP" == "0" ]] || fail "Queue was not empty before concurrent retry; messages=$QUEUE_AFTER_STOP"
curl --silent --show-error --max-time 30 -o "$BODY_FILE" -w '%{http_code}' -X POST "$API_URL/campaigns/$RETRY_QUEUE_CAMPAIGN_ID/retry-failed" > /tmp/e2e-retry-queue-1.code &
RQ1=$!
curl --silent --show-error --max-time 30 -o "$BODY_FILE_2" -w '%{http_code}' -X POST "$API_URL/campaigns/$RETRY_QUEUE_CAMPAIGN_ID/retry-failed" > /tmp/e2e-retry-queue-2.code &
RQ2=$!
wait "$RQ1"; wait "$RQ2"
RQS1="$(cat /tmp/e2e-retry-queue-1.code)"; RQS2="$(cat /tmp/e2e-retry-queue-2.code)"
rm -f /tmp/e2e-retry-queue-1.code /tmp/e2e-retry-queue-2.code
if [[ ! ( "$RQS1" == "202" && "$RQS2" == "409" ) && ! ( "$RQS1" == "409" && "$RQS2" == "202" ) ]]; then
  fail "Concurrent retry queue probe must produce one 202 and one 409, got $RQS1/$RQS2"
fi
for worker_container in notify-worker-1 notify-worker-2; do
  worker_state="$(docker inspect -f '{{.State.Status}}' "$worker_container")"
  [[ "$worker_state" == "exited" ]] || fail "Worker $worker_container restarted during retry queue probe (state=$worker_state)"
done
QUEUE_AFTER_RETRY=0
for i in {1..10}; do
  QUEUE_AFTER_RETRY="$(queue_messages notification.jobs)"
  [[ "$QUEUE_AFTER_RETRY" -gt 0 ]] && break
  sleep 1
done
if [[ "$QUEUE_AFTER_RETRY" -gt 1 ]]; then
  echo "FINDING: BUG-32 — concurrent retry-failed published $QUEUE_AFTER_RETRY messages for one Failed delivery; duplicate queue messages are masked by Worker idempotency."
elif [[ "$QUEUE_AFTER_RETRY" == "1" ]]; then
  PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: concurrent retry-failed produced exactly one queue message"
else
  fail "Expected one queued message after concurrent retry, got $QUEUE_AFTER_RETRY"
fi
docker compose start notification-worker-1 >/dev/null
wait_for_campaign "$RETRY_QUEUE_CAMPAIGN_ID" "CompletedWithErrors" 60
curl --silent --show-error "$API_URL/campaigns/$RETRY_QUEUE_CAMPAIGN_ID/deliveries" -o "$BODY_FILE"
RETRY_QUEUE_ATTEMPTS="$(jq -r '.[0].attemptCount' "$BODY_FILE")"
[[ "$RETRY_QUEUE_ATTEMPTS" == "2" ]] || fail "Expected exactly one additional retry attempt after queue duplication probe; AttemptCount=$RETRY_QUEUE_ATTEMPTS"
docker compose start notification-worker-2 >/dev/null

echo "=== E2E: poison JSON -> DLQ ==="
PUBLISH_RESPONSE="$(curl --silent --show-error --max-time 10 -u "$RABBITMQ_USER:$RABBITMQ_PASS" -H 'Content-Type: application/json' -X POST "$RABBITMQ_URL/api/exchanges/%2F/amq.default/publish" -d '{"properties":{},"routing_key":"notification.jobs","payload":"{not-valid-json","payload_encoding":"string"}')"
[[ "$(echo "$PUBLISH_RESPONSE" | jq -r '.routed // false')" == "true" ]] || fail "Could not route poison JSON to jobs queue"
DLQ_MESSAGES=0
for i in {1..20}; do
  DLQ_MESSAGES="$(queue_messages notification.dlq)"
  [[ "$DLQ_MESSAGES" -ge 1 ]] && break
  sleep 1
done
[[ "$DLQ_MESSAGES" -ge 1 ]] || fail "Poison JSON did not arrive in notification.dlq"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: poison JSON arrived in DLQ (messages=$DLQ_MESSAGES)"

echo "=== E2E: durable jobs while both Workers are stopped ==="
docker compose stop notification-worker-1 notification-worker-2 >/dev/null
HTTP="$(request POST /campaigns '{"title":"E2E worker outage","message":"wait for worker","channel":"Email","recipients":[{"name":"Offline one","address":"offline-one@example.test"},{"name":"Offline two","address":"offline-two@example.test"}]}')"
assert_status 201 "$HTTP" "Create campaign while Workers stopped"
OFFLINE_CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
HTTP="$(request POST "/campaigns/$OFFLINE_CAMPAIGN_ID/start")"
assert_status 202 "$HTTP" "Enqueue jobs while both Workers are stopped"
QUEUE_COUNT=0
for i in {1..20}; do
  QUEUE_COUNT="$(queue_messages notification.jobs)"
  [[ "$QUEUE_COUNT" -ge 2 ]] && break
  sleep 1
done
[[ "$QUEUE_COUNT" -ge 2 ]] || fail "Expected two queued jobs while Workers stopped; found $QUEUE_COUNT"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: jobs stay queued while both Workers are stopped"
docker compose start notification-worker-1 >/dev/null
wait_for_campaign "$OFFLINE_CAMPAIGN_ID" "Completed" 60
curl --silent --show-error "$API_URL/campaigns/$OFFLINE_CAMPAIGN_ID/deliveries" -o "$BODY_FILE"
OFFLINE_SENT="$(jq '[.[] | select(.status=="Sent")] | length' "$BODY_FILE")"
[[ "$OFFLINE_SENT" == "2" ]] || fail "Expected two queued deliveries to be sent, got $OFFLINE_SENT"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: restarting one Worker drains queue and completes campaign"
docker compose start notification-worker-2 >/dev/null

echo "=== E2E: RabbitMQ outage and recovery ==="
HTTP="$(request POST /campaigns '{"title":"E2E RabbitMQ outage","message":"resume after broker restart","channel":"Email","recipients":[{"name":"Broker recovery","address":"broker-recovery@example.test"}]}')"
assert_status 201 "$HTTP" "Create campaign before broker outage"
BROKER_CAMPAIGN_ID="$(jq -r '.id' "$BODY_FILE")"
docker compose stop rabbitmq >/dev/null
sleep 2
HTTP="$(request GET /health)"
assert_status 503 "$HTTP" "Health check detects RabbitMQ outage"
HTTP="$(request POST "/campaigns/$BROKER_CAMPAIGN_ID/start")"
assert_status 503 "$HTTP" "Start reports broker unavailable while RabbitMQ is stopped"
docker compose start rabbitmq >/dev/null
for i in {1..40}; do
  if docker compose exec -T rabbitmq rabbitmq-diagnostics -q ping >/dev/null 2>&1; then break; fi
  [[ "$i" != "40" ]] || fail "RabbitMQ did not restart"
  sleep 1
done
for i in {1..40}; do
  if curl --silent --fail "$API_URL/health" -o "$BODY_FILE" && jq -e '.status == "Healthy" and .rabbitmq == "Connected"' "$BODY_FILE" >/dev/null; then break; fi
  [[ "$i" != "40" ]] || fail "API did not recover RabbitMQ connectivity"
  sleep 1
done
HTTP="$(request POST "/campaigns/$BROKER_CAMPAIGN_ID/start")"
assert_status 202 "$HTTP" "Resume Pending deliveries after RabbitMQ recovery"
wait_for_campaign "$BROKER_CAMPAIGN_ID" "Completed" 60
curl --silent --show-error "$API_URL/campaigns/$BROKER_CAMPAIGN_ID/deliveries" -o "$BODY_FILE"
BROKER_SENT="$(jq '[.[] | select(.status=="Sent")] | length' "$BODY_FILE")"
[[ "$BROKER_SENT" == "1" ]] || fail "Expected broker-outage delivery to be sent after recovery, got $BROKER_SENT"
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: pending delivery resumed after RabbitMQ outage"

echo "=== E2E: database health degradation and recovery ==="
docker compose stop postgres >/dev/null
sleep 2
HTTP="$(request GET /health)"
assert_status 503 "$HTTP" "Health check reports PostgreSQL outage"
docker compose start postgres >/dev/null
for i in {1..30}; do
  if docker compose exec -T postgres pg_isready -U notifier -d notificationdb >/dev/null 2>&1; then break; fi
  [[ "$i" != "30" ]] || fail "PostgreSQL did not restart"
  sleep 1
done
for i in {1..30}; do
  if curl --silent --fail "$API_URL/health" -o "$BODY_FILE" && jq -e '.status == "Healthy"' "$BODY_FILE" >/dev/null; then break; fi
  [[ "$i" != "30" ]] || fail "API did not recover after PostgreSQL restart"
  sleep 1
done
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: API recovers after PostgreSQL restart"

echo "=== E2E: API process restart ==="
docker compose restart campaign-api >/dev/null
for i in {1..30}; do
  if curl --silent --fail "$API_URL/health" -o "$BODY_FILE" && jq -e '.status == "Healthy"' "$BODY_FILE" >/dev/null; then break; fi
  [[ "$i" != "30" ]] || fail "API did not recover after restart"
  sleep 1
done
PASS_COUNT=$((PASS_COUNT + 1)); echo "PASS: Campaign API recovers after restart"

echo "=== E2E summary ==="
echo "PASS_COUNT=$PASS_COUNT"
echo "RESULT=PASS"
