using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TentacionSana.Application.Deliveries;
using TentacionSana.Application.Orders;
using TentacionSana.Domain.Catalog;
using TentacionSana.Domain.Customers;
using TentacionSana.Domain.Orders;
using TentacionSana.Infrastructure.Orders;
using TentacionSana.Infrastructure.Persistence;

namespace TentacionSana.IntegrationTests.Orders;

public sealed class CreateOrderInOneStepTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConfirmedOrderIsCreatedWithAllLinesAndReservationsInOneCall()
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.Service.CreateOrderAsync(new(fixture.Configuration(), [
            new OrderLineCommand(fixture.BudinId, 10, 2, 0, 15m, null, "Producto vencido", null),
            new OrderLineCommand(fixture.BarraId, 4, 0, 1, 8m, null, null, null, "Muestra comercial")], Confirm: true), fixture.UserId);

        Assert.True(result.Succeeded, string.Join(" ", result.Errors));
        fixture.Db.ChangeTracker.Clear();
        var order = await fixture.Db.Orders.Include(x => x.Lines).Include(x => x.Reservations).SingleAsync();
        Assert.Equal(result.Id, order.Id);
        Assert.Equal(OrderStatus.Confirmed, order.Status);
        Assert.Equal(fixture.PointId, order.DeliveryPointId);
        Assert.Equal(DeliveryDates.ToUtc(new(2026, 12, 5)).AddHours(12), order.PromisedAtUtc);
        Assert.Equal(2, order.Lines.Count);
        Assert.Equal(12, order.Lines.Single(x => x.ProductId == fixture.BudinId).Quantity);
        Assert.Equal(5, order.Lines.Single(x => x.ProductId == fixture.BarraId).Quantity);
        Assert.Equal(17, order.Reservations.Sum(x => x.Quantity));
    }

    [Fact]
    public async Task DraftCanBeSavedWithoutConfirming()
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.Service.CreateOrderAsync(new(fixture.Configuration() with { PromisedAtUtc = null },
            [new OrderLineCommand(fixture.BudinId, 3, 0, 0, 15m, null, null, null)], Confirm: false), fixture.UserId);

        Assert.True(result.Succeeded, string.Join(" ", result.Errors));
        fixture.Db.ChangeTracker.Clear();
        var order = await fixture.Db.Orders.Include(x => x.Lines).SingleAsync();
        Assert.Equal(OrderStatus.Draft, order.Status);
        Assert.Single(order.Lines);
    }

    [Fact]
    public async Task InvalidLineLeavesNoOrphanDraft()
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.Service.CreateOrderAsync(new(fixture.Configuration(), [
            new OrderLineCommand(fixture.BudinId, 3, 0, 0, 15m, null, null, null),
            new OrderLineCommand(fixture.BarraId, 0, 2, 0, 8m, null, null, null)], Confirm: true), fixture.UserId);

        Assert.False(result.Succeeded);
        Assert.Null(result.Id);
        Assert.StartsWith("Barra proteica:", Assert.Single(result.Errors));
        fixture.Db.ChangeTracker.Clear();
        // Igual que al eliminar un borrador a mano: queda archivado para auditoría y no aparece en ninguna lista.
        Assert.All(await fixture.Db.Orders.ToListAsync(), x => Assert.NotNull(x.ArchivedAtUtc));
        Assert.Empty(await fixture.Service.ListAsync());
    }

    [Fact]
    public async Task RequestsWithoutProductsOrDateAreRejectedBeforeCreatingAnything()
    {
        await using var fixture = await Fixture.CreateAsync();

        var empty = await fixture.Service.CreateOrderAsync(new(fixture.Configuration(), [], Confirm: true), fixture.UserId);
        var withoutDate = await fixture.Service.CreateOrderAsync(new(fixture.Configuration() with { PromisedAtUtc = null },
            [new OrderLineCommand(fixture.BudinId, 1, 0, 0, 15m, null, null, null)], Confirm: true), fixture.UserId);
        var repeated = await fixture.Service.CreateOrderAsync(new(fixture.Configuration(), [
            new OrderLineCommand(fixture.BudinId, 1, 0, 0, 15m, null, null, null),
            new OrderLineCommand(fixture.BudinId, 2, 0, 0, 15m, null, null, null)], Confirm: true), fixture.UserId);

        Assert.False(empty.Succeeded);
        Assert.False(withoutDate.Succeeded);
        Assert.False(repeated.Succeeded);
        Assert.Empty(await fixture.Db.Orders.ToListAsync());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required ApplicationDbContext Db { get; init; }
        public required OrderManagementService Service { get; init; }
        public Guid UserId { get; init; }
        public Guid CustomerId { get; init; }
        public Guid PointId { get; init; }
        public Guid BudinId { get; init; }
        public Guid BarraId { get; init; }

        public OrderConfiguration Configuration() =>
            new(CustomerId, PointId, null, null, DeliveryDates.ToUtc(new(2026, 12, 5)).AddHours(12), "Entregar temprano");

        public static async Task<Fixture> CreateAsync()
        {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
            var customer = Customer.Create("Gimnasio Fuerza", "70000000", null, Now, CustomerKind.Company, CustomerCategory.Gym);
            var point = customer.AddDeliveryPoint(DeliveryPointKind.MainLocation, "Principal", "Av. Busch 123", null, null, null, null, Now);
            var budin = Product.Create("Budín proteico", "budin", "Unidad", Now);
            var barra = Product.Create("Barra proteica", "barra", "Unidad", Now);
            db.Customers.Add(customer);
            db.DeliveryPoints.Add(point);
            db.Products.AddRange(budin, barra);
            db.ProductPrices.AddRange(new ProductPrice(Guid.NewGuid(), budin.Id, 15m, Now.AddDays(-30)), new ProductPrice(Guid.NewGuid(), barra.Id, 8m, Now.AddDays(-30)));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            return new Fixture
            {
                Db = db, Service = new OrderManagementService(db, new FixedClock(), null!, null!), UserId = Guid.NewGuid(),
                CustomerId = customer.Id, PointId = point.Id, BudinId = budin.Id, BarraId = barra.Id
            };
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class FixedClock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
}
