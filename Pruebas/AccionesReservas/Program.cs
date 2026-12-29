using BebesNadadores.Application.Inscripciones;
using BebesNadadores.Domain.Enums;

void Check(string nombre, bool ok)
{
    if (!ok) throw new Exception("Falló: " + nombre);
    Console.WriteLine("OK: " + nombre);
}

var hoy = new DateOnly(2026, 12, 29);
var inicio = new DateOnly(2027, 2, 1);
var pendiente = new ReservaVacanteItemDto(Guid.NewGuid(), Guid.NewGuid(), "Alumno de prueba", 2027,
    Guid.NewGuid(), "Turno", 40000m, EstadoReservaVacanteCiclo.Confirmada, DateTimeOffset.UtcNow, null);

ReservaVacanteItemDto Evaluar(ReservaVacanteItemDto reserva, DateOnly fecha,
    EstadoCicloLectivo ciclo = EstadoCicloLectivo.Publicado, bool activo = true, bool vigente = true) =>
    reserva with
    {
        MotivoNoCobrar = ReglasAccionesReservaVacante.MotivoNoCobrar(reserva.Estado,
            reserva.PagoId.HasValue, reserva.InscripcionId.HasValue, ciclo, fecha, inicio, activo, vigente),
        MotivoNoLiberar = ReglasAccionesReservaVacante.MotivoNoLiberar(reserva.Estado,
            reserva.PagoId.HasValue, reserva.InscripcionId.HasValue, ciclo, fecha, inicio)
    };

var impaga = Evaluar(pendiente, hoy);
Check("Reserva pendiente sin inscripción: admite cobro y baja", impaga.PuedeCobrar && impaga.PuedeLiberar);
var pagada = Evaluar(pendiente with { PagoId = Guid.NewGuid() }, hoy);
Check("Pagada: no permite doble cobro ni baja directa", !pagada.PuedeCobrar && !pagada.PuedeLiberar);
var anulada = Evaluar(pagada with { PagoId = null }, hoy);
Check("Tras anular pago: recupera ambas acciones y conserva la reserva", anulada.PuedeCobrar && anulada.PuedeLiberar && anulada.Id == pendiente.Id);
Check("Importe corregido $30.000", ImportesReservaVacante.Validar(30000m) == 30000m);
Check("Importe parcial ingreso nuevo", ImportesReservaVacante.Validar(70000m) == 70000m);
Check("Importe con centavos", ImportesReservaVacante.Validar(30000.25m) == 30000.25m);
foreach (var importe in new[] { 0m, -1m, 30000.001m })
{
    bool rechazado = false;
    try { ImportesReservaVacante.Validar(importe); }
    catch (InvalidOperationException) { rechazado = true; }
    Check("Importe inválido rechazado: " + importe, rechazado);
}
var asociada = Evaluar(pendiente with { InscripcionId = Guid.NewGuid() }, hoy);
Check("Inscripción asociada impaga: permite cobro, no libera desde reserva", asociada.PuedeCobrar && !asociada.PuedeLiberar);
var cancelada = Evaluar(pendiente with { Estado = EstadoReservaVacanteCiclo.Cancelada }, hoy);
Check("Reserva cancelada: sin acciones", !cancelada.PuedeCobrar && !cancelada.PuedeLiberar);
var comenzado = Evaluar(pendiente, inicio);
Check("Ciclo comenzado sin inscripción: no admite acciones", !comenzado.PuedeCobrar && !comenzado.PuedeLiberar);
var asociadaComenzada = Evaluar(asociada, inicio);
Check("Ciclo empezado con inscripción: cobro permitido, baja por inscripción", asociadaComenzada.PuedeCobrar && !asociadaComenzada.PuedeLiberar);
var cerrado = Evaluar(pendiente, hoy, EstadoCicloLectivo.Cerrado);
Check("Ciclo cerrado: bloqueado", !cerrado.PuedeCobrar && !cerrado.PuedeLiberar);
var inactivo = Evaluar(pendiente, hoy, activo: false);
Check("Alumno inactivo: admite liberar lugar pero no cobrar", !inactivo.PuedeCobrar && inactivo.PuedeLiberar);
var turnoInvalido = Evaluar(pendiente, hoy, vigente: false);
Check("Turno no vigente: admite liberar lugar pero no cobrar", !turnoInvalido.PuedeCobrar && turnoInvalido.PuedeLiberar);
