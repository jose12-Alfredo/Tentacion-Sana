using Microsoft.AspNetCore.Components;

namespace TentacionSana.Web.Components;

/// <summary>
/// Página interactiva con su propio alcance de servicios (y por tanto su propio DbContext).
/// En Blazor Server el alcance normal dura todo el circuito: si el usuario cambia de pantalla mientras la
/// anterior todavía consulta la base, ambas usarían el mismo DbContext a la vez y EF lanza
/// "A second operation was started on this context". Con un alcance por página eso no puede pasar.
/// </summary>
public abstract class ScopedComponentBase : OwningComponentBase
{
    private bool _leaving;

    /// <summary>Servicio resuelto dentro del alcance de esta página.</summary>
    protected T Scoped<T>() where T : notnull => ScopedServices.GetRequiredService<T>();

    public override async Task SetParametersAsync(ParameterView parameters)
    {
        try
        {
            await base.SetParametersAsync(parameters);
        }
        catch (Exception) when (_leaving || IsDisposed)
        {
            // El usuario ya salió de la página: su DbContext se liberó y la carga pendiente ya no importa.
        }
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _leaving = true;
        try
        {
            await base.DisposeAsyncCore();
        }
        catch (Exception)
        {
            // Si una consulta seguía en curso, cerrar la conexión puede fallar. La página ya no existe y
            // la conexión se descarta igual; no debe tumbar el circuito del usuario.
        }
    }
}
