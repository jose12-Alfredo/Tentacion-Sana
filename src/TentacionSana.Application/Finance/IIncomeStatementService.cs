namespace TentacionSana.Application.Finance;

public interface IIncomeStatementService
{
    Task<IncomeStatementReport> GetAsync(DateOnly startDate, DateOnly endDate, CancellationToken cancellationToken = default);
}

public sealed record IncomeStatementLine(string Category, decimal Amount);

public sealed record IncomeStatementReport(
    DateOnly From,
    DateOnly To,
    decimal SalesRevenue,
    decimal OtherIncome,
    decimal CostOfGoodsSold,
    decimal OtherDirectCosts,
    IReadOnlyList<IncomeStatementLine> OperatingExpenses,
    decimal InventoryPurchases,
    decimal Investments,
    int SalesWithoutCalculatedCost)
{
    public IReadOnlyList<IncomeStatementLine> IncomeAccounts { get; init; } = [];
    public IReadOnlyList<IncomeStatementLine> DirectCostAccounts { get; init; } = [];
    public IReadOnlyList<IncomeStatementLine> InvestmentAccounts { get; init; } = [];
    /// <summary>Costo de reposiciones, degustaciones, muestras y mermas: producto que salió sin venderse.</summary>
    public decimal GiveawayCost { get; init; }
    /// <summary>Costo de lo producido en el período. Es informativo: entra al inventario y se vuelve costo al venderse.</summary>
    public decimal ProducedCost { get; init; }
    public decimal TotalRevenue => SalesRevenue + OtherIncome;
    public decimal TotalCosts => CostOfGoodsSold + GiveawayCost + OtherDirectCosts;
    public decimal GrossProfit => TotalRevenue - TotalCosts;
    public decimal TotalOperatingExpenses => OperatingExpenses.Sum(x => x.Amount);
    public decimal NetIncome => GrossProfit - TotalOperatingExpenses;
    public decimal GrossMargin => TotalRevenue == 0 ? 0 : decimal.Round(GrossProfit / TotalRevenue * 100, 1);
    public decimal NetMargin => TotalRevenue == 0 ? 0 : decimal.Round(NetIncome / TotalRevenue * 100, 1);
}
