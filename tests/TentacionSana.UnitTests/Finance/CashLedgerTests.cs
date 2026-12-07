using TentacionSana.Domain.Finance;

namespace TentacionSana.UnitTests.Finance;

public sealed class CashLedgerTests
{
    [Fact]
    public void QrCustomerPaymentCreatesBankIncomeWithEvidence()
    {
        var paymentId = Guid.NewGuid();
        var movement = CashMovement.Create(CashAccount.Bank, CashDirection.Income, CashSource.CustomerPayment,
            DateTimeOffset.UtcNow, "Pago pedido 42", 350.456m, "pagos/respaldo", "qr.jpg", "jpg", 1200,
            Guid.NewGuid(), DateTimeOffset.UtcNow, paymentId: paymentId);

        Assert.Equal(CashAccount.Bank, movement.Account);
        Assert.Equal(CashDirection.Income, movement.Direction);
        Assert.Equal(350.46m, movement.Amount);
        Assert.Equal(paymentId, movement.PaymentId);
        Assert.Equal("qr.jpg", movement.EvidenceFileName);
    }

    [Fact]
    public void CashPurchaseCreatesCashExpense()
    {
        var purchaseId = Guid.NewGuid();
        var movement = CashMovement.Create(CashAccount.Cash, CashDirection.Expense, CashSource.InventoryPurchase,
            DateTimeOffset.UtcNow, "Compra de leche", 210m, "compras/foto", "recibo.png", "png", 900,
            Guid.NewGuid(), DateTimeOffset.UtcNow, supplyPurchaseReceiptId: purchaseId);

        Assert.Equal(CashAccount.Cash, movement.Account);
        Assert.Equal(CashDirection.Expense, movement.Direction);
        Assert.Equal(purchaseId, movement.SupplyPurchaseReceiptId);
    }

    [Fact]
    public void MovementRequiresDetailAmountAndEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Throws<ArgumentException>(() => CashMovement.Create(CashAccount.Bank,CashDirection.Expense,CashSource.Manual,now,"",10,"foto","x.jpg","jpg",1,Guid.NewGuid(),now));
        Assert.Throws<ArgumentException>(() => CashMovement.Create(CashAccount.Bank,CashDirection.Expense,CashSource.Manual,now,"Motivo",0,"foto","x.jpg","jpg",1,Guid.NewGuid(),now));
        Assert.Throws<ArgumentException>(() => CashMovement.Create(CashAccount.Bank,CashDirection.Expense,CashSource.Manual,now,"Motivo",10,"","x.jpg","jpg",1,Guid.NewGuid(),now));
    }

    [Fact]
    public void MigrationAdjustmentCanRecordBankDifferenceWithoutPurchaseEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var movement = CashMovement.Create(CashAccount.Bank, CashDirection.Expense,
            CashSource.BalanceMigrationAdjustment, now, "Saldo inicial al migrar datos", 125.50m,
            "", "", "", 0, Guid.NewGuid(), now, category: "Migración de saldo bancario");

        Assert.Equal(CashAccount.Bank, movement.Account);
        Assert.Equal(CashSource.BalanceMigrationAdjustment, movement.Source);
        Assert.Equal(125.50m, movement.Amount);
        Assert.Null(movement.AccountingAccountId);
    }

    [Fact]
    public void RenditionCreatesPendingPayableForPerson()
    {
        var payable = CashPayable.Create(Guid.NewGuid(), "María Pérez", 125.555m, "rendiciones/foto", "ticket.webp", "webp", 500,
            Guid.NewGuid(), DateTimeOffset.UtcNow);

        Assert.Equal("María Pérez", payable.PersonName);
        Assert.Equal(125.56m, payable.Amount);
        Assert.Equal(PayableStatus.Pending, payable.Status);
    }

    [Fact]
    public void RenditionRequiresPersonAndEvidence()
    {
        var now=DateTimeOffset.UtcNow;
        Assert.Throws<ArgumentException>(()=>CashPayable.Create(Guid.NewGuid(),"",10,"foto","x.jpg","jpg",1,Guid.NewGuid(),now));
        Assert.Throws<ArgumentException>(()=>CashPayable.Create(Guid.NewGuid(),"José",10,"","x.jpg","jpg",1,Guid.NewGuid(),now));
    }

    [Fact]
    public void RenditionPaymentsReduceBalanceAndCloseDebt()
    {
        var payable = CashPayable.Create(Guid.NewGuid(), "María", 100m, "foto", "x.jpg", "jpg", 1, Guid.NewGuid(), DateTimeOffset.UtcNow);
        payable.ApplyPayment(40m);
        Assert.Equal(60m, payable.Balance);
        Assert.Equal(PayableStatus.Pending, payable.Status);
        Assert.Throws<ArgumentException>(() => payable.ApplyPayment(60.01m));
        payable.ApplyPayment(60m);
        Assert.Equal(0m, payable.Balance);
        Assert.Equal(PayableStatus.Paid, payable.Status);
        Assert.Throws<ArgumentException>(() => payable.ApplyPayment(1m));
    }

    [Fact]
    public void TransferPairKeepsSameAmountAndInternalReference()
    {
        var transferId=Guid.NewGuid();var now=DateTimeOffset.UtcNow;var user=Guid.NewGuid();
        var output=CashMovement.Create(CashAccount.Bank,CashDirection.Expense,CashSource.Transfer,now,"Retiro",80,"foto","x.jpg","jpg",1,user,now,category:"Transferencia",transferId:transferId);
        var input=CashMovement.Create(CashAccount.Cash,CashDirection.Income,CashSource.Transfer,now,"Retiro",80,"foto","x.jpg","jpg",1,user,now,category:"Transferencia",transferId:transferId);
        Assert.Equal(output.Amount,input.Amount);Assert.Equal(transferId,output.TransferId);Assert.Equal(transferId,input.TransferId);
    }

    [Fact]
    public void ManualCorrectionUpdatesBalanceInputsAndKeepsEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var accountId = Guid.NewGuid();
        var movement = CashMovement.Create(CashAccount.Cash, CashDirection.Expense, CashSource.Manual,
            now, "Compra", 25, "foto-original", "recibo.jpg", "jpg", 100, Guid.NewGuid(), now,
            category: "Gasto", accountingAccountId: accountId);

        movement.CorrectManual(CashAccount.Bank, CashDirection.Income, now.AddDays(1), "Aporte corregido", 30.129m,
            Guid.NewGuid(), "Patrimonio");

        Assert.Equal(CashAccount.Bank, movement.Account);
        Assert.Equal(CashDirection.Income, movement.Direction);
        Assert.Equal(30.13m, movement.Amount);
        Assert.Equal("foto-original", movement.EvidencePublicId);
    }

    [Fact]
    public void AutomaticMovementCannotBeCorrectedAsManual()
    {
        var now = DateTimeOffset.UtcNow;
        var movement = CashMovement.Create(CashAccount.Bank, CashDirection.Income, CashSource.CustomerPayment,
            now, "Pago", 30, "foto", "pago.jpg", "jpg", 100, Guid.NewGuid(), now);

        Assert.Throws<InvalidOperationException>(() => movement.CorrectManual(CashAccount.Cash,
            CashDirection.Expense, now, "Cambio", 10, Guid.NewGuid(), "Gasto"));
    }

    [Fact]
    public void TransferCorrectionPreservesItsLink()
    {
        var now = DateTimeOffset.UtcNow;
        var transferId = Guid.NewGuid();
        var movement = CashMovement.Create(CashAccount.Bank, CashDirection.Expense, CashSource.Transfer,
            now, "Retiro", 80, "foto", "retiro.jpg", "jpg", 100, Guid.NewGuid(), now,
            category: "Transferencia", transferId: transferId);

        movement.CorrectTransfer(CashAccount.Cash, CashDirection.Expense, now.AddDays(1), "Retiro corregido", 90);

        Assert.Equal(transferId, movement.TransferId);
        Assert.Equal(CashAccount.Cash, movement.Account);
        Assert.Equal(90, movement.Amount);
    }

    [Fact]
    public void CashCountRequiresEvidenceOnlyWhenThereIsDifference()
    {
        var now=DateTimeOffset.UtcNow;var user=Guid.NewGuid();
        var balanced=CashCount.Create(now,100,100,"",null,null,null,0,user);
        Assert.Equal(0,balanced.Difference);
        Assert.Throws<ArgumentException>(()=>CashCount.Create(now,100,80,"Faltante",null,null,null,0,user));
        var shortage=CashCount.Create(now,100,80,"Faltante","foto","arqueo.jpg","jpg",1,user);
        Assert.Equal(-20,shortage.Difference);
    }
}
