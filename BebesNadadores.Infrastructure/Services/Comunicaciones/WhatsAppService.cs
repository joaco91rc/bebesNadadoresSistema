using BebesNadadores.Application.Comunicaciones;
using System.Text;


namespace BebesNadadores.Infrastructure.Services.Comunicaciones;

public sealed class WhatsAppService
    : IWhatsAppService
{
   public string CrearUrl(
    string telefono,
    string mensaje)
{
    if (string.IsNullOrWhiteSpace(
        telefono))
    {
        throw new InvalidOperationException(
            "El responsable no tiene un número de WhatsApp cargado.");
    }


    if (string.IsNullOrWhiteSpace(
        mensaje))
    {
        throw new InvalidOperationException(
            "El mensaje de WhatsApp no puede estar vacío.");
    }


    var numero =
        NormalizarNumeroArgentina(
            telefono);


    if (string.IsNullOrWhiteSpace(
        numero))
    {
        throw new InvalidOperationException(
            "El número de WhatsApp no es válido.");
    }


    var mensajeCodificado =
        CodificarUtf8(
            mensaje.Trim());


    return
        $"https://web.whatsapp.com/send" +
        $"?phone={numero}" +
        $"&text={mensajeCodificado}";
}

    public string? CrearUrlChat(
        string? telefono)
    {
        if (string.IsNullOrWhiteSpace(
            telefono))
        {
            return null;
        }

        var numero =
            NormalizarNumeroArgentina(
                telefono);

        return string.IsNullOrWhiteSpace(numero)
            ? null
            : $"https://wa.me/{numero}";
    }


private static string CodificarUtf8(
    string texto)
{
    var bytes =
        Encoding.UTF8.GetBytes(
            texto);


    var sb =
        new StringBuilder();


    foreach (var b in bytes)
    {
        var c =
            (char)b;


        if (
            b >= (byte)'A' &&
            b <= (byte)'Z'

            ||

            b >= (byte)'a' &&
            b <= (byte)'z'

            ||

            b >= (byte)'0' &&
            b <= (byte)'9'

            ||

            c == '-'
            ||
            c == '_'
            ||
            c == '.'
            ||
            c == '~')
        {
            sb.Append(
                c);
        }
        else
        {
            sb.Append(
                '%');

            sb.Append(
                b.ToString("X2"));
        }
    }


    return sb.ToString();
}


    // =========================================================
    // NORMALIZAR NÚMERO
    // =========================================================

    /// <summary>
    /// Número internacional sin separadores para WhatsApp. Quita el 0 interurbano
    /// y el 15 de telefonía móvil argentina, únicamente donde corresponde.
    /// Los números locales sin característica quedan para revisión.
    /// </summary>
    public static string NormalizarNumeroArgentina(string? telefono)
    {
        if (string.IsNullOrWhiteSpace(telefono)) return string.Empty;
        var original = telefono.Trim();
        if (original.Any(c => !char.IsAsciiDigit(c) && !char.IsWhiteSpace(c)
            && c != '+' && c != '(' && c != ')' && c != '-' && c != '.'))
            return string.Empty;
        if (original.Skip(1).Contains('+')) return string.Empty;
        var numero = new string(original.Where(char.IsAsciiDigit).ToArray());
        var internacional = original.StartsWith("+") || numero.StartsWith("00");
        if (numero.StartsWith("00")) numero = numero[2..];

        if (internacional && !numero.StartsWith("54"))
            return numero.Length is >= 8 and <= 15 && numero[0] != '0'
                ? numero : string.Empty;

        if (numero.StartsWith("54"))
        {
            numero = numero[2..];
            if (numero.StartsWith("9")) numero = numero[1..];
        }
        if (numero.StartsWith("0")) numero = numero[1..];

        // Con código de área + número de abonado se esperan diez dígitos.
        // Si además trae el prefijo móvil local 15, son doce.
        // No quitar un 15 que forme parte de un número nacional ya completo.
        if (numero.Length == 12)
        {
            var candidatos = new List<string>();
            for (var largoArea = 2; largoArea <= 4; largoArea++)
            {
                var area = numero[..largoArea];
                if ((largoArea == 2 ? area == "11" : area[0] is '2' or '3')
                    && numero.Substring(largoArea, 2) == "15")
                    candidatos.Add(numero.Remove(largoArea, 2));
            }
            if (candidatos.Distinct().Count() != 1) return string.Empty;
            numero = candidatos[0];
        }
        if (numero.Length != 10 || !(numero.StartsWith("11") || numero[0] is '2' or '3'))
            return string.Empty;
        return "549" + numero;
    }

    // Conservar el dato original para poder revisarlo si falta la característica
    // o su formato es ambiguo. Nunca inventar un teléfono ni perder el existente.
    public static string NormalizarParaGuardar(string? telefono)
    {
        var numero = NormalizarNumeroArgentina(telefono);
        return numero.Length > 0 ? "+" + numero : telefono?.Trim() ?? string.Empty;
    }
}
