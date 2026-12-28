using BebesNadadores.Web.Services.Facturas;
using ClosedXML.Excel;
using System.Text;

// Valores de prueba; no se crean facturas ni se accede a PostgreSQL.
const string a = "30999999995", b = "27999999994";
void Ok(bool condicion, string nombre)
{
    if (!condicion) throw new Exception("Falló: " + nombre);
    Console.WriteLine("OK: " + nombre);
}
void Rechaza(Action prueba, string nombre)
{
    try { prueba(); } catch (InvalidDataException) { Console.WriteLine("OK: " + nombre); return; }
    throw new Exception("No rechazó: " + nombre);
}
string Nombre(string cuit) => $"Mis Comprobantes Emitidos - CUIT {cuit}(1).xlsx";
byte[] Libro(string titulo, string? columna = null)
{
    using var wb = new XLWorkbook();
    var hoja = wb.AddWorksheet("Listado");
    int fila = 1;
    if (titulo.Length > 0) hoja.Cell(fila++,1).Value = titulo;
    string[] cab = ["Fecha", "Tipo", "Punto de Venta", "Número Desde", "Número Hasta", "Nro. Doc. Receptor", "Importe Total"];
    string[] datos = ["17/12/2026", "1 - Factura A", "6", "80", "80", "12345678", "120000,00"];
    for (int i = 0; i < cab.Length; i++) { hoja.Cell(fila,i+1).Value = cab[i]; hoja.Cell(fila+1,i+1).Value = datos[i]; }
    if (columna is not null) { hoja.Cell(fila,8).Value = "CUIT emisor"; hoja.Cell(fila+1,8).Value = columna; }
    using var ms = new MemoryStream(); wb.SaveAs(ms); return ms.ToArray();
}
Ok(IdentificacionEmisorArca.Resolver(Nombre(a), "") == a, "CUIT en nombre con sufijo de descarga");
Ok(IdentificacionEmisorArca.Resolver("Mis Comprobantes Emitidos - CUIT 30-99999999-5.xlsx", "") == a, "CUIT con guiones");
Ok(FacturasService.LeerListado(Libro(""), Nombre(a)).Single().Emisor == a, "XLSX sin título: emisor del nombre");
Ok(FacturasService.LeerListado(Libro("Mis Comprobantes Emitidos - CUIT " + b), "listado.xlsx").Single().Emisor == b, "XLSX renombrado: emisor del título");
Rechaza(() => FacturasService.LeerListado(Libro("Mis Comprobantes Emitidos - CUIT " + b), Nombre(a)), "nombre y título discrepantes");
Rechaza(() => FacturasService.LeerListado(Libro("", b), Nombre(a)), "nombre y columna discrepantes");
Rechaza(() => FacturasService.LeerListado(Libro(""), "listado.xlsx"), "sin datos de emisor");
var csv = Encoding.UTF8.GetBytes("Fecha;Tipo;Punto de Venta;Número Desde;Nro. Doc. Receptor;Importe Total\n17/12/2026;1;6;80;12345678;120000,00\n");
Ok(FacturasService.LeerListado(csv, Nombre(b).Replace(".xlsx", ".csv")).Single().Emisor == b, "CSV con CUIT en nombre");
var lote = FacturasService.LeerListado(Libro(""), Nombre(a)).Concat(FacturasService.LeerListado(Libro(""), Nombre(b))).Distinct().ToList();
Ok(lote.Count == 2 && lote.Select(x=>x.Emisor).Distinct().Count()==2, "mismo punto y número, emisores diferentes");
var cfg = new ConfiguracionFiscalDatos { CuitEmisor = a, CuitsEmisoresAdicionales = b + "\n" + b };
Ok(ConfiguracionFiscalService.EmisorAutorizado(cfg,a) && ConfiguracionFiscalService.EmisorAutorizado(cfg,b), "principal y adicional autorizados");
Ok(!ConfiguracionFiscalService.EmisorAutorizado(new ConfiguracionFiscalDatos { CuitEmisor = a },b), "emisor no autorizado");
Ok(ConfiguracionFiscalService.EmisoresAdicionales(cfg.CuitsEmisoresAdicionales).Length==1, "normaliza duplicados");

var conTitulo = Encoding.UTF8.GetBytes("Mis Comprobantes Emitidos - CUIT " + b + "\r\nFecha;Tipo;Punto de Venta;Número Desde;Nro. Doc. Receptor;Imp. Total\r\n17/12/2026;11;8;179;12345678;40000,00\r\n");
Ok(FacturasService.LeerListado(conTitulo, "listado.csv").Single().Emisor == b, "CSV con título sin separador y cabecera real");
var csvAnsi = Encoding.Latin1.GetBytes("Fecha;Tipo;Punto de Venta;Número Desde;Nro. Doc. Receptor;Imp. Total\n17/12/2026;11;8;179;12345678;40000,00");
Ok(FacturasService.LeerListado(csvAnsi, Nombre(a).Replace(".xlsx", ".csv")).Single().Importe == 40000m, "CSV ANSI");
var csvComa = Encoding.UTF8.GetBytes("Fecha,Tipo,Punto de Venta,Número Desde,Nro. Doc. Receptor,Imp. Total\n17/12/2026,11,8,179,12345678,\"40000,00\"");
Ok(FacturasService.LeerListado(csvComa, Nombre(b).Replace(".xlsx", ".csv")).Single().Importe == 40000m, "CSV separado por comas, importe entre comillas");
