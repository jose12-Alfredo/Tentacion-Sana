using Microsoft.EntityFrameworkCore;
using TentacionSana.Application.Deliveries;
using TentacionSana.Application.Orders;
using TentacionSana.Domain.Deliveries;
using TentacionSana.Domain.Orders;
using TentacionSana.Infrastructure.Orders;

namespace TentacionSana.IntegrationTests.Deliveries;

// Al cambiar la fecha prometida de un pedido con repartidor asignado, la entrega abierta (la que usan
// la nota de entrega y la pantalla del repartidor) debe seguir a la nueva fecha sin perder nada.
public sealed class PromisedDateChangeTests
{
    // Mismo "ahora" que el fixture de entregas: la entrega asignada quedó programada en este instante.
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 16, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NewPromise = DeliveryDates.PromisedUtc(new DateTime(2026, 11, 25));

    [Fact]
    public async Task FutureDateReschedulesOpenDeliveryAndKeepsDriverWithoutDuplicates()
    {
        await using var fixture = await DeliveryDateTests.Fixture.CreateAsync();
        var (service, order) = await ConfirmedOrderAsync(fixture);
        var createdAt = order.CreatedAtUtc;
        var deliveryVersion = (await fixture.Db.Deliveries.AsNoTracking().SingleAsync()).Version;

        var result = await ChangePromisedDateAsync(fixture, service, order, NewPromise);

        Assert.True(result.Succeeded, string.Join(" ", result.Errors));
        fixture.Db.ChangeTracker.Clear();
        var delivery = Assert.Single(await fixture.Db.Deliveries.ToListAsync());
        Assert.Equal(NewPromise, delivery.ScheduledAtUtc);
        Assert.Equal(fixture.UserId, delivery.DriverUserId);
        Assert.Equal(DeliveryStatus.Assigned, delivery.Status);
        Assert.Equal(deliveryVersion + 1, delivery.Version);
        Assert.Single(await fixture.Db.DeliveryLines.ToListAsync());
        Assert.Contains(await fixture.Db.DeliveryStatusHistory.Where(x => x.DeliveryId == delivery.Id).Select(x => x.Reason).ToListAsync(),
            reason => reason.StartsWith("Fecha programada actualizada por cambio de fecha prometida", StringComparison.Ordinal));
        var saved = await fixture.Db.Orders.SingleAsync();
        Assert.Equal(NewPromise, saved.PromisedAtUtc);
        Assert.Equal(createdAt, saved.CreatedAtUtc);
        // "Mis entregas" y la nota leen Delivery.ScheduledAtUtc, verificado arriba.
    }

    [Fact]
    public async Task PastDateSchedulesTheDeliveryForNowLikeANewAssignment()
    {
        await using var fixture = await DeliveryDateTests.Fixture.CreateAsync();
        var (service, order) = await ConfirmedOrderAsync(fixture);

        var result = await ChangePromisedDateAsync(fixture, service, order, Now.AddDays(-5));

        Assert.True(result.Succeeded, string.Join(" ", result.Errors));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(Now, (await fixture.Db.Deliveries.SingleAsync()).ScheduledAtUtc);
    }

    [Fact]
    public async Task PlannedRouteForAnotherDayReleasesTheDeliveryButKeepsTheDriver()
    {
        await using var fixture = await DeliveryDateTests.Fixture.CreateAsync();
        var (service, order) = await ConfirmedOrderAsync(fixture);
        fixture.Db.DeliveryRoutes.Add(DeliveryRoute.Create(fixture.UserId, DeliveryDates.ToUtc(new DateTime(2026, 11, 20)), [fixture.DeliveryId], fixture.UserId, Now));
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();

        var result = await ChangePromisedDateAsync(fixture, service, order, NewPromise);

        Assert.True(result.Succeeded, string.Join(" ", result.Errors));
        fixture.Db.ChangeTracker.Clear();
        Assert.Empty(await fixture.Db.DeliveryRoutes.ToListAsync());
        Assert.Empty(await fixture.Db.DeliveryRouteStops.ToListAsync());
        var delivery = await fixture.Db.Deliveries.SingleAsync();
        Assert.Equal(fixture.UserId, delivery.DriverUserId);
        Assert.Equal(DeliveryStatus.Assigned, delivery.Status);
        Assert.Equal(NewPromise, delivery.ScheduledAtUtc);
    }

    [Fact]
    public async Task PlannedRouteForTheSameDayIsKept()
    {
        await using var fixture = await DeliveryDateTests.Fixture.CreateAsync();
        var (service, order) = await ConfirmedOrderAsync(fixture);
        fixture.Db.DeliveryRoutes.Add(DeliveryRoute.Create(fixture.UserId, DeliveryDates.ToUtc(new DateTime(2026, 11, 25)), [fixture.DeliveryId], fixture.UserId, Now));
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();

        var result = await ChangePromisedDateAsync(fixture, service, order, NewPromise);

        Assert.True(result.Succeeded, string.Join(" ", result.Errors));
        fixture.Db.ChangeTracker.Clear();
        var stop = Assert.Single(await fixture.Db.DeliveryRouteStops.ToListAsync());
        Assert.Equal(fixture.DeliveryId, stop.DeliveryId);
    }

    [Fact]
    public async Task CancelledDeliveryKeepsItsOriginalDate()
    {
        await using var fixture = await DeliveryDateTests.Fixture.CreateAsync();
        var (service, order) = await ConfirmedOrderAsync(fixture);
        var lineId = (await fixture.Db.OrderLines.AsNoTracking().SingleAsync()).Id;
        var oldDate = Now.AddDays(-10);
        var cancelled = Delivery.Create(order.Id, fixture.UserId, oldDate, [(lineId, 1)], fixture.UserId, oldDate);
        cancelled.Cancel("Salida anulada", fixture.UserId, oldDate);
        fixture.Db.Deliveries.Add(cancelled);
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();

        var result = await ChangePromisedDateAsync(fixture, service, order, NewPromise);

        Assert.True(result.Succeeded, string.Join(" ", result.Errors));
        fixture.Db.ChangeTracker.Clear();
        Assert.Equal(oldDate, (await fixture.Db.Deliveries.SingleAsync(x => x.Id == cancelled.Id)).ScheduledAtUtc);
        Assert.Equal(NewPromise, (await fixture.Db.Deliveries.SingleAsync(x => x.Id == fixture.DeliveryId)).ScheduledAtUtc);
    }

    [Fact]
    public async Task EditingWithoutChangingTheDateLeavesTheDeliveryUntouched()
    {
        await using var fixture = await DeliveryDateTests.Fixture.CreateAsync();
        var (service, order) = await ConfirmedOrderAsync(fixture);
        var before = await fixture.Db.Deliveries.AsNoTracking().SingleAsync();

        var result = await service.ReviseConfigurationAsync(order.Id, order.Version,
            new(order.CustomerId, order.DeliveryPointId, order.ContactId, order.PaymentResponsiblePartyId, order.PromisedAtUtc, "Tocar timbre", order.DeliveryFee),
            "Nota para el repartidor", fixture.UserId);

        Assert.True(result.Succeeded, string.Join(" ", result.Errors));
        fixture.Db.ChangeTracker.Clear();
        var after = await fixture.Db.Deliveries.SingleAsync();
        Assert.Equal(before.ScheduledAtUtc, after.ScheduledAtUtc);
        Assert.Equal(before.Version, after.Version);
    }

    private static async Task<(OrderManagementService Service, Order Order)> ConfirmedOrderAsync(DeliveryDateTests.Fixture fixture)
    {
        var order = await fixture.Db.Orders.SingleAsync();
        fixture.Db.Entry(order).Property(x => x.Status).CurrentValue = OrderStatus.Confirmed;
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();
        return (new OrderManagementService(fixture.Db, new FixedClock(), null!, null!), await fixture.Db.Orders.AsNoTracking().SingleAsync());
    }

    private static Task<OrderOperationResult> ChangePromisedDateAsync(DeliveryDateTests.Fixture fixture, OrderManagementService service, Order order, DateTimeOffset promised) =>
        service.ReviseConfigurationAsync(order.Id, order.Version,
            new(order.CustomerId, order.DeliveryPointId, order.ContactId, order.PaymentResponsiblePartyId, promised, order.Notes, order.DeliveryFee),
            "El cliente pidió otro día", fixture.UserId);

    private sealed class FixedClock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
}
