using System.Globalization;
using System.Security.Claims;
using BebesNadadores.Application.Caja;
using BebesNadadores.Application.Caja.Dtos;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Infrastructure.Persistence;
using BebesNadadores.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace BebesNadadores.Web.Components.Layout;

// Coordinador de caja bajo demanda: solo se solicita desde un cobro/pago en efectivo.
// La interfaz de consulta permanece montada y conserva sus formularios.
public partial class ControlCajaObligatoria : ComponentBase, IAsyncDisposable
{
    [Parameter] public RenderFragment? ChildContent { get; set; }
    [Inject] private AuthenticationStateProvider Auth { get; set; } = default!;
    [Inject] private IAuthorizationService Autorizacion { get; set; } = default!;
    [Inject] private IDbContextFactory<AppDbContext> DbFactory { get; set; } = default!;
    [Inject] private ICajaService CajaService { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;

    private enum Paso { Verificando, Libre, CerrarAnterior, AbrirHoy, ReabrirHoy, Error }
    private Paso _estado = Paso.Libre;
    private DateOnly _hoy;
    private Guid? _cajaObjetivo;
    private CajaDetalleDto? _anterior;
    private decimal? _importe;
    private string? _nota;
    private string? _aviso;
    private string? _error;
    private bool _consultando, _procesando, _disposed;
    private TaskCompletionSource<bool>? _solicitud;
    private bool _mostrar;
    private string? _rutaSolicitud;
    private readonly CancellationTokenSource _vida = new();
    private static readonly CultureInfo Cultura = CultureInfo.GetCultureInfo("es-AR");

    private string Titulo => _estado switch
    {
        Paso.CerrarAnterior => "Hay una caja anterior sin cerrar",
        Paso.AbrirHoy => "Abrí la caja para registrar el pago",
        Paso.ReabrirHoy => "La caja de hoy está cerrada",
        Paso.Error => "No se pudo verificar la caja",
        _ => "Verificando caja"
    };
    private string TextoAccion => _estado switch
    {
        Paso.CerrarAnterior => "Cerrar caja anterior",
        Paso.ReabrirHoy => "Reabrir caja de hoy",
        _ => "Abrir caja de hoy"
    };
    private bool PuedeConfirmar => !_procesando && !_consultando && (_estado switch
    {
        Paso.CerrarAnterior => _anterior is not null && _importe is >= 0m,
        Paso.AbrirHoy => _importe is >= 0m,
        Paso.ReabrirHoy => !string.IsNullOrWhiteSpace(_nota),
        _ => false
    });
    private static string Moneda(decimal monto) => monto.ToString("C2", Cultura);

    private static DateTimeOffset AhoraArgentina()
    {
        var ahora = DateTimeOffset.UtcNow;
        try
        {
            return TimeZoneInfo.ConvertTime(ahora,
                TimeZoneInfo.FindSystemTimeZoneById("America/Argentina/Buenos_Aires"));
        }
        catch (TimeZoneNotFoundException) { return ahora.ToOffset(TimeSpan.FromHours(-3)); }
        catch (InvalidTimeZoneException) { return ahora.ToOffset(TimeSpan.FromHours(-3)); }
    }

    // Se invoca únicamente al confirmar una operación en efectivo.
    // Antes de las 08:00 no mostramos el asistente; el servicio de cobros
    // conserva su validación normal de caja abierta para la fecha operativa.
    public async Task<bool> VerificarCobroAsync()
    {
        if (_disposed || _solicitud is not null) return false;
        if (AhoraArgentina().Hour < 8) return true;

        var solicitud = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _solicitud = solicitud;
        _rutaSolicitud = Navegacion.Uri;
        _mostrar = false;
        _aviso = null;
        CambiarPaso(Paso.Verificando, DateOnly.FromDateTime(AhoraArgentina().DateTime));
        await ConsultarAsync();
        if (_disposed) return false;
        if (_rutaSolicitud != Navegacion.Uri) Completar(false);
        else if (_estado == Paso.Libre) Completar(true);
        else _mostrar = true;
        await InvokeAsync(StateHasChanged);
        return await solicitud.Task;
    }

    private async Task<bool> TienePermisoAsync(ClaimsPrincipal user)
        => user.Identity?.IsAuthenticated == true
            && (await Autorizacion.AuthorizeAsync(user, PoliticasSistema.GestionCaja)).Succeeded;

    private void Completar(bool continuar)
    {
        var solicitud = _solicitud;
        continuar = continuar && _rutaSolicitud == Navegacion.Uri;
        _rutaSolicitud = null;
        _solicitud = null;
        _mostrar = false;
        _aviso = null;
        CambiarPaso(Paso.Libre, DateOnly.FromDateTime(AhoraArgentina().DateTime));
        solicitud?.TrySetResult(continuar);
    }

    private void Cancelar()
    {
        if (!_procesando && !_consultando) Completar(false);
    }

    private async Task ConsultarAsync(bool duranteOperacion = false)
    {
        if (_disposed || _consultando || (_procesando && !duranteOperacion)) return;
        _consultando = true;
        try
        {
            var ahora = AhoraArgentina();
            var fecha = DateOnly.FromDateTime(ahora.DateTime);
            var auth = await Auth.GetAuthenticationStateAsync();
            if (ahora.Hour < 8)
            {
                CambiarPaso(Paso.Libre, fecha);
                return;
            }
            if (!await TienePermisoAsync(auth.User))
            {
                CambiarPaso(Paso.Error, fecha);
                _error = "No tenés permiso para regularizar la caja. Solicitá asistencia a un administrador.";
                return;
            }

            // Consulta pequeña: solo cajas abiertas y la de la fecha operativa.
            await using var db = await DbFactory.CreateDbContextAsync(_vida.Token);
            var cajas = await db.Cajas.AsNoTracking()
                .Where(x => x.Estado == EstadoCaja.Abierta || x.FechaOperativa == fecha)
                .Select(x => new { x.Id, x.FechaOperativa, x.Estado })
                .OrderBy(x => x.FechaOperativa)
                .ToListAsync(_vida.Token);

            var anterior = cajas.FirstOrDefault(x => x.Estado == EstadoCaja.Abierta && x.FechaOperativa < fecha);
            if (anterior is not null)
            {
                var detalle = await CajaService.ObtenerAsync(anterior.Id, _vida.Token);
                if (detalle is null || detalle.Estado != EstadoCaja.Abierta)
                {
                    // Otro usuario pudo haber cerrado esta caja entre las consultas.
                    CambiarPaso(Paso.Error, fecha);
                    _error = "El estado de la caja cambió. Verificá nuevamente.";
                    return;
                }
                CambiarPaso(Paso.CerrarAnterior, fecha, anterior.Id);
                _anterior = detalle;
                return;
            }

            if (cajas.Any(x => x.Estado == EstadoCaja.Abierta && x.FechaOperativa > fecha)
                || cajas.Count(x => x.FechaOperativa == fecha) > 1)
            {
                CambiarPaso(Paso.Error, fecha);
                _error = "Se encontraron cajas con fechas o estados inconsistentes. Avisale al administrador.";
                return;
            }

            var hoy = cajas.SingleOrDefault(x => x.FechaOperativa == fecha);
            if (hoy is null) CambiarPaso(Paso.AbrirHoy, fecha);
            else if (hoy.Estado == EstadoCaja.Abierta) CambiarPaso(Paso.Libre, fecha);
            else if (hoy.Estado == EstadoCaja.Cerrada) CambiarPaso(Paso.ReabrirHoy, fecha, hoy.Id);
            else
            {
                CambiarPaso(Paso.Error, fecha);
                _error = "La caja tiene un estado desconocido. Avisale al administrador.";
            }
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                CambiarPaso(Paso.Error, DateOnly.FromDateTime(AhoraArgentina().DateTime));
                _error = Errores.Mensaje(ex);
            }
        }
        finally { _consultando = false; }
    }

    private void CambiarPaso(Paso paso, DateOnly fecha, Guid? objetivo = null)
    {
        if (_disposed) return;
        if (_estado != paso || _cajaObjetivo != objetivo || _hoy != fecha)
        {
            _importe = null;
            _nota = null;
            _error = null;
            _anterior = null;
        }
        _estado = paso;
        _hoy = fecha;
        _cajaObjetivo = objetivo;
        if (paso == Paso.Libre) { _error = null; _aviso = null; }
    }

    private async Task ReintentarAsync()
    {
        _error = null;
        await ConsultarAsync();
        if (_estado == Paso.Libre) Completar(true);
    }

    private async Task ConfirmarAsync()
    {
        if (!PuedeConfirmar || _disposed) return;
        if (_rutaSolicitud != Navegacion.Uri) { Completar(false); return; }
        // Capturar el formulario antes de cualquier await: no aplicar un importe
        // de una caja a otra si cambia la fecha o el estado en otra terminal.
        var paso = _estado;
        var objetivo = _cajaObjetivo;
        var fecha = _hoy;
        var importe = _importe;
        var nota = _nota;
        _procesando = true;
        _error = null;
        try
        {
            var auth = await Auth.GetAuthenticationStateAsync();
            var ahora = AhoraArgentina();
            if (!await TienePermisoAsync(auth.User) || ahora.Hour < 8
                || !Guid.TryParse(auth.User.FindFirstValue(ClaimTypes.NameIdentifier), out var usuarioId)
                || usuarioId == Guid.Empty)
                throw new InvalidOperationException("No se pudo verificar el permiso de caja del usuario.");

            await ConsultarAsync(duranteOperacion: true);
            if (_estado != paso || _cajaObjetivo != objetivo || _hoy != fecha
                || DateOnly.FromDateTime(AhoraArgentina().DateTime) != fecha)
            {
                if (_estado != Paso.Libre) _error ??= "El estado de la caja cambió. Revisá el formulario actualizado.";
                return;
            }

            // Las operaciones existentes vuelven a validar estados y concurrencia,
            // guardan la auditoría y realizan su propia transacción.
            switch (paso)
            {
                case Paso.CerrarAnterior:
                    var cierre = await CajaService.CerrarAsync(objetivo!.Value,
                        new CerrarCajaDto { SaldoFinalDeclarado = importe!.Value, Observaciones = nota }, usuarioId, _vida.Token);
                    _aviso = $"Caja anterior cerrada. Diferencia de arqueo: {Moneda(cierre.Diferencia)}.";
                    break;
                case Paso.AbrirHoy:
                    await CajaService.AbrirAsync(new AbrirCajaDto { SaldoInicial = importe!.Value, Observaciones = nota }, usuarioId, _vida.Token);
                    break;
                case Paso.ReabrirHoy:
                    await CajaService.ReabrirAsync(objetivo!.Value, nota!, usuarioId, _vida.Token);
                    break;
            }
            await ConsultarAsync(duranteOperacion: true);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                var mensaje = Errores.Mensaje(ex);
                await ConsultarAsync(duranteOperacion: true);
                if (_estado != Paso.Libre) _error = mensaje;
            }
        }
        finally
        {
            _procesando = false;
            if (!_disposed && _estado == Paso.Libre) Completar(true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _solicitud?.TrySetResult(false);
        _solicitud = null;
        await _vida.CancelAsync();
        _vida.Dispose();
    }
}
