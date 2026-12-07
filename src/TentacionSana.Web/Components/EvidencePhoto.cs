using Microsoft.AspNetCore.Components.Forms;

namespace TentacionSana.Web.Components;

/// <summary>
/// Reduce las fotos de respaldo en el propio navegador antes de subirlas. Una foto de celular pesa de 3 a 12 MB:
/// con datos móviles tarda en subir y, si pasa de 10 MB, el servidor la rechaza. A 1600 px sigue siendo legible
/// (boletas, billetes, comprobantes QR) y pesa unos cientos de KB.
/// </summary>
public static class EvidencePhoto
{
    private const int MaxSide = 1600;
    private const long AlreadySmallBytes = 1024 * 1024;
    private static readonly string[] ResizableTypes = ["image/jpeg", "image/png", "image/webp"];

    public static async Task<IBrowserFile> ShrinkAsync(IBrowserFile file)
    {
        if (file.Size <= AlreadySmallBytes || !ResizableTypes.Contains(file.ContentType.ToLowerInvariant())) return file;
        try
        {
            var resized = await file.RequestImageFileAsync("image/jpeg", MaxSide, MaxSide);
            return resized.Size > 0 && resized.Size < file.Size ? resized : file;
        }
        catch (Exception)
        {
            // Si el navegador no puede reducirla se usa la original; el tamaño máximo se valida al subir.
            return file;
        }
    }
}
