using Microsoft.JSInterop;

namespace TentacionSana.Web.Components;

/// <summary>
/// Aviso flotante de confirmación (ver window.tentacionSana.toast en site.js). Sirve para acciones que no dejan
/// un mensaje en la página; si la conexión ya se cerró, el aviso simplemente no se muestra.
/// </summary>
public static class Toast
{
    public static async Task ShowToastAsync(this IJSRuntime js, string message, bool error = false)
    {
        try { await js.InvokeVoidAsync("tentacionSana.toast", message, error ? "error" : "success"); }
        catch (JSDisconnectedException) { }
        catch (InvalidOperationException) { }
    }
}
