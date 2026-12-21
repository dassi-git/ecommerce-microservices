# E-Commerce Microservices (.NET 10)

[![Build and Test](https://github.com/dassi-git/ecommerce-microservices/actions/workflows/ci.yml/badge.svg)](https://github.com/dassi-git/ecommerce-microservices/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![Docker Compose](https://img.shields.io/badge/Docker-Compose-2496ED)

An e-commerce backend broken out of a monolith into four independent services behind an API gateway.
Services talk through RabbitMQ events, each one owns its own database, and the whole system starts with one command.

<p align="center">
  <img src="docs/demo.gif" alt="Placing orders through the gateway, the saga confirming and rejecting them, and the RabbitMQ queues" width="900">
</p>
<p align="center"><sub>Demo with Hebrew and English subtitles · <a href="docs/demo.webm">sharper video (webm)</a></sub></p>

## Highlights

- **Choreography-based saga** – an order is `Pending` until Inventory reserves stock (`Confirmed`) or rejects it (`Rejected`). Cancelling an order publishes a compensation event that returns the stock.
- **Database per service** – SQL Server for orders and inventory (ACID), MongoDB for the product catalog (flexible documents).
- **Redis cache-aside** for catalog reads, invalidated on update.
- **YARP API Gateway** as the single entry point, with BFF endpoints that compose data from several services.
- **Load balancing** – two catalog replicas behind Nginx.
- **Observability** – Serilog structured logs with a correlation ID that follows a request across services, Prometheus metrics, Grafana dashboards and health checks.
- **CI** – GitHub Actions builds every service and validates the compose file on each push.

## Architecture

```mermaid
flowchart LR
    client([Client]) --> gw[API Gateway<br/>YARP + BFF]
    gw --> lb[Nginx]
    lb --> cat1[Catalog #1]
    lb --> cat2[Catalog #2]
    cat1 & cat2 --> mongo[(MongoDB)]
    cat1 & cat2 --> redis[(Redis)]
    gw --> ord[Order Service]
    gw --> inv[Inventory Service]
    ord --> sql1[(SQL Server<br/>orders)]
    inv --> sql2[(SQL Server<br/>inventory)]
    ord <-. events .-> mq{{RabbitMQ}}
    inv <-. events .-> mq
    mq -.-> notif[Notification Service]
```

### Order saga

```mermaid
sequenceDiagram
    participant C as Client
    participant O as Order Service
    participant MQ as RabbitMQ
    participant I as Inventory Service
    participant N as Notification Service
    C->>O: POST /api/orders
    O->>O: save order (Pending)
    O-)MQ: OrderPlacedEvent
    MQ-)I: OrderPlacedEvent
    alt enough stock
        I-)MQ: InventoryReservedEvent
        MQ-)O: order → Confirmed
    else not enough stock
        I-)MQ: InventoryRejectedEvent
        MQ-)O: order → Rejected
    end
    MQ-)N: log confirmation / rejection
    C->>O: POST /api/orders/{id}/cancel
    O-)MQ: OrderCancelledEvent
    MQ-)I: return stock (compensation)
```

Design decisions are recorded as ADRs in [docs/adr](docs/adr), and the full overview is in [docs/architecture.md](docs/architecture.md).

## Quick start

Requirements: Docker Desktop.

```bash
git clone https://github.com/dassi-git/ecommerce-microservices.git
cd ecommerce-microservices
docker compose up -d --build
```

The first start takes a few minutes while SQL Server, MongoDB and RabbitMQ come up. Inventory is seeded with three products (IDs 1–3).

| Service | URL |
|---|---|
| API Gateway | http://localhost:8080 |
| Nginx (catalog load balancer) | http://localhost:8081/health |
| RabbitMQ management | http://localhost:15672 |
| Prometheus | http://localhost:9090 |
| Grafana | http://localhost:3000 |

## Try it

```bash
# Place an order (product 1 has 12 units in stock)
curl -X POST http://localhost:8080/api/orders \
  -H "Content-Type: application/json" \
  -H "X-Correlation-ID: demo-1" \
  -d '{"productId": 1, "quantity": 2}'

# Check its status: Pending → Confirmed
curl http://localhost:8080/api/orders/1

# Order more than is in stock → Rejected
curl -X POST http://localhost:8080/api/orders \
  -H "Content-Type: application/json" \
  -d '{"productId": 1, "quantity": 999}'

# Cancel the first order → stock is returned
curl -X POST http://localhost:8080/api/orders/1/cancel
curl http://localhost:8080/api/inventory

# Catalog: create a product, then read it twice (cache miss, then hit)
curl -X POST http://localhost:8080/api/products \
  -H "Content-Type: application/json" \
  -d '{"name": "Monitor", "price": 899, "stock": 5}'
curl http://localhost:8080/api/products/<id>

# BFF: one call that combines data from several services
curl http://localhost:8080/api/bff/dashboard
```

Follow one request across services by its correlation ID:

```bash
docker compose logs -f orderservice inventoryservice notificationservice | grep demo-1
```

## Tech stack

C#, .NET 10, ASP.NET Core Minimal APIs, YARP, MassTransit, RabbitMQ, Entity Framework Core, SQL Server, MongoDB, Redis, Nginx, Serilog, Prometheus, Grafana, Docker Compose, GitHub Actions.

## Project structure

```
ApiGateway/             YARP reverse proxy + BFF endpoints
ProductCatalogService/  MongoDB + Redis cache-aside (2 replicas)
OrderService/           SQL Server, starts and tracks the saga
InventoryService/       SQL Server, reserves and returns stock
NotificationService/    RabbitMQ consumers
Shared/                 Event contracts shared by the services
EcommerceMonolith/      The original monolith, kept for comparison
docs/                   Architecture overview, ADRs, design document (PDF)
nginx/ prometheus.yml grafana/   Infrastructure configuration
```
