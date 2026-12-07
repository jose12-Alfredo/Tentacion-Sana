using TentacionSana.Application.Deliveries;

namespace TentacionSana.UnitTests.Deliveries;

public sealed class DeliveryDatesTests
{
    [Fact]
    public void PromisedDateIsStoredAtBoliviaNoonAndReadsBackAsTheSameDay()
    {
        var promised = DeliveryDates.PromisedUtc(new DateTime(2026, 12, 5));

        Assert.Equal(new DateTimeOffset(2026, 12, 5, 16, 0, 0, TimeSpan.Zero), promised);
        Assert.Equal(new DateTime(2026, 12, 5), DeliveryDates.LocalDate(promised));
        // Leída en UTC (servidor sin zona configurada) sigue siendo el mismo día.
        Assert.Equal(new DateTime(2026, 12, 5), promised.UtcDateTime.Date);
    }

    [Fact]
    public void PromisedDateIgnoresAnyTimeOfDay()
    {
        var late = DeliveryDates.PromisedUtc(new DateTime(2026, 12, 5, 23, 45, 0));

        Assert.Equal(DeliveryDates.PromisedUtc(new DateTime(2026, 12, 5)), late);
    }

    [Fact]
    public void EveningInBoliviaIsStillTheSameBusinessDay()
    {
        // 23:00 en Bolivia ya es el día siguiente en UTC.
        Assert.Equal(new DateTime(2026, 12, 4), DeliveryDates.LocalDate(new DateTimeOffset(2026, 12, 5, 3, 0, 0, TimeSpan.Zero)));
    }
}
