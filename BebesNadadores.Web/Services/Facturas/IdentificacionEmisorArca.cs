using System.Text.RegularExpressions;

namespace BebesNadadores.Web.Services.Facturas;

public static class IdentificacionEmisorArca
{
    private const string Patron = @"\b(?:CUIT|CUIL)\s*[:\-]?\s*(\d{2}-?\d{8}-?\d)(?![\d-])";

    public static string Resolver(string nombre, string titulo)
    {
        var delNombre = Extraer(Path.GetFileNameWithoutExtension(nombre));
        var delTitulo = Extraer(titulo);
        if (delNombre.Length > 0 && delTitulo.Length > 0 && delNombre != delTitulo)
            throw new InvalidDataException("El CUIT emisor del nombre del archivo no coincide con el título interno del listado ARCA.");
        return delNombre.Length > 0 ? delNombre : delTitulo;
    }

    private static string Extraer(string texto)
    {
        var documentos = Regex.Matches(texto, Patron, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Cast<Match>().Select(m => m.Groups[1].Value.Replace("-", ""))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (documentos.Length > 1)
            throw new InvalidDataException("El nombre o título del listado contiene varios CUIT emisores distintos.");
        return documentos.SingleOrDefault() ?? "";
    }
}
