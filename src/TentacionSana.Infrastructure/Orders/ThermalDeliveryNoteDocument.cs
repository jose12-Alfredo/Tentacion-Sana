using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using TentacionSana.Application.Deliveries;
using TentacionSana.Application.Orders;

namespace TentacionSana.Infrastructure.Orders;

public static class ThermalDeliveryNoteDocument
{
    private static readonly CultureInfo MoneyCulture = CultureInfo.GetCultureInfo("es-BO");
    private static string Money(decimal value) => $"Bs {value.ToString("N2", MoneyCulture)}";

    public static (byte[] Pdf, byte[] Png) Generate(ThermalNoteContent note, string number)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPDF.Settings.UseSystemFonts = false;
        var document = Document.Create(root => root.Page(page =>
        {
            page.ContinuousSize(note.PaperWidthMm, Unit.Millimetre);
            page.MarginHorizontal((note.PaperWidthMm - note.PrintableWidthMm) / 2, Unit.Millimetre);
            page.MarginVertical(2, Unit.Millimetre);
            page.DefaultTextStyle(x => x.FontFamily("Lato").FontSize(8).FontColor("#000000"));
            page.PageColor("#FFFFFF");
            page.Content().PaddingHorizontal(.5f, Unit.Millimetre).Column(column =>
            {
                column.Spacing(2f);
                // Encabezado de marca: logo compacto (ahorra papel) y banda negra con el tipo de documento.
                if (note.Logo.Length > 0) column.Item().AlignCenter().Width(note.PrintableWidthMm * .46f, Unit.Millimetre).Image(note.Logo).FitWidth();
                column.Item().PaddingTop(2).Background(Black).PaddingVertical(3).AlignCenter()
                    .Text("NOTA DE ENTREGA").Bold().FontSize(11).FontColor(White).LetterSpacing(.04f);
                column.Item().AlignCenter().Text(number == "VISTA PREVIA" ? number : $"N.º {number}").Bold().FontSize(9.5f);

                Dashed(column);
                Field(column, "Pedido", $"#{note.OrderNumber}", true);
                Field(column, "Emisión", $"{note.IssuedAtUtc.ToOffset(DeliveryDates.BusinessOffset):dd/MM/yyyy}");
                if (note.PromisedAtUtc is { } promised) Field(column, "Fecha prometida", $"{DeliveryDates.LocalDate(promised):dd/MM/yyyy}", true);
                if (note.ScheduledAtUtc is { } scheduled && (note.PromisedAtUtc is null || DeliveryDates.LocalDate(scheduled) != DeliveryDates.LocalDate(note.PromisedAtUtc.Value)))
                    Field(column, "Salida programada", $"{DeliveryDates.LocalDate(scheduled):dd/MM/yyyy}");
                if (note.CompletedAtUtc is { } actual) Field(column, "Entrega realizada", $"{DeliveryDates.LocalDate(actual):dd/MM/yyyy}", true);
                if (note.Scope == "RegisteredSummary") column.Item().AlignCenter().Text("RESUMEN DE ENTREGA").Bold().FontSize(7.5f);

                Dashed(column);
                Section(column, "CLIENTE");
                column.Item().Text(note.Customer).Bold().FontSize(9.5f);
                var point = CompactPoint(note.Customer, note.Point);
                if (!string.IsNullOrWhiteSpace(point)) column.Item().Text(text => { text.Span("Sucursal: ").FontSize(7.5f); text.Span(point).SemiBold(); });
                if (!string.IsNullOrWhiteSpace(note.Address) && !Contained(note.Address, note.Customer) && !Contained(note.Address, note.Point))
                    column.Item().Text(note.Address).FontSize(7.5f);

                var sales = note.Lines.Where(x => x.SaleQuantity > 0).ToList();
                if (sales.Count > 0)
                {
                    Dashed(column);
                    ItemsHeader(column, "PRODUCTOS", "IMPORTE");
                    foreach (var item in sales)
                        ItemRow(column, item.SaleQuantity, item.ProductName, $"{Money(item.SoldUnitPrice)} c/u", Money(item.LineTotal));
                }
                if (note.Lines.Any(x => x.ReplacementQuantity + x.TastingQuantity > 0))
                {
                    Dashed(column);
                    ItemsHeader(column, "SIN CARGO", "");
                    foreach (var item in note.Lines)
                    {
                        Additional(column, item.ProductName, item.ReplacementQuantity, "Reposición", item.ReplacementReason, item.ReplacementNotes);
                        Additional(column, item.ProductName, item.TastingQuantity, "Degustación", item.TastingReason, item.TastingNotes, item.DeliveryTastingNotes);
                    }
                }

                Dashed(column);
                var breakdown = new List<string>();
                if (note.SaleUnits > 0 && note.ReplacementUnits + note.TastingUnits > 0) breakdown.Add($"{note.SaleUnits} venta");
                if (note.TastingUnits > 0) breakdown.Add($"{note.TastingUnits} degustación");
                if (note.ReplacementUnits > 0) breakdown.Add($"{note.ReplacementUnits} reposición");
                column.Item().Row(row =>
                {
                    row.RelativeItem().Text(note.Scope == "RegisteredSummary" ? "Unidades entregadas" : "Unidades a entregar").SemiBold();
                    row.AutoItem().Text(note.PhysicalUnits.ToString(MoneyCulture)).Bold().FontSize(9.5f);
                });
                if (breakdown.Count > 0) column.Item().AlignRight().Text(string.Join(" · ", breakdown)).FontSize(7);
                if (note.DeliveryFee > 0)
                {
                    Amount(column, "Subtotal productos", Money(note.Subtotal));
                    Amount(column, "Envío", Money(note.DeliveryFee));
                }

                // El total es lo primero que se busca: recuadro grueso y cifra grande.
                column.Item().PaddingTop(3).Border(1.4f).PaddingHorizontal(4).PaddingVertical(4).Row(row =>
                {
                    row.RelativeItem().AlignMiddle().Text("TOTAL").Bold().FontSize(11);
                    row.AutoItem().AlignMiddle().Text(Money(note.Total)).ExtraBold().FontSize(14);
                });
                // Estado de cobro: banda negra para que se vea de lejos y no se confunda con el total.
                if (note.ShowPaymentStatus && note.SaleUnits > 0 && note.Total > 0 && note.PaymentLabel == "PENDIENTE DE PAGO")
                    column.Item().Background(Black).PaddingVertical(4).AlignCenter().Text("PENDIENTE DE PAGO").ExtraBold().FontSize(10.5f).FontColor(White).LetterSpacing(.05f);

                Dashed(column);
                Section(column, "OBSERVACIONES");
                if (!string.IsNullOrWhiteSpace(note.OrderNotes)) column.Item().Text($"Pedido: {note.OrderNotes}").FontSize(7.5f);
                column.Item().Height(11).BorderBottom(.4f);
                column.Item().Height(11).BorderBottom(.4f);

                Signature(column, "ENTREGADO POR", note.Driver);
                Signature(column, "RECIBIDO POR", note.Receiver);
                column.Item().PaddingTop(2).AlignCenter().Text("La firma acredita la recepción de los productos detallados.").FontSize(6.5f);

                Dashed(column);
                column.Item().AlignCenter().Text("¡Gracias por tu compra!").Bold().FontSize(8.5f);
                column.Item().AlignCenter().Text("TENTACIÓN SANA").Bold().FontSize(7.5f).LetterSpacing(.06f);
                column.Item().AlignCenter().Text("No tenés que elegir entre cuidarte y disfrutar.").Italic().FontSize(6.5f);
                if (!string.IsNullOrWhiteSpace(note.CommercialPhone)) column.Item().AlignCenter().Text($"Pedidos y consultas: {note.CommercialPhone}").SemiBold().FontSize(7.5f);
            });
        }));
        var pdf = document.GeneratePdf();
        var dpi = (int)Math.Ceiling(note.PixelWidth * 25.4 / note.PrintableWidthMm);
        var images = document.GenerateImages(new ImageGenerationSettings { RasterDpi = dpi }).ToList();
        if (images.Count != 1) throw new InvalidOperationException("La nota excedió la longitud de una hoja continua. Reduce su contenido.");
        return (pdf, ThermalPng.Monochrome(images[0], note.PixelWidth, note.PaperWidthMm, note.PrintableWidthMm, dpi));
    }

    private const string Black = "#000000";
    private const string White = "#FFFFFF";
    private const float QtyWidth = 20;

    // Rótulo a la izquierda y dato a la derecha: se lee como un recibo.
    private static void Field(ColumnDescriptor column, string label, string value, bool strong = false) => column.Item().Row(row =>
    {
        row.RelativeItem().Text(label).FontSize(7.5f);
        row.ConstantItem(3);
        var text = row.AutoItem().Text(value).FontSize(8.5f);
        if (strong) text.Bold(); else text.SemiBold();
    });
    private static void Amount(ColumnDescriptor column, string label, string value) => column.Item().Row(row =>
    {
        row.RelativeItem().Text(label); row.ConstantItem(5); row.AutoItem().Text(value).SemiBold();
    });
    private static void Section(ColumnDescriptor column, string title) => column.Item().Text(title).Bold().FontSize(7.5f).LetterSpacing(.06f);
    private static void Dashed(ColumnDescriptor column) => column.Item().PaddingVertical(2.5f).LineHorizontal(.6f).LineColor(Black).LineDashPattern([2.5f, 1.5f]);
    private static void ItemsHeader(ColumnDescriptor column, string title, string amount) => column.Item().PaddingBottom(1).BorderBottom(.6f).PaddingBottom(1.5f).Row(row =>
    {
        row.ConstantItem(QtyWidth).Text("CANT").Bold().FontSize(6.5f);
        row.RelativeItem().Text(title).Bold().FontSize(7);
        row.AutoItem().Text(amount).Bold().FontSize(7);
    });
    private static void ItemRow(ColumnDescriptor column, int quantity, string product, string detail, string amount) => column.Item().PaddingTop(1.5f).Row(row =>
    {
        row.ConstantItem(QtyWidth).Text(quantity.ToString(MoneyCulture)).Bold().FontSize(9);
        row.RelativeItem().Column(text =>
        {
            text.Item().Text(product).SemiBold();
            text.Item().Text(detail).FontSize(7);
        });
        row.ConstantItem(3);
        row.AutoItem().Text(amount).Bold();
    });
    private static void Signature(ColumnDescriptor column, string role, string? name)
    {
        Dashed(column);
        column.Item().AlignCenter().Text(role).Bold().FontSize(10).LetterSpacing(.04f);
        column.Item().PaddingTop(5).AlignCenter().Text("Nombre y apellido").SemiBold().FontSize(9);
        var nameField = column.Item().PaddingHorizontal(3).BorderBottom(.6f);
        if (string.IsNullOrWhiteSpace(name))
            nameField.Height(10, Unit.Millimetre);
        else
            nameField.PaddingVertical(3).Text(name.Trim()).AlignCenter().Bold().FontSize(9);

        column.Item().PaddingTop(5).AlignCenter().Text("Firma").SemiBold().FontSize(9);
        column.Item().PaddingHorizontal(3).Height(12, Unit.Millimetre).BorderBottom(.6f);
        column.Item().Height(3);
    }
    private static string[] Words(string? value) => Regex.Matches(value ?? "", @"[\p{L}\p{N}]+").Select(x =>
        string.Concat(x.Value.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).ToUpperInvariant()).ToArray();

    // Solo se omiten secuencias completas de palabras: nunca coincidencias parciales,
    // ni direcciones que agreguen una calle, número u otro dato diferenciador.
    private static bool Contained(string value, string? previous)
    {
        var words = Words(value); var other = Words(previous);
        return words.Length > 0 && Enumerable.Range(0, Math.Max(0, other.Length - words.Length + 1))
            .Any(start => other.Skip(start).Take(words.Length).SequenceEqual(words));
    }

    private static string? CompactPoint(string customer, string? point)
    {
        if (string.IsNullOrWhiteSpace(point) || Contained(point, customer)) return null;
        var customerWords = Words(customer); var pointWords = Words(point);
        if (customerWords.Length == 0 || pointWords.Length <= customerWords.Length || !pointWords.Take(customerWords.Length).SequenceEqual(customerWords)) return point;
        var prefixEnd = Regex.Matches(point, @"[\p{L}\p{N}]+")[customerWords.Length - 1];
        return point[(prefixEnd.Index + prefixEnd.Length)..].Trim(' ', '-', '–', '—', '·', ',', '/', ':');
    }
    private static void Additional(ColumnDescriptor column, string product, int quantity, string type, string? reason, string? notes, string? deliveryNotes = null)
    {
        if (quantity == 0) return;
        column.Item().PaddingTop(1.5f).Row(row =>
        {
            row.ConstantItem(QtyWidth).Text(quantity.ToString(MoneyCulture)).Bold().FontSize(9);
            row.RelativeItem().Column(text =>
            {
                text.Item().Text(product).SemiBold();
                text.Item().Text(type).SemiBold().FontSize(7.5f);
                if (!string.IsNullOrWhiteSpace(reason)) text.Item().Text($"Motivo: {reason}").FontSize(7.5f);
                if (!string.IsNullOrWhiteSpace(notes)) text.Item().Text($"Obs.: {notes}").FontSize(7);
                if (!string.IsNullOrWhiteSpace(deliveryNotes)) text.Item().Text($"Obs. al entregar: {deliveryNotes}").FontSize(7);
            });
            row.ConstantItem(3);
            row.AutoItem().Text(Money(0)).SemiBold();
        });
    }
}
