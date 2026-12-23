using BebesNadadores.Application.Inscripciones;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Infrastructure.Services.Comunicaciones;

void Verificar(bool condicion, string caso)
{
    if (!condicion) throw new Exception("FALLÓ: " + caso);
    Console.WriteLine("OK: " + caso);
}
var whatsapp = new WhatsAppService();
foreach (var numero in new[] { "2215551234", "0221 15 555-1234", "221155551234",
    "+54 221 15 555-1234", "0054 9 221 5551234", "+54 9 221 15 555-1234", "+5492215551234" })
    Verificar(whatsapp.CrearUrlChat(numero) == "https://wa.me/5492215551234", numero);
Verificar(whatsapp.CrearUrlChat("011 15 5555-1234") == "https://wa.me/5491155551234", "Buenos Aires");
Verificar(whatsapp.CrearUrlChat("02244 15 555123") == "https://wa.me/5492244555123", "Característica de cuatro dígitos");
Verificar(whatsapp.CrearUrlChat("2211551234") == "https://wa.me/5492211551234", "Conservar 15 como parte del abonado");
Verificar(whatsapp.CrearUrlChat("+1 202 555 0123") == "https://wa.me/12025550123", "Internacional explícito");
Verificar(whatsapp.CrearUrlChat("15 5551234") is null, "Sin código de área");
Verificar(whatsapp.CrearUrlChat("2215551234 interno 5") is null, "No concatenar extensiones");
Verificar(WhatsAppService.NormalizarParaGuardar("15 5551234") == "15 5551234", "Conservar dato ambiguo");
Verificar(whatsapp.CrearUrl("0221 15 555-1234", "Hola bebé").Contains("phone=5492215551234&text=Hola%20beb%C3%A9"), "Enlace con texto UTF-8");
Verificar(ImportesReservaVacante.CalcularIngreso(140000m, null, null) == 140000m, "Tarifa completa");
Verificar(ImportesReservaVacante.CalcularIngreso(140000m, TipoDescuento.MontoFijo, 10000m) == 130000m, "Monto fijo");
Verificar(ImportesReservaVacante.CalcularIngreso(150000m, TipoDescuento.Porcentaje, 10m) == 135000m, "Porcentaje con tarifa diferente");
foreach (var (tipo, valor) in new[] { (TipoDescuento.MontoFijo, 140000m), (TipoDescuento.Porcentaje, 100m), (TipoDescuento.MontoFijo, -1m) })
{
    bool rechazo = false;
    try { ImportesReservaVacante.CalcularIngreso(140000m, tipo, valor); }
    catch (InvalidOperationException) { rechazo = true; }
    Verificar(rechazo, "Rechazo de descuento inválido");
}
