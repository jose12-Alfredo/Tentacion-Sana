using TentacionSana.Domain.Inventory;
namespace TentacionSana.UnitTests.Inventory;
public sealed class InventoryTests
{
 [Fact]public void BalanceSeparatesPhysicalReservedAndAvailable(){var x=ProductStockBalance.Create(Guid.NewGuid());x.Produce(10);Assert.Equal(6,x.Reserve(6));Assert.Equal(10,x.PhysicalQuantity);Assert.Equal(6,x.ReservedQuantity);Assert.Equal(4,x.AvailableQuantity);}
 [Fact]public void BalanceNeverRemovesReservedStock(){var x=ProductStockBalance.Create(Guid.NewGuid());x.Produce(5);x.Reserve(4);Assert.Throws<InvalidOperationException>(()=>x.Remove(2));}
 [Fact]public void BatchFreezesEstimatedCostAndConsumption(){var x=ProductionBatch.Create("L-1",Guid.NewGuid(),Guid.NewGuid(),DateTimeOffset.UtcNow,10,2,3.25m,Guid.NewGuid());x.Consume(4);Assert.Equal(6,x.RemainingUnits);Assert.Equal(32.50m,x.EstimatedTotalCost);}
 [Fact]public void RepricingExistingBatchPreservesDeliveredUnitsAndValuesGoodProduction(){var batch=ProductionBatch.Create("L-120",Guid.NewGuid(),Guid.NewGuid(),DateTimeOffset.UtcNow,118,2,null,Guid.NewGuid());batch.Consume(40);var version=batch.Version;batch.Reprice(4.25m);Assert.Equal(118,batch.GoodUnits);Assert.Equal(2,batch.WasteUnits);Assert.Equal(78,batch.RemainingUnits);Assert.Equal(4.25m,batch.EstimatedUnitCost);Assert.Equal(501.50m,batch.EstimatedTotalCost);Assert.Equal(version+1,batch.Version);}
 [Fact]public void StockCountKeepsExpectedCountedAndDifference(){var x=StockCount.Create(Guid.NewGuid(),10,8,"Conteo",Guid.NewGuid(),DateTimeOffset.UtcNow);Assert.Equal(-2,x.Difference);}
 [Fact]public void AdministratorCorrectionPreservesConsumedUnits(){var x=ProductionBatch.Create("L-2",Guid.NewGuid(),null,DateTimeOffset.UtcNow,10,1,null,Guid.NewGuid());x.Consume(4);Assert.Throws<InvalidOperationException>(()=>x.Correct(3,0));Assert.Equal(-2,x.Correct(8,1));Assert.Equal(4,x.RemainingUnits);}
 [Fact]public void VoidingUnusedBatchKeepsHistoryAndRemovesItsStock(){var user=Guid.NewGuid();var x=ProductionBatch.Create("L-3",Guid.NewGuid(),null,DateTimeOffset.UtcNow,10,0,null,user);var removed=x.Void(user,DateTimeOffset.UtcNow,"Registro equivocado");Assert.Equal(10,removed);Assert.True(x.IsVoided);Assert.Equal(0,x.RemainingUnits);Assert.Equal(10,x.GoodUnits);}
 [Fact]public void VoidingConsumedBatchIsRejected(){var user=Guid.NewGuid();var x=ProductionBatch.Create("L-4",Guid.NewGuid(),null,DateTimeOffset.UtcNow,10,0,null,user);x.Consume(3);Assert.Throws<InvalidOperationException>(()=>x.Void(user,DateTimeOffset.UtcNow,"Registro equivocado"));Assert.False(x.IsVoided);Assert.Equal(7,x.RemainingUnits);}
 [Fact]public void PurchaseConvertsPackagesToRecipeUnit(){var purchase=SupplyPurchase.Create(Receipt(),Guid.NewGuid(),"bolsa de 500 g",2,35,500);Assert.Equal(1000,purchase.TotalBaseQuantity);Assert.Equal(70,purchase.TotalPrice);Assert.Equal("bolsa de 500 g",purchase.PurchasePresentation);}
 [Fact]public void CorrectingPurchaseRecalculatesQuantityAndTotal(){var purchase=SupplyPurchase.Create(Receipt(),Guid.NewGuid(),"bolsa de 500 g",2,70,500);var difference=purchase.Correct(DateTimeOffset.UtcNow,"bolsa de 500 g",2,35,500);Assert.Equal(0,difference);Assert.Equal(35,purchase.UnitPrice);Assert.Equal(70,purchase.TotalPrice);}
 [Fact]public void SupplyBalanceKeepsAVisibleDeficitAfterProduction(){var balance=SupplyBalance.Create(Guid.NewGuid());balance.Add(10);balance.Consume(12.5m);Assert.Equal(-2.5m,balance.Quantity);}
 [Fact]public void SupplyBalanceCalculatesWeightedAverageUnitCost(){var balance=SupplyBalance.Create(Guid.NewGuid());balance.Add(1000,0.04m);balance.Consume(400);balance.Add(400,0.07m);Assert.Equal(1000,balance.Quantity);Assert.Equal(0.052m,balance.AverageUnitCost);}
 [Fact]public void AdjustmentPriceCanBeCorrectedWithoutChangingItsQuantity(){var user=Guid.NewGuid();var movement=SupplyMovement.Create(Guid.NewGuid(),null,null,SupplyMovementKind.PositiveAdjustment,111.1428m,231.7857m,"Stock inicial",user,DateTimeOffset.UtcNow);movement.CorrectAdjustmentCost(0.23m);Assert.Equal(111.1428m,movement.Quantity);Assert.Equal(0.23m,movement.HistoricalBaseUnitCost);}
 [Fact]public void RecipeStoresItsBatchYield(){var recipe=RecipeVersion.Create(Guid.NewGuid(),1,"Budín",DateTimeOffset.UtcNow,5);Assert.Equal(5,recipe.YieldQuantity);}

 private static SupplyPurchaseReceipt Receipt(string? supplier=null)=>SupplyPurchaseReceipt.Create(new DateTimeOffset(2026,12,4,12,0,0,TimeSpan.Zero),supplier,Guid.NewGuid(),DateTimeOffset.UtcNow);

 [Fact]
 public void ReceiptLinesShareTheReceiptDateUserAndId()
 {
     var receipt = Receipt("Hipermaxi");
     var milk = SupplyPurchase.Create(receipt, Guid.NewGuid(), "caja de 1 litro", 11, 10, 1000);
     var granola = SupplyPurchase.Create(receipt, Guid.NewGuid(), "paquete de 1 kilo", 4, 33, 1000);

     Assert.All([milk, granola], line =>
     {
         Assert.Equal(receipt.Id, line.ReceiptId);
         Assert.Equal(receipt.PurchasedAtUtc, line.PurchasedAtUtc);
         Assert.Equal(receipt.RegisteredByUserId, line.RegisteredByUserId);
     });
     Assert.Equal(242, milk.TotalPrice + granola.TotalPrice);
     Assert.Equal("Hipermaxi", receipt.SupplierName);
 }

 [Fact]
 public void ReceiptIgnoresBlankSupplierAndRejectsTooLongOne()
 {
     Assert.Null(Receipt("   ").SupplierName);
     Assert.Throws<ArgumentException>(() => Receipt(new string('x', SupplyPurchaseReceipt.MaxSupplierLength + 1)));
 }

 [Fact]
 public void ReceiptDescriptionNamesSingleAndMultipleLines()
 {
     Assert.Equal("Compra de Leche: 11 caja de 1 litro",
         SupplyPurchaseReceipt.Describe([("Leche", 11m, "caja de 1 litro")]));
     Assert.Equal("Compra en Hipermaxi de 2 insumos: Leche (11 caja de 1 litro), Granola (4 paquete de 1 kilo)",
         SupplyPurchaseReceipt.Describe([("Leche", 11m, "caja de 1 litro"), ("Granola", 4m, "paquete de 1 kilo")], "Hipermaxi"));
     Assert.Throws<ArgumentException>(() => SupplyPurchaseReceipt.Describe([]));
 }

 [Fact]
 public void ReceiptDescriptionFitsTheCashDetailLimit()
 {
     var lines = Enumerable.Range(1, SupplyPurchaseReceipt.MaxLines).Select(x => ($"Insumo con nombre largo {x}", 1m, "paquete de 1 kilo")).ToList();
     var detail = SupplyPurchaseReceipt.Describe(lines);
     Assert.Equal(500, detail.Length);
     Assert.EndsWith("...", detail);
 }

 [Fact]
 public void InvalidLineIsRejectedBeforeAnythingIsSaved()
 {
     var receipt = Receipt();
     Assert.Throws<ArgumentException>(() => SupplyPurchase.Create(receipt, Guid.NewGuid(), "bolsa", 0, 10, 500));
     Assert.Throws<ArgumentException>(() => SupplyPurchase.Create(receipt, Guid.NewGuid(), "", 1, 10, 500));
     Assert.Throws<ArgumentException>(() => SupplyPurchase.Create(receipt, Guid.NewGuid(), "bolsa", 1, -1, 500));
 }

 [Fact]public void SupplyCanUpdateItsFuturePurchaseDefaults(){var now=DateTimeOffset.UtcNow;var supply=Supply.Create("Granola",MeasurementUnit.Gram,"bolsa de 1 kg",1000,now);supply.Update("Granola de avena",MeasurementUnit.Gram,"bolsa de 800 g",800,now.AddMinutes(1));Assert.Equal("Granola de avena",supply.Name);Assert.Equal("bolsa de 800 g",supply.PurchasePresentation);Assert.Equal(800,supply.BaseQuantityPerPackage);}
}
