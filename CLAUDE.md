# CLAUDE.md

## Project
Multi-vendor marketplace backend on .NET 10 (portfolio project, local development only).
A customer's checkout is split into one `SellerOrder` per seller. Payments go through a separate
PaymentService and a bundled payment-provider simulator. RabbitMQ carries events between services.

Stack: ASP.NET Core, EF Core 10 (SQL Server 2022), ASP.NET Core Identity + JWT, RabbitMQ 4,
Serilog + Seq (API only), MailKit + Mailpit, AutoMapper, Docker Compose.

## Solution structure (`ECommerce.Api.slnx`)
| Project | References | Role |
|---|---|---|
| `ECommerce.Api` | Application, Infrastructure | HTTP host, composition root, controllers (`ApiControllerBase.MapError` maps `Error` to HTTP) |
| `ECommerce.Application` | Domain, Contracts | Use-case services, DTOs, AutoMapper profiles, `Results/` (Result, Error, ErrorType), abstractions (`IUnitOfWork`, repositories, outbox) |
| `ECommerce.Infrastructure` | Application, Domain | EF Core `ECommerceDbContext`, repositories, outbox/inbox, Identity, JWT, RabbitMQ, `Migrations/` |
| `ECommerce.Domain` | — | Entities and enums |
| `ECommerce.Contracts` | — | Event records and routing keys shared across services |
| `ECommerce.PaymentService` | Contracts | Payments API, signed provider webhook, outbox; own `PaymentDb` and migrations (`Persistence/Migrations`) |
| `ECommerce.NotificationService` | Contracts | Worker that consumes email requests and sends them over SMTP; own `NotificationDb` and migrations |
| `ECommerce.FakePaymentProvider` | — | Payment-provider simulator: checkout sessions and refunds, Razor checkout page, webhook sender; own `FakePaymentProviderDb` and migrations (`Persistence/Migrations`) |

## Commands
```bash
# Build
dotnet build ECommerce.Api.slnx

# Test (Docker must be running: integration tests start SQL Server via Testcontainers)
dotnet test ECommerce.Api.slnx

# Full stack: 4 .NET services + sqlserver, rabbitmq, seq, mailpit (needs .env, see .env.example)
docker compose up -d --build
docker compose ps
docker compose logs -f api
docker compose down            # add -v to also delete data volumes

# Infrastructure only, to run the services from an IDE (secrets in dotnet user-secrets)
docker compose -f compose.yml -f compose.ide.yml up -d sqlserver rabbitmq seq mailpit

# New migration (main API database)
dotnet ef migrations add <Name> --project ECommerce.Infrastructure --startup-project ECommerce.Api
# PaymentService / NotificationService / FakePaymentProvider keep their own migrations
dotnet ef migrations add <Name> --project ECommerce.PaymentService
dotnet ef migrations add <Name> --project ECommerce.NotificationService
dotnet ef migrations add <Name> --project ECommerce.FakePaymentProvider
```
Migrations are applied on startup when `Database__ApplyMigrationsOnStartup=true` (set in Compose).
Default local ports: API 8080, PaymentService 8081, FakePaymentProvider 8082, Mailpit 8025, RabbitMQ UI 15672, Seq 5341.
CI (`.github/workflows/main.yml`) runs restore, a Release build and the tests on pushes and PRs to `master`.

## Testing
```
tests/
├── ECommerce.UnitTests/          # pure logic, no database or network
├── ECommerce.IntegrationTests/   # real SQL Server (and RabbitMQ when needed) via Testcontainers
└── ECommerce.EndToEndTests/      # planned (block 2)
```
- xUnit for all test projects.
- Testcontainers for a real SQL Server; add a RabbitMQ container only when a scenario needs the broker.
- Never use the EF Core InMemory provider to verify transactions, concurrency, `ExecuteUpdateAsync` or SQL constraints.
- Simulate external HTTP outcomes (success, business rejection, timeout, transport errors) with a fake `IPaymentGateway` or a fake `HttpMessageHandler`.
- Concurrency tests run operations in parallel, each with its own DI scope and `DbContext`, and assert the final database state, not only the returned `Result` or HTTP code.
- Every new business feature ships with automated tests for its critical paths. Extending coverage of older features is planned separately (block 2).

## Rules
- Clean Architecture: Domain → Application → Infrastructure → Api. No EF Core in Application/Domain.
- Use the Result pattern (Result / Result<T> + Error) instead of exceptions for business errors.
- Every schema change = a new EF Core migration. Never edit existing migrations.
- Stock and status changes must be atomic conditional updates (ExecuteUpdateAsync + affected rows check).
- Cross-service events go through the outbox; consumers must be idempotent (inbox).
- Refunds are partial, per SellerOrder; total refunded must never exceed the paid amount.
- Never commit or push without asking. Never work directly on master.
- Plan first for big changes. Do not touch secrets (.env, connection strings, keys).
- Before finishing a task: dotnet build and the affected tests must pass; the full suite runs in CI.
- Do not change unrelated code.

## Git and Commit Guidelines
- Never add Claude or other AI tools as automatic co-authors in Git commits.
- Never include automatically generated AI attribution trailers, signatures, or promotional text in commit messages or pull request descriptions.
- Use concise, professional Conventional Commits.
- Never create commits, push changes, or merge pull requests without explicit user approval.
- Never rewrite published Git history without explicit user approval.
- Keep master history linear: merge pull requests with "Rebase and merge" only. Do not create merge commits or squash merges.
- Rebase feature branches onto the latest master before merging instead of merging master into them.
