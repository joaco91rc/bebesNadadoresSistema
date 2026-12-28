using BebesNadadores.Web.Services.Facturas;

void Verificar(string resultado, string esperado)
{
    if (!resultado.Contains(esperado, StringComparison.OrdinalIgnoreCase))
        throw new Exception($"Se esperaba '{esperado}', se obtuvo '{resultado}'");
}
Verificar(DiagnosticoEnvioFactura.Describir(null,null,null,null),"sin proporcionar el motivo");
Verificar(DiagnosticoEnvioFactura.Describir("PDF faltante o inválido",null,"preparacion","42"),"archivos PDF");
Verificar(DiagnosticoEnvioFactura.Describir("Recipient rejected","550","envio","42"),"Código SMTP: 550");
Verificar(DiagnosticoEnvioFactura.Describir("Authentication failed","535","envio",null),"autenticación");
Verificar(DiagnosticoEnvioFactura.Describir("timeout","ETIMEDOUT","envio",null),"incierto");
Verificar(DiagnosticoEnvioFactura.Describir("Too many requests","429","envio",null),"límite de envíos");
Verificar(DiagnosticoEnvioFactura.Describir("unexpected error",null,null,"123"),"Ejecución de n8n #123");
var privado=DiagnosticoEnvioFactura.Describir("token secreto, prueba@example.org",null,"otro","payload sensible");
if(privado.Contains("secreto") || privado.Contains("example.org") || privado.Contains("payload sensible"))
    throw new Exception("Se filtró un detalle sensible.");
Console.WriteLine("Pruebas de diagnóstico correctas.");
