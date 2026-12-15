using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using System.Text.Json;
using TentacionSana.Application.Orders;
using TentacionSana.Application.Customers;
using TentacionSana.Application.Deliveries;
using TentacionSana.Application.Security;
using TentacionSana.Domain.Orders;
using TentacionSana.Domain.Deliveries;
using TentacionSana.Domain.Inventory;
using TentacionSana.Domain.Requests;
using TentacionSana.Infrastructure.Auditing;
using TentacionSana.Infrastructure.Identity;
using TentacionSana.Infrastructure.Persistence;

#pragma warning disable CA1725

namespace TentacionSana.Infrastructure.Orders;

public sealed class OrderManagementService(ApplicationDbContext db, TimeProvider clock, UserManager<ApplicationUser> users, IDeliveryPointImageService pointImages, IDeliveryEvidenceService? deliveryEvidence = null) : IOrderManagementService
{
    public async Task<OrderOperationResult> CreateDraftAsync(Guid customerId, Guid userId, CancellationToken ct = default)
    {
        if (!await db.Customers.AnyAsync(x => x.Id == customerId && x.IsActive && x.ArchivedAtUtc == null, ct)) return Fail("El cliente no existe o está inactivo.");
        var now=clock.GetUtcNow(); var order=Order.CreateDraft(customerId,null,userId,now); db.Orders.Add(order); Audit("OrderCreated",order.Id,userId,now); await db.SaveChangesAsync(ct); return Ok(order.Id);
    }

    public async Task<OrderOperationResult> CreateOrderAsync(NewOrderCommand command, Guid userId, CancellationToken ct = default)
    {
        if (command.Lines.Count == 0) return Fail("Añade al menos un producto al pedido.");
        if (command.Lines.Any(x => x.SaleQuantity < 0 || x.ReplacementQuantity < 0 || x.TastingQuantity < 0)) return Fail("Las cantidades no pueden ser negativas.");
        if (command.Lines.GroupBy(x => x.ProductId).Any(x => x.Count() > 1)) return Fail("Cada producto debe aparecer una sola vez en el pedido.");
        if (command.Confirm && command.Configuration.PromisedAtUtc is null) return Fail("Define la fecha de entrega antes de confirmar.");

        // Todo el pedido se arma en memoria y se guarda de una sola vez: antes eran 5 pasos que
        // recargaban el pedido completo cada uno (unas 35 consultas); ahora son unas 6.
        var c = command.Configuration;
        var now = clock.GetUtcNow();
        var customerName = await db.Customers.AsNoTracking().Where(x => x.Id == c.CustomerId && x.IsActive && x.ArchivedAtUtc == null).Select(x => x.Name).SingleOrDefaultAsync(ct);
        if (customerName is null) return Fail("El cliente no existe o está inactivo.");

        var point = c.DeliveryPointId is { } pointId
            ? await db.DeliveryPoints.AsNoTracking().Where(x => x.Id == pointId && x.CustomerId == c.CustomerId && x.IsActive)
                .Select(x => new { x.Kind, x.Label, x.Address, x.Reference, x.Location, x.PaymentResponsiblePartyId }).SingleOrDefaultAsync(ct)
            : null;
        if (c.DeliveryPointId is not null && point is null) return Fail("La sucursal, contacto o responsable de pago no pertenece al cliente.");
        if (c.PaymentResponsiblePartyId is null && point?.PaymentResponsiblePartyId is { } pointPayer) c = c with { PaymentResponsiblePartyId = pointPayer };
        var contact = c.ContactId is { } contactId
            ? await db.CustomerContacts.AsNoTracking().Where(x => x.Id == contactId && x.CustomerId == c.CustomerId && x.IsActive).Select(x => new { x.Name, x.Phone }).SingleOrDefaultAsync(ct)
            : null;
        var payer = c.PaymentResponsiblePartyId is { } payerId
            ? await db.PaymentResponsibleParties.AsNoTracking().Where(x => x.Id == payerId && x.CustomerId == c.CustomerId && x.IsActive).Select(x => new { x.Name, x.Kind }).SingleOrDefaultAsync(ct)
            : null;
        if ((c.ContactId is not null && contact is null) || (c.PaymentResponsiblePartyId is not null && payer is null)
            || (point?.Kind == Domain.Customers.DeliveryPointKind.Franchise && payer?.Kind != Domain.Customers.PaymentResponsibleKind.Franchisee))
            return Fail("La sucursal, contacto o responsable de pago no pertenece al cliente.");

        var productIds = command.Lines.Select(x => x.ProductId).ToList();
        var products = await db.Products.AsNoTracking().Where(x => productIds.Contains(x.Id)).Select(x => new
        {
            x.Id, x.Name, x.IsActive,
            Price = db.ProductPrices.Where(p => p.ProductId == x.Id && p.EffectiveFromUtc <= now && (p.EffectiveToUtc == null || p.EffectiveToUtc > now))
                .OrderByDescending(p => p.EffectiveFromUtc).Select(p => (decimal?)p.Amount).FirstOrDefault()
        }).ToDictionaryAsync(x => x.Id, ct);
        foreach (var line in command.Lines)
        {
            products.TryGetValue(line.ProductId, out var known);
            var name = known?.Name ?? "Producto";
            if (known is null || !known.IsActive) return Fail($"{name}: El producto no existe o está inactivo.");
            if (known.Price is null) return Fail($"{name}: El producto no tiene precio vigente.");
        }
        var discounted = command.Lines.FirstOrDefault(x => x.SoldUnitPrice < products[x.ProductId].Price!.Value);
        if (discounted is not null)
        {
            var actor = await users.FindByIdAsync(userId.ToString());
            if (actor is null || !await users.IsInRoleAsync(actor, AppRoles.Administrator))
                return Fail($"{products[discounted.ProductId].Name}: El descuento requiere autorización de una persona administradora.");
        }

        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var order = Order.CreateDraft(c.CustomerId, null, userId, now);
            try
            {
                order.Configure(c.CustomerId, c.DeliveryPointId, c.ContactId, c.PaymentResponsiblePartyId, c.PromisedAtUtc, c.Notes, userId, now);
                order.SetDeliveryFee(c.DeliveryFee, userId, now);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Fail(ex.Message); }
            foreach (var line in command.Lines)
            {
                var product = products[line.ProductId];
                try
                {
                    order.AddLine(product.Id, product.Name, line.SaleQuantity, line.ReplacementQuantity, line.TastingQuantity, product.Price!.Value, line.SoldUnitPrice,
                        line.DiscountReason, line.ReplacementReason, line.ReplacementNotes, line.TastingReason, line.TastingNotes, userId, now);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Fail($"{product.Name}: {ex.Message}"); }
            }
            Audit("OrderCreated", order.Id, userId, now);
            Audit("OrderConfigured", order.Id, userId, now);
            foreach (var _ in command.Lines) Audit("OrderLineAdded", order.Id, userId, now);
            if (command.Confirm)
            {
                var linesJson = JsonSerializer.Serialize(order.Lines.Where(x => x.IsActive).Select(x => new { x.ProductId, x.ProductName, x.SaleQuantity, x.ReplacementQuantity, x.TastingQuantity, x.Quantity, x.StandardUnitPrice, x.SoldUnitPrice, x.DiscountReason, x.ReplacementReason, x.ReplacementNotes, x.TastingReason, x.TastingNotes }));
                try { order.Confirm(OrderSnapshot.Create(order.Id, customerName, point?.Label, point?.Address, contact?.Name, contact?.Phone, payer?.Name, now, point?.Reference, point?.Location, linesJson), userId, now); }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { db.ChangeTracker.Clear(); return Fail(ex.Message); }
                var balances = await db.ProductStockBalances.Where(x => productIds.Contains(x.ProductId)).ToDictionaryAsync(x => x.ProductId, ct);
                foreach (var group in order.Reservations.GroupBy(x => x.ProductId))
                {
                    if (!balances.TryGetValue(group.Key, out var balance)) { balance = TentacionSana.Domain.Inventory.ProductStockBalance.Create(group.Key); db.ProductStockBalances.Add(balance); }
                    foreach (var reservation in group) reservation.Allocate(balance.Reserve(reservation.Quantity));
                }
                Audit("OrderConfirmed", order.Id, userId, now);
            }
            db.Orders.Add(order);
            try
            {
                await db.SaveChangesAsync(ct);
                return Ok(order.Id);
            }
            catch (DbUpdateConcurrencyException) when (attempt < 3)
            {
                // Otro pedido reservó stock del mismo producto al mismo tiempo: se vuelve a calcular.
            }
            catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); return Conflict(); }
            catch (DbUpdateException) { db.ChangeTracker.Clear(); return Fail("No se pudo guardar el pedido en la base de datos. Intenta nuevamente."); }
        }
    }

    private Task<int> VersionAsync(Guid orderId, CancellationToken ct) =>
        db.Orders.AsNoTracking().Where(x => x.Id == orderId).Select(x => x.Version).SingleAsync(ct);

    public async Task<OrderOperationResult> ConfigureDraftAsync(Guid id,int version,OrderConfiguration c,Guid user,CancellationToken ct=default)
    {
        c = await ResolvePointPayerAsync(c, ct);
        var order=await Load(id,ct); if(order is null)return Fail("El pedido no existe."); if(order.Version!=version)return Conflict();
        if(!await ValidateRelations(c,ct))return Fail("La sucursal, contacto o responsable de pago no pertenece al cliente.");
        try { var dates=order.PromisedDateHistory.Count; var changes=order.ChangeHistory.Count; var now=clock.GetUtcNow(); order.Configure(c.CustomerId,c.DeliveryPointId,c.ContactId,c.PaymentResponsiblePartyId,c.PromisedAtUtc,c.Notes,user,now); order.SetDeliveryFee(c.DeliveryFee,user,now); if(order.PromisedDateHistory.Count>dates)db.PromisedDateHistory.Add(order.PromisedDateHistory[^1]); foreach(var item in order.ChangeHistory.Skip(changes))db.OrderChangeHistory.Add(item); return await Save(order,"OrderConfigured",user,ct); } catch(Exception ex) when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
    }

    public async Task<OrderOperationResult> AddLineAsync(Guid id,int version,OrderLineCommand c,Guid user,CancellationToken ct=default)
    {
        var order=await Load(id,ct); if(order is null)return Fail("El pedido no existe."); if(order.Version!=version)return Conflict();
        var now=clock.GetUtcNow(); var product=await db.Products.SingleOrDefaultAsync(x=>x.Id==c.ProductId&&x.IsActive,ct); if(product is null)return Fail("El producto no existe o está inactivo.");
        var standard=await db.ProductPrices.Where(x=>x.ProductId==c.ProductId&&x.EffectiveFromUtc<=now&&(x.EffectiveToUtc==null||x.EffectiveToUtc>now)).OrderByDescending(x=>x.EffectiveFromUtc).Select(x=>(decimal?)x.Amount).FirstOrDefaultAsync(ct); if(standard is null)return Fail("El producto no tiene precio vigente.");
        if(c.SoldUnitPrice<standard.Value){var actor=await users.FindByIdAsync(user.ToString());if(actor is null||!await users.IsInRoleAsync(actor,AppRoles.Administrator))return Fail("El descuento requiere autorización de una persona administradora.");}
        try
        {
            var line=order.AddLine(product.Id,product.Name,c.SaleQuantity,c.ReplacementQuantity,c.TastingQuantity,standard.Value,c.SoldUnitPrice,c.DiscountReason,c.ReplacementReason,c.ReplacementNotes,c.TastingReason,c.TastingNotes,user,now);
            db.OrderLines.Add(line);
            db.OrderChangeHistory.Add(order.ChangeHistory[^1]);
            var saved=await Save(order,"OrderLineAdded",user,ct);
            return saved.Succeeded?Ok(line.Id):saved;
        }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
    }

    public async Task<OrderOperationResult> RemoveLineAsync(Guid id,Guid lineId,int version,Guid user,CancellationToken ct=default)
    {
        var order=await Load(id,ct); if(order is null)return Fail("El pedido no existe."); if(order.Version!=version)return Conflict();
        try { var line=order.Lines.SingleOrDefault(x=>x.Id==lineId); order.RemoveLine(lineId,user,clock.GetUtcNow()); if(line is not null)db.OrderLines.Remove(line); db.OrderChangeHistory.Add(order.ChangeHistory[^1]); return await Save(order,"OrderLineRemoved",user,ct); } catch(Exception ex) when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
    }

    public async Task<OrderOperationResult> ConfirmAsync(Guid id,int version,Guid user,CancellationToken ct=default)
    {
        var strategy=db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx=await db.Database.BeginTransactionAsync(ct);
                var order=await Load(id,ct);
                if(order is null)return Fail("El pedido no existe.");
                if(order.Status is OrderStatus.Confirmed or OrderStatus.InPreparation or OrderStatus.Ready or OrderStatus.OutForDelivery or OrderStatus.Delivered)return Ok(order.Id);
                if(order.Version!=version)return Conflict();
                var customer=await db.Customers.SingleAsync(x=>x.Id==order.CustomerId,ct);
                var point=order.DeliveryPointId is null?null:await db.DeliveryPoints.SingleAsync(x=>x.Id==order.DeliveryPointId,ct);
                var contact=order.ContactId is null?null:await db.CustomerContacts.SingleAsync(x=>x.Id==order.ContactId,ct);
                var payer=order.PaymentResponsiblePartyId is null?null:await db.PaymentResponsibleParties.SingleAsync(x=>x.Id==order.PaymentResponsiblePartyId,ct);
                var now=clock.GetUtcNow();
                var linesJson=JsonSerializer.Serialize(order.Lines.Where(x=>x.IsActive).Select(x=>new{x.ProductId,x.ProductName,x.SaleQuantity,x.ReplacementQuantity,x.TastingQuantity,x.Quantity,x.StandardUnitPrice,x.SoldUnitPrice,x.DiscountReason,x.ReplacementReason,x.ReplacementNotes,x.TastingReason,x.TastingNotes}));
                order.Confirm(OrderSnapshot.Create(order.Id,customer.Name,point?.Label,point?.Address,contact?.Name,contact?.Phone,payer?.Name,now,point?.Reference,point?.Location,linesJson),user,now);
                foreach(var group in order.Reservations.GroupBy(x=>x.ProductId))
                {
                    var balance=await db.ProductStockBalances.SingleOrDefaultAsync(x=>x.ProductId==group.Key,ct);
                    if(balance is null){balance=TentacionSana.Domain.Inventory.ProductStockBalance.Create(group.Key);db.ProductStockBalances.Add(balance);}
                    foreach(var reservation in group)reservation.Allocate(balance.Reserve(reservation.Quantity));
                }
                db.OrderSnapshots.Add(order.Snapshots[^1]);
                db.OrderStatusHistory.Add(order.StatusHistory[^1]);
                db.StockReservations.AddRange(order.Reservations);
                var result=await Save(order,"OrderConfirmed",user,ct);
                if(result.Succeeded)await tx.CommitAsync(ct);
                return result;
            });
        }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
        catch(DbUpdateException){return Fail("No se pudo confirmar el pedido en la base de datos. Intenta nuevamente.");}
    }

    public async Task<OrderOperationResult> RegisterCompletedOrderAsync(Guid id,int version,OrderConfiguration configuration,DateTimeOffset completedAtUtc,string receiverName,Guid user,HistoricalDeliveryEvidence? evidence=null,CancellationToken ct=default)
    {
        if (evidence is null) return Fail("Adjunta la foto de la boleta antes de registrar el pedido ya realizado.");
        if (evidence.Length is <= 0 or > 10 * 1024 * 1024 || evidence.ContentType.ToLowerInvariant() is not ("image/jpeg" or "image/png" or "image/webp"))
            return Fail("La boleta debe ser una imagen JPG, PNG o WebP de hasta 10 MB.");
        if (deliveryEvidence is null) return Fail("El servicio de boletas no está disponible.");
        await using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await evidence.Content.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > 10 * 1024 * 1024) return Fail("La boleta supera el tamaño máximo de 10 MB.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        if (buffer.Length != evidence.Length) return Fail("La foto de la boleta no se cargó completa. Vuelve a seleccionarla.");
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            buffer.Position = 0;
            return await RegisterCompletedOrderTransactionalAsync(id, version, configuration, completedAtUtc, receiverName, user, evidence with { Content = buffer }, ct);
        });
    }

    private async Task<OrderOperationResult> RegisterCompletedOrderTransactionalAsync(Guid id,int version,OrderConfiguration configuration,DateTimeOffset completedAtUtc,string receiverName,Guid user,HistoricalDeliveryEvidence evidence,CancellationToken ct)
    {
        configuration = await ResolvePointPayerAsync(configuration, ct);
        if(!await IsAdministrator(user)) return Fail("Solo una persona administradora puede registrar un pedido ya realizado.");
        if(completedAtUtc==default||completedAtUtc>clock.GetUtcNow()) return Fail("Indica la fecha real de entrega; no puede ser futura.");
        if(string.IsNullOrWhiteSpace(receiverName)) return Fail("La persona receptora es obligatoria.");

        await using var transaction=await db.Database.BeginTransactionAsync(ct);
        try
        {
            var order=await Load(id,ct);
            if(order is null) return Fail("El pedido no existe.");
            if(order.Version!=version) return Conflict();
            if(order.Status!=OrderStatus.Draft) return Fail("Solo se puede registrar como ya realizado un pedido pendiente.");
            if(!await ValidateRelations(configuration,ct)) return Fail("La sucursal, contacto o responsable de pago no pertenece al cliente.");

            var changes=order.ChangeHistory.Count;
            var promisedDates=order.PromisedDateHistory.Count;
            order.Configure(configuration.CustomerId,configuration.DeliveryPointId,configuration.ContactId,configuration.PaymentResponsiblePartyId,configuration.PromisedAtUtc,configuration.Notes,user,completedAtUtc);
            order.SetDeliveryFee(configuration.DeliveryFee,user,completedAtUtc);
            foreach(var change in order.ChangeHistory.Skip(changes)) db.OrderChangeHistory.Add(change);
            foreach(var date in order.PromisedDateHistory.Skip(promisedDates)) db.PromisedDateHistory.Add(date);

            var snapshot=await Snapshot(order,completedAtUtc,ct);
            order.Confirm(snapshot,user,completedAtUtc);
            db.OrderSnapshots.Add(snapshot);
            db.OrderStatusHistory.Add(order.StatusHistory[^1]);
            db.StockReservations.AddRange(order.Reservations);

            foreach(var group in order.Reservations.GroupBy(x=>x.ProductId))
            {
                var balance=await db.ProductStockBalances.SingleOrDefaultAsync(x=>x.ProductId==group.Key,ct);
                if(balance is null) { balance=ProductStockBalance.Create(group.Key); db.ProductStockBalances.Add(balance); }
                foreach(var reservation in group)
                {
                    reservation.Allocate(balance.Reserve(reservation.Quantity));
                    if(reservation.ShortageQuantity>0) throw new InvalidOperationException("No hay stock físico suficiente para registrar este pedido ya realizado.");
                }
            }

            decimal saleAmount=0;
            decimal? historicalCost=0;
            foreach(var line in order.Lines.Where(x=>x.IsActive))
            {
                var reservation=order.Reservations.Single(x=>x.OrderLineId==line.Id&&x.IsActive);
                var balance=await db.ProductStockBalances.SingleAsync(x=>x.ProductId==line.ProductId,ct);
                balance.DeliverReserved(line.Quantity);
                reservation.Consume(line.Quantity);
                var batches=await db.ProductionBatches.Where(x=>x.ProductId==line.ProductId&&x.RemainingUnits>0).OrderBy(x=>x.ProducedAtUtc).ThenBy(x=>x.Number).ToListAsync(ct);
                var components=new[]
                {
                    (Quantity:line.SaleQuantity,Kind:InventoryMovementKind.DeliveredSale,Reason:"Venta registrada como ya realizada."),
                    (Quantity:line.ReplacementQuantity,Kind:InventoryMovementKind.Replacement,Reason:"Reposición registrada como ya realizada."),
                    (Quantity:line.TastingQuantity,Kind:InventoryMovementKind.Tasting,Reason:"Degustación registrada como ya realizada.")
                };
                foreach(var component in components.Where(x=>x.Quantity>0))
                {
                    var movement=InventoryMovement.Create(line.ProductId,null,component.Kind,-component.Quantity,0,component.Reason,user,completedAtUtc);
                    db.InventoryMovements.Add(movement);
                    var remaining=component.Quantity;
                    foreach(var batch in batches.Where(x=>x.RemainingUnits>0))
                    {
                        var take=Math.Min(remaining,batch.RemainingUnits);
                        if(take==0) continue;
                        batch.Consume(take);
                        db.InventoryMovementAllocations.Add(InventoryMovementAllocation.Create(movement.Id,batch.Id,take,batch.EstimatedUnitCost));
                        if(component.Kind==InventoryMovementKind.DeliveredSale&&historicalCost is not null) historicalCost=batch.EstimatedUnitCost is null?null:historicalCost+take*batch.EstimatedUnitCost.Value;
                        remaining-=take;
                        if(remaining==0) break;
                    }
                    if(remaining>0) throw new InvalidOperationException("Los lotes no respaldan el inventario del pedido ya realizado.");
                }
                saleAmount+=line.SaleQuantity*line.SoldUnitPrice;
            }

            var delivery=Delivery.CreateHistoricallyCompleted(order.Id,completedAtUtc,receiverName,order.Lines.Where(x=>x.IsActive).Select(x=>(x.Id,x.SaleQuantity,x.ReplacementQuantity,x.TastingQuantity)),user);
            db.Deliveries.Add(delivery);
            order.AdvanceTo(OrderStatus.InPreparation,"Pedido registrado como ya realizado.",user,completedAtUtc);
            db.OrderStatusHistory.Add(order.StatusHistory[^1]);
            order.AdvanceTo(OrderStatus.Ready,"Pedido registrado como ya realizado.",user,completedAtUtc);
            db.OrderStatusHistory.Add(order.StatusHistory[^1]);
            order.MarkOutForDelivery(user,completedAtUtc);
            db.OrderStatusHistory.Add(order.StatusHistory[^1]);
            order.MarkDelivered(user,completedAtUtc);
            db.OrderStatusHistory.Add(order.StatusHistory[^1]);

            if(saleAmount>0 || order.DeliveryFee>0)
            {
                if(saleAmount>0) db.Sales.Add(Sale.Create(order.Id,delivery.Id,saleAmount,historicalCost,completedAtUtc));
                var receivable=Receivable.Create(order.Id,order.CustomerId,order.PaymentResponsiblePartyId);
                receivable.AddSale(saleAmount+order.DeliveryFee);
                db.Receivables.Add(receivable);
            }

            // La entrega debe existir dentro de esta transacción antes de adjuntar su
            // evidencia. Si la subida falla, se revierten venta, stock y entrega.
            await db.SaveChangesAsync(ct);
            var upload = await deliveryEvidence!.UploadAsync(new(delivery.Id, evidence.Content, evidence.FileName, evidence.ContentType, evidence.Length), user, ct);
            if (!upload.Succeeded || !await db.DeliveryEvidence.AnyAsync(x => x.DeliveryId == delivery.Id && x.IsActive, ct))
                throw new InvalidOperationException(upload.Succeeded ? "No se pudo vincular la boleta a la entrega." : string.Join(" ", upload.Errors));
            Audit("HistoricalOrderCompleted",order.Id,user,clock.GetUtcNow(),"Pedido registrado como ya realizado con boleta.");
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Ok(order.Id);
        }
        catch(DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return Conflict();
        }
        catch(DbUpdateException)
        {
            await transaction.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return Conflict();
        }
        catch(Exception exception) when(exception is ArgumentException or InvalidOperationException)
        {
            await transaction.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return Fail(exception.Message);
        }
    }

    public async Task<OrderOperationResult> CancelAsync(Guid id,int version,string reason,Guid user,CancellationToken ct=default)
    {
        var order=await Load(id,ct); if(order is null)return Fail("El pedido no existe."); if(order.Version!=version)return Conflict();
        try
        {
            var now=clock.GetUtcNow();
            var releases=order.Reservations.Where(x=>x.IsActive&&x.ReservedQuantity>0).GroupBy(x=>x.ProductId).ToDictionary(x=>x.Key,x=>x.Sum(y=>y.ReservedQuantity));
            order.Cancel(reason,user,now);
            foreach(var item in releases){var balance=await db.ProductStockBalances.SingleAsync(x=>x.ProductId==item.Key,ct);balance.Release(item.Value);}
            db.OrderStatusHistory.Add(order.StatusHistory[^1]);

            var activeDeliveries=await db.Deliveries.Include(x=>x.History)
                .Where(x=>x.OrderId==id&&x.Status!=DeliveryStatus.Delivered&&x.Status!=DeliveryStatus.Cancelled)
                .ToListAsync(ct);
            if(activeDeliveries.Count>0)
            {
                var deliveryIds=activeDeliveries.Select(x=>x.Id).ToList();
                var routeStops=await db.DeliveryRouteStops.Where(x=>deliveryIds.Contains(x.DeliveryId)).ToListAsync(ct);
                db.DeliveryRouteStops.RemoveRange(routeStops);
                foreach(var delivery in activeDeliveries)
                {
                    delivery.Cancel($"Pedido cancelado: {reason}",user,now);
                    db.DeliveryStatusHistory.Add(delivery.History[^1]);
                }
            }

            return await Save(order,"OrderCancelled",user,ct,reason);
        }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
    }

    public async Task<OrderOperationResult> ReviseConfigurationAsync(Guid id,int version,OrderConfiguration c,string reason,Guid user,CancellationToken ct=default)
    {
        c = await ResolvePointPayerAsync(c, ct);
        var order=await Load(id,ct);if(order is null)return Fail("El pedido no existe.");if(order.Version!=version)return Conflict();if(!await CanModifyProgressed(order,user))return Fail("Este estado requiere autorización administrativa.");
        if (c.CustomerId != order.CustomerId)
        {
            if (!await IsAdministrator(user)) return Fail("Solo un administrador puede cambiar el cliente de un pedido confirmado.");
            if (await db.Deliveries.AnyAsync(x => x.OrderId == id, ct) || await db.Payments.AnyAsync(x => x.OrderId == id, ct) || await db.Receivables.AnyAsync(x => x.OrderId == id, ct))
                return Fail("El pedido ya tiene entregas o cobros. No se puede cambiar el cliente sin afectar ese historial.");
        }
        if (c.DeliveryFee != order.DeliveryFee && await db.Deliveries.AnyAsync(x => x.OrderId == id && x.CompletedAtUtc != null, ct))
            return Fail("El costo de envío ya fue incluido en una entrega. No se puede modificar después de cobrarlo.");
        if(!await ValidateRelations(c,ct))return Fail("Las relaciones comerciales no pertenecen al cliente.");
        var changes=order.ChangeHistory.Count;var dates=order.PromisedDateHistory.Count;var now=clock.GetUtcNow();var previousPromised=order.PromisedAtUtc;try{order.ReviseConfiguration(c.CustomerId,c.DeliveryPointId,c.ContactId,c.PaymentResponsiblePartyId,c.PromisedAtUtc,c.Notes,reason,user,now);order.ReviseDeliveryFee(c.DeliveryFee,reason,user,now);if(order.PromisedAtUtc is { } promised && promised!=previousPromised)await RescheduleOpenDeliveriesAsync(order.Id,promised,reason,user,now,ct);foreach(var x in order.ChangeHistory.Skip(changes))db.OrderChangeHistory.Add(x);foreach(var x in order.PromisedDateHistory.Skip(dates))db.PromisedDateHistory.Add(x);var snapshot=await Snapshot(order,now,ct);order.Snapshots.Add(snapshot);db.OrderSnapshots.Add(snapshot);return await Save(order,"ConfirmedOrderConfigured",user,ct,reason);}catch(Exception ex)when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
    }

    // La fecha de la entrega (la que ven el repartidor y la nota) se copia del pedido al asignarla.
    // Si después cambia la fecha prometida, la entrega abierta se reprograma en el mismo guardado:
    // conserva repartidor, líneas e historial; las entregas completadas o canceladas no se tocan.
    private async Task RescheduleOpenDeliveriesAsync(Guid orderId, DateTimeOffset promisedAtUtc, string reason, Guid user, DateTimeOffset now, CancellationToken ct)
    {
        var deliveries = await db.Deliveries.Where(x => x.OrderId == orderId && x.Status != DeliveryStatus.Delivered && x.Status != DeliveryStatus.Cancelled).ToListAsync(ct);
        if (deliveries.Count == 0) return;
        // Misma regla que al asignar: una fecha ya pasada se programa para ahora.
        var scheduledAt = promisedAtUtc < now ? now : promisedAtUtc;
        var ids = deliveries.Select(x => x.Id).ToList();
        var plannedRoutes = await db.DeliveryRoutes.Include(x => x.Stops)
            .Where(x => x.Status == DeliveryRouteStatus.Planned && x.Stops.Any(stop => ids.Contains(stop.DeliveryId))).ToListAsync(ct);
        foreach (var delivery in deliveries)
        {
            if (delivery.Reschedule(scheduledAt, reason, user, now)) db.DeliveryStatusHistory.Add(delivery.History[^1]);
            // Una ruta preparada para otro día ya no corresponde: la entrega sale de esa ruta y queda
            // asignada al mismo repartidor para el nuevo día. Una ruta ya iniciada no se toca.
            var route = plannedRoutes.FirstOrDefault(x => x.Stops.Any(stop => stop.DeliveryId == delivery.Id));
            if (route is null || DeliveryDates.LocalDate(route.PromisedDateUtc) == DeliveryDates.LocalDate(scheduledAt)) continue;
            if (route.Stops.Count == 1) { db.DeliveryRoutes.Remove(route); plannedRoutes.Remove(route); }
            else route.RemoveStop(delivery.Id);
        }
    }

    public async Task<OrderOperationResult> DeleteDraftAsync(Guid id,int version,Guid user,CancellationToken ct=default)
    {
        var order=await Load(id,ct);
        if(order is null)return Fail("El pedido no existe.");
        if(order.Version!=version)return Conflict();
        if(order.Status!=OrderStatus.Draft)return Fail("Solo se pueden eliminar pedidos pendientes. Los pedidos confirmados deben cancelarse para conservar su historial.");

        if(order.SourceRequestId is { } requestId)
        {
            var request=await db.ProductRequests.Include(x=>x.StatusHistory).SingleOrDefaultAsync(x=>x.Id==requestId,ct);
            if(request is not null&&request.ConvertedOrderId==order.Id)
            {
                request.ReopenAfterOrderDeletion(order.Id,user,clock.GetUtcNow());
                db.RequestStatusHistory.Add(request.StatusHistory[^1]);
            }
        }

        var now=clock.GetUtcNow();
        const string reason="Pedido pendiente eliminado.";
        var previousChangeCount=order.ChangeHistory.Count;
        order.Cancel(reason,user,now);
        db.OrderStatusHistory.Add(order.StatusHistory[^1]);
        order.DetachSourceRequest(user,now);
        order.Archive(reason,user,now);
        db.OrderChangeHistory.AddRange(order.ChangeHistory.Skip(previousChangeCount));
        Audit("OrderDeleted",order.Id,user,now,reason);
        try{await db.SaveChangesAsync(ct);return Ok(id);}
        catch(DbUpdateConcurrencyException){return Conflict();}
    }

    public async Task<OrderOperationResult> ArchiveAsync(Guid id,int version,string reason,Guid user,CancellationToken ct=default)
    {
        var order=await Load(id,ct);
        if(order is null)return Fail("El pedido no existe.");
        if(order.Version!=version)return Conflict();
        if(order.Status!=OrderStatus.Cancelled&&!await IsAdministrator(user))return Fail("Solo una persona administradora puede archivar pedidos entregados.");
        try
        {
            var now=clock.GetUtcNow();
            order.Archive(reason,user,now);
            db.OrderChangeHistory.Add(order.ChangeHistory[^1]);
            var receivable=await db.Receivables.AsNoTracking().Where(x=>x.OrderId==id)
                .Select(x=>new{x.InvoicedAmount,x.PaidAmount}).SingleOrDefaultAsync(ct);
            if(receivable is not null)
                db.AuditEntries.Add(new AuditEntry{Id=Guid.NewGuid(),UserId=user,Action="ReceivableRemovedFromActiveAccounts",EntityType="Receivable",EntityId=id.ToString(),PreviousValuesJson=JsonSerializer.Serialize(new{receivable.InvoicedAmount,receivable.PaidAmount,Balance=Math.Max(0,receivable.InvoicedAmount-receivable.PaidAmount)}),NewValuesJson=JsonSerializer.Serialize(new{Active=false}),Reason=reason.Trim(),OccurredAtUtc=now});
            return await Save(order,"OrderArchived",user,ct,reason);
        }
        catch(Exception ex)when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
    }

    public async Task<OrderOperationResult> ReviseLineAsync(Guid id,Guid lineId,int version,ConfirmedLineCommand c,Guid user,CancellationToken ct=default)
    {
        var strategy=db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx=await db.Database.BeginTransactionAsync(ct);
                var order=await Load(id,ct);
                if(order is null)return Fail("El pedido no existe.");
                if(order.Version!=version)return Conflict();
                if(!await CanModifyProgressed(order,user))return Fail("Este estado requiere autorización administrativa.");
                var line=order.Lines.SingleOrDefault(x=>x.Id==lineId&&x.IsActive);
                if(line is null)return Fail("La línea no existe o ya fue retirada.");
                try
                {
                    var reservation=order.Reservations.Single(x=>x.OrderLineId==lineId&&x.IsActive);
                    var oldProductId=line.ProductId;
                    var oldReserved=reservation.ReservedQuantity;
                    var total=c.SaleQuantity+c.ReplacementQuantity+c.TastingQuantity;
                    var productId=c.ProductId??line.ProductId;
                    var product=productId==oldProductId?null:await db.Products.SingleOrDefaultAsync(x=>x.Id==productId&&x.IsActive,ct);
                    if(productId!=oldProductId&&product is null)return Fail("El producto seleccionado no está disponible.");
                    var now=clock.GetUtcNow();
                    var standardPrice=productId==oldProductId?line.StandardUnitPrice:await db.ProductPrices.Where(x=>x.ProductId==productId&&x.EffectiveFromUtc<=now&&(x.EffectiveToUtc==null||x.EffectiveToUtc>now)).OrderByDescending(x=>x.EffectiveFromUtc).Select(x=>(decimal?)x.Amount).FirstOrDefaultAsync(ct)??0m;
                    if(c.SoldUnitPrice<standardPrice&&!await IsAdministrator(user))return Fail("El descuento requiere autorización de una persona administradora.");
                    order.ReviseLine(lineId,productId,product?.Name??line.ProductName,c.SaleQuantity,c.ReplacementQuantity,c.TastingQuantity,standardPrice,c.SoldUnitPrice,c.DiscountReason,c.ReplacementReason,c.ReplacementNotes,c.TastingReason,c.TastingNotes,c.Reason,user,now);
                    await ReconcileDeliveryAssignmentsAsync(id,lineId,c.SaleQuantity,c.ReplacementQuantity,c.TastingQuantity,user,now,ct);
                    if(productId!=oldProductId)
                    {
                        if(oldReserved>0){var oldBalance=await db.ProductStockBalances.SingleAsync(x=>x.ProductId==oldProductId,ct);oldBalance.Release(oldReserved);}
                        var newBalance=await db.ProductStockBalances.SingleOrDefaultAsync(x=>x.ProductId==productId,ct);
                        if(newBalance is null){newBalance=ProductStockBalance.Create(productId);db.ProductStockBalances.Add(newBalance);}
                        reservation.ChangeProduct(productId,total);
                        reservation.Allocate(newBalance.Reserve(total));
                    }
                    else
                    {
                        var balance=await db.ProductStockBalances.SingleAsync(x=>x.ProductId==productId,ct);
                        if(total<oldReserved){balance.Release(oldReserved-total);reservation.Allocate(total);}
                        else if(total>oldReserved)reservation.Allocate(oldReserved+balance.Reserve(total-oldReserved));
                    }
                    db.OrderChangeHistory.Add(order.ChangeHistory[^1]);
                    var result=await Save(order,"ConfirmedOrderLineChanged",user,ct,c.Reason);
                    if(result.Succeeded)await tx.CommitAsync(ct);
                    return result;
                }
                catch(Exception ex)when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
            });
        }
        catch(Exception ex)when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
        catch(DbUpdateException){return Fail("No se pudo guardar el ajuste en la base de datos. Recarga el pedido y vuelve a intentarlo.");}
    }
    public async Task<OrderOperationResult> CorrectDeliveredLineAsync(Guid id, Guid lineId, int version, ConfirmedLineCommand command, Guid user, CancellationToken ct = default)
    {
        if (!await IsAdministrator(user)) return Fail("Solo administración puede corregir un pedido entregado.");
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var order = await Load(id, ct);
                if (order is null) return Fail("El pedido no existe.");
                if (order.Version != version) return Conflict();
                if (order.Status != OrderStatus.Delivered) return Fail("El pedido aún no está entregado.");
                var line = order.Lines.SingleOrDefault(x => x.Id == lineId && x.IsActive);
                if (line is null) return Fail("La línea ya no existe.");
                if (command.ProductId is { } productId && productId != line.ProductId)
                    return Fail("No se puede cambiar el producto de una entrega ya realizada.");
                var correctedQuantity = command.SaleQuantity + command.ReplacementQuantity + command.TastingQuantity;
                var additionalQuantity = correctedQuantity - line.Quantity;
                if (additionalQuantity < 0)
                    return Fail("Para reducir unidades físicas ya entregadas, primero se necesita registrar la devolución.");
                if (additionalQuantity > 0 && !command.AdditionalUnitsAlreadyDelivered)
                    return Fail("Confirma que las unidades adicionales ya fueron entregadas. Si todavía faltan por entregar, registra una nueva entrega.");

                var deliveryLines = await db.DeliveryLines
                    .Where(x => x.OrderLineId == lineId).OrderBy(x => x.Id).ToListAsync(ct);
                if (deliveryLines.Sum(x => x.DeliveredQuantity) != line.Quantity ||
                    deliveryLines.Any(x => x.AssignedQuantity != x.DeliveredQuantity))
                    return Fail("El detalle de entrega no coincide con las unidades del pedido. Revisa la entrega antes de corregirla.");

                var receivable = await db.Receivables.SingleOrDefaultAsync(x => x.OrderId == id, ct);
                var now = clock.GetUtcNow();
                var oldSale = line.SaleQuantity;
                var oldReplacement = line.ReplacementQuantity;
                var oldTasting = line.TastingQuantity;
                var breakdownChanged = line.SaleQuantity != command.SaleQuantity ||
                    line.ReplacementQuantity != command.ReplacementQuantity || line.TastingQuantity != command.TastingQuantity;
                if (additionalQuantity > 0)
                {
                    var balance = await db.ProductStockBalances.SingleOrDefaultAsync(x => x.ProductId == line.ProductId, ct);
                    if (balance is null || balance.AvailableQuantity < additionalQuantity)
                        return Fail($"No hay stock libre suficiente para registrar las {additionalQuantity} unidades adicionales como entregadas.");
                    var batches = await db.ProductionBatches
                        .Where(x => x.ProductId == line.ProductId && x.RemainingUnits > 0 && !x.IsVoided)
                        .OrderBy(x => x.ProducedAtUtc).ThenBy(x => x.Number).ToListAsync(ct);
                    if (batches.Sum(x => x.RemainingUnits) < additionalQuantity)
                        return Fail($"Los lotes disponibles no respaldan las {additionalQuantity} unidades adicionales.");
                    balance.Remove(additionalQuantity);
                    var unrecorded = additionalQuantity;
                    var components = new[]
                    {
                        (Count: Math.Max(0, command.SaleQuantity - oldSale), Kind: InventoryMovementKind.DeliveredSale),
                        (Count: Math.Max(0, command.ReplacementQuantity - oldReplacement), Kind: InventoryMovementKind.Replacement),
                        (Count: Math.Max(0, command.TastingQuantity - oldTasting), Kind: InventoryMovementKind.Tasting)
                    };
                    foreach (var component in components)
                    {
                        var quantity = Math.Min(unrecorded, component.Count);
                        if (quantity == 0) continue;
                        var movement = InventoryMovement.Create(line.ProductId, null, component.Kind, -quantity, null,
                            $"Corrección de entrega del pedido #{order.Number}: {command.Reason}", user, now);
                        db.InventoryMovements.Add(movement);
                        var remaining = quantity;
                        decimal historicalCost = 0;
                        var hasKnownCost = true;
                        foreach (var batch in batches.Where(x => x.RemainingUnits > 0))
                        {
                            var take = Math.Min(remaining, batch.RemainingUnits);
                            batch.Consume(take);
                            db.InventoryMovementAllocations.Add(InventoryMovementAllocation.Create(movement.Id, batch.Id, take, batch.EstimatedUnitCost));
                            if (batch.EstimatedUnitCost is { } unitCost) historicalCost += take * unitCost;
                            else hasKnownCost = false;
                            remaining -= take;
                            if (remaining == 0) break;
                        }
                        if (hasKnownCost) movement.Reprice(historicalCost / quantity);
                        unrecorded -= quantity;
                    }
                    if (unrecorded != 0) throw new InvalidOperationException("No se pudo distribuir la salida adicional de inventario.");
                }
                order.CorrectDeliveredLine(lineId, command.SaleQuantity, command.ReplacementQuantity,
                    command.TastingQuantity, command.SoldUnitPrice, command.DiscountReason,
                    command.ReplacementReason, command.ReplacementNotes, command.TastingReason,
                    command.TastingNotes, command.Reason, user, now);

                var remainingSale = command.SaleQuantity;
                var remainingReplacement = command.ReplacementQuantity;
                for (var index = 0; index < deliveryLines.Count; index++)
                {
                    var deliveryLine = deliveryLines[index];
                    var deliveryQuantity = deliveryLine.DeliveredQuantity + (index == deliveryLines.Count - 1 ? additionalQuantity : 0);
                    var sale = Math.Min(remainingSale, deliveryQuantity);
                    var replacement = Math.Min(remainingReplacement, deliveryQuantity - sale);
                    var tasting = deliveryQuantity - sale - replacement;
                    deliveryLine.CorrectDeliveredBreakdown(sale, replacement, tasting);
                    remainingSale -= sale;
                    remainingReplacement -= replacement;
                }
                if (remainingSale != 0 || remainingReplacement != 0 || deliveryLines.Sum(x => x.DeliveredTastingQuantity) != command.TastingQuantity)
                    throw new InvalidOperationException("No se pudo distribuir la corrección entre las entregas.");

                var newTotal = order.Lines.Where(x => x.IsActive).Sum(x => x.LineTotal) + order.DeliveryFee;
                var correctedInvoice = newTotal;
                if (receivable is null && correctedInvoice > 0)
                {
                    receivable = Receivable.Create(id, order.CustomerId, order.PaymentResponsiblePartyId);
                    db.Receivables.Add(receivable);
                }
                receivable?.CorrectInvoice(correctedInvoice);
                var deliveries = await db.Deliveries.Include(x => x.Lines).Where(x => x.OrderId == id).ToListAsync(ct);
                var sales = await db.Sales.Where(x => x.OrderId == id).ToListAsync(ct);
                foreach (var delivery in deliveries)
                {
                    if (deliveryLines.Any(x => x.DeliveryId == delivery.Id))
                    {
                        delivery.ReviseAssignment(user, now);
                        db.DeliveryStatusHistory.Add(delivery.History[^1]);
                    }
                    var amount = delivery.Lines.Sum(x => x.DeliveredSaleQuantity * order.Lines.Single(lineItem => lineItem.Id == x.OrderLineId).SoldUnitPrice);
                    var sale = sales.SingleOrDefault(x => x.DeliveryId == delivery.Id);
                    if (sale is null && amount > 0) db.Sales.Add(Sale.Create(id, delivery.Id, amount, null, delivery.CompletedAtUtc ?? now));
                    else if (sale is not null)
                    {
                        sale.CorrectAmount(amount);
                        if (breakdownChanged) sale.Reprice(null);
                    }
                }
                db.OrderChangeHistory.Add(order.ChangeHistory[^1]);
                Audit("DeliveredOrderLineCorrected", id, user, now, command.Reason);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Ok(id);
            });
        }
        catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); return Conflict(); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); return Fail("No se pudo guardar la corrección. Recarga el pedido e intenta nuevamente."); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { db.ChangeTracker.Clear(); return Fail(ex.Message); }
    }

    private async Task ReconcileDeliveryAssignmentsAsync(Guid orderId,Guid lineId,int sale,int replacement,int tasting,Guid user,DateTimeOffset now,CancellationToken ct)
    {
        var deliveries=await db.Deliveries.Include(x=>x.Lines)
            .Where(x=>x.OrderId==orderId && x.Status!=DeliveryStatus.Delivered && x.Status!=DeliveryStatus.Cancelled)
            .OrderByDescending(x=>x.ScheduledAtUtc).ToListAsync(ct);
        var lines=deliveries.SelectMany(x=>x.Lines.Where(line=>line.OrderLineId==lineId).Select(line=>(Delivery:x,Line:line))).ToList();
        var delivered=await db.DeliveryLines.AsNoTracking()
            .Where(x=>x.OrderLineId==lineId)
            .GroupBy(x=>x.OrderLineId)
            .Select(g=>new {Sale=g.Sum(x=>x.DeliveredSaleQuantity),Replacement=g.Sum(x=>x.DeliveredReplacementQuantity),Tasting=g.Sum(x=>x.DeliveredTastingQuantity)})
            .SingleOrDefaultAsync(ct);
        if(sale<(delivered?.Sale??0) || replacement<(delivered?.Replacement??0) || tasting<(delivered?.Tasting??0))
            throw new InvalidOperationException("La cantidad del pedido no puede ser menor que la ya entregada.");

        var excessSale=Math.Max(0,lines.Sum(x=>x.Line.PendingSaleQuantity)-(sale-(delivered?.Sale??0)));
        var excessReplacement=Math.Max(0,lines.Sum(x=>x.Line.PendingReplacementQuantity)-(replacement-(delivered?.Replacement??0)));
        var excessTasting=Math.Max(0,lines.Sum(x=>x.Line.PendingTastingQuantity)-(tasting-(delivered?.Tasting??0)));
        foreach(var (delivery,line) in lines)
        {
            var takeSale=Math.Min(excessSale,line.PendingSaleQuantity);
            var takeReplacement=Math.Min(excessReplacement,line.PendingReplacementQuantity);
            var takeTasting=Math.Min(excessTasting,line.PendingTastingQuantity);
            if(takeSale+takeReplacement+takeTasting==0)continue;
            line.SetPendingQuantities(line.PendingSaleQuantity-takeSale,line.PendingReplacementQuantity-takeReplacement,line.PendingTastingQuantity-takeTasting);
            delivery.ReviseAssignment(user,now);
            db.DeliveryStatusHistory.Add(delivery.History[^1]);
            excessSale-=takeSale;
            excessReplacement-=takeReplacement;
            excessTasting-=takeTasting;
        }
        var target=lines.FirstOrDefault(x=>x.Delivery.Status is DeliveryStatus.InRoute or DeliveryStatus.Assigned or DeliveryStatus.Scheduled or DeliveryStatus.Partial);
        if(target.Line is not null)
        {
            var missingSale=Math.Max(0,sale-(delivered?.Sale??0)-lines.Sum(x=>x.Line.PendingSaleQuantity));
            var missingReplacement=Math.Max(0,replacement-(delivered?.Replacement??0)-lines.Sum(x=>x.Line.PendingReplacementQuantity));
            var missingTasting=Math.Max(0,tasting-(delivered?.Tasting??0)-lines.Sum(x=>x.Line.PendingTastingQuantity));
            if(missingSale+missingReplacement+missingTasting>0)
            {
                target.Line.SetPendingQuantities(target.Line.PendingSaleQuantity+missingSale,target.Line.PendingReplacementQuantity+missingReplacement,target.Line.PendingTastingQuantity+missingTasting);
                target.Delivery.ReviseAssignment(user,now);
                db.DeliveryStatusHistory.Add(target.Delivery.History[^1]);
            }
        }
    }

    public async Task<OrderOperationResult> RemoveConfirmedLineAsync(Guid id,Guid lineId,int version,string reason,Guid user,CancellationToken ct=default)
    {
        var order=await Load(id,ct);
        if(order is null)return Fail("El pedido no existe.");
        if(order.Version!=version)return Conflict();
        if(!await CanModifyProgressed(order,user))return Fail("Este estado requiere autorización administrativa.");
        try
        {
            var reservation=order.Reservations.Single(x=>x.OrderLineId==lineId&&x.IsActive);
            var release=reservation.ReservedQuantity;
            order.RemoveConfirmedLine(lineId,reason,user,clock.GetUtcNow());
            if(release>0)
            {
                var balance=await db.ProductStockBalances.SingleAsync(x=>x.ProductId==reservation.ProductId,ct);
                balance.Release(release);
            }
            db.OrderChangeHistory.Add(order.ChangeHistory[^1]);
            return await Save(order,"ConfirmedOrderLineRemoved",user,ct,reason);
        }
        catch(Exception ex)when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
        catch(DbUpdateException){return Fail("No se pudo retirar la línea. Recarga el pedido y vuelve a intentarlo.");}
    }
    public async Task<OrderOperationResult> AdvanceStatusAsync(Guid id,int version,string nextStatus,string reason,Guid user,CancellationToken ct=default)
    {
        var order=await Load(id,ct);if(order is null)return Fail("El pedido no existe.");if(order.Version!=version)return Conflict();if(!Enum.TryParse<OrderStatus>(nextStatus,true,out var next))return Fail("El estado solicitado no es válido.");if(order.Status!=OrderStatus.Confirmed&&!await IsAdministrator(user))return Fail("Este cambio de estado requiere autorización administrativa.");try{order.AdvanceTo(next,reason,user,clock.GetUtcNow());db.OrderStatusHistory.Add(order.StatusHistory[^1]);return await Save(order,"OrderStatusChanged",user,ct,reason);}catch(Exception ex)when(ex is ArgumentException or InvalidOperationException){return Fail(ex.Message);}
    }

    public async Task<OrderDetail?> GetAsync(Guid id,CancellationToken ct=default)
    {
        var o=await db.Orders.AsNoTracking().AsSplitQuery().Include(x=>x.Lines).Include(x=>x.StatusHistory).Include(x=>x.ChangeHistory).Include(x=>x.PromisedDateHistory).Include(x=>x.Reservations).SingleOrDefaultAsync(x=>x.Id==id&&x.ArchivedAtUtc==null,ct); if(o is null)return null;
        // Datos sueltos del pedido en un solo viaje a la base (antes eran cinco consultas).
        var extra=await db.Orders.AsNoTracking().Where(x=>x.Id==id).Select(x=>new
        {
            Customer=db.Customers.Where(c=>c.Id==x.CustomerId).Select(c=>c.Name).FirstOrDefault(),
            Point=db.DeliveryPoints.Where(d=>d.Id==x.DeliveryPointId).Select(d=>d.Label).FirstOrDefault(),
            Contact=db.CustomerContacts.Where(c=>c.Id==x.ContactId).Select(c=>c.Name).FirstOrDefault(),
            Receivable=db.Receivables.Where(r=>r.OrderId==x.Id).Select(r=>new { r.InvoicedAmount,r.PaidAmount,r.Version }).FirstOrDefault(),
            DeliveredAt=db.Deliveries.Where(d=>d.OrderId==x.Id).Max(d=>d.CompletedAtUtc)
        }).SingleAsync(ct);
        var customer=extra.Customer??"Cliente";
        var point=o.DeliveryPointId is null?null:extra.Point;
        var contact=o.ContactId is null?null:extra.Contact;
        var delivery=await db.Deliveries.AsNoTracking().Where(x=>x.OrderId==id).OrderByDescending(x=>x.ScheduledAtUtc).Select(x=>new { x.Id,Status=x.Status.ToString(), Driver=x.DriverUserId==null?null:db.Users.Where(u=>u.Id==x.DriverUserId).Select(u=>u.DisplayName).FirstOrDefault() }).FirstOrDefaultAsync(ct);
        var deliveryHistory=await db.DeliveryStatusHistory.AsNoTracking().Where(x=>db.Deliveries.Any(d=>d.Id==x.DeliveryId&&d.OrderId==id)).Select(x=>new OrderHistoryItem(x.ChangedAtUtc,"Entrega",$"{x.PreviousStatus} → {x.NewStatus}: {x.Reason}")).ToListAsync(ct);
        var receivable=extra.Receivable;
        var payments=await db.Payments.AsNoTracking().Where(x=>x.OrderId==id&&x.Status==Domain.Deliveries.PaymentStatus.Confirmed).OrderBy(x=>x.ReceivedAtUtc).Select(x=>new { Method=x.Method.ToString(),x.Amount,x.ReceivedAtUtc }).ToListAsync(ct);
        var paymentMethod=PaymentMethod(payments.Select(x=>x.Method)); var paid=receivable?.PaidAmount??payments.Sum(x=>x.Amount); var orderTotal=o.Lines.Where(x=>x.IsActive).Sum(x=>x.LineTotal)+o.DeliveryFee; var balance=Math.Max(0,orderTotal-paid);
        var history=new[]{new OrderHistoryItem(o.CreatedAtUtc,"Pedido","Pedido creado")}.Concat(o.StatusHistory.Select(x=>new OrderHistoryItem(x.ChangedAtUtc,"Estado",$"{x.PreviousStatus} → {x.NewStatus}: {x.Reason}")))
            .Concat(o.ChangeHistory.Select(x=>new OrderHistoryItem(x.ChangedAtUtc,"Cambio",$"{x.Field}: {x.PreviousValue} → {x.NewValue}")))
            .Concat(o.PromisedDateHistory.Select(x=>new OrderHistoryItem(x.ChangedAtUtc,"Fecha prometida",$"{x.PreviousDateUtc:g} → {x.NewDateUtc:g}")))
            .Concat(deliveryHistory).Concat(payments.Select(x=>new OrderHistoryItem(x.ReceivedAtUtc,"Pago",$"Pago registrado por {PaymentMethodText(x.Method)} · Bs {x.Amount:0.00}"))).OrderByDescending(x=>x.AtUtc).ToList();
        var lines=o.Lines.Where(x=>x.IsActive).Select(x=>{var r=o.Reservations.FirstOrDefault(r=>r.OrderLineId==x.Id&&r.IsActive);return new OrderLineDetail(x.Id,x.ProductId,x.ProductName,x.SaleQuantity,x.ReplacementQuantity,x.TastingQuantity,x.Quantity,x.StandardUnitPrice,x.SoldUnitPrice,x.UnitDiscount,x.DiscountReason,x.ReplacementReason,x.ReplacementNotes,x.TastingReason,x.TastingNotes,r?.ReservedQuantity??0,r?.ShortageQuantity??0);}).ToList();
        var deliveredAt=extra.DeliveredAt;
        return new(o.Id,o.Number,o.CustomerId,o.DeliveryPointId,o.ContactId,o.PaymentResponsiblePartyId,customer,point,contact,delivery?.Driver,delivery?.Status,o.Status.ToString(),PaymentStatus(paid,balance,payments.Count),paymentMethod,paid,balance,receivable?.Version??1,o.PromisedAtUtc,o.Notes,o.Version,lines,history,o.Reservations.Where(x=>x.IsActive).Sum(x=>x.ShortageQuantity),o.DeliveryFee,deliveredAt);
    }
    public async Task<IReadOnlyList<OrderListItem>> ListAsync(CancellationToken ct=default)
    {
        var orders=await db.Orders.AsNoTracking().Where(x=>x.ArchivedAtUtc==null).OrderByDescending(x=>x.CreatedAtUtc).Select(x=>new {x.Id,x.Number,x.CustomerId,x.DeliveryPointId,x.ContactId,Status=x.Status.ToString(),x.PromisedAtUtc,x.Notes,x.CreatedAtUtc,x.Version,x.DeliveryFee,Total=x.Lines.Where(l=>l.IsActive).Sum(l=>l.SoldUnitPrice*l.SaleQuantity)+x.DeliveryFee,Sale=x.Lines.Where(l=>l.IsActive).Sum(l=>l.SaleQuantity),Replacement=x.Lines.Where(l=>l.IsActive).Sum(l=>l.ReplacementQuantity),Tasting=x.Lines.Where(l=>l.IsActive).Sum(l=>l.TastingQuantity),Quantity=x.Lines.Where(l=>l.IsActive).Sum(l=>l.Quantity),Products=x.Lines.Where(l=>l.IsActive).Select(l=>l.ProductName).ToList()}).ToListAsync(ct);
        var ids=orders.Select(x=>x.Id).ToList(); var customerIds=orders.Select(x=>x.CustomerId).Distinct().ToList(); var pointIds=orders.Where(x=>x.DeliveryPointId!=null).Select(x=>x.DeliveryPointId!.Value).Distinct().ToList();
        var customers=await db.Customers.AsNoTracking().Where(x=>customerIds.Contains(x.Id)).ToDictionaryAsync(x=>x.Id,x=>x.Name,ct);
        var points=await db.DeliveryPoints.AsNoTracking().Where(x=>pointIds.Contains(x.Id)).ToDictionaryAsync(x=>x.Id,x=>new{x.Label,x.Location,x.ContactId},ct);
        var contactIds=orders.Where(x=>x.ContactId!=null).Select(x=>x.ContactId!.Value).Concat(points.Values.Where(x=>x.ContactId!=null).Select(x=>x.ContactId!.Value)).Distinct().ToList();
        var contacts=await db.CustomerContacts.AsNoTracking().Where(x=>contactIds.Contains(x.Id)).ToDictionaryAsync(x=>x.Id,x=>x.Phone,ct);
        var receivables=await db.Receivables.AsNoTracking().Where(x=>ids.Contains(x.OrderId)).ToDictionaryAsync(x=>x.OrderId,x=>new {x.InvoicedAmount,x.PaidAmount},ct);
        var payments=await db.Payments.AsNoTracking().Where(x=>ids.Contains(x.OrderId)&&x.Status==Domain.Deliveries.PaymentStatus.Confirmed).Select(x=>new {x.OrderId,Method=x.Method.ToString(),x.Amount,x.PaymentDateUtc}).ToListAsync(ct);
        var deliveries=await db.Deliveries.AsNoTracking().Where(x=>ids.Contains(x.OrderId)).SelectMany(x=>x.Lines.Select(l=>new {x.OrderId,l.DeliveredQuantity,l.DeliveredSaleQuantity,l.DeliveredReplacementQuantity,l.DeliveredTastingQuantity})).ToListAsync(ct);
        var methods=payments.GroupBy(x=>x.OrderId).ToDictionary(x=>x.Key,x=>PaymentMethod(x.Select(y=>y.Method))); var paymentCounts=payments.GroupBy(x=>x.OrderId).ToDictionary(x=>x.Key,x=>x.Count());
        var today=clock.GetLocalNow().Date; var todayPayments=payments.Where(x=>x.PaymentDateUtc.ToLocalTime().Date==today).GroupBy(x=>x.OrderId).ToDictionary(x=>x.Key,x=>new {QrCount=x.Count(y=>y.Method=="Qr"),QrAmount=x.Where(y=>y.Method=="Qr").Sum(y=>y.Amount),CashCount=x.Count(y=>y.Method=="Cash"),CashAmount=x.Where(y=>y.Method=="Cash").Sum(y=>y.Amount)});
        var delivered=deliveries.GroupBy(x=>x.OrderId).ToDictionary(x=>x.Key,x=>new{Total=x.Sum(y=>y.DeliveredQuantity),Sale=x.Sum(y=>y.DeliveredSaleQuantity),Replacement=x.Sum(y=>y.DeliveredReplacementQuantity),Tasting=x.Sum(y=>y.DeliveredTastingQuantity)});
        var deliveryDates=await db.Deliveries.AsNoTracking().Where(x=>ids.Contains(x.OrderId)).GroupBy(x=>x.OrderId).Select(g=>new{OrderId=g.Key,Date=g.Max(x=>x.CompletedAtUtc)}).ToDictionaryAsync(x=>x.OrderId,x=>x.Date,ct);
        var imageUrls=pointIds.Count==0?new Dictionary<Guid,string?>():await pointImages.GetUrlsAsync(pointIds,ct);
        return orders.Select(x=>{receivables.TryGetValue(x.Id,out var r);todayPayments.TryGetValue(x.Id,out var tp);points.TryGetValue(x.DeliveryPointId??Guid.Empty,out var point);delivered.TryGetValue(x.Id,out var done);var contactId=x.ContactId??point?.ContactId;var paid=r?.PaidAmount??payments.Where(p=>p.OrderId==x.Id).Sum(p=>p.Amount);var balance=Math.Max(0,x.Total-paid);var closed=x.Status is "Delivered" or "Cancelled";var pendingSale=closed?0:Math.Max(0,x.Sale-(done?.Sale??0));var pendingReplacement=closed?0:Math.Max(0,x.Replacement-(done?.Replacement??0));var pendingTasting=closed?0:Math.Max(0,x.Tasting-(done?.Tasting??0));var pending=pendingSale+pendingReplacement+pendingTasting;return new OrderListItem(x.Id,x.Number,customers.GetValueOrDefault(x.CustomerId,"—"),point?.Label,x.DeliveryPointId is null?null:imageUrls.GetValueOrDefault(x.DeliveryPointId.Value),contactId is null?null:contacts.GetValueOrDefault(contactId.Value),point?.Location,x.Status,PaymentStatus(paid,balance,paymentCounts.GetValueOrDefault(x.Id)),methods.GetValueOrDefault(x.Id),tp?.QrCount??0,tp?.QrAmount??0,tp?.CashCount??0,tp?.CashAmount??0,x.PromisedAtUtc,x.Sale,x.Replacement,x.Tasting,x.Quantity,pendingSale,pendingReplacement,pendingTasting,pending,x.Notes,x.Total,paid,balance,x.CreatedAtUtc,x.Version,x.Products,x.DeliveryFee,deliveryDates.GetValueOrDefault(x.Id));}).ToList();
    }
    public async Task<IReadOnlyList<OrderOption>> CustomerOptionsAsync(CancellationToken ct=default)=>await db.Customers.AsNoTracking().AsSplitQuery().Where(x=>x.IsActive&&x.ArchivedAtUtc==null).OrderBy(x=>x.Name).Select(x=>new OrderOption(x.Id,x.Name,x.DeliveryPoints.Where(y=>y.IsActive).Select(y=>new OrderPointOption(y.Id,y.Label,y.Address,y.Reference,y.Location,y.ContactId,y.PaymentResponsiblePartyId)).ToList(),x.Contacts.Where(y=>y.IsActive).Select(y=>new OrderSubOption(y.Id,y.Name,y.Phone)).ToList(),x.PaymentResponsibleParties.Where(y=>y.IsActive).Select(y=>new OrderSubOption(y.Id,y.Label??y.Name,y.Phone)).ToList(),x.Kind==Domain.Customers.CustomerKind.Company?"Company":"Individual",x.Phone)).ToListAsync(ct);
    public async Task<IReadOnlyDictionary<Guid,decimal>> LastPricesForCustomerAsync(Guid customerId,CancellationToken ct=default)
    {
        var rows=await (from line in db.OrderLines.AsNoTracking()
                        join order in db.Orders.AsNoTracking() on line.OrderId equals order.Id
                        where order.CustomerId==customerId&&order.Status!=OrderStatus.Draft&&order.Status!=OrderStatus.Cancelled&&line.IsActive&&line.SaleQuantity>0
                        select new{line.ProductId,line.SoldUnitPrice,order.CreatedAtUtc}).ToListAsync(ct);
        return rows.GroupBy(x=>x.ProductId).ToDictionary(g=>g.Key,g=>g.OrderByDescending(x=>x.CreatedAtUtc).First().SoldUnitPrice);
    }
    public async Task<IReadOnlyList<ProductOption>> ProductOptionsAsync(CancellationToken ct=default){var now=clock.GetUtcNow();return await db.Products.AsNoTracking().Where(x=>x.IsActive).OrderBy(x=>x.Name).Select(x=>new ProductOption(x.Id,x.Name,db.ProductPrices.Where(p=>p.ProductId==x.Id&&p.EffectiveFromUtc<=now&&(p.EffectiveToUtc==null||p.EffectiveToUtc>now)).OrderByDescending(p=>p.EffectiveFromUtc).Select(p=>p.Amount).FirstOrDefault())).ToListAsync(ct);}

    private Task<Order?> Load(Guid id,CancellationToken ct)=>db.Orders.AsSplitQuery().Include(x=>x.Lines).Include(x=>x.Reservations).Include(x=>x.ChangeHistory).Include(x=>x.StatusHistory).Include(x=>x.PromisedDateHistory).SingleOrDefaultAsync(x=>x.Id==id,ct);
    private async Task<OrderConfiguration> ResolvePointPayerAsync(OrderConfiguration command, CancellationToken ct)
    {
        if (command.PaymentResponsiblePartyId is not null || command.DeliveryPointId is null) return command;
        var payerId = await db.DeliveryPoints.Where(x => x.Id == command.DeliveryPointId && x.CustomerId == command.CustomerId)
            .Select(x => x.PaymentResponsiblePartyId).SingleOrDefaultAsync(ct);
        return command with { PaymentResponsiblePartyId = payerId };
    }
    private async Task<bool> ValidateRelations(OrderConfiguration c,CancellationToken ct)
    {
        if (!await db.Customers.AnyAsync(x => x.Id == c.CustomerId && x.IsActive && x.ArchivedAtUtc == null, ct)) return false;
        if (c.DeliveryPointId is { } pointId)
        {
            var point = await db.DeliveryPoints.AsNoTracking().SingleOrDefaultAsync(x => x.Id == pointId && x.CustomerId == c.CustomerId && x.IsActive, ct);
            if (point is null) return false;
            if (point.Kind == Domain.Customers.DeliveryPointKind.Franchise && !await db.PaymentResponsibleParties.AnyAsync(x =>
                x.Id == c.PaymentResponsiblePartyId && x.CustomerId == c.CustomerId && x.IsActive && x.Kind == Domain.Customers.PaymentResponsibleKind.Franchisee, ct)) return false;
        }
        return (c.ContactId is null || await db.CustomerContacts.AnyAsync(x => x.Id == c.ContactId && x.CustomerId == c.CustomerId && x.IsActive, ct)) &&
            (c.PaymentResponsiblePartyId is null || await db.PaymentResponsibleParties.AnyAsync(x => x.Id == c.PaymentResponsiblePartyId && x.CustomerId == c.CustomerId && x.IsActive, ct));
    }
    private async Task<OrderSnapshot> Snapshot(Order order,DateTimeOffset now,CancellationToken ct){var customer=await db.Customers.SingleAsync(x=>x.Id==order.CustomerId,ct);var point=order.DeliveryPointId is null?null:await db.DeliveryPoints.SingleAsync(x=>x.Id==order.DeliveryPointId,ct);var contact=order.ContactId is null?null:await db.CustomerContacts.SingleAsync(x=>x.Id==order.ContactId,ct);var payer=order.PaymentResponsiblePartyId is null?null:await db.PaymentResponsibleParties.SingleAsync(x=>x.Id==order.PaymentResponsiblePartyId,ct);var linesJson=JsonSerializer.Serialize(order.Lines.Where(x=>x.IsActive).Select(x=>new{x.ProductId,x.ProductName,x.SaleQuantity,x.ReplacementQuantity,x.TastingQuantity,x.Quantity,x.StandardUnitPrice,x.SoldUnitPrice,x.DiscountReason,x.ReplacementReason,x.ReplacementNotes,x.TastingReason,x.TastingNotes}));return OrderSnapshot.Create(order.Id,customer.Name,point?.Label,point?.Address,contact?.Name,contact?.Phone,payer?.Name,now,point?.Reference,point?.Location,linesJson);}
    private async Task<bool> CanModifyProgressed(Order order,Guid user)=>order.Status==OrderStatus.Confirmed||await IsAdministrator(user);
    private async Task<bool> IsAdministrator(Guid user){var actor=await users.FindByIdAsync(user.ToString());return actor is not null&&(await users.IsInRoleAsync(actor,AppRoles.Administrator)||await db.UserRoles.AnyAsync(x=>x.UserId==user&&db.RoleClaims.Any(c=>c.RoleId==x.RoleId&&c.ClaimType==AppPermissions.ClaimType&&c.ClaimValue==AppPermissions.Administration)));}
    private async Task<OrderOperationResult> Save(Order o,string action,Guid user,CancellationToken ct,string? reason=null){Audit(action,o.Id,user,clock.GetUtcNow(),reason);try{await db.SaveChangesAsync(ct);return Ok(o.Id);}catch(DbUpdateConcurrencyException){db.ChangeTracker.Clear();return Conflict();}}
    private void Audit(string action,Guid id,Guid user,DateTimeOffset now,string? reason=null)=>db.AuditEntries.Add(new AuditEntry{Id=Guid.NewGuid(),UserId=user,Action=action,EntityType="Order",EntityId=id.ToString(),Reason=reason,OccurredAtUtc=now});
    private static OrderOperationResult Ok(Guid id)=>new(true,id,[]); private static OrderOperationResult Fail(string e)=>new(false,null,[e]); private static OrderOperationResult Conflict()=>new(false,null,["El pedido fue modificado por otra sesión. Actualiza el pedido antes de continuar."],"ConcurrencyConflict");
    private static string PaymentStatus(decimal paid,decimal balance,int paymentCount)=>paymentCount==0?"Pending":balance>0?"Partial":"Paid";
    private static string? PaymentMethod(IEnumerable<string> methods){var distinct=methods.Distinct().ToList();return distinct.Count switch{0=>null,1=>distinct[0],_=>"Mixed"};}
    private static string PaymentMethodText(string method)=>method switch{"Qr"=>"QR","Cash"=>"efectivo","Transfer"=>"transferencia",_=>method};
}
#pragma warning restore CA1725
