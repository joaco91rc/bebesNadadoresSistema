using BebesNadadores.Domain.Enums;
using static BebesNadadores.Web.Services.Facturas.ImportadorDatosFamilias;

var alumno=new Alumno(Guid.NewGuid(),"Alumno Demo",null);
List<Alumno> alumnos=[alumno];
Fila Fuente(string madre="Madre Demo",string dniMadre="30123456",string padre="Padre Demo",string dniPadre="31123456",string nombre="Alumno Demo")
    =>new(nombre,"Lunes 15:30",padre,dniPadre,madre,dniMadre,"familia@example.com","","Prueba sintética");
void Verificar(bool condicion,string caso)
{
    if(!condicion)throw new Exception("Fallo: "+caso);
    Console.WriteLine("OK: "+caso);
}
Revision Caso(params Fila[] filas)=>Preparar(filas.ToList(),alumnos).Single();

var ambos=Caso(Fuente());
Verificar(ambos.Seleccionado&&ambos.Relacion==RelacionResponsable.Madre&&ambos.Documento=="30123456","madre antes que padre");
Verificar(alumno.CantidadResponsables==0&&ambos.Seleccionado,"legajo sin responsables no bloquea la selección");
var conResponsable=Preparar([Fuente()],[alumno with { CantidadResponsables=1 }]).Single();
Verificar(conResponsable.Seleccionado,"legajo con responsable tampoco bloquea la selección");
Verificar(ambos.PrincipalContacto&&ambos.PrincipalFiscal&&ambos.Autorizar,"opciones tildadas");
Verificar(ambos.Email=="familia@example.com","usar el correo familiar único de la planilla");
Verificar(Caso(Fuente() with {MailMadre="madre@example.com",MailPadre="padre@example.com"}).Email=="madre@example.com","priorizar el correo específico del titular");
var padreConMail= Caso(Fuente(dniMadre:"") with {MailMadre="madre@example.com",MailPadre="padre@example.com"});
Verificar(padreConMail.Email=="padre@example.com","no usar el correo específico de la madre si se elige el padre");
var variosMails=Caso(Fuente(),Fuente() with {Mail="otro@example.com"});
Verificar(variosMails.ConflictoContacto&&!variosMails.Seleccionado,"no seleccionar automáticamente correos contradictorios");
var conTelefono=Caso(Fuente() with {Telefono="2215551234",WhatsApp="+5492215551234"});
Verificar(conTelefono.Telefono=="2215551234"&&conTelefono.WhatsApp=="+5492215551234","cargar teléfono y WhatsApp de la planilla");
Verificar(WhatsAppDesdeTelefono("2215551234")=="+5492215551234","normalizar contacto nacional completo");
Verificar(WhatsAppDesdeTelefono("155551234")=="","no inferir área de teléfono local");
Verificar(EsLegacySinNombre("Sin nombre Legacy",null)&&EsLegacySinNombre("SIN NOMBRE LEGACY","00000000"),"reconocer marcador exacto de migración");
Verificar(!EsLegacySinNombre("Sin nombre Legacy","30123456")&&!EsLegacySinNombre("Ana Legacy",null),"no confundir personas identificadas con marcador");
Verificar(ResolverDatoContacto("nuevo@example.com","viejo@example.com",["legacy@example.com"],true)=="nuevo@example.com","correo de planilla tiene prioridad");
Verificar(ResolverDatoContacto("","",["+5492215551234"],false)=="+5492215551234","recuperar WhatsApp de migración");
Verificar(ResolverDatoContacto("2215556789","",["2215551234"],false)=="2215556789","teléfono de planilla tiene prioridad");
Verificar(ResolverDatoContacto("","2215556789",["2215551234"],false)=="2215556789","conservar un contacto válido real si no hay dato de planilla");
Verificar(ResolverDatoContacto("","",["2215551234","+5492215551234"],false)=="2215551234","un mismo número con formato distinto no es conflicto");
bool contactosAmbiguos=false;
try{ResolverDatoContacto("","",["2215551234","2215556789"],false);}catch(InvalidOperationException){contactosAmbiguos=true;}
Verificar(contactosAmbiguos,"no elegir arbitrariamente entre teléfonos migrados distintos");
var csv=System.Text.Encoding.UTF8.GetBytes("ALUMNO;PADRE;DNI PADRE;MADRE;DNI MADRE;MAIL;TELEFONO;WHATSAPP;MAIL MADRE\nAlumno Demo;Padre Demo;31123456;Madre Demo;30123456;familia@example.com;2215551234;+5492215551234;madre@example.com\n");
var campos=Leer(csv,"prueba.csv").Single();
Verificar(campos.Telefono=="2215551234"&&campos.WhatsApp=="+5492215551234"&&campos.MailMadre=="madre@example.com","leer columnas nuevas sin alterar CSV anterior");
var soloPadre=Caso(Fuente(dniMadre:""));
Verificar(soloPadre.Seleccionado&&soloPadre.Relacion==RelacionResponsable.Padre,"padre cuando madre no tiene DNI válido");
Verificar(Caso(Fuente(madre:"",dniMadre:"")).Seleccionado,"padre como única opción");
Verificar(!Caso(Fuente(dniMadre:"",dniPadre:"")).Seleccionado,"sin documentos válidos");
Verificar(!Caso(Fuente(nombre:"Otro Alumno")).Seleccionado,"sin coincidencia de alumno");
var dosMadres=Caso(Fuente(),Fuente(madre:"Otra Madre",dniMadre:"32123456"));
Verificar(!dosMadres.Seleccionado&&dosMadres.PersonaIndice<0,"dos madres distintas, revisión manual");
var repetida=Caso(Fuente(),Fuente(dniMadre:"30.123.456"));
Verificar(repetida.Seleccionado&&repetida.Personas.Count==2,"documento repetido con distinto formato");
var dosDocumentos=Caso(Fuente(),Fuente(dniMadre:"32123456"));
Verificar(!dosDocumentos.Seleccionado,"misma madre con documento distinto");
var duplicado=Preparar([Fuente()], [alumno,new Alumno(Guid.NewGuid(),alumno.Nombre,null)]).Single();
Verificar(!duplicado.Seleccionado&&duplicado.BebeId==Guid.Empty,"dos alumnos con el mismo nombre");
var conflicto=Preparar([Fuente(),Fuente(madre:"Otra Madre",nombre:"Otro Alumno")], [alumno,new Alumno(Guid.NewGuid(),"Otro Alumno",null)]);
Verificar(conflicto.All(r=>!r.Seleccionado),"mismo DNI con nombres distintos");
var docInvalido=Caso(Fuente(dniMadre:"00000000"));
Verificar(docInvalido.Seleccionado&&docInvalido.Relacion==RelacionResponsable.Padre,"DNI cero no se considera válido");
// Complementarios: la planilla no tiene datos de padres, pero el mismo alumno
// puede tener responsables con DNI en su legajo.
var sinDatos=Fuente(madre:"",dniMadre:"",padre:"",dniPadre:"");
var madreLegajo=new PersonaLegajo("Madre Legajo","34123456",RelacionResponsable.Madre,false,true);
var padreLegajo=new PersonaLegajo("Padre Legajo","35123456",RelacionResponsable.Padre,true,true);
Alumno ConLegajo(params PersonaLegajo[] personas)=>alumno with {CantidadResponsables=personas.Length,Responsables=personas.ToList()};
Revision ConDatos(Fila fila,params PersonaLegajo[] personas)=>Preparar([fila],[ConLegajo(personas)]).Single();
var recuperable=ConDatos(sinDatos,madreLegajo,padreLegajo);
Verificar(recuperable.SugerenciaComplementaria&&!recuperable.Seleccionado&&recuperable.Relacion==RelacionResponsable.Madre,"sugerencia complementaria desde el legajo, madre prioritaria");
Verificar(recuperable.Personas.Count==2,"ambos responsables del legajo disponibles para revisar");
Verificar(ConDatos(sinDatos,padreLegajo).SugerenciaComplementaria,"padre del legajo");
var tutor=padreLegajo with {Relacion=RelacionResponsable.Tutor};
Verificar(ConDatos(sinDatos,tutor).SugerenciaComplementaria,"contacto principal del legajo como tercera opción");
Verificar(!ConDatos(sinDatos,madreLegajo with {Activo=false}).SugerenciaComplementaria,"no usa responsables inactivos");
Verificar(!ConDatos(sinDatos,madreLegajo with {Documento=null}).SugerenciaComplementaria,"no inventa documentos");
Verificar(!ConDatos(sinDatos,madreLegajo,madreLegajo with {Nombre="Otra Madre",Documento="36123456"}).SugerenciaComplementaria,"dos madres del legajo requieren revisión");
Verificar(!Caso(sinDatos).SugerenciaComplementaria,"sin datos en planilla ni legajo");
var legadoSinNombre=new PersonaLegajo("Sin nombre Legacy",null,RelacionResponsable.Otro,true,true,"155551234","+5492215551234");
Verificar(!ConDatos(sinDatos,legadoSinNombre).SugerenciaComplementaria,"sin titular real no sustituir el único contacto migrado");
Verificar(ConDatos(Fuente(),legadoSinNombre,madreLegajo).Seleccionado,"preparar importación aun con marcador y responsable real existentes");
var soloNombre=Fuente(madre:"Madre Legajo",dniMadre:"",padre:"",dniPadre:"");
Verificar(ConDatos(soloNombre,madreLegajo,padreLegajo).SugerenciaComplementaria,"completa DNI desde un responsable con nombre coincidente");
Verificar(!ConDatos(soloNombre,padreLegajo).SugerenciaComplementaria,"no cambia por descarte al titular nombrado en la planilla");
var conOtro=sinDatos with {Otro="Abuela: Abuela Demo DNI: 37123456"};
Verificar(Caso(conOtro).SugerenciaComplementaria,"titular alternativo único de la planilla");
List<Revision> seleccion=[ambos,recuperable,dosMadres];
SeleccionarComplementarias(seleccion,true);
Verificar(ambos.Seleccionado&&recuperable.Seleccionado&&!dosMadres.Seleccionado,"check suma al grupo sin quitar sugeridas ni forzar ambiguas");
SeleccionarComplementarias(seleccion,false);
Verificar(ambos.Seleccionado&&!recuperable.Seleccionado,"desmarcar complementarias conserva sugeridas");
recuperable.Guardado=true;
SeleccionarComplementarias(seleccion,true);
Verificar(!recuperable.Seleccionado,"no vuelve a seleccionar guardadas");
Console.WriteLine("Pruebas de selección completadas.");
