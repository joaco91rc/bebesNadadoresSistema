using BebesNadadores.Web.Services.Facturas;

var alumno = Guid.NewGuid();
var hermano = Guid.NewGuid();
var fecha = new DateOnly(2026, 12, 5);
PagoConciliacionFactura P(Guid bebe, decimal importe, DateOnly dia, bool reserva = false,
    bool anulado = false, string? usado = null, bool vinculado = false) =>
    new(Guid.NewGuid(), bebe, "Alumno de prueba", dia, importe, "Transferencia", anulado,
        reserva ? "Reserva 2027" : null, reserva ? "" : "12/2026", usado, vinculado);
void Check(string nombre, bool ok)
{
    if (!ok) throw new Exception("Falló: " + nombre);
    Console.WriteLine("OK: " + nombre);
}

var cuota = P(alumno, 120000, fecha);
var reserva = P(alumno, 40000, fecha.AddDays(21), true);
var previa = P(alumno, 120000, fecha.AddMonths(-1));
var historial = new[] { cuota, reserva, previa };
var alumnos = new[] { alumno };
Check("Reserva posterior a factura, dentro del mes",
    ConciliacionManualFactura.Sugerir(historial, fecha, 40000, alumnos).SequenceEqual(new[] { reserva.Id }));
Check("Cuota más reserva, sin usar cuota de noviembre",
    ConciliacionManualFactura.Sugerir(historial, fecha, 160000, alumnos).ToHashSet().SetEquals(new[] { cuota.Id, reserva.Id }));
Check("Guardar cuota más reserva", ConciliacionManualFactura.Validar(new[] { cuota, reserva }, 160000, alumnos) is null);
Check("Guardar fecha posterior en otro mes (explícita)", ConciliacionManualFactura.Validar(new[] { reserva with { Fecha = fecha.AddMonths(1) } }, 40000, alumnos) is null);
Check("Importe insuficiente", ConciliacionManualFactura.Validar(new[] { cuota }, 160000, alumnos) != null);
Check("Importe excedido", ConciliacionManualFactura.Validar(historial, 160000, alumnos) != null);
Check("No inventar segundo pago", ConciliacionManualFactura.Sugerir(new[] { reserva }, fecha, 80000, alumnos).Count == 0);
var usada = cuota with { UsadoEn = "011 00008-00000216" };
Check("No usar pago conciliado en otra factura", ConciliacionManualFactura.Validar(new[] { usada, reserva }, 160000, alumnos) != null);
Check("No sugerir pago conciliado en otra factura", ConciliacionManualFactura.Sugerir(new[] { usada, reserva }, fecha, 160000, alumnos).Count == 0);
Check("Pago anulado", ConciliacionManualFactura.Validar(new[] { reserva with { Anulado = true } }, 40000, alumnos) != null);
Check("No sugerir anulado", ConciliacionManualFactura.Sugerir(new[] { reserva with { Anulado = true } }, fecha, 40000, alumnos).Count == 0);
Check("No duplicar pago", ConciliacionManualFactura.Validar(new[] { reserva, reserva }, 80000, alumnos) != null);
Check("No elegir coincidencia ambigua", ConciliacionManualFactura.Sugerir(new[] { reserva, P(alumno, 40000, fecha) }, fecha, 40000, alumnos).Count == 0);
Check("Permitir corregir pago de misma factura", ConciliacionManualFactura.Validar(new[] { reserva with { Vinculado = true } }, 40000, alumnos) is null);
var pagoHermano = P(hermano, 40000, fecha, true);
Check("No incluir un hermano no asociado", ConciliacionManualFactura.Validar(new[] { reserva, pagoHermano }, 80000, alumnos) != null);
Check("Ambos hermanos asociados", ConciliacionManualFactura.Validar(new[] { reserva, pagoHermano }, 80000, new[] { alumno, hermano }) is null);
Check("No dejar alumno asociado sin pago", ConciliacionManualFactura.Validar(new[] { reserva }, 40000, new[] { alumno, hermano }) != null);
Check("Centavos exactos", ConciliacionManualFactura.Validar(new[] { P(alumno, 30000.12m, fecha), P(alumno, 9999.88m, fecha) }, 40000, alumnos) is null);
Check("Vacío", ConciliacionManualFactura.Validar(Array.Empty<PagoConciliacionFactura>(), 40000, alumnos) != null);

// Factura compartida con descuento adicional real y documentado.
var pagoA = P(alumno, 120000, fecha);
var pagoB = P(hermano, 120000, fecha);
var grupo = new[] { alumno, hermano };
var ambos = new[] { pagoA, pagoB };
Check("Descuento extra aplicado a dos hermanos", ConciliacionManualFactura.Validar(ambos, 220000, grupo, 20000, "Descuento especial autorizado") is null);
Check("Sin descuento no se acepta diferencia", ConciliacionManualFactura.Validar(ambos, 220000, grupo) != null);
Check("Descuento con motivo obligatorio", ConciliacionManualFactura.Validar(ambos, 220000, grupo, 20000, " ") != null);
Check("Descuento negativo rechazado", ConciliacionManualFactura.Validar(ambos, 250000, grupo, -10000, "Motivo") != null);
Check("Descuento mayor al total rechazado", ConciliacionManualFactura.Validar(ambos, 20000, grupo, 250000, "Motivo") != null);
Check("Descuento no oculta pago insuficiente", ConciliacionManualFactura.Validar(ambos, 250000, grupo, 10000, "Motivo") != null);
Check("Descuento con más de dos decimales rechazado", ConciliacionManualFactura.Validar(ambos, 220000, grupo, 20000.001m, "Motivo") != null);
Check("Descuento no habilita alumnos ajenos", ConciliacionManualFactura.Validar(ambos, 220000, alumnos, 20000, "Motivo") != null);
Check("Descuento no habilita pago de otro comprobante", ConciliacionManualFactura.Validar(new[] { pagoA, pagoB with { UsadoEn="Otra factura" } }, 220000, grupo, 20000, "Motivo") != null);
Check("Sugerencia ignora candidatos no marcados", ConciliacionManualFactura.Sugerir(new[] { pagoA, pagoB }, fecha, 120000, alumnos).SequenceEqual(new[] { pagoA.Id }));
Check("Ejemplo video: 280 mil menos 80 mil", ConciliacionManualFactura.Validar(new[] { pagoA, pagoB, P(hermano,40000,fecha,true) }, 200000, grupo, 80000, "Descuento verificado") is null);
Check("Factura mayor a pagos: ajuste por descuento sumado", ConciliacionManualFactura.Validar(ambos, 260000, grupo, 20000, "Descuento documentado", true) is null);
Check("Sumar no permite usar el sentido opuesto", ConciliacionManualFactura.Validar(ambos, 220000, grupo, 20000, "Motivo", true) != null);
Check("Restar no permite usar el sentido opuesto", ConciliacionManualFactura.Validar(ambos, 260000, grupo, 20000, "Motivo", false) != null);
Check("Sumar también exige motivo", ConciliacionManualFactura.Validar(ambos, 260000, grupo, 20000, null, true) != null);
Check("Sumar nunca sustituye pagos", ConciliacionManualFactura.Validar(Array.Empty<PagoConciliacionFactura>(), 80000, grupo, 80000, "Motivo", true) != null);
