using InventoryService.Data;
using InventoryService.Models;
using MassTransit;
using Prometheus;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Shared.Contracts;
using System.Diagnostics;

var builder = WebApplication.CreateBuilder(args);

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "InventoryService")
    .WriteTo.Console()
    .CreateLogger();

builder.Host.UseSerilog();

builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();
builder.Logging.ClearProviders();
builder.Logging.AddSerilog();

var messagingEnabled = builder.Configuration.GetValue("Messaging:Enabled", true);

var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

var connectionString = builder.Configuration.GetConnectionString("InventoryDb")
    ?? "Server=sqlserver,1433;Database=InventoryDb;User Id=sa;Password=YourStrong!Passw0rd;Encrypt=False;TrustServerCertificate=True;";

builder.Services.AddDbContext<InventoryDbContext>(options =>
    options.UseSqlServer(connectionString));

if (messagingEnabled)
{
    builder.Services.AddMassTransit(x =>
    {
        x.SetEndpointNameFormatter(new KebabCaseEndpointNameFormatter("inventory", false));
        x.AddConsumer<OrderPlacedConsumer>();
        x.AddConsumer<OrderCancelledConsumer>();
        x.UsingRabbitMq((context, cfg) =>
        {
            cfg.Host("rabbitmq", "/", h =>
            {
                h.Username("guest");
                h.Password("guest");
            });
            cfg.ConfigureEndpoints(context);
        });
    });
}

var app = builder.Build();

app.UseMetricServer();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.Use(async (context, next) =>
{
    var correlationId = CorrelationHelpers.GetCorrelationId(context);
    context.Items["CorrelationId"] = correlationId;
    context.Response.Headers["X-Correlation-ID"] = correlationId;

    using (Serilog.Context.LogContext.PushProperty("CorrelationId", correlationId))
    {
        using var scope = app.Logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = correlationId });
        await next();
    }
});

app.MapHealthChecks("/health");

app.MapGet("/api/inventory", async (HttpContext httpContext, InventoryDbContext db, ILoggerFactory loggerFactory) =>
{
    var correlationId = CorrelationHelpers.GetCorrelationId(httpContext);
    var logger = loggerFactory.CreateLogger("InventoryService");
    logger.LogInformation("Inventory requested for correlation {CorrelationId}", correlationId);

    var inventory = await db.InventoryItems.OrderBy(i => i.ProductId).ToListAsync();
    return Results.Ok(inventory);
});

using (var scope = app.Services.CreateScope())
{
    var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
    await inventoryDb.Database.EnsureCreatedAsync();

    if (!await inventoryDb.InventoryItems.AnyAsync())
    {
        inventoryDb.InventoryItems.AddRange(
        [
            new InventoryItemEntity { ProductId = 1, Name = "Laptop", Stock = 12 },
            new InventoryItemEntity { ProductId = 2, Name = "Mouse", Stock = 50 },
            new InventoryItemEntity { ProductId = 3, Name = "Keyboard", Stock = 30 }
        ]);
        await inventoryDb.SaveChangesAsync();
    }
}

app.Run();

public static class CorrelationHelpers
{
    public static string GetCorrelationId(HttpContext httpContext)
    {
        return httpContext.Request.Headers["X-Correlation-ID"].ToString()
            ?? httpContext.Items["CorrelationId"]?.ToString()
            ?? Guid.NewGuid().ToString("N");
    }
}

public class OrderPlacedConsumer : IConsumer<OrderPlacedEvent>
{
    private readonly InventoryDbContext _db;
    private readonly IPublishEndpoint _publisher;
    private readonly ILogger<OrderPlacedConsumer> _logger;

    public OrderPlacedConsumer(InventoryDbContext db, IPublishEndpoint publisher, ILogger<OrderPlacedConsumer> logger)
    {
        _db = db;
        _publisher = publisher;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<OrderPlacedEvent> context)
    {
        var correlationId = context.Headers.Get<string>("X-Correlation-ID") ?? Activity.Current?.TraceId.ToString() ?? "n/a";
        using (Serilog.Context.LogContext.PushProperty("CorrelationId", correlationId))
        {
            var item = await _db.InventoryItems.FirstOrDefaultAsync(i => i.ProductId == context.Message.ProductId);

            if (item is null || item.Stock < context.Message.Quantity)
            {
                _logger.LogWarning("Inventory reservation failed for order {OrderId} correlation {CorrelationId}", context.Message.OrderId, correlationId);
                await _publisher.Publish(new InventoryRejectedEvent(context.Message.OrderId, context.Message.ProductId, context.Message.Quantity, "Insufficient stock", DateTime.UtcNow), messageContext =>
                {
                    messageContext.Headers.Set("X-Correlation-ID", correlationId);
                });
                return;
            }

            item.Stock -= context.Message.Quantity;
            await _db.SaveChangesAsync();
            _logger.LogInformation("Inventory reserved for order {OrderId} correlation {CorrelationId}", context.Message.OrderId, correlationId);
            await _publisher.Publish(new InventoryReservedEvent(context.Message.OrderId, context.Message.ProductId, context.Message.Quantity, DateTime.UtcNow), messageContext =>
            {
                messageContext.Headers.Set("X-Correlation-ID", correlationId);
            });
        }
    }
}

public class OrderCancelledConsumer : IConsumer<OrderCancelledEvent>
{
    private readonly InventoryDbContext _db;
    private readonly ILogger<OrderCancelledConsumer> _logger;

    public OrderCancelledConsumer(InventoryDbContext db, ILogger<OrderCancelledConsumer> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<OrderCancelledEvent> context)
    {
        var correlationId = context.Headers.Get<string>("X-Correlation-ID") ?? Activity.Current?.TraceId.ToString() ?? "n/a";
        using (Serilog.Context.LogContext.PushProperty("CorrelationId", correlationId))
        {
            var item = await _db.InventoryItems.FirstOrDefaultAsync(i => i.ProductId == context.Message.ProductId);
            if (item is null)
            {
                _logger.LogWarning("Compensation skipped for order {OrderId}; no inventory item found for correlation {CorrelationId}", context.Message.OrderId, correlationId);
                return;
            }

            item.Stock += context.Message.Quantity;
            await _db.SaveChangesAsync();
            _logger.LogWarning("Inventory compensation applied for order {OrderId} correlation {CorrelationId}", context.Message.OrderId, correlationId);
        }
    }
}