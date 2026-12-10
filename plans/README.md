# Improvement Plans Index

Generated against commit `6c306f3` (tv2/orders-notifications-integration).

| # | Plan | Category | Impact | Effort | Risk | Dependencies | Status |
|---|------|----------|--------|--------|------|--------------|--------|
| 01 | Extract Payment IPN Handlers to Application Layer | Architecture | High | M | Low | — | ✅ Done |
| 02 | Add Idempotency Keys to MoMo IPN Endpoint | Correctness | High | S | Low | — | ✅ Done |
| 03 | Centralize Payment State Machine Logic | Architecture | High | M | Medium | 01 | ✅ Done |
| 04 | Add Unit Tests for VnPay/MoMo Signature Verification | Tests | High | S | Low | — | ✅ Done |
| 05 | Add Rate Limiting to Admin Webhook Endpoints | Security | Medium | S | Low | — | 📋 Ready |
| 06 | Add Pagination + Cursor to Webhook List API | Performance | Medium | S | Low | — | 📋 Ready |
| 07 | Add OpenAPI/Swagger Docs for Payment Endpoints | DX | Medium | S | Low | — | 📋 Ready |
| 08 | Add Inbox Pattern to Orders for Duplicate IPN Safety | Architecture | High | L | Medium | — | 📋 Ready |
| 09 | Add Health Check Endpoint for Payment Module | Observability | Medium | S | Low | — | 📋 Ready |
| 10 | Add Payment Webhook Retention/Cleanup Policy | Operations | Medium | M | Low | 06 | ✅ Done |

---

## Summary of Findings (Vetted)

### Correctness / Bugs
- **MoMo IPN lacks idempotency key** — relies only on `requestId` from gateway; a replayed IPN with same `requestId` but different `signature` could cause issues. The VNPay endpoint uses `txnRef` (orderId) but also lacks explicit idempotency key in the log.
- **PaymentWebhookLog always logs `SignatureValid: true`** — both IPN endpoints create logs with `signatureValid: true` even when verification fails (they return early before log creation, but if a bug bypasses the check, invalid signatures would be logged as valid).

### Architecture / Tech Debt
- **Payment logic lives in OrdersModule.cs** — 900+ lines of endpoints mixed with domain logic. Should be extracted to Application layer handlers (CQRS pattern like other modules).
- **Payment state machine duplicated** — identical logic in VNPay IPN and MoMo IPN handlers (lines 677-722 and 864-908). Should be centralized.
- **No Application layer for Orders** — only `OrderExpiryWorker` exists. Endpoints directly manipulate domain entities and call Ticketing API.

### Security
- **Admin webhook endpoints lack rate limiting** — `/api/payments/admin/webhooks` allows unlimited requests; could be abused for enumeration or DoS.
- **Webhook payloads stored as raw JSON** — potential PII exposure if admin UI shows full payloads. Should consider masking sensitive fields.

### Performance
- **Webhook list has no pagination cursor** — only `limit` with max 200. Large datasets will require offset pagination which is inefficient.
- **No index on `ReceivedAt`** — the list query orders by `ReceivedAt DESC` but EF config only has composite index on `(Provider, TxnRef)`.

### Tests
- **No unit tests for signature verification** — VNPay/MoMo HMAC logic is critical but only tested via integration tests (which need full stack).
- **Webhook E2E tests rely on seeded VNPay logs** — no MoMo webhook log in seed, so MoMo filter test is weak.

### DX / Observability
- **No health check for payment module** — cannot verify VNPay/MoMo config or IPN endpoint reachability.
- **No OpenAPI docs for payment endpoints** — frontend devs have to read source code.

---

## Dependency Graph

```
01 (Extract IPN Handlers) ───► 03 (Centralize State Machine)
                                    │
         04 (Unit Tests for Signature) ◄──┘
                                    │
02 (MoMo Idempotency Key) ─────────┘
                                    │
05 (Admin Rate Limiting) ──────────► (independent)
                                    │
06 (Pagination + Cursor) ──────────► 10 (Retention Policy)
                                    │
07 (OpenAPI Docs) ─────────────────► (independent)
                                    │
08 (Inbox Pattern) ────────────────► (independent, architectural)
                                    │
09 (Health Check) ─────────────────► (independent)
```

---

## Execution Order Recommendation

1. **02 → 04 → 01 → 03** (Correctness → Tests → Architecture)
2. **05, 06, 07, 09** can run in parallel (Security/Perf/DX/Observability)
3. **10** after 06
4. **08** is a larger architectural change; schedule after 01-03 stabilize