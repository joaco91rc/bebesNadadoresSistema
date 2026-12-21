using BebesNadadores.Web.Services.Facturas;
using BebesNadadores.Domain.Enums;
using static BebesNadadores.Web.Services.Facturas.PendientesDatosFiscales;

var id=Guid.NewGuid();
var adulto=new Contacto(Guid.NewGuid(),"Responsable Demo","30123456","familia@example.com","5492211234567",true,true,true);
var identidad=new IdentidadBebeFiscal
{
    BebeId=id,Titular=adulto.Nombre,Documento=adulto.Dni!,Email=adulto.Email!,
    Autorizado=true,DestinoAutorizado=true,Principal=true
};
bool TelefonoValido(string? t)=>t?.Length==13&&t.StartsWith("549");
ResumenFiscalAlumno Alumno(params IdentidadBebeFiscal[] identidades)=>new(id,"Alumno Demo",true,identidades.ToList());
Pendiente? EvaluarCaso(ResumenFiscalAlumno a,params Contacto[] c)=>Evaluar(a,c,[],TelefonoValido);
void Verificar(bool condicion,string caso)
{
    if(!condicion)throw new Exception("Fallo: "+caso);
    Console.WriteLine("OK: "+caso);
}
Verificar(TieneDatosFiscales(Alumno(identidad))&&Preparado(Alumno(identidad)),"titular registrado y habilitado");
Verificar(!TieneDatosFiscales(Alumno())&&!Preparado(Alumno()),"sin identidad fiscal registrada");
Verificar(EvaluarCaso(Alumno(identidad),adulto) is null,"alumno con destino fiscal habilitado no aparece");
Verificar(EvaluarCaso(Alumno() with {Activo=false}) is null,"no incluir bajas");
var ninguno=EvaluarCaso(Alumno())!;
Verificar(ninguno.Tiene(TipoMotivo.Responsable)&&ninguno.Tiene(TipoMotivo.Documento)&&ninguno.Tiene(TipoMotivo.Correo),"legajo vacío sin datos");
Verificar(ninguno.ParaReclamar&&!ninguno.PuedeReclamarWhatsApp,"sin inventar contacto");
var soloLegacy=EvaluarCaso(Alumno(),adulto with {Nombre="Sin nombre Legacy",Dni=null,Email=null})!;
Verificar(soloLegacy.Tiene(TipoMotivo.Responsable)&&soloLegacy.PuedeReclamarWhatsApp,"contacto de migración sin titular identificado mantiene posibilidad de reclamo");
var docEnLegajo=EvaluarCaso(Alumno(),adulto)!;
Verificar(docEnLegajo.DocumentoEnLegajo&&!docEnLegajo.ParaReclamar,"documento disponible para revisión interna");
var sinDoc=EvaluarCaso(Alumno(),adulto with {Dni=null})!;
Verificar(sinDoc.ParaReclamar&&sinDoc.PuedeReclamarWhatsApp&&MensajeWhatsApp(sinDoc).Contains("DNI o CUIL"),"reclamar documento al contacto autorizado");
var sinMail=EvaluarCaso(Alumno(),adulto with {Email=null})!;
Verificar(sinMail.Tiene(TipoMotivo.Correo)&&MensajeWhatsApp(sinMail).Contains("correo electrónico"),"reclamo de correo faltante");
var identidadDeshabilitada=new IdentidadBebeFiscal{BebeId=id,Titular=adulto.Nombre,Documento=adulto.Dni!,Email=adulto.Email!,Autorizado=false,DestinoAutorizado=false};
Verificar(TieneDatosFiscales(Alumno(identidadDeshabilitada))&&!Preparado(Alumno(identidadDeshabilitada)),"datos fiscales guardados sin autorización no cuentan como titular faltante");
var interno=EvaluarCaso(Alumno(identidadDeshabilitada),adulto)!;
Verificar(interno.Tiene(TipoMotivo.AutorizacionFiscal)&&!interno.ParaReclamar&&!interno.PuedeReclamarWhatsApp,"si sólo falta habilitar dato fiscal, revisión interna");
var noAut=EvaluarCaso(Alumno(),adulto with {Dni=null,AutorizaComunicaciones=false})!;
Verificar(noAut.Tiene(TipoMotivo.AutorizacionContacto)&&!noAut.PuedeReclamarWhatsApp,"no contactar a quien no autorizó");
var otro=adulto with {Id=Guid.NewGuid(),Nombre="Otro Demo",Principal=false,Dni=null};
var dosPrincipales=EvaluarCaso(Alumno(),adulto with {Dni=null},otro with {Principal=true})!;
Verificar(dosPrincipales.Tiene(TipoMotivo.ContactoPrincipal)&&dosPrincipales.ContactoWhatsApp is null,"no elegir arbitrariamente entre dos principales");
var principal=EvaluarCaso(Alumno(),adulto with {Dni=null},otro)!;
Verificar(principal.ContactoWhatsApp?.Id==adulto.Id,"priorizar contacto principal autorizado");
var invalidDoc=new IdentidadBebeFiscal{Documento="00000000",Titular="Titular Demo",Email="familia@example.com",DestinoAutorizado=true,Autorizado=true};
Verificar(!TieneDatosFiscales(Alumno(invalidDoc)),"no contar documento inválido como dato cargado");
Verificar(EvaluarCaso(Alumno(invalidDoc),adulto) is not null,"documento inválido no excluye de pendientes");
var horarios=Evaluar(Alumno(),[],[new(DiaSemana.Sabado,new TimeOnly(12,30)),new(DiaSemana.Lunes,new TimeOnly(15,30))],TelefonoValido)!;
Verificar(horarios.Horarios[0].Texto=="Lunes 15:30","días y horarios actuales ordenados");
Console.WriteLine("Casos de pendientes fiscales completados.");
