using System.Text.RegularExpressions;

namespace BebesNadadores.Web.Services.Facturas;

// Traducir códigos y causas de n8n a mensajes operativos.
// Nunca persistir el payload del proveedor (puede contener correo, credenciales o PDF).
public static class DiagnosticoEnvioFactura
{
    public static string Describir(string? motivo, string? codigo, string? etapa, string? ejecucion)
    {
        static string Acotar(string? texto) => (texto ?? "")[..Math.Min(texto?.Length ?? 0, 2000)];
        var dato = (Acotar(codigo) + " " + Acotar(motivo)).ToLowerInvariant();
        var smtp = Regex.Match(dato, @"(?<!\d)(421|450|451|452|535|550|551|552|553|554)(?!\d)").Value;
        var http = Regex.Match(Acotar(codigo), @"^(400|401|403|429|500|502|503|504)$").Value;
        string detalle;
        if (dato.Contains("documentación fiscal incompleta") || dato.Contains("documentacion fiscal incompleta"))
            detalle = "La documentación fiscal entregada a n8n está incompleta.";
        else if (dato.Contains("pdf faltante o inválido") || dato.Contains("pdf faltante o invalido"))
            detalle = "Uno de los archivos PDF está ausente o no es válido.";
        else if (smtp == "535" || http is "401" or "403" || dato.Contains("authentication") || dato.Contains("eauth"))
            detalle = "El proveedor de correo rechazó la autenticación o autorización. Revisá las credenciales en n8n.";
        else if (smtp == "552" || dato.Contains("message too large") || dato.Contains("size limit"))
            detalle = "El proveedor informó un límite de tamaño o almacenamiento. Revisá el tamaño de los adjuntos y el mensaje original.";
        else if (smtp is "550" or "551" or "553" || dato.Contains("recipient rejected") || dato.Contains("invalid recipient") || dato.Contains("user unknown"))
            detalle = "El servidor rechazó el destinatario o remitente. Revisá la dirección y el mensaje del proveedor.";
        else if (smtp == "554")
            detalle = "El servidor rechazó el correo por su política o contenido. Revisá el mensaje del proveedor.";
        else if (http == "429" || dato.Contains("rate limit") || dato.Contains("too many requests") || dato.Contains("quota"))
            detalle = "El proveedor informó un límite de envíos o cuota.";
        else if (smtp is "421" or "450" or "451" or "452" || http is "500" or "502" or "503" or "504")
            detalle = "El proveedor informó un fallo temporal o indisponibilidad.";
        else if (dato.Contains("timeout") || dato.Contains("timed out") || dato.Contains("etimedout") || dato.Contains("econnreset"))
            detalle = "Se agotó el tiempo de espera o se interrumpió la conexión. El resultado del envío podría ser incierto.";
        else if (dato.Contains("econnrefused") || dato.Contains("enotfound") || dato.Contains("eai_again") || dato.Contains("certificate"))
            detalle = "No se pudo establecer la conexión con el proveedor. Revisá la configuración de red y correo.";
        else if (string.IsNullOrWhiteSpace(dato))
            detalle = "n8n informó un fallo sin proporcionar el motivo. Revisá la ejecución del workflow.";
        else
            detalle = "n8n informó un error no clasificado. Consultá el mensaje original en la ejecución del workflow.";

        // Sólo códigos conocidos y un identificador numérico de ejecución; no devolver datos libres.
        if (smtp.Length > 0) detalle += $" Código SMTP: {smtp}.";
        if (http.Length > 0) detalle += $" Código HTTP: {http}.";
        var prefijo = etapa switch
        {
            "preparacion" => "Preparación del correo: ",
            "envio" => "Envío del correo: ",
            _ => ""
        };
        if (ejecucion != null && Regex.IsMatch(ejecucion, @"\A[0-9]{1,20}\z"))
            detalle += $" Ejecución de n8n #{ejecucion}.";
        return prefijo + detalle;
    }
}
