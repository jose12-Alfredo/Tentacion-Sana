namespace TentacionSana.Domain.Deliveries;

public sealed partial class DeliveryLine
{
    public string? TastingNotes { get; private set; }

    internal void RecordTastingNotes(string? notes, int tastingQuantity)
    {
        if (string.IsNullOrWhiteSpace(notes)) return;
        if (tastingQuantity <= 0) throw new ArgumentException("La observación de degustación requiere unidades entregadas.");
        var entry = notes.Trim();
        if (entry.Length > 350) throw new ArgumentException("La observación de degustación admite hasta 350 caracteres.");
        var combined = string.IsNullOrWhiteSpace(TastingNotes) ? entry : $"{TastingNotes} · {entry}";
        if (combined.Length > 1000) throw new ArgumentException("Las observaciones de esta degustación superan 1000 caracteres.");
        TastingNotes = combined;
    }
}
