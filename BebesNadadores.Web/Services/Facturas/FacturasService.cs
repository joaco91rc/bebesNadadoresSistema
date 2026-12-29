using System.Globalization;
using System.Net.Mail;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using BebesNadadores.Infrastructure.Persistence;
using BebesNadadores.Web.Services.Comprobantes;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig;
using ClosedXML.Excel;
using Microsoft.VisualBasic.FileIO;

namespace BebesNadadores.Web.Services.Facturas;

public sealed record DatosFactura(string Emisor, int Tipo, int Punto, long Numero, string Receptor, DateOnly Fecha, decimal Importe, string Cae);
public sealed class FacturaFila
{
    public Guid Id {get;set;}
    public string Emisor {get;set;} = "";
    public int Tipo {get;set;}
    public int Punto {get;set;}
    public long Numero {get;set;}
    public string Receptor {get;set;} = "";
    public DateOnly Fecha {get;set;}
    public decimal Importe {get;set;}
    public string Cae {get;set;} = "";
    public string Estado {get;set;} = "";
    public string? MotivoEstado {get;set;}
    public bool TienePagosConciliados {get;set;}
    public decimal DescuentoConciliacion {get;set;}
    public bool DescuentoConciliacionSuma {get;set;}
    public string? MotivoDescuentoConciliacion {get;set;}
    public Guid? DescuentoConciliacionUsuarioId {get;set;}
    public DateTimeOffset? DescuentoConciliacionUtc {get;set;}
    public Guid? ResponsableId {get;set;}
    public Guid? IdentidadBebeId {get;set;}
    public Guid? BebeId {get;set;}
    [System.ComponentModel.DataAnnotations.Schema.NotMapped] public List<FacturaAlumnoVinculo> Alumnos {get;set;}=[];
    [System.ComponentModel.DataAnnotations.Schema.NotMapped] public bool Vinculada => !string.IsNullOrWhiteSpace(Destinatario) && (ResponsableId!=null || IdentidadBebeId!=null);
    public string? Destinatario {get;set;}
    public string? ResponsableNombre {get;set;}
    public DateTimeOffset? EnviadoUtc {get;set;}
    public bool Contrastada {get;set;}
    [System.ComponentModel.DataAnnotations.Schema.NotMapped] public string Comprobante => $"{Tipo:000} {Punto:00000}-{Numero:00000000}";
}
public sealed record AlumnoFiscal(Guid Id,string Nombre,bool Activo);
public sealed record ResumenFiscalAlumno(Guid Id,string Nombre,bool Activo,List<IdentidadBebeFiscal> Identidades);
public sealed class FacturaAlumnoVinculo
{
    public Guid FacturaId {get;set;}
    public Guid BebeId {get;set;}
    public string Nombre {get;set;}="";
}
public sealed class IdentidadBebeFiscal
{
    public Guid Id {get;set;}
    public Guid BebeId {get;set;}
    public string Documento {get;set;}="";
    [System.ComponentModel.DataAnnotations.Schema.NotMapped] public string TipoDocumento {get;set;}="";
    public string Titular {get;set;}="";
    public string Email {get;set;}="";
    public bool Principal {get;set;}
    public bool Autorizado {get;set;}
    public Guid? ResponsableId {get;set;}
    public bool DestinoAutorizado {get;set;}
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool ListoParaFacturar => DestinoAutorizado && MailAddress.TryCreate(Email,out var direccion) && string.Equals(direccion.Address,Email.Trim(),StringComparison.OrdinalIgnoreCase);
}
public sealed record ResponsableFiscalLegajo(Guid Id,string Nombre,string Email,string Relacion,bool Activo,bool AutorizaComunicaciones,bool Principal);
public sealed record ContactoFiscal(Guid Id,string Nombre,string Documento,string Email);
// En ARCA el emisor puede figurar solamente en el encabezado del libro.
public sealed record FilaArca(DateOnly Fecha,string Emisor,string Receptor,string Numero,decimal Importe,
    int Tipo=0,int Punto=0,string Cae="");
public sealed record VistaPreviaArca(string Comprobante,string Emisor,string Receptor,decimal Importe,string Alumnos,string Situacion);
public sealed class FacturaCuentaFiscal
{
    public Guid FacturaId {get;set;}
    public Guid? PagoId {get;set;}
    public int Tipo {get;set;}
    public int Punto {get;set;}
    public long Numero {get;set;}
    public DateOnly Fecha {get;set;}
    public decimal Importe {get;set;}
    public string Estado {get;set;}="";
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string Comprobante => $"{Tipo:000} {Punto:00000}-{Numero:00000000}";
}

public sealed record AdjuntoComprobanteFactura(string Archivo, string PdfBase64);
public sealed record TrabajoFactura(Guid Id,string Destinatario,string Asunto,string Archivo,string PdfBase64,
    string Comprobante, string FechaEmision, string ImporteTexto, List<AdjuntoComprobanteFactura> ComprobantesPago);
public sealed class FacturasService(IDbContextFactory<AppDbContext> factory,IConfiguration config,ConfiguracionFiscalService configuracionFiscal,
    ComprobantePagoService comprobantesPago, ILogger<FacturasService> logger)
{
    private static readonly CultureInfo Ar = CultureInfo.GetCultureInfo("es-AR");
    public bool Habilitado => config.GetValue("Automatizaciones:Habilitadas",false) && config.GetValue("Facturas:HabilitarEnvios",false);
    public async Task<bool> EnviosHabilitadosAsync()
    {
        if(!Habilitado)return false;
        await using var db=await factory.CreateDbContextAsync();
        return await EnviosHabilitadosAsync(db);
    }
    private async Task<bool> EnviosHabilitadosAsync(AppDbContext db)
    {
        if(!Habilitado)return false;
        return await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS(SELECT 1 FROM "ConfiguracionComunicaciones" WHERE "Tipo"='facturas' AND "Habilitada") AS "Value"
            """).SingleAsync();
    }
    static string Digitos(string? s) => Regex.Replace(s ?? "", @"\D", "");
    static string Valor(string texto,string patron)
    {
        var m=Regex.Match(texto,patron,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        if(!m.Success) throw new InvalidDataException("No se reconocieron todos los datos fiscales del PDF.");
        return m.Groups[1].Value;
    }
    static decimal Importe(string s) => decimal.Parse(s.Trim().Replace("$", "").Trim(), NumberStyles.Number,Ar);
    static string? DniPersonal(string doc)
    {
        if(doc.Length!=11 || !new[]{"20","23","24","27"}.Contains(doc[..2]))return null;
        int[] pesos=[5,4,3,2,7,6,5,4,3,2];
        int resto=11-Enumerable.Range(0,10).Sum(i=>(doc[i]-'0')*pesos[i])%11;
        if(resto==11)resto=0;
        if(resto!=doc[10]-'0')return null;
        return doc.Substring(2,8).TrimStart('0');
    }
    public static DatosFactura LeerPdf(byte[] bytes)
    {
        using var doc=PdfDocument.Open(bytes);
        if(doc.NumberOfPages<1 || doc.NumberOfPages>60) throw new InvalidDataException("Cantidad de páginas no admitida.");
        DatosFactura? resultado=null;
        foreach(var page in doc.GetPages())
        {
            // Reconstruir filas por coordenadas, no por orden interno de los objetos PDF.
            var palabras=page.GetWords().OrderByDescending(w=>w.BoundingBox.Bottom).ToArray();
            var filas=new List<List<UglyToad.PdfPig.Content.Word>>();
            foreach(var w in palabras)
            {
                var fila=filas.LastOrDefault();
                if(fila==null || Math.Abs(fila[0].BoundingBox.Bottom-w.BoundingBox.Bottom)>3) {fila=[];filas.Add(fila);}
                fila.Add(w);
            }
            var texto=string.Join("\n",filas.Select(f=>string.Join(" ",f.OrderBy(w=>w.BoundingBox.Left).Select(w=>w.Text))));
            if(!Regex.IsMatch(texto,@"\bFACTURA\b",RegexOptions.IgnoreCase)) throw new InvalidDataException("Solo se admiten facturas; revisar otros comprobantes manualmente.");
            var tipo=int.Parse(Valor(texto,@"COD\.?\s*0*(\d+)"));
            if(tipo is not (1 or 6 or 11)) throw new InvalidDataException("Tipo de factura no admitido.");
            var docs=Regex.Matches(texto,@"(?:CUIT|CUIL|DNI)\s*:\s*([\d-]{7,13})",RegexOptions.IgnoreCase).Select(m=>Digitos(m.Groups[1].Value)).ToArray();
            if(docs.Length!=2 || docs[0].Length!=11 || docs[1].Length is not (7 or 8 or 11)) throw new InvalidDataException("No se identificó inequívocamente el documento receptor.");
            var datos=new DatosFactura(docs[0],tipo,int.Parse(Valor(texto,@"Punto\s+de\s+Venta\s*:\s*(\d+)")),long.Parse(Valor(texto,@"Comp\.\s*Nro\s*:\s*(\d+)")),docs[1],DateOnly.ParseExact(Valor(texto,@"Fecha\s+de\s+Emisi[oó]n\s*:\s*(\d{2}/\d{2}/\d{4})"),"dd/MM/yyyy",Ar),Importe(Valor(texto,@"Importe\s+Total\s*:\s*\$?\s*([\d.,]+)")),Valor(texto,@"CAE\s*N[°ºo]\s*:\s*(\d{14})"));
            if(resultado!=null && resultado!=datos) throw new InvalidDataException("El PDF contiene páginas de comprobantes distintos o no coincidentes.");
            resultado=datos;
        }
        return resultado!;
    }
    static string Normal(string s)=>new string(s.Normalize(System.Text.NormalizationForm.FormD).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    private static bool EsCabeceraArca(string[] fila)
    {
        var cols = fila.Select(Normal).ToHashSet();
        return cols.Overlaps(new[] { "fecha", "fechaemision", "fechadeemision" })
            && cols.Overlaps(new[] { "importe", "importetotal", "total", "imptotal" })
            && cols.Overlaps(new[] { "nrodocreceptor", "nrodocumentoreceptor", "numerodocumentoreceptor", "documentoreceptor", "cuitreceptor", "cuilreceptor", "cuitcuilreceptor" })
            && cols.Overlaps(new[] { "nrocomprobante", "numerocomprobante", "comprobante", "nrodecomprobante", "nrocomprobantedesde", "numerocomprobantedesde", "numerodesde" });
    }
    public static List<FilaArca> LeerListado(byte[] bytes,string nombre)
    {
        var filas=new List<string[]>();
        if(nombre.EndsWith(".xlsx",StringComparison.OrdinalIgnoreCase))
        {
            using var libro=new XLWorkbook(new MemoryStream(bytes));
            var hoja=libro.Worksheet(1);
            var ult= Math.Min(100,hoja.LastColumnUsed()?.ColumnNumber()??1);
            foreach(var r in hoja.RowsUsed().Take(10016))
                filas.Add(r.Cells(1,ult).Select(c=>c.TryGetValue<DateTime>(out var d)&&c.DataType==XLDataType.DateTime
                    ?d.ToString("dd/MM/yyyy",Ar)
                    : c.DataType == XLDataType.Number ? c.GetDouble().ToString("0.################", Ar)
                    : c.GetFormattedString(Ar)).ToArray());
        }
        else if(nombre.EndsWith(".csv",StringComparison.OrdinalIgnoreCase))
        {
            string contenido;
            // StreamReader detecta BOM UTF-8 y UTF-16. ARCA también puede exportar CSV
            // ANSI; usar Latin1 sólo si UTF-8 estricto no es válido.
            try
            {
                using var reader = new StreamReader(new MemoryStream(bytes), new System.Text.UTF8Encoding(false, true), true);
                contenido = reader.ReadToEnd();
            }
            catch (System.Text.DecoderFallbackException)
            {
                contenido = System.Text.Encoding.Latin1.GetString(bytes);
            }
            contenido = contenido.TrimStart('\uFEFF');
            // El título de ARCA suele ocupar una sola celda: no deducir el separador
            // a partir de la primera línea. Parsear hasta encontrar la cabecera real.
            foreach (var separador in new[] { ";", ",", "\t" })
            {
                using var prueba = new TextFieldParser(new StringReader(contenido));
                prueba.SetDelimiters(separador); prueba.HasFieldsEnclosedInQuotes = true;
                var primeras = new List<string[]>();
                try
                {
                    while (!prueba.EndOfData && primeras.Count < 15)
                        primeras.Add(prueba.ReadFields() ?? []);
                }
                catch (MalformedLineException) { continue; }
                if (!primeras.Any(EsCabeceraArca)) continue;
                using var parser = new TextFieldParser(new StringReader(contenido));
                parser.SetDelimiters(separador); parser.HasFieldsEnclosedInQuotes = true;
                while (!parser.EndOfData && filas.Count < 10016)
                    filas.Add(parser.ReadFields() ?? []);
                break;
            }
            if (filas.Count == 0)
                throw new InvalidDataException("No se encontró la cabecera del CSV ARCA. Se admiten punto y coma, coma o tabulador.");
        }
        else throw new InvalidDataException("Seleccioná un Excel .xlsx o CSV de ARCA.");
        if(filas.Count>=10016)throw new InvalidDataException("El listado supera el límite de 10.000 comprobantes; dividilo en archivos menores.");
        // Identidad del lote: el nombre descargado de ARCA y el título interior
        // deben coincidir cuando ambos existen. No inferir el emisor del receptor.
        for(int h=0;h<Math.Min(15,filas.Count);h++)
        {
            var cols=filas[h].Select(Normal).ToArray();
            int Col(params string[] candidatos)=>Array.FindIndex(cols,x=>candidatos.Contains(x));
            int fecha=Col("fecha","fechaemision","fechadeemision"),emisor=Col("cuitemisor","cuitdelemisor");
            int receptor=Col("cuilreceptor","cuitreceptor","cuitcuilreceptor","nrodocreceptor","nrodocumentoreceptor","numerodocumentoreceptor","documentoreceptor");
            int numero=Col("nrocomprobante","numerocomprobante","comprobante","nrodecomprobante","nrocomprobantedesde","numerocomprobantedesde","numerodesde");
            int importe=Col("importe","importetotal","total","imptotal");
            int punto=Col("puntodeventa","ptoventa","puntoventa");
            int tipo=Col("tipo","tipocomprobante");
            int cae=Col("codautorizacion","codigoautorizacion","cae");
            int hasta=Col("numerohasta","nrocomprobantehasta");
            if(new[]{fecha,receptor,numero,importe}.Any(x=>x<0))continue;
            // Sólo el texto anterior a la cabecera puede ser título de emisor.
            var titulo=string.Join(" ", filas.Take(h).SelectMany(x=>x));
            var emisorPredeterminado=IdentificacionEmisorArca.Resolver(nombre,titulo);
            if(emisor<0 && emisorPredeterminado.Length!=11)
                throw new InvalidDataException("Falta el CUIT emisor. Conservá el nombre original de ARCA (Mis Comprobantes Emitidos - CUIT …), o la columna CUIT emisor.");
            var result=new List<FilaArca>();
            for(var indice = h+1; indice < filas.Count; indice++)
            {
                var r = filas[indice];
                if (!r.Any(x=>!string.IsNullOrWhiteSpace(x))) continue;
                try
                {
                int indiceMax=new[]{fecha,receptor,numero,importe,emisor,punto,tipo,cae,hasta}.Max();
                if(r.Length<=indiceMax)throw new InvalidDataException("Fila incompleta en el listado.");
                var doc=Digitos(r[receptor]);
                if(doc.Length is not (7 or 8 or 11))throw new InvalidDataException("Documento receptor incorrecto en el listado.");
                var numeroTexto=Digitos(r[numero]);
                if(!long.TryParse(numeroTexto,out var numeroValor))throw new InvalidDataException("Número de comprobante incorrecto.");
                if(hasta>=0 && Digitos(r[hasta])!=numeroTexto)
                    throw new InvalidDataException("Hay una fila con rango de comprobantes; exportá el listado individualizado.");
                int puntoValor=0,tipoValor=0;
                if(punto>=0 && !int.TryParse(Digitos(r[punto]),out puntoValor))throw new InvalidDataException("Punto de venta incorrecto.");
                if(tipo>=0)
                {
                    var m=Regex.Match(r[tipo],@"^\s*(\d+)");
                    if(!m.Success || !int.TryParse(m.Groups[1].Value,out tipoValor))throw new InvalidDataException("Tipo de comprobante incorrecto.");
                }
                var emisorValor=emisor>=0?Digitos(r[emisor]):emisorPredeterminado;
                if(!ConfiguracionFiscalService.CuitValido(emisorValor))throw new InvalidDataException("Falta un CUIT emisor válido en el listado.");
                if(emisorPredeterminado.Length>0 && emisorValor!=emisorPredeterminado)
                    throw new InvalidDataException("El CUIT emisor de una fila no coincide con el nombre o título del listado.");
                result.Add(new(DateOnly.Parse(r[fecha],Ar),emisorValor,doc,numeroValor.ToString(),
                    Importe(r[importe]),tipoValor,puntoValor,cae>=0?Digitos(r[cae]):""));
                }
                catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
                {
                    throw new InvalidDataException($"Fila {indice+1}: {ex.Message}", ex);
                }
            }
            if(result.Count > 10000) throw new InvalidDataException("El listado supera 10.000 comprobantes.");
            return result;
        }
        throw new InvalidDataException("No se reconoció el listado ARCA: requiere Fecha, documento receptor, número e importe total, y CUIT emisor en el nombre del archivo, título o columna.");
    }

    // Vista previa de solo lectura: el Excel no reemplaza los PDF fiscales ni crea pagos.
    public async Task<List<VistaPreviaArca>> PrevisualizarListadoAsync(List<FilaArca> listado)
    {
        await using var db=await factory.CreateDbContextAsync();
        var ajustes=await configuracionFiscal.ObtenerAsync(db);
        var noAutorizados=listado.Select(x=>x.Emisor).Distinct().Where(c=>!ConfiguracionFiscalService.EmisorAutorizado(ajustes,c)).ToArray();
        if(noAutorizados.Length>0)
            throw new InvalidDataException("CUIT emisores no autorizados: "+string.Join(", ",noAutorizados)+". Agregalos en Configuración > Facturación fiscal.");
        var documentos=listado.Select(x=>x.Receptor).Distinct().ToArray();
        var identidades=await db.Database.SqlQuery<IdentidadBebeFiscal>($"SELECT * FROM \"BebesIdentidadesFiscalesVigentes\" WHERE \"Documento\"=ANY({documentos})").ToListAsync();
        var byDoc=identidades.ToLookup(x=>x.Documento);
        var alumnos=await db.Bebes.AsNoTracking().Select(x=>new{x.Id,x.Nombre,x.Apellido}).ToListAsync();
        var nombres=alumnos.ToDictionary(x=>x.Id,x=>x.Nombre+" "+x.Apellido);
        return listado.Select(x=>
        {
            var candidatos=byDoc[x.Receptor].Select(y=>y.BebeId).Distinct().ToList();
            var estado=candidatos.Count switch
            {
                0=>"Sin documento fiscal registrado",
                1=>"Bebé identificado; falta PDF y conciliación del pago",
                _=>"Varios bebés: conciliar pagos antes de confirmar"
            };
            return new VistaPreviaArca($"{x.Tipo:000} {x.Punto:00000}-{x.Numero.PadLeft(8,'0')}",x.Emisor,x.Receptor,x.Importe,
                string.Join(", ",candidatos.Select(id=>nombres.GetValueOrDefault(id,"Legajo "+id.ToString("N")[..8]))),estado);
        }).ToList();
    }

    // Vínculos para mostrar el PDF fiscal junto al pago sin modificar movimientos contables.
    public async Task<List<FacturaCuentaFiscal>> FacturasCuentaAsync(Guid bebe)
    {
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.SqlQuery<FacturaCuentaFiscal>($"""
            SELECT f."Id" AS "FacturaId",fp."PagoId" AS "PagoId",f."Tipo",f."Punto",f."Numero",
                   f."Fecha",f."Importe",f."Estado"
            FROM "FacturasFiscalesBebes" fb
            JOIN "FacturasFiscales" f ON f."Id"=fb."FacturaId"
            LEFT JOIN "FacturasFiscalesPagos" fp ON fp."FacturaId"=f."Id"
                 AND EXISTS(SELECT 1 FROM "Pagos" p WHERE p."Id"=fp."PagoId" AND p."BebeId"={bebe})
            WHERE fb."BebeId"={bebe}
            ORDER BY f."Fecha" DESC,f."Numero" DESC
            """).ToListAsync();
    }

    public async Task<List<ContactoFiscal>> ContactosAsync()
    {
        await using var db=await factory.CreateDbContextAsync();
        var filas=await db.Responsables.AsNoTracking().Where(r=>r.Activo && r.Bebes.Any(b=>b.EsContactoPrincipal && b.AutorizaComunicaciones)).Select(r=>new {r.Id,r.Nombre,r.Apellido,r.Dni,r.Email}).ToListAsync();
        return filas.Where(r=>CorreoValido(r.Email)).Select(r=>new ContactoFiscal(r.Id,r.Apellido+", "+r.Nombre,Digitos(r.Dni),r.Email.Trim())).OrderBy(r=>r.Nombre).ToList();
    }
    static bool CorreoValido(string? email)=>MailAddress.TryCreate(email,out var a)&&string.Equals(a.Address,email?.Trim(),StringComparison.OrdinalIgnoreCase);
    public async Task<List<IdentidadBebeFiscal>> IdentidadesAsync(Guid bebe)
    {
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.SqlQuery<IdentidadBebeFiscal>($"SELECT * FROM \"BebesIdentidadesFiscalesVigentes\" WHERE \"BebeId\"={bebe}").ToListAsync();
    }
    public async Task<string?> NombreBebeAsync(Guid bebe)
    {
        await using var db=await factory.CreateDbContextAsync();
        return await db.Bebes.Where(b=>b.Id==bebe).Select(b=>b.Nombre+" "+b.Apellido).SingleOrDefaultAsync();
    }
    public async Task<List<ResumenFiscalAlumno>> ResumenAlumnosAsync()
    {
        await using var db=await factory.CreateDbContextAsync();
        var alumnos=await db.Bebes.AsNoTracking().OrderBy(b=>b.Apellido).ThenBy(b=>b.Nombre)
            .Select(b=>new AlumnoFiscal(b.Id,b.Apellido+", "+b.Nombre,b.Estado==BebesNadadores.Domain.Enums.EstadoBebe.Activo)).ToListAsync();
        var identidades=(await db.Database.SqlQueryRaw<IdentidadBebeFiscal>("SELECT * FROM \"BebesIdentidadesFiscalesVigentes\"").ToListAsync()).ToLookup(x=>x.BebeId);
        return alumnos.Select(a=>new ResumenFiscalAlumno(a.Id,a.Nombre,a.Activo,identidades[a.Id].OrderByDescending(x=>x.Principal).ThenBy(x=>x.Titular).ToList())).ToList();
    }
    public async Task<List<ResponsableFiscalLegajo>> ResponsablesLegajoAsync(Guid bebe)
    {
        await using var db=await factory.CreateDbContextAsync();
        var filas=await db.BebesResponsables.AsNoTracking().Where(x=>x.BebeId==bebe)
            .Select(x=>new {x.ResponsableId,x.Responsable.Nombre,x.Responsable.Apellido,x.Responsable.Email,x.Relacion,x.Responsable.Activo,x.AutorizaComunicaciones,x.EsContactoPrincipal}).ToListAsync();
        return filas.OrderByDescending(x=>x.EsContactoPrincipal).ThenBy(x=>x.Apellido).Select(x=>new ResponsableFiscalLegajo(x.ResponsableId,(x.Nombre+" "+x.Apellido).Trim(),x.Email??"",x.Relacion.ToString(),x.Activo,x.AutorizaComunicaciones,x.EsContactoPrincipal)).ToList();
    }
    public async Task<List<AlumnoFiscal>> HermanosAsync(Guid bebe,Guid? responsable=null)
    {
        await using var db=await factory.CreateDbContextAsync();
        return await db.Bebes.AsNoTracking().Where(b=>b.Id!=bebe && b.Responsables.Any(r=>(responsable==null||r.ResponsableId==responsable) && db.BebesResponsables.Any(o=>o.BebeId==bebe&&o.ResponsableId==r.ResponsableId)))
            .OrderBy(b=>b.Apellido).ThenBy(b=>b.Nombre).Select(b=>new AlumnoFiscal(b.Id,b.Apellido+", "+b.Nombre,b.Estado==BebesNadadores.Domain.Enums.EstadoBebe.Activo)).ToListAsync();
    }
    public async Task GuardarIdentidadAsync(IdentidadBebeFiscal x,IEnumerable<Guid>? copiarA=null)
    {
        var doc=DocumentoFiscalReceptor.SoloDigitos(x.Documento); var titular=x.Titular.Trim(); var email=x.Email.Trim();
        // Cada identidad fiscal es independiente: un auxiliar puede pertenecer a otro titular.
        // El tipo de documento se detecta por su longitud si no se indicó explícitamente.
        var tipo=string.IsNullOrWhiteSpace(x.TipoDocumento)?DocumentoFiscalReceptor.Tipo(doc):x.TipoDocumento;
        if(!DocumentoFiscalReceptor.Valido(doc,tipo))
            throw new InvalidOperationException(tipo=="DNI"
                ? "Ingresá un DNI válido de 7 u 8 dígitos."
                : "Ingresá un CUIL válido de 11 dígitos (con dígito verificador).");
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        // El titular del documento NO es necesariamente quien recibe el email.
        // El único destinatario de cada bebé es su contacto principal del legajo.
        if(x.ResponsableId is Guid responsable)
        {
            var fiscal=await db.BebesResponsables.AsNoTracking()
                .Where(r=>r.BebeId==x.BebeId && r.ResponsableId==responsable)
                .Select(r=>new {r.Responsable.Nombre,r.Responsable.Apellido,r.Responsable.Activo}).SingleOrDefaultAsync();
            if(fiscal==null && (x.Autorizado || x.Id==Guid.Empty ||
                !await db.Database.SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM \"BebesIdentidadesFiscales\" WHERE \"Id\"={x.Id} AND \"BebeId\"={x.BebeId} AND \"ResponsableId\"={responsable}) AS \"Value\"").SingleAsync()))
                throw new InvalidOperationException("El titular fiscal seleccionado ya no pertenece al legajo.");
            if(x.Autorizado && fiscal is { Activo: false })
                throw new InvalidOperationException("El titular fiscal debe estar activo en el legajo para autorizar documentos.");
            titular=""; // El nombre del titular fiscal se consulta desde el legajo.
        }
        else if(titular.Length==0||titular.Length>200)
            throw new InvalidOperationException("Ingresá el nombre del titular fiscal externo.");

        // El correo fiscal almacenado deja de utilizarse como destino.
        email="";
        if(x.Autorizado)
            await ValidarContactoPrincipalAsync(db,x.BebeId);
        if(x.Principal)await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"BebesIdentidadesFiscales\" SET \"Principal\"=false WHERE \"BebeId\"={x.BebeId}");
        if(x.Id==Guid.Empty)
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"BebesIdentidadesFiscales\" (\"Id\",\"BebeId\",\"Documento\",\"Titular\",\"Email\",\"Principal\",\"Autorizado\",\"ResponsableId\") VALUES ({Guid.NewGuid()},{x.BebeId},{doc},{titular},{email},{x.Principal},{x.Autorizado},{x.ResponsableId})");
        else if(await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"BebesIdentidadesFiscales\" SET \"Titular\"={titular},\"Email\"={email},\"Principal\"={x.Principal},\"Autorizado\"={x.Autorizado},\"ResponsableId\"={x.ResponsableId} WHERE \"Id\"={x.Id} AND \"BebeId\"={x.BebeId} AND \"Documento\"={doc}")!=1)throw new InvalidOperationException("El documento no se puede cambiar; desautorizalo y agregá otro.");
        foreach(var hermano in (copiarA??Array.Empty<Guid>()).Distinct().Where(id=>id!=x.BebeId))
        {
            if(!await db.BebesResponsables.AnyAsync(r=>r.BebeId==hermano && (x.ResponsableId==null||r.ResponsableId==x.ResponsableId) && db.BebesResponsables.Any(o=>o.BebeId==x.BebeId&&o.ResponsableId==r.ResponsableId)))
                throw new InvalidOperationException("El alumno seleccionado no comparte el responsable requerido con este legajo.");
            if(x.Autorizado)
                await ValidarContactoPrincipalAsync(db,hermano);
            // No sobrescribir datos ni autorizaciones preexistentes en el hermano.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "BebesIdentidadesFiscales" ("Id","BebeId","Documento","Titular","Email","Principal","Autorizado","ResponsableId")
                VALUES ({Guid.NewGuid()},{hermano},{doc},{titular},{email},
                    {x.Principal} AND NOT EXISTS (SELECT 1 FROM "BebesIdentidadesFiscales" WHERE "BebeId"={hermano} AND "Principal"),{x.Autorizado},{x.ResponsableId})
                ON CONFLICT ("BebeId","Documento") DO NOTHING
                """);
        }
        await tx.CommitAsync();
    }
    private static async Task<string> ValidarContactoPrincipalAsync(AppDbContext db,Guid bebe)
    {
        var principales=await db.BebesResponsables.AsNoTracking()
            .Where(r=>r.BebeId==bebe && r.EsContactoPrincipal)
            .Select(r=>new {r.Responsable.Email,r.Responsable.Activo,r.AutorizaComunicaciones})
            .ToListAsync();
        if(principales.Count!=1)
            throw new InvalidOperationException("El alumno debe tener exactamente un contacto principal en su legajo.");
        var p=principales[0];
        if(!p.Activo || !p.AutorizaComunicaciones || !CorreoValido(p.Email))
            throw new InvalidOperationException("El contacto principal del alumno debe estar activo, autorizar comunicaciones y tener un correo válido. Completá su ficha antes de autorizar el documento fiscal.");
        return p.Email.Trim();
    }
    private static Task<List<IdentidadBebeFiscal>> CoincidenciasBebeAsync(AppDbContext db,string doc)
        => db.Database.SqlQuery<IdentidadBebeFiscal>($"SELECT * FROM \"BebesIdentidadesFiscalesVigentes\" WHERE \"Documento\"={doc}").ToListAsync();
    private static bool DestinosCoincidentes(List<IdentidadBebeFiscal> matches) => matches.Count>0 && matches.All(x=>x.ListoParaFacturar) && matches.Select(x=>x.Email.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count()==1;
    private async Task<List<AlumnoFiscal>> CandidatosAsync(AppDbContext db,string receptor,Guid? identidad,Guid? responsable,bool incluirFamilia=false)
    {
        if(identidad!=null)
        {
            var coincidencias=await db.Database.SqlQuery<IdentidadBebeFiscal>($"SELECT * FROM \"BebesIdentidadesFiscalesVigentes\" WHERE \"Documento\"={receptor}").ToListAsync();
            var ids=coincidencias.Select(x=>x.BebeId).Distinct().ToArray();
            if(incluirFamilia)
                ids=(await AlumnosAutorizadosFamiliaAsync(db,coincidencias,identidad.Value)).ToArray();
            return await db.Bebes.AsNoTracking().Where(b=>ids.Contains(b.Id)).OrderBy(b=>b.Apellido).ThenBy(b=>b.Nombre)
                .Select(b=>new AlumnoFiscal(b.Id,b.Apellido+", "+b.Nombre,b.Estado==BebesNadadores.Domain.Enums.EstadoBebe.Activo)).ToListAsync();
        }
        if(responsable==null)return [];
        return await db.Bebes.AsNoTracking().Where(b=>b.Responsables.Any(r=>r.ResponsableId==responsable && r.EsContactoPrincipal && r.AutorizaComunicaciones && r.Responsable.Activo) && b.Responsables.Count(r=>r.EsContactoPrincipal)==1)
            .OrderBy(b=>b.Apellido).ThenBy(b=>b.Nombre).Select(b=>new AlumnoFiscal(b.Id,b.Apellido+", "+b.Nombre,b.Estado==BebesNadadores.Domain.Enums.EstadoBebe.Activo)).ToListAsync();
    }
    // Sólo para una agrupación explícita. No ampliar la búsqueda automática por
    // apellido, coincidencia de correo ni pagos de alumnos ajenos.
    private static async Task<HashSet<Guid>> AlumnosAutorizadosFamiliaAsync(AppDbContext db,
        List<IdentidadBebeFiscal> matches, Guid identidad)
    {
        var titular=matches.SingleOrDefault(x=>x.Id==identidad);
        if(titular==null || !DestinosCoincidentes(matches))return [];
        var ids=matches.Select(x=>x.BebeId).ToHashSet();
        var directos=ids.ToArray();
        var principales=await db.BebesResponsables.AsNoTracking()
            .Where(r=>directos.Contains(r.BebeId) && r.EsContactoPrincipal)
            .Select(r=>new {r.BebeId,r.ResponsableId,r.AutorizaComunicaciones,r.Responsable.Activo,r.Responsable.Email}).ToListAsync();
        var email=titular.Email.Trim();
        var responsables=principales.GroupBy(r=>r.BebeId).Where(g=>g.Count()==1)
            .Select(g=>g.Single()).Where(r=>r.Activo && r.AutorizaComunicaciones && CorreoValido(r.Email) &&
                string.Equals(r.Email.Trim(),email,StringComparison.OrdinalIgnoreCase))
            .Select(r=>r.ResponsableId).Distinct().ToArray();
        if(responsables.Length==0)return ids;
        var posibles=await db.BebesResponsables.AsNoTracking()
            .Where(r=>r.EsContactoPrincipal && responsables.Contains(r.ResponsableId))
            .Select(r=>r.BebeId).Distinct().ToArrayAsync();
        var familiares=await db.BebesResponsables.AsNoTracking()
            .Where(r=>posibles.Contains(r.BebeId) && r.EsContactoPrincipal)
            .Select(r=>new {r.BebeId,r.ResponsableId,r.AutorizaComunicaciones,r.Responsable.Activo,r.Responsable.Email}).ToListAsync();
        foreach(var grupo in familiares.GroupBy(r=>r.BebeId).Where(g=>g.Count()==1))
        {
            var r=grupo.Single();
            if(responsables.Contains(r.ResponsableId) && r.Activo && r.AutorizaComunicaciones &&
                CorreoValido(r.Email) && string.Equals(r.Email.Trim(),email,StringComparison.OrdinalIgnoreCase))
                ids.Add(r.BebeId);
        }
        return ids;
    }
    public async Task<List<AlumnoFiscal>> CandidatosFacturaAsync(Guid id)
    {
        await using var db=await factory.CreateDbContextAsync();
        var f=await LeerFacturaAsync(db,id)??throw new InvalidOperationException("Factura no encontrada.");
        return await CandidatosAsync(db,f.Receptor,f.IdentidadBebeId,f.ResponsableId, f.Estado=="Pendiente");
    }
    private static async Task ReemplazarAlumnosAsync(AppDbContext db,Guid factura,IEnumerable<Guid> alumnos)
    {
        var ids=alumnos.Distinct().ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"FacturasFiscalesBebes\" WHERE \"FacturaId\"={factura}");
        foreach(var id in ids)
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"FacturasFiscalesBebes\" (\"FacturaId\",\"BebeId\") VALUES ({factura},{id})");
        Guid? unico=ids.Length==1?ids[0]:null;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"BebeId\"={unico},\"MotivoEstado\"=CASE WHEN \"Estado\"='Pendiente' THEN NULL ELSE \"MotivoEstado\" END WHERE \"Id\"={factura}");
    }
    // El pago conserva el importe efectivamente cobrado (incluido cualquier descuento).
    // No adivinar por tarifa vigente, orden de importación ni cantidad de hermanos.
    private async Task<bool> AsociarAutomaticamenteAsync(AppDbContext db,Guid factura,string receptor,
        Guid? identidad,Guid? responsable,DateOnly fecha,decimal importe,ConfiguracionFiscalDatos? ajustes=null)
    {
        ajustes ??= await configuracionFiscal.ObtenerAsync(db);
        if(!ajustes.AsociacionAutomatica)return false;
        var opciones=await CandidatosAsync(db,receptor,identidad,responsable);
        if(opciones.Count==0)return false;
        var unico=opciones.Count==1;
        if(unico) await ReemplazarAlumnosAsync(db,factura,new[]{opciones[0].Id});
        if(importe<=0 || (!unico && !ajustes.ConciliarHermanos))return unico;
        var ids=opciones.Select(x=>x.Id).ToArray();
        // Día de emisión y días anteriores permitidos, en Argentina; no usar la fecha UTC directamente.
        var inicio=new DateTimeOffset(fecha.ToDateTime(TimeOnly.MinValue),TimeSpan.FromHours(-3)).ToUniversalTime();
        var fin=inicio.AddDays(1);
        inicio=inicio.AddDays(-ajustes.DiasTolerancia);
        var pagos=await db.Pagos.AsNoTracking()
            .Where(p=>ids.Contains(p.BebeId) && p.AnuladoUtc==null && p.Importe>0 && p.FechaUtc>=inicio && p.FechaUtc<fin)
            .OrderBy(p=>p.Id).Select(p=>new PagoFiscalCandidato(p.Id,p.BebeId,p.Importe)).Take(19).ToListAsync();
        var coincidencia=ConciliadorFacturas.BuscarUnica(pagos,importe);
        if(coincidencia==null)
        {
            // Conciliación histórica: cuando el pago fue cargado posteriormente,
            // usar sus imputaciones COMPLETAS al período de la factura como evidencia.
            // No alcanza con que el importe coincida: el pago entero debe estar
            // imputado a cuotas de ese período y pertenecer a los bebés candidatos.
            var periodo=new DateOnly(fecha.Year,fecha.Month,1);
            var pagosDelPeriodo=await db.ImputacionesPago.AsNoTracking()
                .Where(ip=>ip.Cuota.Periodo==periodo && ids.Contains(ip.Pago.BebeId) &&
                    ip.Pago.AnuladoUtc==null && ip.Pago.Importe>0)
                .Select(ip=>ip.PagoId).Distinct().Take(20).ToListAsync();
            if(pagosDelPeriodo.Count is >0 and <=18)
            {
                var pagosCandidatos=await db.Pagos.AsNoTracking()
                    .Where(p=>pagosDelPeriodo.Contains(p.Id) && p.AnuladoUtc==null)
                    .Select(p=>new PagoFiscalCandidato(p.Id,p.BebeId,p.Importe)).ToListAsync();
                var imputaciones=await db.ImputacionesPago.AsNoTracking()
                    .Where(ip=>pagosDelPeriodo.Contains(ip.PagoId))
                    .Select(ip=>new {ip.PagoId,ip.Importe,ip.Cuota.Periodo}).ToListAsync();
                var completos=pagosCandidatos.Where(p=>
                {
                    var filas=imputaciones.Where(i=>i.PagoId==p.Id).ToList();
                    return filas.Count>0 && filas.All(i=>i.Periodo==periodo) &&
                           filas.Sum(i=>i.Importe)==p.Importe;
                }).ToList();
                coincidencia=ConciliadorFacturas.BuscarUnica(completos,importe);
            }
        }
        if(coincidencia==null)return unico;
        var pagosIds=coincidencia.Select(p=>p.Id).ToArray();
        // No usar una segunda factura para el mismo pago; no eliminar pagos ya usados
        // de la búsqueda porque convertiría una ambigüedad en una falsa coincidencia.
        var usados=await db.Database.SqlQuery<Guid>($"""
            SELECT "PagoId" AS "Value" FROM "FacturasFiscalesPagos"
            WHERE "PagoId"=ANY({pagosIds}) AND "FacturaId"<>{factura}
            """).ToListAsync();
        if(usados.Count>0)return unico;
        await ReemplazarAlumnosAsync(db,factura,coincidencia.Select(p=>p.BebeId));
        foreach(var pago in coincidencia)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "FacturasFiscalesPagos" ("FacturaId","PagoId") VALUES ({factura},{pago.Id})
                ON CONFLICT ("PagoId") DO NOTHING
                """);
        // Una importación concurrente puede haber reservado un pago de otro CUIT.
        // Si ocurrió, revertimos toda la asociación de esta factura.
        var reservados=await db.Database.SqlQuery<Guid>($"""
            SELECT "PagoId" AS "Value" FROM "FacturasFiscalesPagos" WHERE "FacturaId"={factura}
            """).ToListAsync();
        if(pagosIds.Any(id=>!reservados.Contains(id)))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"FacturasFiscalesPagos\" WHERE \"FacturaId\"={factura}");
            await ReemplazarAlumnosAsync(db,factura,Array.Empty<Guid>());
            return unico;
        }
        return true;
    }
    public async Task GuardarAlumnosFacturaAsync(Guid factura,IEnumerable<Guid> alumnos)
    {
        var ids=alumnos.Distinct().ToArray();
        if(ids.Length==0)throw new InvalidOperationException("Seleccioná al menos un alumno incluido en este comprobante.");
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var f=await LeerFacturaAsync(db,factura,true)??throw new InvalidOperationException("Factura no encontrada.");
        if(f.Estado != "Pendiente" || !f.Vinculada)
            throw new InvalidOperationException("La factura no tiene un destinatario identificado o está en proceso de envío.");
        var opciones=await CandidatosAsync(db,f.Receptor,f.IdentidadBebeId,f.ResponsableId,true);
        if(ids.Any(id=>!opciones.Any(a=>a.Id==id)))throw new InvalidOperationException("Hay alumnos que no corresponden al titular fiscal de esta factura.");
        var cambio=!ids.ToHashSet().SetEquals(f.Alumnos.Select(a=>a.BebeId));
        f.Alumnos=opciones.Where(a=>ids.Contains(a.Id)).Select(a=>new FacturaAlumnoVinculo
            {FacturaId=f.Id,BebeId=a.Id,Nombre=a.Nombre}).ToList();
        if(!await ActualizarDestinoVigenteAsync(db,f))
            throw new InvalidOperationException("El grupo debe incluir un alumno del titular fiscal y compartir un destinatario autorizado.");
        if(cambio)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"FacturasFiscalesPagos\" WHERE \"FacturaId\"={factura}");
            await LimpiarDescuentoAsync(db,factura);
        }
        await ReemplazarAlumnosAsync(db,factura,ids);
        await tx.CommitAsync();
    }
    private static Task<int> LimpiarDescuentoAsync(AppDbContext db,Guid factura)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "FacturasFiscales" SET "DescuentoConciliacion"=0,"DescuentoConciliacionSuma"=false,"MotivoDescuentoConciliacion"=NULL,
                "DescuentoConciliacionUsuarioId"=NULL,"DescuentoConciliacionUtc"=NULL WHERE "Id"={factura}
            """);
    // La conciliación manual sólo vincula pagos ya existentes, nunca crea cobros ni encola.
    private async Task ValidarFacturaConciliableAsync(AppDbContext db, FacturaFila f)
    {
        if (f.Estado != "Pendiente" || !f.Vinculada || f.Alumnos.Count == 0)
            throw new InvalidOperationException("La factura debe estar pendiente y tener destinatario y alumnos asociados.");
        var candidatos = await CandidatosAsync(db, f.Receptor, f.IdentidadBebeId, f.ResponsableId, true);
        if (f.Alumnos.Any(a => !candidatos.Any(c => c.Id == a.BebeId)))
            throw new InvalidOperationException("Revisá los alumnos: ya no corresponden al titular fiscal.");
        if (!await ActualizarDestinoVigenteAsync(db, f))
            throw new InvalidOperationException("Revisá el destinatario y su autorización fiscal antes de conciliar.");
    }

    public sealed class UsoPagoFiscal
    {
        public Guid PagoId { get; set; }
        public Guid FacturaId { get; set; }
        public string Emisor { get; set; } = "";
        public int Tipo { get; set; }
        public int Punto { get; set; }
        public long Numero { get; set; }
    }

    private static async Task<List<PagoConciliacionFactura>> LeerPagosConciliacionAsync(
        AppDbContext db, FacturaFila f, Guid[]? seleccion = null, List<FacturaAlumnoVinculo>? grupo = null)
    {
        var alumnos = (grupo ?? f.Alumnos).Select(a => a.BebeId).ToArray();
        var consulta = db.Pagos.AsNoTracking().Where(p => alumnos.Contains(p.BebeId));
        if (seleccion != null) consulta = consulta.Where(p => seleccion.Contains(p.Id));
        var pagos = await consulta.OrderByDescending(p => p.FechaUtc).ThenBy(p => p.Id)
            .Select(p => new { p.Id, p.BebeId, p.FechaUtc, p.Importe, p.MedioPago, p.AnuladoUtc }).ToListAsync();
        if (pagos.Count == 0) return [];
        var ids = pagos.Select(p => p.Id).ToArray();
        var usos = (await db.Database.SqlQuery<UsoPagoFiscal>($"""
            SELECT fp."PagoId",fp."FacturaId",f."Emisor",f."Tipo",f."Punto",f."Numero"
            FROM "FacturasFiscalesPagos" fp JOIN "FacturasFiscales" f ON f."Id"=fp."FacturaId"
            WHERE fp."PagoId"=ANY({ids})
            """).ToListAsync()).ToLookup(u => u.PagoId);
        var reservas = (await db.ReservasVacantesCiclo.AsNoTracking()
            .Where(r => r.PagoId.HasValue && ids.Contains(r.PagoId.Value))
            .Select(r => new { PagoId = r.PagoId!.Value, r.CicloLectivo.Anio }).ToListAsync())
            .ToLookup(r => r.PagoId);
        var periodos = (await db.ImputacionesPago.AsNoTracking()
            .Where(i => ids.Contains(i.PagoId))
            .Select(i => new { i.PagoId, i.Cuota.Periodo }).Distinct().ToListAsync())
            .ToLookup(i => i.PagoId);
        var nombres = (grupo ?? f.Alumnos).ToDictionary(a => a.BebeId, a => a.Nombre);
        return pagos.Select(p =>
        {
            var otros = usos[p.Id].Where(u => u.FacturaId != f.Id)
                .Select(u => $"{u.Tipo:000} {u.Punto:00000}-{u.Numero:00000000} (CUIT {u.Emisor})");
            var usado = string.Join(", ", otros);
            var ciclos = string.Join(", ", reservas[p.Id].Select(r => r.Anio).Distinct().OrderBy(x => x));
            var cuotas = string.Join(", ", periodos[p.Id].Select(i => i.Periodo).Distinct().OrderBy(x => x)
                .Select(d => d.ToString("MM/yyyy")));
            return new PagoConciliacionFactura(p.Id, p.BebeId, nombres[p.BebeId],
                DateOnly.FromDateTime(p.FechaUtc.ToOffset(TimeSpan.FromHours(-3)).DateTime),
                p.Importe, p.MedioPago.ToString(), p.AnuladoUtc != null,
                ciclos.Length == 0 ? null : "Reserva " + ciclos, cuotas,
                usado.Length == 0 ? null : usado, usos[p.Id].Any(u => u.FacturaId == f.Id));
        }).ToList();
    }

    public async Task<VistaConciliacionFactura> PagosParaConciliarAsync(Guid factura)
    {
        await using var db = await factory.CreateDbContextAsync();
        var f = await LeerFacturaAsync(db, factura) ?? throw new InvalidOperationException("Factura no encontrada.");
        if(f.Estado!="Pendiente" || !f.Vinculada)
            throw new InvalidOperationException("La factura debe estar pendiente y tener destinatario identificado.");
        var opciones = await CandidatosAsync(db, f.Receptor, f.IdentidadBebeId, f.ResponsableId, true);
        var grupo = opciones.Select(a=>new FacturaAlumnoVinculo {FacturaId=f.Id,BebeId=a.Id,Nombre=a.Nombre}).ToList();
        var asociados = f.Alumnos.Select(a=>a.BebeId).Where(id=>opciones.Any(a=>a.Id==id)).ToList();
        if(asociados.Count==0 && opciones.Count==1)asociados.Add(opciones[0].Id);
        // Validar los candidatos antes de mostrar sus cobros, aunque todavía no exista un grupo guardado.
        f.Alumnos=grupo;
        if(grupo.Count==0 || !await ActualizarDestinoVigenteAsync(db,f))
            throw new InvalidOperationException("No hay alumnos con un destinatario fiscal autorizado. Revisá Datos de facturación.");
        var pagos = await LeerPagosConciliacionAsync(db, f, grupo:grupo);
        var sugerencia = ConciliacionManualFactura.Sugerir(pagos, f.Fecha, f.Importe + (f.DescuentoConciliacionSuma ? -f.DescuentoConciliacion : f.DescuentoConciliacion), asociados);
        return new VistaConciliacionFactura(pagos, sugerencia, opciones.Select(a=>new AlumnoConciliacionFactura(a.Id,a.Nombre,a.Activo)).ToList(),
            asociados,f.DescuentoConciliacion,f.MotivoDescuentoConciliacion,f.DescuentoConciliacionSuma);
    }

    public async Task GuardarConciliacionManualAsync(Guid factura, IEnumerable<Guid> pagosElegidos,
        IEnumerable<Guid> alumnosElegidos, decimal descuento, string? motivoDescuento, bool sumarDescuento, Guid usuario)
    {
        var ids = pagosElegidos.ToArray();
        if (ids.Length == 0 || ids.Distinct().Count() != ids.Length)
            throw new InvalidOperationException("Seleccioná uno o más pagos sin repetir.");
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var f = await LeerFacturaAsync(db, factura, true) ?? throw new InvalidOperationException("Factura no encontrada.");
        if(f.Estado!="Pendiente" || !f.Vinculada)
            throw new InvalidOperationException("La factura debe estar pendiente y tener destinatario identificado.");
        var alumnos=alumnosElegidos.Distinct().ToArray();
        if(alumnos.Length==0)throw new InvalidOperationException("Seleccioná al menos un alumno.");
        if(usuario==Guid.Empty)throw new InvalidOperationException("Usuario no identificado.");
        var opciones=await CandidatosAsync(db,f.Receptor,f.IdentidadBebeId,f.ResponsableId,true);
        if(alumnos.Any(id=>!opciones.Any(a=>a.Id==id)))
            throw new InvalidOperationException("Hay alumnos que no comparten un destinatario fiscal autorizado.");
        f.Alumnos=opciones.Where(a=>alumnos.Contains(a.Id)).Select(a=>new FacturaAlumnoVinculo
            {FacturaId=f.Id,BebeId=a.Id,Nombre=a.Nombre}).ToList();
        await ValidarFacturaConciliableAsync(db, f);
        // Bloquear los pagos elegidos durante la operación; el índice único de PagoId
        // también protege contra una importación simultánea de otra factura.
        var bloqueados = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "Pagos" WHERE "Id"=ANY({ids}) ORDER BY "Id" FOR UPDATE
            """).ToListAsync();
        if (bloqueados.Count != ids.Length)
            throw new InvalidOperationException("Uno o más pagos ya no existen.");
        var pagos = await LeerPagosConciliacionAsync(db, f, ids);
        if (pagos.Count != ids.Length)
            throw new InvalidOperationException("Hay pagos que no pertenecen a los alumnos de esta factura.");
        var motivo = ConciliacionManualFactura.Validar(pagos, f.Importe, f.Alumnos.Select(a => a.BebeId), descuento, motivoDescuento, sumarDescuento);
        if (motivo != null) throw new InvalidOperationException(motivo);
        await ReemplazarAlumnosAsync(db,factura,alumnos);
        f.DescuentoConciliacion=descuento;
        f.DescuentoConciliacionSuma=descuento>0 && sumarDescuento;
        f.MotivoDescuentoConciliacion=descuento>0?motivoDescuento!.Trim():null;
        f.DescuentoConciliacionUsuarioId=descuento>0?usuario:null;
        f.DescuentoConciliacionUtc=descuento>0?DateTimeOffset.UtcNow:null;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "FacturasFiscales" SET "DescuentoConciliacion"={f.DescuentoConciliacion},
                "DescuentoConciliacionSuma"={f.DescuentoConciliacionSuma},
                "MotivoDescuentoConciliacion"={f.MotivoDescuentoConciliacion},
                "DescuentoConciliacionUsuarioId"={f.DescuentoConciliacionUsuarioId},
                "DescuentoConciliacionUtc"={f.DescuentoConciliacionUtc}
            WHERE "Id"={factura}
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"FacturasFiscalesPagos\" WHERE \"FacturaId\"={factura}");
        foreach (var id in ids.OrderBy(x => x))
        {
            var filas = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "FacturasFiscalesPagos" ("FacturaId","PagoId") VALUES ({factura},{id})
                ON CONFLICT ("PagoId") DO NOTHING
                """);
            if (filas != 1)
                throw new InvalidOperationException("Otro comprobante utilizó uno de los pagos. Actualizá la selección.");
        }
        var bloqueo = await MotivoBloqueoAsync(db, f);
        if (bloqueo != null) throw new InvalidOperationException(bloqueo);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"MotivoEstado\"=NULL WHERE \"Id\"={factura}");
        await tx.CommitAsync();
    }

    private async Task<string?> MotivoBloqueoAsync(AppDbContext db,FacturaFila f)
    {
        if(f.Alumnos.Count==0)return "Falta asociar los alumnos incluidos en la factura.";
        var candidatos=await CandidatosAsync(db,f.Receptor,f.IdentidadBebeId,f.ResponsableId,true);
        if(f.Alumnos.Any(a=>!candidatos.Any(c=>c.Id==a.BebeId)))return "Uno o más alumnos ya no corresponden al titular fiscal.";
        var evidencia=await db.Database.SqlQuery<Guid>($"""
            SELECT "PagoId" AS "Value" FROM "FacturasFiscalesPagos" WHERE "FacturaId"={f.Id}
            """).ToListAsync();
        // No enviar una factura solo por identificar al bebé: exigimos
        // conciliación fiscal con uno o más pagos reales y vigentes.
        if(evidencia.Count==0)return "No hay pagos conciliados con esta factura. Revisá el importe, la fecha y los pagos del alumno.";
        if(evidencia.Count>0)
        {
            var pagos=await db.Pagos.AsNoTracking().Where(p=>evidencia.Contains(p.Id) && p.AnuladoUtc==null)
                .Select(p=>new {p.BebeId,p.Importe}).ToListAsync();
            if(pagos.Count!=evidencia.Count)return "Uno o más pagos vinculados fueron anulados o ya no existen.";
            if(pagos.Any(p=>p.Importe<=0))return "Hay pagos vinculados con importe inválido.";
            if(f.DescuentoConciliacion>0 && (f.DescuentoConciliacionUsuarioId is null || f.DescuentoConciliacionUsuarioId==Guid.Empty || f.DescuentoConciliacionUtc is null))
                return "Falta verificar el descuento adicional registrado.";
            var diferencia=ConciliacionManualFactura.ValidarImporte(pagos.Sum(p=>p.Importe),f.Importe,
                f.DescuentoConciliacion,f.MotivoDescuentoConciliacion,f.DescuentoConciliacionSuma);
            if(diferencia!=null)return diferencia;
            if(!pagos.Select(p=>p.BebeId).ToHashSet().SetEquals(f.Alumnos.Select(a=>a.BebeId)))
                return "Los pagos vinculados no corresponden a todos los alumnos seleccionados.";
        }
        return await ActualizarDestinoVigenteAsync(db,f)
            ? null : "El destinatario fiscal no está autorizado, no tiene un correo válido o existen destinatarios incompatibles. Revisá los datos fiscales y el contacto principal.";
    }
    // Sólo modifica la proyección en memoria. Se persiste al encolar o entregar a n8n,
    // nunca se sobreescribe el destinatario histórico de una factura enviada.
    private static async Task<bool> ActualizarDestinoVigenteAsync(AppDbContext db,FacturaFila f)
    {
        var matches=await CoincidenciasBebeAsync(db,f.Receptor);
        if(f.IdentidadBebeId!=null)
        {
            var titular=matches.SingleOrDefault(x=>x.Id==f.IdentidadBebeId);
            if(titular==null||!DestinosCoincidentes(matches))return false;
            if(f.Alumnos.Any(a=>!matches.Any(x=>x.BebeId==a.BebeId)))
            {
                var autorizados=await AlumnosAutorizadosFamiliaAsync(db,matches,titular.Id);
                if(f.Alumnos.Any(a=>!autorizados.Contains(a.BebeId)))return false;
            }
            // La familia amplía los alumnos, no reemplaza la identidad fiscal que justifica el comprobante.
            if(!f.Alumnos.Any(a=>matches.Any(x=>x.BebeId==a.BebeId)))return false;
            f.Destinatario=titular.Email.Trim(); f.ResponsableNombre=titular.Titular;
            return true;
        }
        if(matches.Count!=0||f.ResponsableId==null)return false;
        // Compatibilidad con asociaciones manuales antiguas: ningún comprobante
        // puede salir al correo de un titular fiscal auxiliar.
        var contacto=await db.Responsables.AsNoTracking()
            .Where(r=>r.Id==f.ResponsableId && r.Activo)
            .Select(r=>new {r.Email,r.Nombre,r.Apellido}).SingleOrDefaultAsync();
        if(contacto==null || !CorreoValido(contacto.Email))return false;
        foreach(var alumno in f.Alumnos)
        {
            var correo=await db.BebesResponsables.AsNoTracking()
                .Where(r=>r.BebeId==alumno.BebeId && r.EsContactoPrincipal &&
                          r.ResponsableId==f.ResponsableId && r.AutorizaComunicaciones && r.Responsable.Activo)
                .Select(r=>r.Responsable.Email).ToListAsync();
            if(correo.Count!=1 || !CorreoValido(correo[0]) ||
                !string.Equals(correo[0].Trim(),contacto.Email.Trim(),StringComparison.OrdinalIgnoreCase))return false;
        }
        f.Destinatario=contacto.Email.Trim();
        f.ResponsableNombre=(contacto.Nombre+" "+contacto.Apellido).Trim();
        return true;
    }
    public async Task<string> ImportarAsync(byte[] pdf,List<FilaArca>? listado)
    {
        var d=LeerPdf(pdf);
        var ajustes=await configuracionFiscal.ObtenerAsync();
        if(!ConfiguracionFiscalService.EmisorAutorizado(ajustes,d.Emisor))
            throw new InvalidDataException($"El CUIT emisor {d.Emisor} del PDF no está autorizado en Configuración > Facturación fiscal.");
        var contrastada=false;
        if(listado!=null)
        {
            var coincidencias=listado.Where(x=>x.Emisor==d.Emisor && x.Receptor==d.Receptor && x.Fecha==d.Fecha && x.Importe==d.Importe &&
                (x.Tipo==0 || x.Tipo==d.Tipo) && (x.Punto==0 || x.Punto==d.Punto) &&
                (x.Cae.Length==0 || x.Cae==d.Cae) &&
                (long.TryParse(x.Numero,out var n)&&n==d.Numero || Digitos(x.Numero)==$"{d.Punto:00000}{d.Numero:00000000}")).ToList();
            if(coincidencias.Count!=1)throw new InvalidDataException("El PDF no tiene una coincidencia única en los listados ARCA cargados (incluido el CUIT emisor).");
            contrastada=true;
        }
        await using var db=await factory.CreateDbContextAsync();
        var contactos=await ContactosAsync();
        var ids=await db.Database.SqlQuery<Guid>($"SELECT \"ResponsableId\" AS \"Value\" FROM \"IdentidadesFiscales\" WHERE \"Documento\"={d.Receptor}").ToListAsync();
        var dni=DniPersonal(d.Receptor);
        var todos=await db.Responsables.AsNoTracking().Select(r=>new {r.Id,r.Dni}).ToListAsync();
        var candidatos=todos.Where(r=>Digitos(r.Dni)==d.Receptor || ids.Contains(r.Id) || (dni!=null && (Digitos(r.Dni).Length is 7 or 8) && Digitos(r.Dni).TrimStart('0')==dni)).Select(r=>r.Id).Distinct().ToList();
        var c=candidatos.Count==1?contactos.SingleOrDefault(c=>c.Id==candidatos[0]):null;
        var fiscales=await CoincidenciasBebeAsync(db,d.Receptor);
        var fiscal=DestinosCoincidentes(fiscales) ? fiscales.OrderBy(x=>x.Id).First() : null;
        if(fiscales.Count>0)c=null;
        Guid? bebeFiscal=ajustes.AsociacionAutomatica && fiscal!=null && fiscales.Select(x=>x.BebeId).Distinct().Count()==1 ? fiscal.BebeId : null;
        var id=Guid.NewGuid(); var hash=Convert.ToHexString(SHA256.HashData(pdf));
        await using var tx=await db.Database.BeginTransactionAsync();
        var nfilas=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "FacturasFiscales" ("Id","Emisor","Tipo","Punto","Numero","Receptor","Fecha","Importe","Cae","Pdf","Hash","ResponsableId","Destinatario","ResponsableNombre","Contrastada","IdentidadBebeId","BebeId")
            VALUES ({id},{d.Emisor},{d.Tipo},{d.Punto},{d.Numero},{d.Receptor},{d.Fecha},{d.Importe},{d.Cae},{pdf},{hash},{c?.Id},{fiscal?.Email??c?.Email},{fiscal?.Titular??c?.Nombre},{contrastada},{fiscal?.Id},{bebeFiscal}) ON CONFLICT ("Emisor","Tipo","Punto","Numero") DO NOTHING
            """);
        if(nfilas==1)
        {
            var asociada=await AsociarAutomaticamenteAsync(db,id,d.Receptor,fiscal?.Id,c?.Id,d.Fecha,d.Importe,ajustes);
            // Sólo las importaciones contrastadas con Excel/CSV pueden entrar automáticamente.
            // Sin habilitación, quedan pendientes (no se libera un lote histórico al activar).
            bool encolada=asociada && contrastada && d.Importe>0 && Habilitado && await EncolarUnaAsync(db,id);
            await tx.CommitAsync();
            if(encolada)return "Importada, asociada y en cola de envío";
            return asociada ? "Importada y asociada automáticamente (pendiente de envío)" : "Importada: requiere revisión de datos fiscales o pagos";
        }
        await tx.CommitAsync();
        var hashes=await db.Database.SqlQuery<string>($"SELECT \"Hash\" AS \"Value\" FROM \"FacturasFiscales\" WHERE \"Emisor\"={d.Emisor} AND \"Tipo\"={d.Tipo} AND \"Punto\"={d.Punto} AND \"Numero\"={d.Numero}").ToListAsync();
        if(hashes.Count==1 && hashes[0]==hash)
        {
            // Permite reintentar la conciliación de una factura ya importada
            // sin duplicar el PDF, el comprobante ni pagos y sin enviar correos.
            var existentes=await db.Database.SqlQuery<Guid>($"""
                SELECT "Id" AS "Value" FROM "FacturasFiscales"
                WHERE "Emisor"={d.Emisor} AND "Tipo"={d.Tipo} AND "Punto"={d.Punto} AND "Numero"={d.Numero}
                """).ToListAsync();
            if(existentes.Count==1)
            {
                await using var txReintento=await db.Database.BeginTransactionAsync();
                var f=await LeerFacturaAsync(db,existentes[0],true);
                var vinculados=await db.Database.SqlQuery<Guid>($"""
                    SELECT "PagoId" AS "Value" FROM "FacturasFiscalesPagos" WHERE "FacturaId"={existentes[0]}
                    """).ToListAsync();
                if(f!=null && f.Estado=="Pendiente" && vinculados.Count==0 && f.Vinculada)
                {
                    await LimpiarDescuentoAsync(db,f.Id);
                    await AsociarAutomaticamenteAsync(db,f.Id,f.Receptor,f.IdentidadBebeId,
                        f.ResponsableId,f.Fecha,f.Importe,ajustes);
                    var actualizados=await db.Database.SqlQuery<Guid>($"""
                        SELECT "PagoId" AS "Value" FROM "FacturasFiscalesPagos" WHERE "FacturaId"={f.Id}
                        """).ToListAsync();
                    await txReintento.CommitAsync();
                    if(actualizados.Count>0)return "Ya importada: conciliación con pago completada (sin enviar correo)";
                }
            }
            // No reencolar por una importación repetida: el envío es una acción
            // independiente de la carga del PDF y el Excel. Esto evita que
            // reprocesar el mismo lote mande otra vez facturas ya enviadas.
            if(existentes.Count==1)
            {
                var estadoActual=await db.Database.SqlQuery<string>($"""
                    SELECT "Estado" AS "Value" FROM "FacturasFiscales"
                    WHERE "Id"={existentes[0]}
                    """).SingleAsync();
                return estadoActual switch
                {
                    "Enviado" => "Ya importada y enviada anteriormente. No se envió otro correo.",
                    "EnCola" => "Ya importada y en cola de envío. No se agregó otra vez.",
                    "EnProceso" => "Ya importada; envío en proceso o pendiente de confirmar. Revisar antes de reintentar.",
                    "Error" => "Ya importada; el último envío falló. Requiere revisión antes de reintentar.",
                    _ => "Ya importada (mismo archivo). No se generó otro envío."
                };
            }
            return "Ya importada (mismo archivo). No se generó otro envío.";
        }
        return "Comprobante ya existente con PDF diferente: revisar. No se reemplazó.";
    }
    private const string ColumnasFactura="""
        SELECT "Id","Emisor","Tipo","Punto","Numero","Receptor","Fecha","Importe","Cae","Estado","ResponsableId","Destinatario","ResponsableNombre","EnviadoUtc","Contrastada","IdentidadBebeId","BebeId","MotivoEstado","DescuentoConciliacion","DescuentoConciliacionSuma","MotivoDescuentoConciliacion","DescuentoConciliacionUsuarioId","DescuentoConciliacionUtc",
        EXISTS (SELECT 1 FROM "FacturasFiscalesPagos" fp WHERE fp."FacturaId"="FacturasFiscales"."Id") AS "TienePagosConciliados" FROM "FacturasFiscales"
        """;
    private static async Task CargarAlumnosAsync(AppDbContext db,List<FacturaFila> filas)
    {
        if(filas.Count==0)return;
        var ids=filas.Select(f=>f.Id).ToArray();
        var alumnos=await db.Database.SqlQuery<FacturaAlumnoVinculo>($"""
            SELECT v."FacturaId",v."BebeId",b."Apellido" || ', ' || b."Nombre" AS "Nombre"
            FROM "FacturasFiscalesBebes" v JOIN "Bebes" b ON b."Id"=v."BebeId"
            WHERE v."FacturaId"=ANY({ids}) ORDER BY b."Apellido",b."Nombre"
            """).ToListAsync();
        var lookup=alumnos.ToLookup(a=>a.FacturaId);
        foreach(var f in filas)f.Alumnos=lookup[f.Id].ToList();
    }
    private static async Task<FacturaFila?> LeerFacturaAsync(AppDbContext db,Guid id,bool bloquear=false)
    {
        var filas= bloquear
            ? await db.Database.SqlQueryRaw<FacturaFila>(ColumnasFactura+" WHERE \"Id\"={0} FOR UPDATE",id).ToListAsync()
            : await db.Database.SqlQueryRaw<FacturaFila>(ColumnasFactura+" WHERE \"Id\"={0}",id).ToListAsync();
        await CargarAlumnosAsync(db,filas);
        return filas.SingleOrDefault();
    }
    public async Task<List<FacturaFila>> ListarAsync()
    {
        await using var db=await factory.CreateDbContextAsync();
        var filas=await db.Database.SqlQueryRaw<FacturaFila>(ColumnasFactura+" ORDER BY \"Fecha\" DESC,\"Numero\" DESC LIMIT 2000").ToListAsync();
        await CargarAlumnosAsync(db,filas);
        var pendientes=filas.Where(f=>f.Estado is "Pendiente" or "EnCola").Where(f=>f.IdentidadBebeId!=null).ToList();
        if(pendientes.Count>0)
        {
            var docs=pendientes.Select(f=>f.Receptor).Distinct().ToArray();
            var lookup=(await db.Database.SqlQuery<IdentidadBebeFiscal>($"SELECT * FROM \"BebesIdentidadesFiscalesVigentes\" WHERE \"Documento\"=ANY({docs})").ToListAsync()).ToLookup(x=>x.Documento);
            foreach(var f in pendientes)
            {
                var matches=lookup[f.Receptor].ToList(); var titular=matches.SingleOrDefault(x=>x.Id==f.IdentidadBebeId);
                if(titular!=null&&DestinosCoincidentes(matches)){f.Destinatario=titular.Email.Trim();f.ResponsableNombre=titular.Titular;}
                else{f.Destinatario=null;f.ResponsableNombre=null;}
            }
        }
        return filas;
    }
    public async Task<List<FacturaFila>> FacturasAlumnoAsync(Guid bebe)
    {
        await using var db=await factory.CreateDbContextAsync();
        var filas=await db.Database.SqlQueryRaw<FacturaFila>(ColumnasFactura+" WHERE \"Id\" IN (SELECT \"FacturaId\" FROM \"FacturasFiscalesBebes\" WHERE \"BebeId\"={0}) ORDER BY \"Fecha\" DESC,\"Numero\" DESC",bebe).ToListAsync();
        await CargarAlumnosAsync(db,filas);
        return filas;
    }
    public async Task VincularAsync(Guid factura,Guid responsable,bool recordar)
    {
        var c=(await ContactosAsync()).SingleOrDefault(x=>x.Id==responsable)??throw new InvalidOperationException("Contacto sin correo autorizado.");
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var docs=await db.Database.SqlQuery<string>($"SELECT \"Receptor\" AS \"Value\" FROM \"FacturasFiscales\" WHERE \"Id\"={factura} AND \"Estado\"='Pendiente' FOR UPDATE").ToListAsync();
        if(docs.Count!=1)throw new InvalidOperationException("La factura no está pendiente.");
        if((await CoincidenciasBebeAsync(db,docs[0])).Count>0)throw new InvalidOperationException("Este DNI/CUIL está registrado en Datos fiscales. Revisá los titulares y usá Buscar DNI/CUIL.");
        if(recordar)await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"IdentidadesFiscales\" (\"Documento\",\"ResponsableId\") VALUES ({docs[0]},{responsable}) ON CONFLICT DO NOTHING");
        var f=await LeerFacturaAsync(db,factura);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"IdentidadBebeId\"=NULL,\"BebeId\"=NULL,\"ResponsableId\"={responsable},\"Destinatario\"={c.Email},\"ResponsableNombre\"={c.Nombre} WHERE \"Id\"={factura} AND \"Estado\"='Pendiente'");
        if(f!=null)await RevalidarAlumnosAsync(db,f,null,responsable);
        await tx.CommitAsync();
    }
    public async Task ReidentificarAsync(Guid id)
    {
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var f=await LeerFacturaAsync(db,id,true);
        if(f==null||f.Estado!="Pendiente")throw new InvalidOperationException("Factura no pendiente.");
        var m=await CoincidenciasBebeAsync(db,f.Receptor);
        if(!DestinosCoincidentes(m))throw new InvalidOperationException("No hay una coincidencia fiscal autorizada e inequívoca.");
        var x=m.OrderBy(x=>x.Id).First(); Guid? bebe=m.Select(x=>x.BebeId).Distinct().Count()==1?x.BebeId:null;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"IdentidadBebeId\"={x.Id},\"BebeId\"={bebe},\"ResponsableId\"=NULL,\"Destinatario\"={x.Email},\"ResponsableNombre\"={x.Titular} WHERE \"Id\"={id} AND \"Estado\"='Pendiente'");
        await RevalidarAlumnosAsync(db,f,x.Id,null);
        await tx.CommitAsync();
    }
    private async Task RevalidarAlumnosAsync(AppDbContext db,FacturaFila f,Guid? identidad,Guid? responsable)
    {
        var candidatos=await CandidatosAsync(db,f.Receptor,identidad,responsable,true);
        if(f.IdentidadBebeId==identidad && f.ResponsableId==responsable && f.Alumnos.Count>0 && f.Alumnos.All(a=>candidatos.Any(c=>c.Id==a.BebeId)))
        {
            await ReemplazarAlumnosAsync(db,f.Id,f.Alumnos.Select(a=>a.BebeId));
            return;
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"FacturasFiscalesPagos\" WHERE \"FacturaId\"={f.Id}");
        await LimpiarDescuentoAsync(db,f.Id);
        await ReemplazarAlumnosAsync(db,f.Id,Array.Empty<Guid>());
        await AsociarAutomaticamenteAsync(db,f.Id,f.Receptor,identidad,responsable,f.Fecha,f.Importe);
    }
    public async Task<int> EncolarAsync(IEnumerable<Guid> ids)
    {
        if(!await EnviosHabilitadosAsync())return 0;
        int total=0;
        foreach(var id in ids.Distinct())if(await EncolarUnaAsync(id))total++;
        return total;
    }
    private async Task<bool> EncolarUnaAsync(Guid id)
    {
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var resultado=await EncolarUnaAsync(db,id);
        await tx.CommitAsync();
        return resultado;
    }
    private async Task<bool> EncolarUnaAsync(AppDbContext db,Guid id)
    {
        if(!await EnviosHabilitadosAsync(db))return false;
        var f=await LeerFacturaAsync(db,id,true);
        if(f==null || f.Estado!="Pendiente")return false;
        var motivo=await MotivoBloqueoAsync(db,f);
        if(motivo!=null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"MotivoEstado\"={motivo} WHERE \"Id\"={id} AND \"Estado\"='Pendiente'");
            return false;
        }
        return (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"Estado\"='EnCola',\"MotivoEstado\"=NULL,\"Destinatario\"={f.Destinatario},\"ResponsableNombre\"={f.ResponsableNombre} WHERE \"Id\"={id} AND \"Estado\"='Pendiente' AND \"ResponsableId\" IS NOT DISTINCT FROM {f.ResponsableId} AND \"IdentidadBebeId\" IS NOT DISTINCT FROM {f.IdentidadBebeId} AND EXISTS (SELECT 1 FROM \"FacturasFiscalesBebes\" WHERE \"FacturaId\"={id}) AND EXISTS (SELECT 1 FROM \"FacturasFiscalesPagos\" WHERE \"FacturaId\"={id}) AND EXISTS (SELECT 1 FROM \"ConfiguracionComunicaciones\" WHERE \"Tipo\"='facturas' AND \"Habilitada\")"))==1;
    }
    public async Task<byte[]?> PdfAsync(Guid id)
    {
        await using var db=await factory.CreateDbContextAsync();
        return (await db.Database.SqlQuery<byte[]>($"SELECT \"Pdf\" AS \"Value\" FROM \"FacturasFiscales\" WHERE \"Id\"={id}").ToListAsync()).SingleOrDefault();
    }
    public async Task<TrabajoFactura?> TomarAsync()
    {
        if(!Habilitado)return null;
        await using var db=await factory.CreateDbContextAsync();
        var ids=await db.Database.SqlQueryRaw<Guid>("""
            UPDATE "FacturasFiscales" SET "Estado"='EnProceso',"MotivoEstado"=NULL WHERE "Id"=(SELECT "Id" FROM "FacturasFiscales" WHERE "Estado"='EnCola' AND EXISTS (SELECT 1 FROM "ConfiguracionComunicaciones" WHERE "Tipo"='facturas' AND "Habilitada") ORDER BY "Fecha","Numero" LIMIT 1 FOR UPDATE SKIP LOCKED) RETURNING "Id" AS "Value"
            """).ToListAsync();
        if(ids.Count==0)return null;
        var id=ids[0];
        var etapa="Validación de destinatario y pagos";
        try
        {
            var f=await LeerFacturaAsync(db,id);
            var motivo=f==null?"No se encontró la factura.":await MotivoBloqueoAsync(db,f);
            if(motivo!=null)
            {
                await DevolverPendienteAsync(db,id,motivo);
                return null;
            }
            etapa="Lectura del PDF fiscal";
            var pdf=await PdfAsync(id);
            if(pdf==null || pdf.Length==0) throw new InvalidOperationException("Factura sin PDF.");
            etapa="Lectura de los pagos conciliados";
            var pagos=await db.Database.SqlQuery<Guid>($"""
                SELECT "PagoId" AS "Value" FROM "FacturasFiscalesPagos" WHERE "FacturaId"={id} ORDER BY "PagoId"
                """).ToListAsync();
            if(pagos.Count==0) throw new InvalidOperationException("Factura sin pagos conciliados.");
            etapa="Generación de los comprobantes de pago";
            var adjuntos=new List<AdjuntoComprobanteFactura>();
            foreach(var pagoId in pagos)
            {
                var recibo=await comprobantesPago.GenerarAsync(pagoId);
                if(recibo is null || recibo.Value.Contenido.Length==0)
                    throw new InvalidOperationException("No se pudo generar un comprobante de pago vigente.");
                // Nombres únicos, incluso si varios recibos corresponden al mismo bebé y período.
                var nombre=$"Comprobante_pago_{adjuntos.Count+1:00}.pdf";
                adjuntos.Add(new(nombre,Convert.ToBase64String(recibo.Value.Contenido)));
            }
            // Verificar nuevamente los vínculos y el destinatario tras generar los PDF.
            etapa="Revalidación de los vínculos fiscales";
            var vigente=await LeerFacturaAsync(db,id);
            var pagosActuales=await db.Database.SqlQuery<Guid>($"""
                SELECT "PagoId" AS "Value" FROM "FacturasFiscalesPagos" WHERE "FacturaId"={id} ORDER BY "PagoId"
                """).ToListAsync();
            if(vigente==null || vigente.Estado!="EnProceso")return null;
            motivo=!pagos.SequenceEqual(pagosActuales)
                ? "Los pagos asociados cambiaron durante la preparación. Revisá la conciliación."
                : await MotivoBloqueoAsync(db,vigente);
            if(motivo!=null)
            {
                await DevolverPendienteAsync(db,id,motivo);
                return null;
            }
            if(!await EnviosHabilitadosAsync(db))
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"Estado\"='EnCola' WHERE \"Id\"={id} AND \"Estado\"='EnProceso'");
                return null;
            }
            if(await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"Destinatario\"={vigente.Destinatario},\"ResponsableNombre\"={vigente.ResponsableNombre} WHERE \"Id\"={id} AND \"Estado\"='EnProceso'")!=1)return null;
            return new(id,vigente.Destinatario!, $"Bebés Nadadores | Factura {vigente.Comprobante} y comprobante de pago",
                $"Factura_{vigente.Emisor}_{vigente.Tipo:000}_{vigente.Punto:00000}_{vigente.Numero:00000000}.pdf",Convert.ToBase64String(pdf),
                $"{vigente.Comprobante} · CUIT emisor {vigente.Emisor}",vigente.Fecha.ToString("dd/MM/yyyy",Ar),vigente.Importe.ToString("C2",Ar),adjuntos);
        }
        catch(Exception ex)
        {
            // Todavía no se entregó el mensaje a n8n: ningún correo fue enviado desde esta preparación.
            logger.LogWarning("No se pudo preparar la documentación fiscal {FacturaId}: {TipoError}",id,ex.GetType().Name);
            var detalle=ex is InvalidOperationException && ex.Message is
                ("Factura sin PDF." or "Factura sin pagos conciliados." or "No se pudo generar un comprobante de pago vigente.")
                ? ex.Message : "No se pudo completar esta etapa. Revisá los registros del servidor.";
            await RegistrarResultadoAsync(id,false,$"{etapa}: {detalle} No se entregó el correo a n8n.");
            return null;
        }
    }
    private static Task<int> DevolverPendienteAsync(AppDbContext db,Guid id,string motivo)
        =>db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"Estado\"='Pendiente',\"MotivoEstado\"={motivo} WHERE \"Id\"={id} AND \"Estado\"='EnProceso'");

    public Task ResultadoAsync(Guid id,bool enviado,string? motivo=null,string? codigo=null,string? etapa=null,string? ejecucion=null)
        => RegistrarResultadoAsync(id,enviado,enviado?null:DiagnosticoEnvioFactura.Describir(motivo,codigo,etapa,ejecucion));

    private async Task RegistrarResultadoAsync(Guid id,bool enviado,string? motivo)
    {
        await using var db=await factory.CreateDbContextAsync();
        var n=await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FacturasFiscales\" SET \"Estado\"={(enviado?"Enviado":"Error")},\"MotivoEstado\"={motivo},\"EnviadoUtc\"=CASE WHEN {enviado} THEN CURRENT_TIMESTAMP ELSE NULL END WHERE \"Id\"={id} AND \"Estado\"='EnProceso'");
        if(n==1 && !enviado)logger.LogWarning("Factura fiscal {FacturaId}: {Motivo}",id,motivo);
    }
}
