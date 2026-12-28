# Bug Hunt Report — BulkNotificationSystem

- Repository: `Admin2cac/thikthp0`
- Working branch: `bugfix/bug-hunt-fixes`
- Base: `main` at `683489c5dbc036ed7ebdacb4fdcd84db38c00e31`
- Rule: all fixes are committed to the working branch only. No changes are made to `main`.
- Verification: source review plus GitHub Actions .NET 10 Release build. PostgreSQL/RabbitMQ runtime, Docker, stress and crash-injection tests have **not** been executed in this session.

## 1. User-reported bugs

| ID | Issue | Branch change | Status |
|---|---|---|---|
| BUG-01 | Campaign Title longer than 200 chars reaches database | Validate before insert; return 400 | Fixed in code |
| BUG-02 | Campaign Message longer than 2,000 chars reaches database | Validate before insert; return 400 | Fixed in code |
| BUG-03 | Delivery RecipientAddress longer than 200 chars reaches database | Validate target name/address before insert | Fixed in code |
| BUG-04 | Recipient FullName longer than 150 chars reaches database | Validate before insert; return 400 | Fixed in code |
| BUG-05 | Invalid email accepted for Email channel | Validate with MailAddress and exact address comparison | Fixed in code |
| BUG-06 | Duplicate recipient email can be created | Normalize email and serialize duplicate check + insert with PostgreSQL advisory lock | API path fixed; no DB unique index yet |
| BUG-07 | Unknown delivery status filter returns 200 [] | Allow only Pending/Sent/Failed; unknown value returns 400 | Fixed in code |
| BUG-08 | Duplicate destination in one campaign creates duplicate deliveries | Deduplicate addresses case-insensitively | Fixed in code |
| BUG-09 | Email address accepted as Sms destination | Validate destination according to selected channel | Fixed in code |
| BUG-10 | Failed deliveries can be retried without a cap | Limit total attempts to 3 in both retry endpoints | Fixed in code |
| BUG-11 | Recipient Email longer than 200 chars reaches database | Validate email length before insert | Fixed in code |
| BUG-12 | Recipient PhoneNumber longer than 30 chars reaches database | Validate phone length and basic syntax | Fixed in code |
| BUG-13 | Missing RecipientIds are silently ignored | Return 400 listing unknown IDs; reject inactive IDs | Fixed in code |

## 2. Additional code-review findings

| ID | Issue | Branch change | Status |
|---|---|---|---|
| BUG-14 / BUG-17 | Campaign start/retry has DB-to-RabbitMQ dual-write window | Persist Processing/Pending before publish; resume Pending jobs with subsequent start/retry calls | Mitigated; not a transactional outbox |
| BUG-15 / BUG-18 | Multiple Workers may process the same Delivery concurrently | PostgreSQL transaction-scoped advisory lock per Delivery; skip stale AttemptNumber | Concurrency path addressed; runtime race test pending |
| BUG-16 | Concurrent retry may publish duplicate jobs or race Worker | API retry uses matching Delivery lock and re-reads after lock; Worker discards stale attempts | Concurrency path addressed; runtime race test pending |
| BUG-19 | Process may crash after external send but before DB commit/ACK | Not fully preventable by local DB lock; use provider idempotency key or transactional provider contract | Open architectural limitation |
| BUG-20 | Health endpoint only checks PostgreSQL | Health now checks PostgreSQL and RabbitMQ | Fixed in code |
| BUG-21 | Publisher does not wait for broker confirms | Enable publisher confirmation + tracking | Fixed in code |
| BUG-22 | Unroutable messages not reported | Set `mandatory: true` with confirmation tracking | Fixed in code |
| BUG-23 | Worker requeues unexpected failures forever | NACK with `requeue: false` routes to DLQ | Fixed with trade-off: transient failures also require DLQ/manual recovery |
| BUG-24 | Multiple API instances may seed sample recipients concurrently | Transaction + PostgreSQL advisory lock around seed check | Fixed in code |
| BUG-25 | Recipient email duplicates have no database unique constraint | API duplicate check serialized with advisory lock | Partially fixed; unique database index/migration remains |
| BUG-26 | Containers connect to RabbitMQ using guest/guest | Use dedicated `notifyapp` account and environment configuration | Fixed in Compose/config; existing RabbitMQ volume may need one-time user creation |
| BUG-27 | Database, RabbitMQ and API ports bind on all host interfaces | Bind published ports to 127.0.0.1 | Fixed in Compose |
| BUG-28 | Concurrent requests publish through one shared RabbitMQ IChannel | Serialize publisher operations with SemaphoreSlim | Fixed in code; runtime concurrency test pending |

## 3. Remaining risks / work not claimed as fixed

1. **Transactional Outbox:** not implemented. Current start/retry flow persists recoverable Pending/Processing state before publishing and can be resumed, but database commit and broker publish are still separate operations.
2. **Exactly-once external delivery:** cannot be guaranteed if the process crashes after the external provider accepted a message but before PostgreSQL records Sent. Use provider-side idempotency keys and reconciliation.
3. **Database uniqueness:** recipient uniqueness is protected through the current API path, but a unique normalized-email index and migration are still recommended. Existing duplicate data must be reconciled before adding the index.
4. **Migrations:** startup still uses `EnsureCreated`; schema evolution should move to EF Core migrations.
5. **API security:** Campaign API endpoints do not currently enforce authentication/authorization or rate limits. Whether this is a bug depends on the assignment's scope; it is a production hardening gap.
6. **DLQ operations:** transient database/provider faults are dead-lettered instead of automatically retried with bounded backoff. A replay/dead-letter inspection workflow remains to be added.
7. **Input limits:** there is no explicit maximum recipient count or request-body size policy in the reviewed API path.

## 4. Verification record

- GitHub Actions workflow: `.github/workflows/build.yml`
- Workflow restores and builds `BulkNotification.slnx` using .NET 10 in Release mode.
- Several commits on this branch passed the workflow. The latest branch commit must be checked again after each new push.
- A green build verifies compilation only. It does not prove runtime behavior with PostgreSQL, RabbitMQ, Docker, concurrent requests, worker crashes, or external provider side effects.

## 5. Branch safety

All modifications are on `bugfix/bug-hunt-fixes`, branched from the recorded `main` commit above. Do not merge this branch into `main` unless the repository owner explicitly requests it.
