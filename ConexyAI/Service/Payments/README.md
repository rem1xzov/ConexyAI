# Checkout reconciliation

Deploy all API replicas at the same version (drain old writers first). The additive
`20261218090000_DurablePaymentCheckout` migration leaves paid invoices, amounts and
entitlements intact. The uniqueness constraint still covers every actual merchant
payment ID; an empty ID means the local order is reserved but has not been linked.

* The web client first reserves a local order (no provider call), saves its ID per
  account/plan, then starts that exact order. If a webhook settles before a lost
  response can be retried, reopening its ID returns the original terminal status.
  The client retains that reference across redirects/reloads until this buyer
  actually sees the matching paid/canceled receipt. A missing reference at the
  server requires review; it is not permission to issue another order.
  Older API clients that send only a plan should adopt this two-step flow to
  distinguish a new intentional purchase from a retry of an already settled one.
* A checkout owns one immutable merchant request and one idempotence key. Replicas
  lock the user's row only while choosing/creating the local order. Do not retry
  with a different key or copy a checkout to a different customer.
* [YooKassa guarantees idempotence for 24 hours](https://yookassa.ru/developers/using-api/interaction-format).
  This integration stops POST retries after 23h. A fresh exact-key retry that still
  fails ambiguously, a legacy row without the original request, or an expired key
  can be reconciled via authenticated, date-bounded merchant reads. Only a
  **complete empty** search after 25h can retire an unmatched local order. Ten pages
  without a conclusive answer, failures and metadata mismatches cannot authorize
  another payment. For old known live IDs only confirmed cancellation frees the slot.
* Terminal events are verified with a merchant GET: provider ID, local order ID,
  user, exact historical plan, amount and RUB must agree. Entitlements and the
  success marker use the same v9 transaction. Unknown webhook metadata is only
  a lookup hint. No secrets or receipt details belong in alerts or support tickets.
* On `PAYMENT_REVIEW` / “Проверяем предыдущую оплату”, ask the customer for the
  local payment reference, **not** to pay again. Support should reconcile with the
  merchant dashboard and, where available, request redelivery of the genuine
  notification for that payment. If the receipt does not agree, escalate to the
  billing operator; do not mark it paid by hand or reuse the key. A repeat checkout
  also checks the authenticated merchant status. The original receipt request is
  discarded on binding or confirmed retirement.
* Before rolling back, resolve any unbound orders; the rollback migration refuses
  to discard their original requests. Do not delete customer orders to force it.
