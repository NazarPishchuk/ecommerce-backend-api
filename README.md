# 🛒 ECommerce Backend

**A multi-vendor marketplace backend built with .NET 10.**

A layered REST API, RabbitMQ-backed messaging, and dedicated payment and email services run together with `docker compose up -d --build`.

> **Work in progress:** this is a portfolio project for local development and learning, not a production storefront.

---

## 📑 Contents

- [Project Overview](#project-overview)
- [Key Features](#key-features)
- [Architecture](#architecture)
- [Technology Stack](#technology-stack)
- [Engineering Highlights](#engineering-highlights)
- [Project Structure](#project-structure)
- [Getting Started](#getting-started)
- [Service Endpoints](#service-endpoints)
- [End-to-End Walkthrough](#end-to-end-walkthrough)
- [Email and Payment Simulation](#email-and-payment-simulation)
- [Operational and Reliability Considerations](#operational-and-reliability-considerations)
- [Roadmap / Planned Enhancements](#roadmap)

---

<a id="project-overview"></a>

## 🌐 Project Overview

This repository implements the backend of a **multi-vendor marketplace**. Customers browse a catalog contributed by independent sellers, fill one cart, and check out once; the system splits that checkout into **per-seller sub-orders**. Payment is handled by a separate service that talks to a bundled provider simulator and reports results back to the main API asynchronously.

> **Order flow:** create an order → complete payment → reconcile the successful payment with the order → let sellers confirm and begin processing their portions. Payment-first is enforced: customers can cancel only unpaid orders, orders that are not paid in time are cancelled automatically, and only paid orders can be confirmed or rejected. Rejecting a paid seller order refunds that seller's part automatically.

The system runs as **four .NET processes** plus four infrastructure containers:

| Process | Kind | Role |
|---|---|---|
| `ECommerce.Api` | ASP.NET Core Web API | Identity, catalog, sellers, cart, orders, payment orchestration |
| `ECommerce.PaymentService` | ASP.NET Core Web API | Payment records, provider integration, signed-webhook endpoint |
| `ECommerce.FakePaymentProvider` | ASP.NET Core (API + Razor Pages) | Simulated payment provider with a hosted checkout page |
| `ECommerce.NotificationService` | .NET Worker Service | Consumes email requests and delivers them over SMTP |

SQL Server, RabbitMQ, Seq and Mailpit complete the Compose stack.

**The engineering problems this codebase is built around:**

- **Consistency across service boundaries without distributed transactions.** State changes and the events that describe them are committed together (transactional outbox), and consumers apply events idempotently (inbox / processed-message tables).
- **At-least-once messaging that tolerates failure.** Publisher confirms, manual acknowledgements, TTL-based retry queues, dead-letter queues, and reconnect loops. The system is designed for at-least-once delivery with idempotent handlers; it does not claim exactly-once processing.
- **Concurrency on shared state.** Stock and cart mutations are expressed as conditional, set-based SQL statements whose affected-row counts decide the outcome, backed by unique indexes where races would otherwise create duplicates.
- **Security boundaries.** JWT with server-side revocation, role and ownership checks on protected resources, and HMAC-verified webhooks.

---

<a id="key-features"></a>

## ✨ Key Features

### Identity and authentication

- Registration creates the user, assigns the `Customer` role, creates the user's cart, and writes an email-confirmation outbox record — **in one database transaction**.
- Email confirmation is required before sign-in (`RequireConfirmedEmail`); a resend endpoint is available. The email links to the store, which confirms with a `POST`: mail scanners open links, so a `GET` changes nothing. Confirming again with a valid token succeeds.
- Account lockout after 5 failed attempts for 15 minutes (ASP.NET Core Identity lockout).
- JWT access tokens (HS256, 15 minutes by default) with issuer, audience and lifetime validation and zero clock skew.
- **Server-side token revocation** through a `token_version` claim that is checked against the database on every authenticated request.
- **Sessions with rotating refresh tokens.** Login also sets the cookie `refresh_token` (`HttpOnly`, `SameSite=Strict`, `Path=/api/auth`, `Secure` outside Development). The refresh token is never in a response body, and the database stores only its SHA-256 hash.
  - A session ends 14 days after login (`Auth:Session:Lifetime`); refreshing does not extend it. A user's expired sessions are deleted at their next login.
  - `POST /api/auth/refresh` replaces the token and returns the same body as login, with the user's current roles and token version. A store opening or a seller ban therefore does not end the session, only changes what it may do.
  - Using a replaced token again revokes the whole session, because the token may be stolen. Within 30 seconds after the replacement it is taken for another browser tab and gets its own new token.
  - An invalid, expired or revoked token gets `401 Auth.InvalidRefreshToken` and the cookie is cleared. After an unexpected error (`500`) the cookie stays, so a short outage signs nobody out.
  - `POST /api/auth/logout` ends only the session of this browser. It does not change the token version, so other visitors of a shared demo account stay signed in; the access token already issued expires by itself. Signing in with another account ends the browser's previous session.
  - The cookie needs the store and `/api` on one origin. CORS does not allow credentials.

### Demo mode

`DemoData:Enabled=true` (`DEMO_DATA_ENABLED` in Compose, off by default) creates demo accounts and a demo catalog at startup and lets visitors try every role with one click.

| `account` | User | Roles |
|---|---|---|
| `customer` | `customer@demo.example` | `Customer` |
| `techSeller` | `tech@demo.example` | `Customer`, `Seller` |
| `fashionSeller` | `fashion@demo.example` | `Customer`, `Seller` |
| `homeSeller` | `home@demo.example` | `Customer`, `Seller` |
| `admin` | `admin@demo.example` | `Admin` |

- `POST /api/auth/demo-login` with `{ "account": "techSeller" }` needs no password and otherwise answers like a successful login: same body, same cookie, and the browser's previous session ends. It shares the login rate limit and ignores a lockout, because anybody could lock a shared account. An unknown name is `400 Auth.UnknownDemoAccount`.
- `GET /api/demo` returns `{ "enabled": true | false }`, so the store knows whether to show the demo buttons.
- Missing accounts are added at every start; existing ones are never changed. An account is skipped with a warning if another user already has its email.
- The customer and the sellers can also sign in with `DemoData:Password`. The demo admin gets a random password that is stored nowhere, so only the demo sign-in works.
- **Anybody can be the demo admin**, who can do everything an administrator can, such as banning sellers or blocking products. Admin responses therefore mask the email and names of every user who is not a demo account (`n***@***`, `N***`), and searching by email or name finds demo accounts only. Searching by order id finds every order. The masking applies to every administrator, not only to the demo admin.
- Outside demo mode `demo-login` is `404`, nothing is masked, and demo admin sessions from before the switch are refused.

### Authorization and roles

- Roles `Customer`, `Seller`, `Admin` are seeded by EF Core seeding during migration.
- `Customer` is assigned at registration. `Seller` is granted **self-service** by creating a seller profile (the response carries a fresh token). `Admin` is created by a development-only seeder from environment configuration; [demo mode](#demo-mode) adds a demo admin.
- Authorization combines `[Authorize(Roles = ...)]` with ownership predicates inside queries (orders by user, products and seller orders by seller profile).

### Product catalog and categories

- Public product listing and detail endpoints show only products that are active, not blocked, and owned by a seller who is not banned.
- `GET /api/products` is paged (`page`, `pageSize`) and sorted (`sort`: `newest`, `priceAsc`, `priceDesc`, `name`). The optional filters `search`, `categoryId`, `sellerProfileId`, `minPrice`, `maxPrice` and `inStock` can be combined. An invalid value returns `400` (for example `Products.InvalidSellerProfileId`); an unknown category, or an unknown or banned seller, returns an empty page.
- Each listed product carries its `sellerProfileId` and `storeName`, so a product card can link to its store.
- Sellers create, update, activate and deactivate their own products; admins block and unblock any product. A blocked product cannot be re-activated by its seller.
- Editing a product never changes its stock. Sellers change stock by a relative adjustment (`{ "adjustment": -3 }`), so concurrent sales are not overwritten. An adjustment that would make stock negative, or leave no room for units that pending orders can still return, gets `409 Product.InvalidStockAdjustment`.
- Sellers upload, replace and remove one image per product:
  - `PUT /api/products/{id}/image` takes `multipart/form-data` with one file field `file` and returns `200 { "imageUrl": "/images/uploads/<random>.webp" }`. `DELETE /api/products/{id}/image` returns `204`, also when there is no image.
  - JPEG, PNG and WebP are accepted, decided by the file content; file name and `Content-Type` are ignored. Limits: 5 MB, 40 megapixels and 10 uploads per minute and user.
  - The image is turned upright (EXIF orientation), reduced to fit 1200×1200 and stored as WebP. The original file and its metadata, such as GPS data, are never stored.
  - Errors: `400 Product.InvalidImage`, `400 Product.TooManyPixels`, `413 Product.ImageTooLarge`, `404 Product.NotFound` (also for another seller's product), and `409 Product.ImageChanged` when another request changed the image at the same time. Clients should check the file size first: a server may close the connection while a far too large body is still being sent, and the client then sees a network error instead of the `413`.
- Stock status is derived (`OutOfStock` at 0, `LowStock` at 5 or fewer, otherwise `InStock`).
- Categories are admin-managed, unique by normalized name, and cannot be deleted while they contain products.

### Seller management

- Create, view, update and delete a seller profile; public seller listing.
- Deleting a profile deactivates and detaches its products, removes the `Seller` role, and rotates the token version.
- Admins can list seller profiles, **ban** and **unban** sellers (role removal plus token revocation take effect immediately), and delete profiles. Deleting a banned seller's store keeps the ban; the user can still be unbanned by user id and may then open a new store.

### Shopping cart

- One cart per user, created at registration.
- Add, increment, decrement and remove items. Quantity changes are atomic and bounded by current stock.
- The cart view reports per-item availability (`Available`, `Unavailable`, `OutOfStock`, `InsufficientStock`) and totals only the available lines.
- Each cart item carries the `sellerProfileId` and `storeName` of its seller. Both are `null` when the product no longer has a seller; such an item is `Unavailable`.

### Orders and checkout

- Checkout turns the whole cart into one `Order` containing one `SellerOrder` per seller, with product name and unit price **snapshotted** into order items.
- Order items in the checkout response and in the customer, seller and admin order details also carry `imageUrl`. It is the product's **current** image, not a snapshot.
- Stock is **reserved at checkout** for 30 minutes (`Orders:Reservation:Ttl`); paying does not extend the reservation.
- Every order has two independent states: `Status` (fulfilment: `Pending`, `Processing`, `Rejected`, `Cancelled`) and `PaymentStatus` (`Unpaid`, `PaymentPending`, `Paid`, `PartiallyRefunded`, `Refunded`).
- Customers can cancel only `Unpaid` orders; cancellation restores stock exactly once.
- A background worker in the API cancels **expired orders** and returns their stock (every 30 s, `Orders:ExpirationWorker`). An `Unpaid` order is cancelled at its reservation deadline. A `PaymentPending` order gets a 2-minute grace period (`Orders:Reservation:PaymentPendingGracePeriod`) so a payment accepted just before the deadline can still be reported; it is cancelled after that, keeping its payment attempt id. Each order is cancelled in its own transaction by a conditional update, so manual cancel, payment start, payment events and several API instances never cancel an order twice or return stock twice. An order that fails to cancel is retried in the next cycle and does not hold up the others.
- Sellers see their seller orders only once the order has been paid (`Paid`, `PartiallyRefunded` or `Refunded`, rejected history included); seller orders of unpaid orders are `404` for listing, details, confirm and reject. Sellers can confirm or reject a pending seller order while the order is `Paid` or `PartiallyRefunded`; a banned seller can do neither.
- Rejecting a paid seller order refunds it automatically (see [Seller order refunds](#seller-order-refunds)); the response stays `204`.
- Customers list and view their own orders; admins have read access to all orders.

### Payment processing

- `POST /api/orders/{id}/pay` returns a provider checkout URL. The API generates the payment attempt id and stores it on the order (`Unpaid` → `PaymentPending`) **before** calling PaymentService, so a retry after a timeout repeats the same attempt instead of creating a second payment.
- PaymentService creates payments idempotently by that id and never returns a payment with another id. If the provider session could not be stored, the next request recovers it. The provider (FakePaymentProvider) is idempotent by payment id as well.
- After paying, the customer returns to `<PUBLIC_STOREFRONT_URL>/orders/{orderId}`. PaymentService builds this address from its own configuration (`Storefront:BaseUrl`), never from the browser or the API request, so it cannot be used as an open redirect. It carries no payment status: the storefront reads the status from the API.
- HTTP answers never decide the financial state on their own. A timeout, a network error or an unexpected status returns `503` and keeps the order `PaymentPending`. Only a reliable terminal failure of the current attempt returns the order to `Unpaid`: a `payment.failed` event or PaymentService reporting the attempt as failed.
- Payment outcomes travel back to the API as `payment.succeeded` / `payment.failed` events. They are applied only to the order's current attempt and only if amount and currency match. Stale failures are ignored, duplicates have no side effects, and an unexpected success is dead-lettered for manual handling.
- `/pay` is refused once the reservation has expired, including retries of a pending attempt.
- The reservation deadline travels with the payment: the API sends it to PaymentService, which stores it and passes it to the provider. Retries never extend it. After the deadline PaymentService creates no payment and no provider session and hands out no checkout URL (`409 Payment.Expired`, shown to the customer as `409 Order.ReservationExpired`); the provider refuses to open a session, and a *successful* completion of an open checkout page at or after the deadline fails the session instead. A payment that already succeeded or failed is reported as it is.

<a id="seller-order-refunds"></a>

### Seller order refunds

Refunds are partial, one per rejected seller order, and travel only over RabbitMQ: `refund.requested` from the API to PaymentService, `refund.succeeded` / `refund.failed` back.

- **Rejection (API, one local transaction).** The order row is locked first (`UPDLOCK`, the lock every seller-order change and refund outcome takes), then a conditional update rejects the seller order with a new **refund id** and `RefundStatus = Pending` (only if it is pending, owned by a non-banned seller, has no refund yet, and the order is active and `Paid` or `PartiallyRefunded`). Its stock is returned once (products in ascending id order), the `refund.requested` command is written to the outbox with the amount paid for that seller order (the item price snapshot, EUR), and the order status is recalculated. Nothing is sent before commit; the order's `PaymentStatus` stays `Paid` until the money is actually back.
- **Refund id.** Generated once at rejection and stored on the seller order. It is the refund's id in PaymentService and the idempotency key at the provider, and it correlates the outcome. A message id only identifies one message (inbox, tracing).
- **PaymentService (`payments.refund-requests` consumer).** It validates the message type, the message id and the payload, checks that the payment exists and belongs to the order, and runs the refund. There is no inbox: the stored refund decides. An unknown refund id is reserved and sent to the provider; a pending one is sent again (the provider is idempotent by refund id); a final one is acknowledged without calling the provider.
- **Never more than was paid.** A refund is reserved before the provider is called: in a short transaction holding an update lock on the payment row, pending and succeeded refunds are summed and the new refund is stored as `Pending`. A request beyond the refundable amount is stored at once as a final `Failed` refund (`Refund.ExceedsRefundableAmount`) without calling the provider. Failed refunds never consume the refundable amount. No transaction or lock is held during the provider call.
- **Outcome events.** Every refund's first final status (`Succeeded` or `Failed`) writes exactly one `refund.succeeded` / `refund.failed` event to PaymentService's outbox in the same transaction, whichever path completed it.
- **Unclear outcomes are retried.** A timeout (30 s per attempt), a network error, a `5xx` or an untrusted answer keeps the refund `Pending` with the amount reserved. The command is copied to a delay queue (30 s, then 2 min, then 10 min) and the original is acknowledged only after the broker confirmed the copy; when the delay expires, the copy returns to the main queue with the same message id and refund id. After the last retry it is dead-lettered (`payments.refund-requests.dlq`) and the refund stays `Pending`. If a copy cannot be published, the original is not acknowledged and is delivered again.
- **Dead-lettered without changes.** Invalid messages, an unknown payment, a payment of another order, a payment that has not succeeded, another currency, or a refund id reused with other parameters. These are disagreements between the services, not refund decisions, so nothing is stored and no outcome is announced.
- **Outcome (API).** Under the order lock and the inbox, the outcome must match the requested refund (order, payment, amount, EUR). `RefundStatus` moves `Pending → Succeeded` (with `RefundedAtUtc`) or `Pending → Failed` once; an opposite outcome is a conflict and is dead-lettered. On success, `PaymentStatus` is derived from all succeeded refunds: `Paid` (none), `PartiallyRefunded` (some), `Refunded` (all). Payment id, payment time and total are kept, stock is never touched again, and a failed refund leaves the payment status unchanged and is logged for manual handling.
- **Seller and customer views** show `refundStatus` and `refundedAtUtc` per seller order (customers and admins also see `refundId`).
- `GET /api/payments/{paymentId}/refunds/{refundId}` (PaymentService, internal key) reads a refund without calling the provider. There is no HTTP endpoint that creates refunds.
- The database enforces both lifecycles with check constraints: refund status, refund id and refund time consistent with each other and with a rejected seller order, a unique refund id per seller order, and PaymentService's refund rows (positive amount, completion time and provider result consistent with the status).

### Email notifications

- Email-confirmation messages are delivered by NotificationService with deduplication, delayed retries and a dead-letter queue. Local delivery goes to Mailpit; an external SMTP server can be configured.

### Administration

- Category management, seller ban/unban/delete, product block/unblock, and read access to all products, orders, stores and users.
- `GET /api/admin/products` is paged, newest first, and lists every product, also those the public catalog hides: inactive, blocked, without a seller, or of a banned seller. The optional filters `search` (name), `categoryId`, `sellerProfileId` and `status` can be combined. `status` is `active`, `inactive` or `blocked`; each product is in exactly one group, and a blocked product is only `blocked`. A banned seller's product keeps its status and has `isSellerBanned: true`. The details add the description.
- `GET /api/admin/orders` takes the optional filters `status`, `paymentStatus` and `search` (the exact order id or part of the customer's email; see [demo mode](#demo-mode) for its limits). The list and the details carry the customer's email and names; customer and seller responses do not change.
- `GET /api/admin/sellerprofiles` also returns the owner's email and names and the number of products of each store.
- `GET /api/admin/users` is paged, newest first, with `search` (email or name) and `sellerBanned`. It also finds a banned user whose store was deleted, who can then be unbanned by user id.
- `GET /api/admin/dashboard?days=7|30|90` (default 30) covers the last UTC days including today:
  - `period`: gross revenue and number of paid orders by payment time (whatever was refunded later), the amount of the refunds that succeeded in the period, and a daily series that also contains days without sales. Amounts are in EUR, calculated from the order snapshots.
  - `current`: products by status, out-of-stock products, stores, banned sellers (also without a store), seller orders waiting for confirmation (of paid orders only), and pending and failed refunds.
- An invalid filter returns `400` with a code such as `Products.InvalidStatus`, `Orders.InvalidPaymentStatus` or `Dashboard.InvalidDays`.
- Emails and names in all admin responses come from one place, `IAdminUserDataReader`, which also masks them in [demo mode](#demo-mode). A user who no longer exists is shown as `unknown`.

---

<a id="architecture"></a>

## 🏗️ Architecture

```mermaid
flowchart LR
    client["Client"]
    api["ECommerce.Api"]
    sql[(SQL Server)]
    payment["ECommerce.PaymentService"]
    provider["ECommerce.FakePaymentProvider"]
    rabbit["RabbitMQ"]
    notification["ECommerce.NotificationService"]

    client -->|HTTP / JWT| api
    api -->|Persist data| sql
    api -->|Create payment| payment
    payment -->|Checkout session| provider
    provider -->|Payment webhook| payment
    api -->|Email confirmation| rabbit
    rabbit -->|Email request| notification
    payment -->|Payment event| rabbit
    rabbit -->|Payment result| api
```

The client calls the main REST API. Its application and domain layers handle requests, while infrastructure persists data to SQL Server, which hosts separate databases for the services. The API starts payments through PaymentService, which integrates with the simulated provider. RabbitMQ carries email requests to NotificationService and payment results back to the API. The API layers are part of one process, not separate services.

---

<a id="technology-stack"></a>

## 🛠️ Technology Stack

| Category | Technologies |
|---|---|
| **Runtime and framework** | .NET 10 (`net10.0`), ASP.NET Core controllers, Worker Service host (NotificationService), Razor Pages (provider checkout page), AutoMapper 16 |
| **Database and ORM** | SQL Server 2022 (Developer edition container), Entity Framework Core 10 with the SQL Server provider, code-first migrations, set-based `ExecuteUpdate` / `ExecuteDelete` |
| **Security and identity** | ASP.NET Core Identity (EF stores), JWT Bearer authentication (HS256), role-based authorization, HMAC-SHA256 webhook signatures |
| **Messaging** | RabbitMQ 4 (management image), `RabbitMQ.Client` 7.2, publisher confirms, quorum queues, dead-letter exchanges, TTL retry queues |
| **Background processing** | `BackgroundService` workers: outbox processors (API, PaymentService), payment-result consumer (API), email consumer (NotificationService) |
| **Images** | SkiaSharp 4.159 (decoding, resizing, WebP encoding) |
| **Payments** | Dedicated PaymentService plus a simulated provider (`FakePaymentProvider`) |
| **Email** | MailKit 4.18 (SMTP, STARTTLS or plain), Mailpit for local capture |
| **Observability** | Serilog (`Serilog.AspNetCore`, console and Seq sinks) in the API with request logging; default console logging in the other services |
| **Containerization** | Docker multi-stage builds (`sdk:10.0` → `aspnet:10.0` / `runtime:10.0`), Docker Compose with health-gated startup |
| **API documentation** | `Microsoft.AspNetCore.OpenApi` and Swashbuckle Swagger UI in the API and PaymentService (Development environment) |
| **Testing and automation** | xUnit unit tests and integration tests against a real SQL Server started with Testcontainers (Docker required); GitHub Actions restores, builds in Release and runs all tests on pushes and pull requests to `master` |

---

<a id="engineering-highlights"></a>

## ⚙️ Engineering Highlights

- **Layered Architecture.** The API handles HTTP requests, Application coordinates use cases, Domain defines the business model, and Infrastructure supplies persistence and integrations. This keeps responsibilities clear as the project grows.
- **Transactional Outbox.** The API and PaymentService store integration events in the same transaction as the related database changes, then publish them asynchronously. This reduces the risk of losing an event after a successful commit.
- **RabbitMQ Messaging.** Email requests, payment results and refund commands and outcomes move between services asynchronously. Consumers use acknowledgements, retries for transient failures, and dead-letter queues for messages that cannot be processed.
- **Idempotent Processing.** PaymentService reuses pending payments and handles repeated provider webhooks safely; consumers track processed messages to limit duplicate effects from redelivery.
- **Payment Integration.** A separate PaymentService owns payment records and works with FakePaymentProvider's browser checkout sessions and signed webhooks. The simulator lets checkout and payment callbacks be exercised locally.
- **Security & Authorization.** ASP.NET Core Identity and JWT protect user sessions, while role checks, ownership predicates, and token revocation restrict access to protected resources.
- **Containerized Environment.** Docker Compose starts the four .NET processes and their SQL Server, RabbitMQ, Seq, and Mailpit dependencies, making local setup repeatable.

---

<a id="project-structure"></a>

## 🗂️ Project Structure

```text
ecommerce-backend-api/
├── compose.yml                          # 8-service local stack
├── compose.ide.yml                      # optional override for running the services from an IDE
├── .env.example                         # required variables (copy to .env)
├── .github/workflows/main.yml           # CI: restore + build + test
├── ECommerce.Api.slnx
│
├── ECommerce.Api/                       # HTTP host (ASP.NET Core)
│   ├── Controllers/                     #   Auth, Carts, Categories, Products, Orders/, SellerProfiles/
│   ├── Program.cs                       #   DI, Identity, JWT, Serilog, migrations, hosted services
│   └── Dockerfile
├── ECommerce.Application/               # use cases (library)
│   ├── Services/                        #   Auth, Cart, Category, Product, SellerProfile, Order, OrderPayment
│   ├── Interfaces/                      #   service + repository + unit-of-work + outbox abstractions
│   ├── DTOs/  Mapping/  Results/        #   request/response models, AutoMapper profiles, Result/Error
│   └── Authorization/  Authentication/  #   role names, custom claim types
├── ECommerce.Domain/                    # entities + enums (library)
├── ECommerce.Contracts/                 # message contracts + routing keys (library)
├── ECommerce.Infrastructure/            # implementations (library)
│   ├── Persistence/                     #   DbContext, configurations, repositories, outbox/inbox, seeding
│   ├── Identity/  Authentication/       #   IdentityService, ApplicationUser, JWT generation
│   ├── Messaging/                       #   RabbitMQ publisher, payment-result consumer + topology
│   ├── Images/                          #   image processing (SkiaSharp), local file storage
│   ├── Orders/                          #   expired order cancellation worker
│   └── Migrations/                      #   ECommerceDb migrations
│
├── ECommerce.PaymentService/            # payments API + webhook + outbox (own DB, own migrations)
├── ECommerce.FakePaymentProvider/       # simulated provider: sessions, refunds, Razor checkout page, webhook sender (own DB, own migrations)
├── ECommerce.NotificationService/       # email consumer worker (own DB, own migrations)
│
└── tests/
    ├── ECommerce.UnitTests/             # no database or network
    └── ECommerce.IntegrationTests/      # SQL Server via Testcontainers
```

| Project | Depends on | Responsibility |
|---|---|---|
| `ECommerce.Api` | Application, Infrastructure | Composition root and HTTP layer: routing, authentication, error mapping, background hosting |
| `ECommerce.Application` | Domain, Contracts | Business workflows; defines the abstractions that Infrastructure implements |
| `ECommerce.Infrastructure` | Application, Domain | EF Core, Identity, JWT, RabbitMQ, outbox/inbox, migrations |
| `ECommerce.Domain` | — | Entities and enums |
| `ECommerce.Contracts` | — | Event records and routing keys shared across processes |
| `ECommerce.PaymentService` | Contracts | Independent service with its own data store |
| `ECommerce.NotificationService` | Contracts | Independent worker with its own data store |
| `ECommerce.FakePaymentProvider` | — | Self-contained simulator with its own data store |

---

<a id="getting-started"></a>

## 🚀 Getting Started

### 1. Prerequisites

- **Git**
- **Docker** with **Docker Compose v2** (Docker Desktop, or Docker Engine with the Compose plugin). SQL Server for Linux needs at least 2 GB of memory available to Docker.
- **Apple Silicon (M1–M4) Macs:** the SQL Server image is amd64-only and runs under emulation (`platform: linux/amd64` in `compose.yml`). In Docker Desktop, enable *Settings → General → Use Rosetta for x86_64/amd64 emulation on Apple Silicon*.
- Free local ports `8080`, `8081`, `8082`, `8025`, `15672`, `5341` (all configurable in `.env`)
- Optional, only for building outside Docker: the .NET 10 SDK

### 2. Clone

```bash
git clone https://github.com/NazarPishchuk/ecommerce-backend-api.git
cd ecommerce-backend-api
```

### 3. Configure the environment

`compose.yml` refuses to start unless these variables are set, and `.env.example` contains all of them:

| Variable | Purpose |
|---|---|
| `SQLSERVER_SA_PASSWORD` | SQL Server `sa` password — must satisfy SQL Server complexity rules |
| `RABBITMQ_PASSWORD` | Password for the `ecommerce` RabbitMQ user |
| `SEQ_ADMIN_PASSWORD` | First-run password for the Seq `admin` user |
| `JWT_KEY` | HS256 signing key, at least 32 characters |
| `SEED_ADMIN_EMAIL` / `SEED_ADMIN_PASSWORD` | Development admin account (password must satisfy Identity's default policy) |
| `PAYMENT_WEBHOOK_SECRET` | Shared HMAC secret between PaymentService and the provider |
| `PAYMENT_INTERNAL_API_KEY` | Shared key for internal requests from the main API to PaymentService (at least 32 characters) |
| `FAKE_PROVIDER_API_KEY` | Merchant key PaymentService sends to FakePaymentProvider's API for session creation and refunds (at least 32 characters) |

Optional variables with defaults: `DEMO_DATA_ENABLED` and `DEMO_DATA_PASSWORD` (see [Demo mode](#demo-mode); the password is required when enabled), `JWT_ISSUER`, `JWT_AUDIENCE`, `API_PORT`, `PAYMENT_PORT`, `FAKE_PAYMENT_PORT`, `MAILPIT_UI_PORT`, `RABBITMQ_UI_PORT`, `SEQ_UI_PORT`, `PUBLIC_FAKE_PAYMENT_URL`, `PUBLIC_STOREFRONT_URL` (the store: the confirmation email links to it and the payment page sends the customer back to it, default `http://localhost:5173`; must be an absolute http(s) URL), and the `SMTP_*` group (see [Email and Payment Simulation](#email-and-payment-simulation)).

Create your local `.env` from the template:

```bash
cp .env.example .env              # macOS / Linux
```
```powershell
Copy-Item .env.example .env       # Windows PowerShell
```

### 4. Generate local development secrets

Generate a fresh value for each of the eight `CHANGE_ME_*` entries and paste it into `.env`. The `Aa1!` prefix guarantees that the two passwords with complexity rules (SQL Server, Identity) are accepted; the rest is random hex, which is safe inside the connection strings Compose builds.

**macOS / Linux** (requires `openssl`):

```bash
gen() { openssl rand -hex "$1"; }

printf 'SQLSERVER_SA_PASSWORD=Aa1!%s\n' "$(gen 16)"
printf 'RABBITMQ_PASSWORD=%s\n'         "$(gen 16)"
printf 'SEQ_ADMIN_PASSWORD=%s\n'        "$(gen 16)"
printf 'JWT_KEY=%s\n'                   "$(gen 32)"
printf 'SEED_ADMIN_PASSWORD=Aa1!%s\n'   "$(gen 16)"
printf 'PAYMENT_WEBHOOK_SECRET=%s\n'    "$(gen 32)"
printf 'PAYMENT_INTERNAL_API_KEY=%s\n'  "$(gen 32)"
printf 'FAKE_PROVIDER_API_KEY=%s\n'     "$(gen 32)"
```

**Windows PowerShell** (5.1 and 7+):

```powershell
function New-Secret([int]$Bytes) {
    $buffer = New-Object byte[] $Bytes
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($buffer)
    $rng.Dispose()
    -join ($buffer | ForEach-Object { $_.ToString('x2') })
}

"SQLSERVER_SA_PASSWORD=Aa1!$(New-Secret 16)"
"RABBITMQ_PASSWORD=$(New-Secret 16)"
"SEQ_ADMIN_PASSWORD=$(New-Secret 16)"
"JWT_KEY=$(New-Secret 32)"
"SEED_ADMIN_PASSWORD=Aa1!$(New-Secret 16)"
"PAYMENT_WEBHOOK_SECRET=$(New-Secret 32)"
"PAYMENT_INTERNAL_API_KEY=$(New-Secret 32)"
"FAKE_PROVIDER_API_KEY=$(New-Secret 32)"
```

Keep `.env` private. It is git-ignored; never commit it or paste its values into issues or logs.

### 5. Start the stack

```bash
docker compose up -d --build
```

The first run builds four .NET images and pulls the infrastructure images. SQL Server and RabbitMQ have health checks, and the .NET services wait for the ones they use. Each .NET service applies its own EF Core migrations on startup (`Database__ApplyMigrationsOnStartup=true`) and retries while SQL Server is still initializing.

### 6. Check container status

```bash
docker compose ps
```

`sqlserver` and `rabbitmq` should report `healthy`; `seq`, `mailpit`, `api`, `payment-service`, `fake-payment-provider` and `notification-service` should be `running`. The main API exposes `/health/live` and `/health/ready`; PaymentService, FakePaymentProvider and NotificationService have no health endpoints. As a smoke test, send a public request to the API:

```bash
curl -i http://localhost:8080/api/categories        # macOS / Linux — expect 200 and []
```
```powershell
Invoke-RestMethod http://localhost:8080/api/categories   # Windows PowerShell — expect an empty result
```

### 7. Access the services

See [Service Endpoints](#service-endpoints).

### 8. View logs

```bash
docker compose logs -f api                     # one service
docker compose logs -f payment-service notification-service
docker compose logs --tail 100                 # everything
```

Service names: `sqlserver`, `rabbitmq`, `seq`, `mailpit`, `api`, `payment-service`, `fake-payment-provider`, `notification-service`. Only the API ships structured logs to Seq; the other services log to the container console.

### 9. Stop the system

```bash
docker compose down        # stop and remove containers, keep data volumes
docker compose down -v     # also delete the SQL Server, RabbitMQ, Seq, Mailpit and product image volumes
```

Rebuild after code changes with `docker compose up -d --build`.

<details>
<summary><strong>Troubleshooting</strong></summary>

| Symptom | Likely cause |
|---|---|
| `Set … in .env` error from Compose | A required variable is missing or empty in `.env` |
| `sqlserver` exits immediately | `SQLSERVER_SA_PASSWORD` does not meet SQL Server complexity rules (use the generator above) |
| Port already allocated | Change the matching `*_PORT` variable; also update `PUBLIC_FAKE_PAYMENT_URL` if you change the provider port, because checkout links use it |
| Services restart a few times on first start | They are waiting for SQL Server or RabbitMQ; `restart: unless-stopped` retries them |
| `sqlserver` keeps restarting on an Apple Silicon Mac | Rosetta emulation is off — enable it in Docker Desktop (see Prerequisites) and run `docker compose up -d` again |
| Changed a password after the first start | The SQL Server, RabbitMQ and Seq credentials are baked into their volumes on first run — use `docker compose down -v` to reinitialize |

</details>

<a id="run-from-an-ide"></a>

### 10. Run from an IDE (optional)

Docker Compose is the recommended way to run the project. To debug the .NET services in Visual Studio, Rider or VS Code, run only the infrastructure in Docker and start the services from the IDE. This requires the .NET 10 SDK.

**1. Start the infrastructure.** `compose.ide.yml` additionally publishes AMQP (`5672`) and SMTP (`1025`) on `127.0.0.1`:

```bash
docker compose -f compose.yml -f compose.ide.yml up -d sqlserver rabbitmq seq mailpit
```

**2. Store the secrets with `dotnet user-secrets`.** Hosts, ports, queue names and service URLs are already in each project's `appsettings.Development.json`; only secrets are missing. Use the values from your `.env`:

```bash
SQL_PASSWORD='<SQLSERVER_SA_PASSWORD>'
RABBIT_PASSWORD='<RABBITMQ_PASSWORD>'
INTERNAL_KEY='<PAYMENT_INTERNAL_API_KEY>'
PROVIDER_KEY='<FAKE_PROVIDER_API_KEY>'
WEBHOOK_SECRET='<PAYMENT_WEBHOOK_SECRET>'
SQL="Server=localhost,14333;User Id=sa;Password=$SQL_PASSWORD;Encrypt=True;TrustServerCertificate=True"

# Main API
dotnet user-secrets set "ConnectionStrings:ECommerceDbConnectionString" "$SQL;Database=ECommerceDb" --project ECommerce.Api
dotnet user-secrets set "RabbitMq:Password" "$RABBIT_PASSWORD"                                   --project ECommerce.Api
dotnet user-secrets set "Jwt:Key" '<JWT_KEY>'                                                     --project ECommerce.Api
dotnet user-secrets set "SeedAdmin:Email" '<SEED_ADMIN_EMAIL>'                                    --project ECommerce.Api
dotnet user-secrets set "SeedAdmin:Password" '<SEED_ADMIN_PASSWORD>'                              --project ECommerce.Api
dotnet user-secrets set "PaymentService:InternalApiKey" "$INTERNAL_KEY"                           --project ECommerce.Api

# PaymentService
dotnet user-secrets set "ConnectionStrings:PaymentDbConnectionString" "$SQL;Database=PaymentDb"   --project ECommerce.PaymentService
dotnet user-secrets set "RabbitMq:Password" "$RABBIT_PASSWORD"                                    --project ECommerce.PaymentService
dotnet user-secrets set "PaymentService:InternalApiKey" "$INTERNAL_KEY"                           --project ECommerce.PaymentService
dotnet user-secrets set "FakePaymentProvider:WebhookSecret" "$WEBHOOK_SECRET"                     --project ECommerce.PaymentService
dotnet user-secrets set "FakePaymentProvider:ApiKey" "$PROVIDER_KEY"                              --project ECommerce.PaymentService

# FakePaymentProvider
dotnet user-secrets set "ConnectionStrings:FakePaymentProviderDbConnectionString" "$SQL;Database=FakePaymentProviderDb" --project ECommerce.FakePaymentProvider
dotnet user-secrets set "FakePaymentProvider:WebhookSecret" "$WEBHOOK_SECRET"                     --project ECommerce.FakePaymentProvider
dotnet user-secrets set "FakePaymentProvider:MerchantApiKey" "$PROVIDER_KEY"                      --project ECommerce.FakePaymentProvider

# NotificationService
dotnet user-secrets set "ConnectionStrings:NotificationDbConnectionString" "$SQL;Database=NotificationDb" --project ECommerce.NotificationService
dotnet user-secrets set "RabbitMq:Password" "$RABBIT_PASSWORD"                                    --project ECommerce.NotificationService
```

On Windows PowerShell, assign the variables with `$SQL_PASSWORD = '...'` and the connection string with `$SQL = "Server=localhost,14333;User Id=sa;Password=$SQL_PASSWORD;Encrypt=True;TrustServerCertificate=True"`; the `dotnet user-secrets` commands are the same.

**3. Start the four services** with their `https` launch profiles. In Visual Studio, use *Configure Startup Projects → Multiple startup projects*. The services then listen on:

| Service | URL |
|---|---|
| Main API | `https://localhost:7037` (Swagger at `/swagger`) |
| PaymentService | `https://localhost:7007` |
| FakePaymentProvider | `https://localhost:7203` |
| NotificationService | background worker, no HTTP endpoint |

Emails go to Mailpit at `http://localhost:8025`, and migrations run on startup as in Docker. If the browser warns about the development certificate, run `dotnet dev-certs https --trust` once.

---

<a id="service-endpoints"></a>

## 🔗 Service Endpoints

All ports are published to `127.0.0.1` only. The defaults below come from `compose.yml` and `.env.example`.

| Component | Local URL | Notes |
|---|---|---|
| **Main REST API** | `http://localhost:8080` | Routes under `/api/...` (`API_PORT`) |
| **Main API Swagger UI** | `http://localhost:8080/swagger` | Interactive API documentation in Development |
| **Main API OpenAPI JSON** | `http://localhost:8080/openapi/v1.json` | Source document for Swagger UI |
| **PaymentService** | `http://localhost:8081` | `/api/payments` (`PAYMENT_PORT`) |
| **PaymentService Swagger UI** | `http://localhost:8081/swagger` | Interactive API documentation in Development |
| **PaymentService OpenAPI JSON** | `http://localhost:8081/openapi/v1.json` | Source document for Swagger UI |
| **FakePaymentProvider checkout** | Returned `paymentUrl` | Session-specific browser page (`FAKE_PAYMENT_PORT`) |
| **Mailpit UI** | `http://localhost:8025` | Captured emails (`MAILPIT_UI_PORT`) |
| **RabbitMQ Management** | `http://localhost:15672` | User `ecommerce`, password = `RABBITMQ_PASSWORD` (`RABBITMQ_UI_PORT`) |
| **Seq** | `http://localhost:5341` | User `admin`, password = `SEQ_ADMIN_PASSWORD` (`SEQ_UI_PORT`) |

SQL Server is published only as `127.0.0.1:14333`. AMQP (5672) and SMTP (1025) stay on the private Compose network unless you use `compose.ide.yml` (see [Run from an IDE](#run-from-an-ide)).

Swagger UI is registered by the main API and PaymentService only when running in Development, as configured by Compose. FakePaymentProvider simulates an external gateway; its browser checkout opens through the `paymentUrl` returned when a payment is started.

<details>
<summary><strong>API route reference (main API)</strong></summary>

Request and response bodies use camelCase JSON; enums are serialized as strings.

Errors are [ProblemDetails](https://www.rfc-editor.org/rfc/rfc9457) with the content type `application/problem+json`. A business error has a stable `code` for clients and a readable `detail`:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "Bad Request",
  "status": 400,
  "detail": "Page must be 1 or greater.",
  "traceId": "00-…",
  "code": "Pagination.InvalidPage"
}
```

A request that fails model validation (missing or invalid fields, malformed JSON) gets `400` with `errors` by field, and neither `code` nor `detail`:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "One or more validation errors occurred.",
  "status": 400,
  "errors": { "Page": ["The value 'abc' is not valid for Page."] },
  "traceId": "00-…"
}
```

| Error | Status | `code` | `detail` |
|---|---|---|---|
| Business error | `400`, `401`, `403`, `404`, `409`, `413`, `503` | yes | yes |
| Unexpected business failure | `500` | yes | generic text |
| Model validation | `400` | no, `errors` instead | no |
| Rate limit exceeded | `429` with `Retry-After` | `RateLimit.Exceeded` | yes |
| Missing, invalid or revoked token; missing role | `401`, `403` | no | no |
| Unknown route, wrong method or content type | `404`, `405`, `415` | no | no |
| Unhandled exception | `500` | no | generic text |


| Area | Method and route | Access |
|---|---|---|
| **Auth** | `POST /api/auth/register` | public |
| | `POST /api/auth/login` | public |
| | `POST /api/auth/demo-login` | public, demo mode only |
| | `POST /api/auth/refresh`, `POST /api/auth/logout` | refresh token cookie |
| | `GET /api/auth/me` | authenticated |
| | `POST /api/auth/confirm-email` | public |
| | `POST /api/auth/resend-confirmation-email` | public |
| **Demo** | `GET /api/demo` | public |
| **Categories** | `GET /api/categories`, `GET /api/categories/{id}` | public |
| | `POST /api/categories`, `PUT /api/categories/{id}`, `DELETE /api/categories/{id}` | Admin |
| **Products** | `GET /api/products`, `GET /api/products/{id}` | public |
| | `GET /api/products/mine`, `GET /api/products/{id}/mine` | Seller |
| | `POST /api/products`, `PUT /api/products/{id}` | Seller |
| | `PATCH /api/products/{id}/stock` | Seller |
| | `PUT /api/products/{id}/image`, `DELETE /api/products/{id}/image` | Seller |
| | `PATCH /api/products/{id}/activate`, `PATCH /api/products/{id}/deactivate` | Seller |
| | `PATCH /api/products/{id}/block`, `PATCH /api/products/{id}/unblock` | Admin |
| | `GET /api/admin/products`, `GET /api/admin/products/{id}` | Admin |
| **Seller profiles** | `GET /api/sellerprofiles`, `GET /api/sellerprofiles/{id}` | public |
| | `POST /api/sellerprofiles` | Customer |
| | `GET /api/sellerprofiles/mine`, `PUT /api/sellerprofiles`, `DELETE /api/sellerprofiles` | Seller |
| | `GET /api/admin/sellerprofiles`, `DELETE /api/admin/sellerprofiles/{id}` | Admin |
| | `PATCH /api/admin/sellerprofiles/{id}/ban`, `PATCH /api/admin/sellerprofiles/{id}/unban` | Admin |
| | `PATCH /api/admin/users/{userId}/unban-seller` | Admin |
| **Users** | `GET /api/admin/users` | Admin |
| **Cart** | `GET /api/carts`, `POST /api/carts/items` | Customer |
| | `PATCH /api/carts/items/{id}/increment`, `PATCH /api/carts/items/{id}/decrement`, `DELETE /api/carts/items/{id}` | Customer |
| **Orders** | `POST /api/orders` (checkout), `GET /api/orders`, `GET /api/orders/{id}` | Customer (own orders) |
| | `PATCH /api/orders/{id}/cancel`, `POST /api/orders/{id}/pay` | Customer (own orders) |
| | `GET /api/seller/orders`, `GET /api/seller/orders/{id}` | Seller |
| | `PATCH /api/seller/orders/{id}/confirm`, `PATCH /api/seller/orders/{id}/reject` | Seller |
| | `GET /api/admin/orders`, `GET /api/admin/orders/{id}` | Admin |
| **Dashboard** | `GET /api/admin/dashboard?days=` | Admin |

**PaymentService:** `POST /api/payments`, `GET /api/payments/{id}` and `GET /api/payments/{id}/refunds/{refundId}` require `X-Internal-Api-Key` with `PAYMENT_INTERNAL_API_KEY`. `POST /api/payments/webhook` uses the provider's HMAC signature instead.

**FakePaymentProvider:** `POST /api/payments` (session creation) and `POST /api/payments/{providerPaymentId}/refunds` require `X-Internal-Api-Key` with `FAKE_PROVIDER_API_KEY`. The checkout page `/pay/{sessionId}` is public.

</details>

---

<a id="end-to-end-walkthrough"></a>

## 🧪 End-to-End Walkthrough

Use [Main API Swagger UI](http://localhost:8080/swagger) to explore routes and try public requests. The current OpenAPI document does not declare a Bearer scheme, so Swagger UI has no JWT **Authorize** dialog. For protected operations, use a REST client such as Postman or Bruno with `Authorization: Bearer <accessToken>` from `POST /api/auth/login`. These links use the default Compose ports.

1. **Administrator setup.** Sign in with the development administrator credentials from `.env` using `POST /api/auth/login`, then create a category with `POST /api/categories`.
2. **Seller setup.** Register with `POST /api/auth/register`, confirm the email (see [below](#confirm-email-by-hand)), then sign in. Create a profile with `POST /api/sellerprofiles`; replace the old Bearer token in your REST client with the returned `auth.accessToken` before calling seller-only routes such as `POST /api/products`.
3. **Customer checkout.** Register and confirm a customer account, then sign in. Browse `GET /api/products`, add an item with `POST /api/carts/items`, and create an order with `POST /api/orders`; the `201` response contains the new order and its `id`.
4. **Payment.** Start payment with `POST /api/orders/{id}/pay`. Open the returned `paymentUrl` on FakePaymentProvider's browser checkout page and choose **Pay now**. The page then sends the browser to `<PUBLIC_STOREFRONT_URL>/orders/{id}`; without a running storefront that address does not load, but the payment is complete. To inspect the payment directly, call PaymentService's `GET /api/payments/{id}` from a REST client with `X-Internal-Api-Key` set to your `PAYMENT_INTERNAL_API_KEY`; allow time for the API to consume the payment event, then check its logs.
5. **Seller order confirmation.** After the payment succeeds and the API has processed its event (`paymentStatus` is `Paid`), switch your REST client back to the seller JWT. Find the seller-order id with `GET /api/seller/orders`, then call `PATCH /api/seller/orders/{id}/confirm`. Confirming before the order is paid returns `409`.
6. **Alternative scenarios.** Simulate a failed checkout and retry payment; reopen the `paymentUrl` of a finished payment and use **Retry sending result** to replay a webhook. PaymentService validates webhook signatures and handles identical replays without creating a second result.

<a id="confirm-email-by-hand"></a>

**Confirming an email without the storefront.** The link in the email opens the store, which does not exist yet. Until then, copy the values from the link into the request yourself:

1. Open the email in [Mailpit](http://localhost:8025) and copy the link. It looks like `<PUBLIC_STOREFRONT_URL>/confirm-email?userId=…&token=…`.
2. The token in the link is URL-encoded (`%2B`, `%2F`, `%3D`). Decode it first; the encoded form is rejected:

   ```powershell
   [uri]::UnescapeDataString('<token from the link>')
   ```

   ```bash
   TOKEN='<token from the link>'; printf '%b\n' "${TOKEN//%/\\x}"
   ```

3. Send both values to `POST /api/auth/confirm-email`:

   ```json
   { "userId": "<userId from the link>", "token": "<decoded token>" }
   ```

---

<a id="email-and-payment-simulation"></a>

## ✉️ Email and Payment Simulation

### Local email with Mailpit

By default NotificationService sends to the `mailpit` container on the private Compose network (`SMTP_HOST=mailpit`, `SMTP_PORT=1025`, no authentication, no TLS). Open `http://localhost:8025` to read captured messages; they persist in the `mailpit_data` volume. The confirmation link is built from `PUBLIC_STOREFRONT_URL` (`<PUBLIC_STOREFRONT_URL>/confirm-email?userId=…&token=…`). Until the storefront exists, [confirm by hand](#confirm-email-by-hand).

### External SMTP (optional)

Mailpit captures email by default for local development. To send real email, configure NotificationService with an external SMTP provider's host, port, credentials, sender, and optional STARTTLS settings in `.env`, using `.env.example` as a reference. The sender supports STARTTLS or a plain connection; recreate `notification-service` after changing its environment settings.

### Fake payment checkout

`FakePaymentProvider` plays the role of a hosted payment page:

1. PaymentService asks it for a session (`POST /api/payments` on the provider, with the merchant key `FAKE_PROVIDER_API_KEY` in `X-Internal-Api-Key`); it returns a `providerPaymentId` and a `paymentUrl` built from `PUBLIC_FAKE_PAYMENT_URL`. The request may carry a `returnUrl`: an absolute http(s) URL, otherwise `400`. It is stored when the session is created; a repeated request never changes it and never fails because of it.
2. The checkout page at `/pay/{sessionId}` is marked as a test payment and has no card fields. It shows the amount and the time left (calculated when the page loads) and offers *Pay now*, *Simulate a failed payment* and *Back to the order without paying*, which changes nothing. A finished or expired session shows its result and a link back to the order; a finished one also offers *Retry sending result*. The page needs no JavaScript, and everything it loads is under `/pay/*`, so a reverse proxy has to expose only that prefix.
3. Completing a session sends a webhook to PaymentService carrying `providerPaymentId`, `paymentId`, `status` (`Succeeded` or `Failed`) and `paidAt` (success only), signed with HMAC-SHA256 using `PAYMENT_WEBHOOK_SECRET`.
4. Once the webhook is delivered, the browser is redirected to the `returnUrl` (without one, the page shows the result). If delivery fails, the page stays open, reports it and the result can be re-sent; the session keeps a single final result and rejects a contradicting one with `409`.
5. Every session carries the order's deadline (shown on the page). After it the page shows the session as expired and offers no payment. Paying at or after it from a page that was still open marks the session `Failed` and sends a `Failed` webhook; requests for a new session after the deadline get `409 Session.Expired`.

6. Refunds are a server-to-server call (`POST /api/payments/{providerPaymentId}/refunds` with `{ refundId, amount, currency }`) that requires the merchant key `FAKE_PROVIDER_API_KEY` in `X-Internal-Api-Key`. The provider decides a refund at once and stores it as `Succeeded` or `Failed` (`Refund.PaymentNotSucceeded`, `Refund.CurrencyMismatch`, `Refund.ExceedsRefundableAmount` against its own record of succeeded refunds). A repeated request with the same refund id returns the stored refund; the same id with other parameters is `409 Refund.ParametersMismatch`. To simulate a business rejection, set `FakePaymentProvider__Refunds__DeclinedAmount` (disabled by default): a refund of exactly that amount is `Failed` with `Refund.Declined`.

Sessions and refunds are stored in the provider's own database (`FakePaymentProviderDb`), so they survive a restart. This is a simulator, not a payment gateway: it demonstrates the integration shape (session creation, signed callbacks, idempotent handling). A payment result is committed before its webhook is sent; if the provider stops in between, the result is kept but is reported only when *Retry sending result* is used. Amounts with more than two decimal places are rejected with `400`. Payments made with the earlier in-memory version are unknown to the provider: a refund of such a payment gets `404`, stays `Pending` in PaymentService and ends in the refund DLQ after its retries.

### Webhook handling and asynchronous notifications

PaymentService validates the signature and payload, applies the conditional status update, and writes `payment.succeeded` / `payment.failed` to its outbox in the same transaction. The outbox worker publishes the event, and the API's consumer applies it to the order. No email is sent for payment events — "notification" here means the asynchronous event flow between services.

---

<a id="operational-and-reliability-considerations"></a>

## 🛡️ Operational and Reliability Considerations

**Containers and startup**
- `compose.yml` defines eight services. SQL Server and RabbitMQ have health checks; the API waits for both (and for Seq and PaymentService to have started), PaymentService waits for both plus the provider, the provider waits for SQL Server, and NotificationService waits for both plus Mailpit.
- Every service uses `restart: unless-stopped`. Named volumes persist SQL Server, RabbitMQ, Seq and Mailpit data and the uploaded product images.
- Uploaded images are files in the folder `ImageStorage:RootPath`: `/app/uploads` on the volume `product_images` in Compose, `ECommerce.Api/App_Data/uploads` (ignored by Git) in an IDE. The API creates the folder at startup and serves it publicly under `/images/uploads` with `Cache-Control: public, max-age=31536000, immutable`; every upload gets a new name. Other storage can replace it by implementing `IProductImageStorage`.
- Application images are multi-stage builds; NotificationService runs on the lighter `runtime` image since it has no HTTP surface.

**Migrations**
- With `Database__ApplyMigrationsOnStartup=true` (set by Compose), the API, PaymentService, FakePaymentProvider and NotificationService each apply their own EF Core migrations at startup, retrying up to 12 times at 5-second intervals while SQL Server is starting.
- Role seeding runs as part of the API's migration step. The admin account is seeded afterwards, in the Development environment only.

**Logging and observability**
- The API uses Serilog with request logging, writing to the console and to Seq. PaymentService, FakePaymentProvider and NotificationService use default console logging.
- Outbox workers, consumers and handlers log published, retried, rejected and failed messages with message ids, which makes the event flow traceable.
- Only the main API exposes health endpoints (`/health/live` and `/health/ready`); PaymentService, FakePaymentProvider and NotificationService have none. There are no metrics or tracing.

**Error handling and retries**
- Application services return `Result` / `Error` values for expected outcomes, which the API answers as ProblemDetails with a `code`; model validation uses `[ApiController]` automatic `400` responses with `errors` by field. See the API route reference under [Service Endpoints](#service-endpoints).
- Behavior when a dependency is unavailable:

| Situation | Behavior |
|---|---|
| RabbitMQ unavailable | Requests that write outbox rows still succeed; workers log the failure and retry every 5 s; rows stay unprocessed until publishing works. |
| SMTP temporarily failing | Retry after 10 s, then 30 s, then dead-letter. |
| Payment-result handling fails | Up to three attempts 5 s apart, then dead-letter. |
| SQL Server still starting | Migrations retry for up to about a minute. |
| Provider webhook not acknowledged | The provider page reports it; the result can be re-sent safely, also after the deadline. |
| Provider unavailable or slow during a refund | The refund stays `Pending` with its amount reserved; the command is retried after 30 s, 2 min and 10 min with the same refund id (never refunding twice), then dead-lettered. |
| Refund outcome handling fails | Same as payment results: up to three attempts 5 s apart, then dead-letter. |
| An expired order cannot be cancelled (for example a database error) | Logged; retried in the next cycle of the expiry worker without blocking other expired orders. |

**Local development scope.** The Compose stack runs in `Development`, uses SQL Server's `sa` login with `TrustServerCertificate=True`, and publishes service ports to localhost. Outbox/inbox records, retries, dead-lettering, and idempotent consumers are implemented; this configuration is intended for local evaluation rather than production deployment.

---

<a id="roadmap"></a>

## 🗺️ Roadmap / Planned Enhancements

The order flow is **create → pay → reconcile payment → seller confirmation → processing**. Known gaps of the current stage:

- A payment accepted before the deadline whose result reaches the API only after the grace period (for example after a long webhook outage) arrives for a cancelled order. It stays `Succeeded` in PaymentService and is dead-lettered for manual refund.
- A payment whose session expired without any action, or whose provider session could not be opened before the deadline, stays `Pending` in PaymentService (no money was taken; the order is cancelled). There is no reconciliation job yet.
- Deadlines are compared with each service's own clock; the grace period absorbs small clock differences between them.
- An unexpected `payment.succeeded` (for example for a cancelled order) is dead-lettered for manual handling.
- A refund command that exhausted its retries stays in `payments.refund-requests.dlq` with the refund `Pending` (amount reserved) and the seller order `RefundStatus = Pending`; it needs a manual redrive until a reconciliation worker exists. Redriving is safe: the refund id makes it idempotent. The same applies to dead-lettered refund outcomes in the API. If the provider does not know the payment (made with its earlier in-memory version, or its database was deleted), such a refund cannot complete and needs manual handling.
- A `Failed` refund (declined by the provider) leaves the seller order rejected with the money not returned; it needs manual handling. There is no manual refund endpoint.
- Seller orders rejected before automatic refunds existed keep `RefundStatus = None`.

Planned:

- Reconcile refunds: resume refunds left `Pending` in PaymentService, re-request refunds that never reached it (same refund id), and apply final outcomes the API missed.
- Reconcile payments left `Pending` in PaymentService after their deadline, and refund late payments for cancelled orders.
- Extend automated tests to authentication, catalog, cart and asynchronous messaging, and add end-to-end tests.
- Add email notification types beyond account confirmation.
- Evaluate Redis caching when justified.
