using System.Globalization;
using System.Net.Mail;
using System.Text;
using System.Text.RegularExpressions;
using BebesNadadores.Domain.Entities;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Infrastructure.Persistence;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualBasic.FileIO;

namespace BebesNadadores.Web.Services.Facturas;

// Regla operativa: sugerir madre con documento válido; si falta, padre.
// La sugerencia no crea datos hasta que el operador guarda el lote.
// El correo general de la planilla se considera contacto familiar del titular elegido.
public static class ImportadorDatosFamilias
{
    public sealed record Fila(string Alumno,string Turno,string Padre,string DniPadre,string Madre,string DniMadre,string Mail,string Otro,string Fuente,
        string Telefono="",string WhatsApp="",string MailMadre="",string MailPadre="",
        string TelefonoMadre="",string TelefonoPadre="",string WhatsAppMadre="",string WhatsAppPadre="");
    public sealed record Persona(string Nombre,string Documento,RelacionResponsable Relacion,string Fuente);
    public sealed record PersonaLegajo(string Nombre,string? Documento,RelacionResponsable Relacion,bool Principal,bool Activo,string? Telefono=null,string? WhatsApp=null,string? Email=null);
    public sealed record Alumno(Guid Id,string Nombre,string? EmailPrincipal,int CantidadResponsables=0,List<PersonaLegajo>? Responsables=null);
    public sealed class Revision(string nombre, List<Fila> filas, List<Persona> personas, List<Guid> coincidencias)
    {
        public string Nombre { get; }=nombre;
        public List<Fila> Filas { get; }=filas;
        public List<Persona> Personas { get; }=personas;
        public List<Guid> Coincidencias { get; }=coincidencias;
        public List<string> Advertencias {get;}=[];
        public Guid BebeId {get;set;}=coincidencias.Count==1?coincidencias[0]:Guid.Empty;
        public int PersonaIndice {get;set;}=-1;
        public string Nombres {get;set;}="";
        public string Apellidos {get;set;}="";
        public string Documento {get;set;}="";
        public string Email {get;set;}="";
        public string Telefono {get;set;}="";
        public string WhatsApp {get;set;}="";
        public bool ConflictoContacto {get;set;}
        public RelacionResponsable Relacion {get;set;}=RelacionResponsable.Otro;
        public bool PrincipalContacto {get;set;}=true;
        public bool PrincipalFiscal {get;set;}=true;
        public bool Autorizar {get;set;}=true;
        public bool Seleccionado {get;set;}
        public bool SugerenciaAutomatica {get;set;}
        public bool SugerenciaComplementaria {get;set;}
        public bool Guardado {get;set;}
        public string? Resultado {get;set;}
    }
    public static string Normal(string? s)
    {
        var limpio=new string((s??"").Normalize(NormalizationForm.FormD).Where(c=>CharUnicodeInfo.GetUnicodeCategory(c)!=UnicodeCategory.NonSpacingMark).Select(c=>char.IsLetterOrDigit(c)?char.ToLowerInvariant(c):' ').ToArray());
        return string.Join(" ",limpio.Split(' ',StringSplitOptions.RemoveEmptyEntries).OrderBy(x=>x,StringComparer.Ordinal));
    }
    static string Limpio(string? s)=>string.IsNullOrWhiteSpace(s)||s.Trim()=="-"?"":s.Trim();
    static string Documento(string? s)=>Regex.IsMatch(s??"",@"^[0-9.\- ]+$")?DocumentoFiscalReceptor.SoloDigitos(s):"";
    static string? ClaveDocumento(string? s)
    {
        var d=Documento(s);
        if(DocumentoFiscalReceptor.DniValido(d))return d.TrimStart('0');
        if(DocumentoFiscalReceptor.CuilValido(d) && new[]{"20","23","24","27"}.Contains(d[..2]))return d.Substring(2,8).TrimStart('0');
        return null;
    }
    static bool EmailValido(string? s)=>s is not null&&MailAddress.TryCreate(s,out var a)&&string.Equals(a.Address,s,StringComparison.OrdinalIgnoreCase)&&!s.Contains("..")&&s.Length<=200;
    public static bool EsLegacySinNombre(string? nombre,string? dni)=>
        Normal(nombre)==Normal("Sin nombre Legacy")
        &&(string.IsNullOrWhiteSpace(dni)||Regex.IsMatch(dni,@"^[0.\- ]+$"));

    public static string TelefonoUtil(string? valor)
    {
        var tel=Limpio(valor);
        if(tel.Length>50||!Regex.IsMatch(tel,@"^[+0-9(). \-]+$"))return "";
        var digitos=new string(tel.Where(char.IsAsciiDigit).ToArray());
        return digitos.Length is >=7 and <=15&&digitos.Any(c=>c!='0')?tel:"";
    }

    public static string WhatsAppDesdeTelefono(string? valor)
    {
        var tel=TelefonoUtil(valor);
        if(tel=="")return "";
        var url=new BebesNadadores.Infrastructure.Services.Comunicaciones.WhatsAppService().CrearUrlChat(tel);
        if(!Uri.TryCreate(url,UriKind.Absolute,out var uri))return "";
        var numero=uri.AbsolutePath.Trim('/');
        return numero.Length==13&&numero.StartsWith("549",StringComparison.Ordinal)
            &&numero.All(char.IsAsciiDigit)? "+"+numero:"";
    }

    static string ClaveTelefono(string valor)=>WhatsAppDesdeTelefono(valor) is {Length:>0} normal
        ?normal:new string(valor.Where(char.IsAsciiDigit).ToArray());

    // Los contactos específicos de la madre/padre tienen prioridad sobre el dato familiar.
    // No interpretar números en OTRO (pueden ser documentos) ni elegir correos contradictorios.
    static void CargarContactoPlanilla(Revision r)
    {
        r.ConflictoContacto=false;
        string Elegir(IEnumerable<string> especificos,IEnumerable<string> generales,Func<string,string> validar,Func<string,string> clave)
        {
            var candidatos=especificos.Select(validar).Where(x=>x!="").DistinctBy(clave,StringComparer.OrdinalIgnoreCase).ToList();
            if(candidatos.Count==0)candidatos=generales.Select(validar).Where(x=>x!="").DistinctBy(clave,StringComparer.OrdinalIgnoreCase).ToList();
            if(candidatos.Count>1){r.ConflictoContacto=true;return "";}
            return candidatos.SingleOrDefault()??"";
        }
        string ElegirRol(string madre,string padre)=>r.Relacion==RelacionResponsable.Madre?madre:r.Relacion==RelacionResponsable.Padre?padre:"";
        // Descartar los datos específicos de otra persona del mismo vínculo.
        var propias=r.Filas.Where(f=>r.Relacion==RelacionResponsable.Madre
            ?ClaveDocumento(f.DniMadre)==ClaveDocumento(r.Documento)&&Normal(f.Madre)==Normal(r.Nombres+" "+r.Apellidos)
            :r.Relacion==RelacionResponsable.Padre
                &&ClaveDocumento(f.DniPadre)==ClaveDocumento(r.Documento)&&Normal(f.Padre)==Normal(r.Nombres+" "+r.Apellidos)).ToList();
        r.Email=Elegir(propias.Select(f=>ElegirRol(f.MailMadre,f.MailPadre)),r.Filas.Select(f=>f.Mail),
            v=>EmailValido(Limpio(v))?Limpio(v):"",v=>v);
        r.Telefono=Elegir(propias.Select(f=>ElegirRol(f.TelefonoMadre,f.TelefonoPadre)),r.Filas.Select(f=>f.Telefono),TelefonoUtil,ClaveTelefono);
        r.WhatsApp=Elegir(propias.Select(f=>ElegirRol(f.WhatsAppMadre,f.WhatsAppPadre)),r.Filas.Select(f=>f.WhatsApp),TelefonoUtil,ClaveTelefono);
    }

    // Prioridad: planilla confirmada, dato válido ya registrado en la persona real,
    // y finalmente dato único del contacto de migración del MISMO alumno.
    public static string ResolverDatoContacto(string? planilla,string? existente,IEnumerable<string?> migrados,bool correo)
    {
        string Validar(string? v)=>correo?(EmailValido(Limpio(v))?Limpio(v):""):TelefonoUtil(v);
        var valor=Validar(planilla);
        if(valor!="")return valor;
        valor=Validar(existente);
        if(valor!="")return valor;
        var opciones=migrados.Select(Validar).Where(v=>v!="")
            .DistinctBy(v=>correo?v:ClaveTelefono(v),StringComparer.OrdinalIgnoreCase).ToList();
        if(opciones.Count>1)
            throw new InvalidOperationException("Hay más de un "+(correo?"correo":"teléfono")+" de migración. Elegí el correcto en la fila antes de guardar.");
        return opciones.SingleOrDefault()??"";
    }

    static bool DocumentoUtil(string? valor)
    {
        var clave=ClaveDocumento(valor);
        return clave is { Length: >=7 and <=8 } && clave.Any(c=>c!='0');
    }
    public static bool PuedeGuardar(Revision r) =>
        !r.Guardado && r.BebeId!=Guid.Empty && r.PersonaIndice>=0 && r.PersonaIndice<r.Personas.Count
        && r.Nombres.Trim().Length is >=1 and <=100 && r.Apellidos.Trim().Length is >=1 and <=100
        && DocumentoUtil(r.Documento) && !EsLegacySinNombre(r.Nombres+" "+r.Apellidos,null)
        && (string.IsNullOrWhiteSpace(r.Email)||EmailValido(r.Email.Trim()))
        && (string.IsNullOrWhiteSpace(r.Telefono)||TelefonoUtil(r.Telefono)!="")
        && (string.IsNullOrWhiteSpace(r.WhatsApp)||TelefonoUtil(r.WhatsApp)!="");

    public static void CargarPersona(Revision r,int indice)
    {
        r.PersonaIndice=indice>=0&&indice<r.Personas.Count?indice:-1;
        r.Nombres=r.Apellidos=r.Documento=r.Email=r.Telefono=r.WhatsApp="";
        r.ConflictoContacto=false;
        r.Relacion=RelacionResponsable.Otro;
        if(r.PersonaIndice<0)return;
        var p=r.Personas[r.PersonaIndice];
        var partes=p.Nombre.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        r.Nombres=partes.Length>1?string.Join(" ",partes[..^1]):p.Nombre;
        r.Apellidos=partes.Length>1?partes[^1]:"";
        r.Documento=p.Documento;r.Relacion=p.Relacion;
        CargarContactoPlanilla(r);
    }

    public static List<Fila> Leer(byte[] bytes,string archivo)
    {
        var resultado=new List<Fila>();
        void Agregar(IEnumerable<string[]> datos,string fuente)
        {
            var filas=datos.Take(2002).ToList();
            if(filas.Count>2001)throw new InvalidDataException("Máximo 2.000 filas por planilla.");
            if(filas.Count==0)return;
            int encabezado=filas.FindIndex(a=>a.Any(c=>Normal(c)=="alumno")&&a.Any(c=>Normal(c)=="padre")&&a.Any(c=>Normal(c)=="madre"));
            if(encabezado<0)throw new InvalidDataException("No se encontró el encabezado ALUMNO, PADRE, MADRE.");
            var h=filas[encabezado].Select(Normal).ToArray();
            int Col(string v)=>Array.IndexOf(h,Normal(v));
            int ColAlias(params string[] nombres)=>nombres.Select(Col).FirstOrDefault(c=>c>=0,-1);
            int padre=Col("PADRE"),madre=Col("MADRE"),dp=Col("DNI PADRE"),dm=Col("DNI MADRE");
            if(dp<0 && padre+1<h.Length && h[padre+1]=="dni")dp=padre+1;
            if(dm<0 && madre+1<h.Length && h[madre+1]=="dni")dm=madre+1;
            if(dp<0||dm<0)throw new InvalidDataException("Faltan columnas DNI de padre y madre.");
            string turno="";
            for(int i=encabezado+1;i<filas.Count;i++)
            {
                var f=filas[i]; string V(int c)=>c>=0&&c<f.Length?Limpio(f[c]):"";
                if(V(Col("TURNO"))!="")turno=V(Col("TURNO"));
                if(V(Col("ALUMNO"))=="")continue;
                var origen=V(Col("ARCHIVO")); var linea=V(Col("FILA"));
                resultado.Add(new(V(Col("ALUMNO")),turno,V(padre),V(dp),V(madre),V(dm),
                    V(ColAlias("MAIL","EMAIL","E-MAIL","CORREO","CORREO ELECTRONICO")),V(Col("OTRO")),
                    (origen==""?fuente:origen)+" · fila "+(linea==""?(i+1).ToString():linea),
                    V(ColAlias("TELEFONO","TEL","CELULAR","TELEFONO RESPONSABLE","CELULAR RESPONSABLE")),
                    V(ColAlias("WHATSAPP","WHATS APP","WHATSAPP RESPONSABLE")),
                    V(ColAlias("MAIL MADRE","EMAIL MADRE","CORREO MADRE")),
                    V(ColAlias("MAIL PADRE","EMAIL PADRE","CORREO PADRE")),
                    V(ColAlias("TELEFONO MADRE","TEL MADRE","CELULAR MADRE")),
                    V(ColAlias("TELEFONO PADRE","TEL PADRE","CELULAR PADRE")),
                    V(ColAlias("WHATSAPP MADRE","WHATS APP MADRE")),
                    V(ColAlias("WHATSAPP PADRE","WHATS APP PADRE"))));
            }
        }
        if(archivo.EndsWith(".xlsx",StringComparison.OrdinalIgnoreCase))
        {
            using var wb=new XLWorkbook(new MemoryStream(bytes));
            foreach(var hoja in wb.Worksheets)
            {
                if(hoja.LastRowUsed()==null)continue;
                int cols=Math.Min(30,hoja.LastColumnUsed()?.ColumnNumber()??1);
                Agregar(hoja.RowsUsed().Select(r=>r.Cells(1,cols).Select(c=>c.GetFormattedString(CultureInfo.InvariantCulture)).ToArray()),archivo+" / "+hoja.Name);
            }
        }
        else if(archivo.EndsWith(".csv",StringComparison.OrdinalIgnoreCase))
        {
            var texto=Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            using var parser=new TextFieldParser(new StringReader(texto));
            parser.SetDelimiters(texto.Split('\n')[0].Contains(';')?";":",");parser.HasFieldsEnclosedInQuotes=true;
            var filas=new List<string[]>(); while(!parser.EndOfData&&filas.Count<2002)filas.Add(parser.ReadFields()??[]);
            Agregar(filas,archivo);
        }
        else throw new InvalidDataException("Seleccioná planillas XLSX o CSV.");
        return resultado;
    }
    public static async Task<List<Alumno>> AlumnosAsync(IDbContextFactory<AppDbContext> factory)
    {
        await using var db=await factory.CreateDbContextAsync();
        var alumnos=await db.Bebes.AsNoTracking().Where(b=>b.Estado==EstadoBebe.Activo).OrderBy(b=>b.Apellido).ThenBy(b=>b.Nombre)
            .Select(b=>new {b.Id,b.Nombre,b.Apellido}).ToListAsync();
        // La existencia del responsable no es una condición para seleccionar al alumno.
        // Mostrar en la vista previa también a los legajos sin ningún vínculo.
        var contactos=await db.BebesResponsables.AsNoTracking().Select(r=>new {
            r.BebeId,r.EsContactoPrincipal,r.Responsable.Email,r.Responsable.Nombre,r.Responsable.Apellido,
            r.Responsable.Dni,r.Responsable.Activo,r.Relacion,r.Responsable.Telefono,r.Responsable.WhatsApp
        }).ToListAsync();
        var lookup=contactos.ToLookup(r=>r.BebeId);
        return alumnos.Select(b=>{
            var legajo=lookup[b.Id].ToList();
            var principales=legajo.Where(r=>r.EsContactoPrincipal).ToList();
            return new Alumno(b.Id,(b.Nombre+" "+b.Apellido).Trim(),principales.Count==1?principales[0].Email:null,legajo.Count,
                legajo.Select(r=>new PersonaLegajo((r.Nombre+" "+r.Apellido).Trim(),r.Dni,r.Relacion,r.EsContactoPrincipal,r.Activo,r.Telefono,r.WhatsApp,r.Email)).ToList());
        }).ToList();
    }
    // Cambia únicamente las filas del grupo complementario; las sugeridas en la
    // planilla y las confirmadas manualmente de otros grupos conservan su selección.
    public static bool EsComplementariaSeleccionable(Revision r)=>r.SugerenciaComplementaria&&PuedeGuardar(r);
    public static void SeleccionarComplementarias(IEnumerable<Revision> revisiones,bool seleccionar)
    {
        foreach(var r in revisiones.Where(EsComplementariaSeleccionable))
            r.Seleccionado=seleccionar;
    }

    private static void PrepararComplementaria(Revision r,Alumno? alumno,
        ILookup<string?,string> nombresPorDocumento)
    {
        // No usar el legajo para resolver alumnos con coincidencia ambigua.
        if(alumno is null||r.BebeId==Guid.Empty)return;
        var candidatos=r.Personas.Select((p,i)=>(Persona:p,Indice:i))
            .Where(x=>DocumentoUtil(x.Persona.Documento)&&x.Persona.Nombre.Split(' ',StringSplitOptions.RemoveEmptyEntries).Length>=2)
            .ToList();
        // Otros titulares de la planilla (p. ej. tutor) sólo cuando es uno inequívoco.
        // Si hay varias personas válidas sin prioridad, conservar revisión manual.
        if(candidatos.Count>1)return;
        if(candidatos.Count==1)
        {
            var candidato=candidatos[0];
            var clave=ClaveDocumento(candidato.Persona.Documento);
            if(nombresPorDocumento[clave].Any(n=>n!=Normal(candidato.Persona.Nombre)))return;
            CargarPersona(r,candidato.Indice);
            r.SugerenciaComplementaria=PuedeGuardar(r)&&!r.ConflictoContacto;
            return;
        }

        // Si faltan los datos del titular de la planilla, utilizar únicamente
        // responsables activos que YA pertenezcan al legajo de ese mismo bebé.
        // Cuando la planilla trae nombres sin DNI utilizable, exigir nombre
        // coincidente para no asociar otra persona por descarte.
        var nombresFuente=r.Personas.Select(p=>Normal(p.Nombre)).Where(n=>n!="").ToHashSet();
        var opcionesLegajo=(alumno.Responsables??[]).Where(p=>p.Activo&&!EsLegacySinNombre(p.Nombre,p.Documento)
            &&p.Nombre.Split(' ',StringSplitOptions.RemoveEmptyEntries).Length>=2
            &&(nombresFuente.Count==0||nombresFuente.Contains(Normal(p.Nombre)))).ToList();
        // Incluso si no se puede elegir automáticamente, dejar las personas del
        // legajo en el selector para que el operador pueda resolver el caso.
        var indicesLegajo=new List<(PersonaLegajo Persona,int Indice)>();
        foreach(var p in opcionesLegajo)
        {
            int indice=r.Personas.FindIndex(x=>Normal(x.Nombre)==Normal(p.Nombre)
                &&ClaveDocumento(x.Documento)==ClaveDocumento(p.Documento)&&x.Relacion==p.Relacion);
            if(indice<0)
            {
                indice=r.Personas.Count;
                r.Personas.Add(new Persona(p.Nombre,p.Documento??"",p.Relacion,"Responsable existente en el legajo"));
            }
            indicesLegajo.Add((p,indice));
        }
        var legajo=indicesLegajo.Where(p=>DocumentoUtil(p.Persona.Documento)).ToList();
        var preferidos=legajo.Where(p=>p.Persona.Relacion==RelacionResponsable.Madre).ToList();
        if(preferidos.Count==0)preferidos=legajo.Where(p=>p.Persona.Relacion==RelacionResponsable.Padre).ToList();
        if(preferidos.Count==0)preferidos=legajo.Where(p=>p.Persona.Principal).ToList();
        if(preferidos.Count!=1)
        {
            if(preferidos.Count>1)r.Advertencias.Add("El legajo tiene varios responsables del vínculo prioritario; revisá el titular.");
            return;
        }
        var elegido=preferidos[0];
        var claveLegajo=ClaveDocumento(elegido.Persona.Documento);
        if(nombresPorDocumento[claveLegajo].Any(n=>n!=Normal(elegido.Persona.Nombre)))
        {
            r.Advertencias.Add("El documento del responsable del legajo aparece con otro nombre en la planilla.");
            return;
        }
        CargarPersona(r,elegido.Indice);
        r.SugerenciaComplementaria=PuedeGuardar(r)&&!r.ConflictoContacto;
        // No seleccionar hasta que el usuario active el grupo complementario.
    }

    public static List<Revision> Preparar(List<Fila> filas,List<Alumno> alumnos)
    {
        var lookup=alumnos.ToLookup(a=>Normal(a.Nombre));
        var salida=filas.GroupBy(f=>Normal(f.Alumno)).Where(g=>g.Key!="").Select(g=>{
            var personas=new List<Persona>();
            void Agregar(string n,string d,RelacionResponsable r,string fuente)
            {
                if(n=="")return;
                if(n.StartsWith("(mama)",StringComparison.OrdinalIgnoreCase)){r=RelacionResponsable.Madre;n=n[6..].Trim();}
                if(n.StartsWith("(abuela)",StringComparison.OrdinalIgnoreCase)){r=RelacionResponsable.Otro;n=n[8..].Trim();}
                personas.Add(new(n,d,r,fuente));
            }
            foreach(var f in g){
                Agregar(f.Padre,f.DniPadre,RelacionResponsable.Padre,f.Fuente);Agregar(f.Madre,f.DniMadre,RelacionResponsable.Madre,f.Fuente);
                foreach(Match m in Regex.Matches(f.Otro,@"\b(abuelo|abuela)\s*:\s*(.+?)\s*\.?\s*DNI\s*:\s*([0-9.\-]+)",RegexOptions.IgnoreCase))
                    Agregar(m.Groups[2].Value.Trim(),m.Groups[3].Value,RelacionResponsable.Otro,f.Fuente);
            }
            // Agrupar repeticiones del mismo titular y DNI/CUIL equivalente.
            // Si existe un CUIL real de esa persona, conservarlo antes que el DNI.
            var unicas=personas.GroupBy(p=>(Normal(p.Nombre),ClaveDocumento(p.Documento)??Documento(p.Documento),p.Relacion))
                .Select(p=>p.OrderByDescending(x=>Documento(x.Documento).Length==11 && DocumentoUtil(x.Documento)).First()).ToList();
            return new Revision(g.First().Alumno,g.ToList(),unicas,lookup[g.Key].Select(a=>a.Id).ToList());
        }).OrderBy(r=>r.Nombre).ToList();
        var nombresPorDocumento=salida.SelectMany(r=>r.Personas).Where(p=>DocumentoUtil(p.Documento))
            .ToLookup(p=>ClaveDocumento(p.Documento),p=>Normal(p.Nombre));
        var contradictorios=nombresPorDocumento.Where(g=>g.Distinct().Count()>1).Select(g=>g.Key).ToHashSet();
        var alumnosPorId=alumnos.ToDictionary(a=>a.Id);
        foreach(var r in salida)
        {
            if(r.Personas.Any(p=>ClaveDocumento(p.Documento)==null))r.Advertencias.Add("Hay documentos vacíos o no válidos: revisá la fuente.");
            if(r.Personas.Any(p=>contradictorios.Contains(ClaveDocumento(p.Documento))))r.Advertencias.Add("Un documento figura con nombres distintos en el lote.");
            if(r.Personas.GroupBy(p=>Normal(p.Nombre)).Any(g=>g.Select(p=>ClaveDocumento(p.Documento)).Where(d=>d!=null).Distinct().Count()>1))r.Advertencias.Add("Una persona figura con documentos diferentes.");
            if(r.Filas.Select(f=>f.Mail).Where(m=>m!="").Distinct(StringComparer.OrdinalIgnoreCase).Count()>1)r.Advertencias.Add("Hay distintos correos en las planillas del alumno; verificá el destino familiar.");

            // Una madre sin documento utilizable no impide importar al padre.
            // Si hay dos madres (o dos padres como segunda opción) válidos y distintos,
            // no elegimos arbitrariamente: esa fila queda para revisión manual.
            var candidatos=r.Personas.Select((p,i)=>(Persona:p,Indice:i))
                .Where(x=>DocumentoUtil(x.Persona.Documento)&&x.Persona.Nombre.Split(' ',StringSplitOptions.RemoveEmptyEntries).Length>=2)
                .ToList();
            var preferidos=candidatos.Where(x=>x.Persona.Relacion==RelacionResponsable.Madre).ToList();
            if(preferidos.Count==0)preferidos=candidatos.Where(x=>x.Persona.Relacion==RelacionResponsable.Padre).ToList();
            if(preferidos.Count!=1)
            {
                if(preferidos.Count>1)
                    r.Advertencias.Add("Hay más de un titular válido del vínculo prioritario; elegí el correcto.");
                else
                    PrepararComplementaria(r,alumnosPorId.GetValueOrDefault(r.BebeId),nombresPorDocumento);
                continue;
            }
            var elegido=preferidos[0];
            CargarPersona(r,elegido.Indice);
            var clave=ClaveDocumento(elegido.Persona.Documento);
            var nombre=Normal(elegido.Persona.Nombre);
            bool contradice=r.Personas.Where(p=>Normal(p.Nombre)==nombre&&DocumentoUtil(p.Documento))
                .Select(p=>ClaveDocumento(p.Documento)).Distinct().Count()>1;
            if(!contradictorios.Contains(clave)&&!contradice&&PuedeGuardar(r)&&!r.ConflictoContacto)
                r.Seleccionado=r.SugerenciaAutomatica=true;

        }
        // Si el mismo adulto (p. ej. hermanos) figura con distintos contactos en
        // este lote, no sobrescribir su registro global según el orden de las filas.
        foreach(var grupo in salida.Where(r=>r.PersonaIndice>=0&&DocumentoUtil(r.Documento)).GroupBy(r=>ClaveDocumento(r.Documento)))
        {
            bool conflicto=grupo.Select(r=>r.Email).Where(v=>v!="").Distinct(StringComparer.OrdinalIgnoreCase).Count()>1
                ||grupo.Select(r=>r.Telefono).Where(v=>v!="").Select(ClaveTelefono).Distinct().Count()>1
                ||grupo.Select(r=>r.WhatsApp).Where(v=>v!="").Select(ClaveTelefono).Distinct().Count()>1;
            if(!conflicto)continue;
            foreach(var r in grupo)
            {
                r.Seleccionado=r.SugerenciaAutomatica=r.SugerenciaComplementaria=false;
                r.Advertencias.Add("El mismo titular tiene contactos diferentes en el lote; verificá el dato antes de guardar.");
            }
        }
        return salida;
    }
    // Esta operación es atómica para un alumno y un titular. No toca cuotas, pagos ni facturas.
    public static async Task<string> AplicarAsync(IDbContextFactory<AppDbContext> factory,Revision r,Guid usuario,bool confirmarDestinos=false)
    {
        if(!r.Seleccionado || !PuedeGuardar(r))
            throw new InvalidOperationException("Elegí alumno y titular, y confirmá la fila.");
        var nombre=r.Nombres.Trim();var apellido=r.Apellidos.Trim();
        var doc=Documento(r.Documento);var clave=ClaveDocumento(doc);
        if(clave is null||!DocumentoUtil(doc))
            throw new InvalidOperationException("Revisá el DNI/CUIL del titular.");
        var titular=Normal(nombre+" "+apellido);
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if(!await db.Bebes.AnyAsync(b=>b.Id==r.BebeId&&b.Estado==EstadoBebe.Activo))
            throw new InvalidOperationException("El alumno ya no está activo.");
        var vinculados=await db.BebesResponsables.Include(b=>b.Responsable).Where(b=>b.BebeId==r.BebeId).ToListAsync();
        // Sólo el marcador exacto creado por SplitLegacyName cuando no había nombre.
        // Nunca eliminar vínculos de personas reales o con documento identificado.
        var legacy=vinculados.Where(v=>EsLegacySinNombre(v.Responsable.Nombre+" "+v.Responsable.Apellido,v.Responsable.Dni)).ToList();
        var idsLegacy=legacy.Select(v=>v.ResponsableId).ToArray();
        var contactosReales=vinculados.Where(v=>!idsLegacy.Contains(v.ResponsableId)).ToList();
        if(idsLegacy.Length>0&&await db.Database.SqlQuery<bool>(
            $"SELECT EXISTS (SELECT 1 FROM \"BebesIdentidadesFiscales\" WHERE \"BebeId\"={r.BebeId} AND \"ResponsableId\"=ANY({idsLegacy})) AS \"Value\"").SingleAsync())
            throw new InvalidOperationException("Un contacto de migración tiene una identidad fiscal vinculada; revisá esa identidad antes de consolidar.");

        var responsables=await db.Responsables.ToListAsync();
        var porDoc=responsables.Where(p=>ClaveDocumento(p.Dni)==clave).ToList();
        if(porDoc.Count>1)throw new InvalidOperationException("Documento repetido en responsables; revisar manualmente.");
        var porNombre=contactosReales.Where(v=>Normal(v.Responsable.Nombre+" "+v.Responsable.Apellido)==titular).Select(v=>v.Responsable).ToList();
        if(porNombre.Count>1)throw new InvalidOperationException("Nombre repetido en el legajo; revisar manualmente.");
        if(porNombre.Count==1 && !string.IsNullOrWhiteSpace(porNombre[0].Dni) && ClaveDocumento(porNombre[0].Dni)!=clave)
            throw new InvalidOperationException("El DNI del responsable existente es distinto. No se sobrescribió.");
        if(porDoc.Count==1 && (Normal(porDoc[0].Nombre+" "+porDoc[0].Apellido)!=titular || (porNombre.Count==1 && porNombre[0].Id!=porDoc[0].Id)))
            throw new InvalidOperationException("El documento pertenece a otro nombre o responsable. Revisá el legajo y la planilla.");
        var persona=porDoc.SingleOrDefault()??porNombre.SingleOrDefault();
        bool responsableNuevo=persona is null;
        if(persona is null)
        {
            persona=new Responsable{Nombre=nombre,Apellido=apellido,Dni=clave,CreadoPorUsuarioId=usuario};db.Responsables.Add(persona);
        }
        else
        {
            if(!persona.Activo)throw new InvalidOperationException("El responsable está inactivo; revisar manualmente.");
            if(string.IsNullOrWhiteSpace(persona.Dni))persona.Dni=clave;
            persona.ModificadoUtc=DateTimeOffset.UtcNow;persona.ModificadoPorUsuarioId=usuario;
        }
        var identidades=await db.Database.SqlQuery<IdentidadBebeFiscal>(
            $"SELECT * FROM \"BebesIdentidadesFiscalesVigentes\" WHERE \"BebeId\"={r.BebeId}").ToListAsync();
        var existentes=identidades.Where(i=>ClaveDocumento(i.Documento)==clave).ToList();
        if(existentes.Count>1||existentes.Any(i=>Normal(i.Titular)!=titular || (i.ResponsableId.HasValue&&i.ResponsableId!=persona.Id)))
            throw new InvalidOperationException("Ya existe una identidad fiscal equivalente con datos distintos; revisar en Datos fiscales.");

        // El campo de email de la vista fiscal corresponde al contacto principal,
        // no necesariamente al titular. No copiarlo de otro contacto real.
        var principalesReales=contactosReales.Where(v=>v.EsContactoPrincipal).ToList();
        var principalMigrado=legacy.Where(v=>v.EsContactoPrincipal).ToList();
        var mailsMigrados=legacy.Select(v=>(string?)v.Responsable.Email).ToList();
        if(principalesReales.Count==0||principalesReales.Count==1&&principalesReales[0].ResponsableId==persona.Id)
            mailsMigrados.AddRange(existentes.Select(i=>(string?)i.Email));
        var email=ResolverDatoContacto(r.Email,persona.Email,mailsMigrados,true);
        var telPlanilla=TelefonoUtil(r.Telefono);
        if(telPlanilla=="")telPlanilla=TelefonoUtil(r.WhatsApp);
        var telefono=ResolverDatoContacto(telPlanilla,persona.Telefono,legacy.Select(v=>v.Responsable.Telefono),false);
        // Priorizar WhatsApp explícito de la planilla. Si sólo trae teléfono,
        // usarlo también para WhatsApp cuando tiene formato argentino completo.
        var waPlanilla=TelefonoUtil(r.WhatsApp);
        if(waPlanilla=="")waPlanilla=WhatsAppDesdeTelefono(r.Telefono);
        var whatsapp=ResolverDatoContacto(waPlanilla,persona.WhatsApp,legacy.Select(v=>v.Responsable.WhatsApp),false);
        if(telefono=="")telefono=ResolverDatoContacto(r.WhatsApp,persona.Telefono,legacy.Select(v=>v.Responsable.WhatsApp),false);
        if(whatsapp=="")whatsapp=WhatsAppDesdeTelefono(telefono);
        // Si no se encontró un sustituto usable, no perder un valor real anterior
        // por más que deba quedar pendiente de revisión.
        if(email=="")email=persona.Email;
        if(telefono=="")telefono=persona.Telefono;
        if(whatsapp=="")whatsapp=persona.WhatsApp;
        persona.Email=email;persona.Telefono=telefono;persona.WhatsApp=whatsapp;
        if(string.IsNullOrWhiteSpace(persona.Domicilio))
        {
            var domicilios=legacy.Select(v=>v.Responsable.Domicilio).Where(v=>!string.IsNullOrWhiteSpace(v)).Distinct().ToList();
            if(domicilios.Count==1)persona.Domicilio=domicilios[0];
        }

        var vinculo=contactosReales.SingleOrDefault(v=>v.ResponsableId==persona.Id);
        bool vinculoNuevo=vinculo is null;
        if(vinculo is null)
        {
            vinculo=new BebeResponsable{BebeId=r.BebeId,ResponsableId=persona.Id,Responsable=persona,Relacion=r.Relacion,AutorizaComunicaciones=false};
            db.BebesResponsables.Add(vinculo);contactosReales.Add(vinculo);
        }
        else if(vinculo.Relacion==RelacionResponsable.Otro&&r.Relacion!=RelacionResponsable.Otro)
            vinculo.Relacion=r.Relacion;

        // No cambiar un principal real distinto. Reemplazar un principal ficticio
        // por el titular real, y conservar su autorización si ya la tenía esa familia.
        bool promover=principalesReales.Count==0&&(r.PrincipalContacto||principalMigrado.Count>0);
        bool heredar=promover&&principalMigrado.Count==1&&principalMigrado[0].Responsable.Activo
            &&principalMigrado[0].AutorizaComunicaciones&&r.Autorizar;
        // Si la familia no autorizaba, no habilitarla por descarte.
        if(heredar) vinculo.AutorizaComunicaciones=true;
        if(vinculoNuevo&&legacy.Count==0&&confirmarDestinos&&r.Autorizar)
            vinculo.AutorizaComunicaciones=true;

        // Desvincular solamente de este bebé. Conservar los IDs históricos a los
        // que apuntan pagos, invitaciones u otros registros. No borrar responsables.
        foreach(var viejo in legacy)
        {
            db.BebesResponsables.Remove(viejo);
            if(!await db.BebesResponsables.AnyAsync(v=>v.ResponsableId==viejo.ResponsableId&&v.BebeId!=r.BebeId))
            {
                viejo.Responsable.Activo=false;
                viejo.Responsable.ModificadoUtc=DateTimeOffset.UtcNow;
                viejo.Responsable.ModificadoPorUsuarioId=usuario;
            }
        }
        // Persistir primero la desvinculación para evitar dos principales
        // transitorios si la base posee un índice único de contacto principal.
        await db.SaveChangesAsync();
        if(promover)vinculo.EsContactoPrincipal=true;
        var cp=contactosReales.Where(v=>v.EsContactoPrincipal).ToList();
        bool destinoValido=cp.Count==1&&cp[0].Responsable.Activo
            &&cp[0].AutorizaComunicaciones&&EmailValido(cp[0].Responsable.Email);
        bool autorizar=r.Autorizar&&confirmarDestinos&&destinoValido;
        bool principalFiscal=r.PrincipalFiscal&&!identidades.Any(i=>i.Principal);
        var identidadId=existentes.Count==0?Guid.NewGuid():existentes[0].Id;
        await db.SaveChangesAsync();

        if(existentes.Count==0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "BebesIdentidadesFiscales" ("Id","BebeId","Documento","Titular","Email","Principal","Autorizado","ResponsableId")
                VALUES ({identidadId},{r.BebeId},{doc},{""},{""},{principalFiscal},{autorizar},{persona.Id})
                """);
        }
        else
        {
            var existente=existentes[0];
            // Reusar la misma identidad fiscal (no duplicar ni desvincular facturas).
            if(existente.ResponsableId is null||autorizar&&!existente.Autorizado)
            {
                var actualizada=await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "BebesIdentidadesFiscales"
                    SET "ResponsableId"={persona.Id},"Titular"={""},
                        "Autorizado"=("Autorizado" OR {autorizar})
                    WHERE "Id"={existente.Id} AND "BebeId"={r.BebeId}
                        AND "Documento"={existente.Documento}
                        AND ("ResponsableId" IS NULL OR "ResponsableId"={persona.Id})
                    """);
                if(actualizada!=1)throw new InvalidOperationException("Cambió la identidad fiscal; recargá el lote.");
            }
        }

        var vinculoVerificado=await db.BebesResponsables.AsNoTracking()
            .AnyAsync(v=>v.BebeId==r.BebeId&&v.ResponsableId==persona.Id&&v.Responsable.Activo
                &&v.Responsable.Email==email&&v.Responsable.Telefono==telefono&&v.Responsable.WhatsApp==whatsapp);
        var quedaLegacy=idsLegacy.Length>0&&await db.BebesResponsables.AsNoTracking()
            .AnyAsync(v=>v.BebeId==r.BebeId&&idsLegacy.Contains(v.ResponsableId));
        var fiscalVerificado=await db.Database.SqlQuery<IdentidadBebeFiscal>(
            $"SELECT * FROM \"BebesIdentidadesFiscalesVigentes\" WHERE \"Id\"={identidadId} AND \"BebeId\"={r.BebeId} AND \"ResponsableId\"={persona.Id}").SingleOrDefaultAsync();
        if(!vinculoVerificado||quedaLegacy||fiscalVerificado is null||ClaveDocumento(fiscalVerificado.Documento)!=clave
            ||string.IsNullOrWhiteSpace(fiscalVerificado.Titular))
            throw new InvalidOperationException("No se pudo verificar el responsable, la consolidación y su identidad fiscal. No se guardó la fila.");
        await tx.CommitAsync();

        string resultadoResponsable=responsableNuevo?"Responsable real creado y agregado al legajo."
            :vinculoNuevo?"Responsable existente agregado al legajo.":"Responsable del legajo actualizado.";
        string resultadoLegacy=legacy.Count>0?$" {legacy.Count} contacto(s) sin nombre Legacy desvinculado(s); historial conservado.":"";
        string resultadoFiscal=existentes.Count==0?" Documento fiscal creado.":" Documento fiscal existente conservado y verificado.";
        string pendiente=fiscalVerificado.ListoParaFacturar?" Listo para recibir facturas.":" Envío pendiente: revisar correo y autorización.";
        return resultadoResponsable+resultadoLegacy+resultadoFiscal+pendiente;
    }
}
