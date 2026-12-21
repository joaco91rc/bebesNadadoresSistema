using System.Net.Mail;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Domain.Entities;
using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BebesNadadores.Web.Services.Facturas;

public static class PendientesDatosFiscales
{
    public enum TipoMotivo
    {
        Documento, Responsable, ContactoPrincipal, Correo,
        AutorizacionContacto, AutorizacionFiscal, DestinoFiscal
    }

    public sealed record Motivo(TipoMotivo Tipo,string Texto);
    public sealed record Contacto(Guid Id,string Nombre,string? Dni,string? Email,string? WhatsApp,
        bool Activo,bool Principal,bool AutorizaComunicaciones);
    public sealed record Horario(DiaSemana Dia,TimeOnly Hora)
    {
        public static string TextoDia(DiaSemana dia)=>dia switch
        {
            DiaSemana.Miercoles=>"Miércoles",
            DiaSemana.Sabado=>"Sábado",
            _=>dia.ToString()
        };
        public string Texto=>$"{TextoDia(Dia)} {Hora:HH:mm}";
    }
    public sealed record Pendiente(Guid BebeId,string Alumno,List<Motivo> Motivos,
        Contacto? Principal,Contacto? ContactoWhatsApp,List<Horario> Horarios,bool DocumentoEnLegajo)
    {
        public bool Tiene(TipoMotivo motivo)=>Motivos.Any(m=>m.Tipo==motivo);
        // Un documento ya presente en el legajo puede ser incorporado desde
        // Datos fiscales, previo control del titular; se distingue de un DNI faltante.
        public bool ParaReclamar=>Tiene(TipoMotivo.Responsable)
            ||Tiene(TipoMotivo.Correo)||Tiene(TipoMotivo.AutorizacionContacto)
            ||(Tiene(TipoMotivo.Documento)&&!DocumentoEnLegajo);
        public bool PuedeReclamarWhatsApp=>ParaReclamar&&ContactoWhatsApp is not null;
    }

    public static bool DocumentoValido(string? valor)
    {
        if(string.IsNullOrWhiteSpace(valor)||valor.Any(c=>!char.IsAsciiDigit(c)&&c!='-'&&c!='.'&&c!=' '))return false;
        var doc=DocumentoFiscalReceptor.SoloDigitos(valor);
        return doc.Any(c=>c!='0')&&DocumentoFiscalReceptor.Valido(doc);
    }

    public static bool CorreoValido(string? valor)=>!string.IsNullOrWhiteSpace(valor)
        &&MailAddress.TryCreate(valor.Trim(),out var direccion)
        &&string.Equals(direccion.Address,valor.Trim(),StringComparison.OrdinalIgnoreCase)
        &&!valor.Contains("..");

    private static bool IdentidadValida(IdentidadBebeFiscal identidad)=>
        DocumentoValido(identidad.Documento)&&!string.IsNullOrWhiteSpace(identidad.Titular);

    // Identidad registrada y destino habilitado son dos estados diferentes.
    public static bool TieneDatosFiscales(ResumenFiscalAlumno alumno)=>
        alumno.Identidades.Any(IdentidadValida);

    public static bool Preparado(ResumenFiscalAlumno alumno)=>
        alumno.Identidades.Any(i=>IdentidadValida(i)&&i.ListoParaFacturar);

    // Padrón de la grilla habitual vigente HOY, considerando todos los días de
    // la semana. No cuenta sesiones de recupero, alumnos sin turno ni reservas
    // del próximo ciclo. Consultar el vínculo, no el flag Activo del bebé solo.
    public static IQueryable<InscripcionTurno> VinculosTurneraVigente(AppDbContext db,DateOnly hoy)=>
        db.InscripcionesTurnos.AsNoTracking().Where(t=>
            t.Inscripcion.Bebe.Estado==EstadoBebe.Activo
            &&t.Inscripcion.Estado==EstadoInscripcion.Activa
            &&t.Inscripcion.FechaInicio<=hoy
            &&(!t.Inscripcion.FechaFin.HasValue||t.Inscripcion.FechaFin.Value>=hoy)
            &&t.Turno.Estado==EstadoTurno.Activo
            &&t.Turno.VigenteDesde<=hoy
            &&(!t.Turno.VigenteHasta.HasValue||t.Turno.VigenteHasta.Value>=hoy)
            &&t.Turno.CicloLectivo!=null
            &&t.Turno.CicloLectivo.Estado==EstadoCicloLectivo.Publicado
            &&t.Turno.CicloLectivo.FechaInicio<=hoy
            &&t.Turno.CicloLectivo.FechaFin>=hoy);

    public static Pendiente? Evaluar(ResumenFiscalAlumno alumno,IEnumerable<Contacto> responsables,
        IEnumerable<Horario> horarios,Func<string?,bool> telefonoValido)
    {
        if(!alumno.Activo||Preparado(alumno))return null;
        var contactos=responsables.ToList();
        var activos=contactos.Where(c=>c.Activo).ToList();
        var principales=contactos.Where(c=>c.Principal).ToList();
        var principal=principales.Count==1&&principales[0].Activo?principales[0]:null;
        var idsValidas=alumno.Identidades.Where(IdentidadValida).ToList();
        var docEnLegajo=activos.Any(c=>DocumentoValido(c.Dni));
        var soloLegacy=activos.Count>0&&activos.All(c=>ImportadorDatosFamilias.EsLegacySinNombre(c.Nombre,c.Dni));
        var motivos=new List<Motivo>();

        if(idsValidas.Count==0)
            motivos.Add(new(TipoMotivo.Documento,docEnLegajo
                ?"Sin titular fiscal registrado (hay DNI/CUIL en legajo)"
                :"Falta DNI/CUIL del titular fiscal"));
        if(activos.Count==0||soloLegacy)
            motivos.Add(new(TipoMotivo.Responsable,soloLegacy?"Falta identificar al responsable del contacto migrado":"Sin responsable activo en el legajo"));

        if(principal is null)
        {
            motivos.Add(new(TipoMotivo.ContactoPrincipal,principales.Count>1
                ?"Hay más de un contacto principal"
                :"Falta contacto principal activo"));
            // Si no hay correo en ningún contacto, también es necesario solicitarlo.
            if(!activos.Any(c=>CorreoValido(c.Email)))
                motivos.Add(new(TipoMotivo.Correo,"Falta correo para recibir comprobantes"));
        }
        else
        {
            if(!CorreoValido(principal.Email))
                motivos.Add(new(TipoMotivo.Correo,"Falta correo válido del contacto principal"));
            if(!principal.AutorizaComunicaciones)
                motivos.Add(new(TipoMotivo.AutorizacionContacto,"Contacto principal sin autorización de comunicaciones"));
        }

        if(idsValidas.Count>0&&!idsValidas.Any(i=>i.Autorizado))
            motivos.Add(new(TipoMotivo.AutorizacionFiscal,"Falta habilitar el documento fiscal"));

        // Si la identidad figura autorizada pero el destino no está habilitado
        // y no hay otro motivo detectable, el caso requiere revisión fiscal.
        if(motivos.Count==0)
            motivos.Add(new(TipoMotivo.DestinoFiscal,"Revisar identidad y destinatario fiscal"));

        // Se usa el principal autorizado; si no lo hay disponible, sólo un
        // contacto autorizado inequívoco del mismo legajo. Nunca se elige al azar.
        var candidatos=activos.Where(c=>c.AutorizaComunicaciones&&telefonoValido(c.WhatsApp)).ToList();
        var preferidos=candidatos.Where(c=>c.Principal).ToList();
        var whatsapp=preferidos.Count==1?preferidos[0]:
            preferidos.Count==0&&candidatos.Count==1?candidatos[0]:null;
        return new Pendiente(alumno.Id,alumno.Nombre,motivos,principal,whatsapp,
            horarios.Distinct().OrderBy(h=>h.Dia).ThenBy(h=>h.Hora).ToList(),docEnLegajo);
    }

    public static string MensajeWhatsApp(Pendiente item)
    {
        var solicitudes=new List<string>();
        if(item.Tiene(TipoMotivo.Documento)&&!item.DocumentoEnLegajo)
            solicitudes.Add("nombre, apellido y DNI o CUIL de la persona a cuyo nombre se emitirá la factura");
        if(item.Tiene(TipoMotivo.Responsable))
            solicitudes.Add(item.ContactoWhatsApp is not null?"nombre y apellido del responsable":"nombre y apellido del responsable y un teléfono de contacto");
        if(item.Tiene(TipoMotivo.Correo))
            solicitudes.Add("correo electrónico donde quieren recibir los comprobantes");
        if(item.Tiene(TipoMotivo.AutorizacionContacto))
            solicitudes.Add("confirmación de que podemos enviar los comprobantes al contacto principal");
        if(solicitudes.Count==0)
            throw new InvalidOperationException("Este caso requiere revisión interna, no reclamar datos por WhatsApp.");
        return $"¡Hola! Somos Bebés Nadadores. Estamos actualizando los datos de facturación de {item.Alumno}. "
            +"¿Nos podrían confirmar lo siguiente?\n\n"
            +string.Join("\n",solicitudes.Select(s=>"- "+s))+"\n\n¡Muchas gracias!";
    }
}
