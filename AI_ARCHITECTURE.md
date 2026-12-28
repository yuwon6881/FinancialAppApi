# Ask AI architecture

Ask AI answers questions about the signed-in user's own money and prepares changes the user confirms. The model chooses its own read-only tools; the server owns every figure, every rule about what may change, and the conversation record.

## Turn pipeline

1. **Guards** (`AiAssistantService.AgentTurn.cs`). Empty or overlong messages, invalid invocation context, small talk, and an unconfigured provider are answered without a model call. In sensitive mode a bare record list ("Coffee 12") is refused up front; every other change is refused by action validation.
2. **Context.** `AiToolContextFactory` fixes the turn's cycle day, currency, today, and sensitive mode. `AiBaselineSnapshotBuilder` sends a compact snapshot on every turn: a 12-cycle calendar (key → date range), accounts, the current cycle's totals and top spending, the next bills, category limits needing attention, and the first saved transaction date. Each part comes from the same tool the model can call; a failing part is left out.
3. **Loop** (`AiAgentEngine`). Up to four rounds against the Responses API with function tools. Reasoning items are echoed between rounds (`store: false`, `reasoning.encrypted_content`). At the limit the model must answer from what it has. Tool calls run sequentially because the scoped `DbContext` is not thread-safe.
4. **Actions.** The model proposes UI actions through `propose_ui_actions`. Each action goes through `ValidateActionAsync` (the shared action rules) against a validation context holding only records a tool surfaced this turn, re-read from the database. The verdict, with a reason for each rejection, goes back to the model so it can correct itself in the same turn.
5. **Post-processing.** Ledger drafts are enriched deterministically (explicit per-line hints, account mentions). Draft claims are rewritten from the accepted action count. A truncated or approximate lookup forces approximate wording. The outgoing state carries the transactions this turn surfaced, invocation references, and any unanswered record request.

## Fast paths

- A message that is only a record list (`CountLedgerDraftListRecords`) forces the first round to `propose_ui_actions` and pins the draft count.
- A screen's "Explain this" preset runs its obvious lookup before the first round (`analyze_transactions` review, `get_investments`, `get_goals_and_rewards`, `get_loans`).

## Tools

| Tool | Purpose |
|---|---|
| `search_transactions` | Text, date, cycle, category, bucket, type, amount, and account search over **all history by default**, with exact SQL count and totals over every match and an exact → spacing → fuzzy match ladder. |
| `get_purchase_pattern` | Purchase cadence, last and next expected date. |
| `get_cycle_summary` / `compare_cycles` | Cycle cash flow, per-bucket net, progress insights; server-computed differences between cycles. |
| `get_spending_breakdown` | Grouping by category, bucket, merchant, account, weekday, or day. |
| `analyze_transactions` | Unusual spending, likely duplicates, and the report review. |
| `get_accounts` | Account and bucket balances from `LedgerAccountService`. |
| `get_recurring` | Recurring payments with occurrence-derived next due dates and normalized cost. |
| `get_category_limits` | Effective-dated limit progress and projection. |
| `get_goals_and_rewards` | Savings-goal pools and pace; wishlist affordability and the Wishlist page's forecast. |
| `get_budget_plan` | Allocation and stability-fund position. |
| `forecast_ledger_balance` | Long-range estimate of when a bucket reaches a target, from its recent savings pace. |
| `forecast_cash_flow` | The Forecast screen's projection (`CashFlowForecastService`): bucket balances through the next 1–12 cycles with upcoming bills, plus optional income, everyday spending, dated what-ifs and skipped bills. |
| `get_loans` / `get_investments` | Loan terms and replay; stored portfolio calculations. |

Each tool is one file under `Services/AI/Tools`, wraps existing services or pure calculators, records the ids it returns as evidence, and declares its sensitive-mode behaviour. `AiToolExecutor` turns argument mistakes, budget exhaustion, and server failures into model-readable errors and strips money fields at any depth in sensitive mode.

## Streaming

`POST /api/ai/chat/stream` emits `status`, `delta`, `reset`, then `done` (the authoritative `AiChatResponse`) or `error` (with the status the JSON endpoint would use). A keep-alive comment is sent every 15 seconds. `POST /api/ai/chat` runs the same turn without progress. The client falls back to the JSON endpoint when the stream endpoint is missing and reads the body whole when the runtime cannot stream it.

## Memory, retention, and cost

Conversation memory is server-owned once a client sends a `clientTurnId`. Prior turns are replayed as real dialogue together with a compact note of the lookups each turn made (`ToolTraceJson`, never kept for sensitive turns). Completed turns and daily usage rows are pruned by `LedgerRetentionService` on indexed keys. A turn left Pending by a crash is released after ten minutes. `AiUsageMeter` records tokens per user per UTC day.

## Configuration

| Key | Default | Meaning |
|---|---|---|
| `OpenAiModels:Chat` | `OpenAiModel` | Model for Ask AI turns. |
| `Ai:RequestsPerMinute` | 20 | Rate limit for `/api/ai/*`. |
| `Retention:AiTurnRetentionDays` | 90 | Age at which conversation turns are pruned. |
| `Retention:AiUsageRetentionDays` | 60 | Age at which daily usage rows are pruned. |

## Required regression coverage

- tool defaults widen scope (all history), and "no match" stays distinct from "no data";
- every tool leaks no seeded amount in sensitive mode;
- an id the model never looked up, or a change the user never asked for, is rejected;
- the round limit stops a turn;
- the stream's `done` event is authoritative and the fallback path works;
- retention prunes aged and abandoned turns.

## Relationship to personal API tokens

Personal API tokens (SEC-19) are a separate surface from Ask AI tools. The in-app model loop calls tools directly; token routes are ordinary controller actions opted in with `[AllowPersonalApiToken]`. `/api/ai/*` carries no token marker, so a token cannot reach the assistant. A token can still run the read-only tools themselves through a gateway: `GET /api/personal-api/tools` lists the allowlisted tools and `POST /api/personal-api/tools/{name}` runs one (token only; a browser session gets 403).

- Parity comes from shared services, not a shared adapter. Where a tool and a route call the same service (accounts, portfolio, loans, forecast, savings goals), their figures agree; where a tool owns its own query or shaping (budget plan, category limits, goals and rewards, recurring, spending breakdown), they can drift. Put new calculation in a service both can call, not in a tool class.
- The gateway (`PersonalApiToolGateway`, allowlist in `PersonalApiToolAllowlist`) runs one tool per request through the same `AiToolExecutor`, with a fresh context from `AiToolContextFactory.CreateForPersonalTokenAsync`: never sensitive (its refresh delegate never turns sensitive mode on, so hidden-when-sensitive tools such as forecasts and investments still run), a one-call, 100,000-character budget, cycle day and currency from settings with defaults and no settings row ever created, and evidence discarded. Failures use `AiToolFailureKind` to become 404, 400, 422 or 500 with a `{ message }` body. Every registered tool must be allowed or excluded with a reason (a test enforces it), and a golden file pins each exposed tool name and parameter schema; descriptions can be tuned freely.
- Tools never mutate, and the gateway only runs them. Token writes (investment activity, and adding an investment) stay ordinary controller actions with their own grant, idempotency, lock and audit trail.
- Tool results record ids in `AiToolContext.Evidence`, which gates proposed actions. That side effect stays in the tool layer when logic moves into a service.
- Tokens ignore sensitive mode by design (`ObfuscationHelper.ReadableAmounts` stays active for tool runs too); the in-app tools mask by property name. A new money property needs an `AmountProperties` entry on every tool that emits it.

The tool-by-route inventory, known drift and the alignment plan live in the workspace `PERSONAL_API_TOOL_ALIGNMENT_PLAN.md`.
