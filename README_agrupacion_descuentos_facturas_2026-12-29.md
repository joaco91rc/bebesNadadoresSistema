# Facturación fiscal: agrupar hermanos y conciliar descuentos (29/12/2026)

Parche acumulado sobre el anterior de facturación y acciones de reservas del 29/12. Incluye las correcciones previas de diagnóstico y conciliación manual, y no reemplaza ningún dato ni el PDF fiscal original.

## Uso
1. Abrir Facturas fiscales, localizar una factura Pendiente e identificar el destinatario fiscal si falta.
2. Entrar en Conciliar pagos (o Editar conciliación). Marcar todos los alumnos que efectivamente estén incluidos en el PDF. El cuadro muestra los alumnos correspondientes al mismo documento fiscal y otros que comparten el mismo responsable principal registrado, activo, con comunicaciones autorizadas y correo coincidente. No se agrupa por apellido o por coincidencia aislada de correo. Si no aparece un hermano, verificar el responsable principal en ambos legajos y los datos fiscales de facturación; al menos uno de los alumnos debe corresponder al receptor fiscal del PDF.
3. Seleccionar los pagos existentes de esos alumnos. Los pagos anulados o utilizados para otras facturas no se admiten. Debe existir evidencia de pago para cada alumno incluido; si un pago único está imputado a un solo hermano no se reparte ficticiamente entre dos.
4. Si hay descuento adicional realmente documentado, informar el monto positivo (hasta dos decimales), elegir Restar o Sumar según corresponda e informar el motivo:
   - Restar: pagos $280.000, descuento $80.000, factura $200.000.
   - Sumar: pagos $180.000, descuento $20.000, factura $200.000.
   - Sin descuento: dejar 0.
   El total ajustado debe ser exactamente igual al importe del PDF. Un ajuste no corrige un cobro mal registrado: corregir ese cobro en Pagos, si corresponde, antes de conciliar. No genera cobros ni cambia caja, bancos, saldo, cuotas, pagos o PDF. Los comprobantes adjuntos siguen siendo los de los pagos reales vinculados.
5. Confirmar la verificación y guardar. El grupo, los pagos, el descuento, su signo, motivo, usuario y fecha se guardan juntos en una transacción. Después seleccionar la factura y preparar la cola de envío. Un solo correo con el PDF original y los comprobantes de todos los pagos relacionados.
6. Si se cambia el grupo desde Agrupar / editar alumnos, se limpia la conciliación y el descuento previo para evitar arrastrar datos. En Editar conciliación se guardan todos los cambios conjuntamente. Las facturas enviadas, con error de envío o en proceso no se editan por este circuito; se conserva su asociación histórica.

## Instalación y pruebas
En local, extraer encima del proyecto actual (conservar rutas), revisar git diff y compilar:
```bash
dotnet build BebesNadadores.Web
dotnet run --project Pruebas/ConciliacionManualFacturas
dotnet run --project Pruebas/DiagnosticoFacturas
dotnet run --project Pruebas/AccionesReservas
```
La migración EF 20261229220000_DescuentoConciliacionFacturas agrega cinco columnas a FacturasFiscales. Si la tabla fiscal no existía cuando se aplicaron las migraciones o el proceso de despliegue no las aplica, ejecutar SQL/09_facturas_descuento_conciliacion.sql (idempotente). Verificar en base de prueba antes de desplegar. El campo MotivoEstado del parche anterior sigue siendo necesario. No se requiere cambiar el workflow de n8n por esta mejora; la misma revalidación del servidor incorpora el descuento.

Verificar:
- Dos hermanos que comparten contacto principal (uno con otro DNI fiscal), marcar ambos y asociar pagos separados; guardar y reabrir, comprobar vínculos.
- Dos alumnos del mismo titular con pagos de $140.000 cada uno y factura de $200.000. Restar $80.000 con motivo, guardar y ver diferencia cero. Encolar sólo si se validó documentación real.
- Factura $200.000 con pagos de $180.000: Sumar ajuste $20.000 con motivo. Reabrir y verificar signo, monto, motivo.
- Rechazar sentido opuesto, monto negativo, motivo vacío, alumno ajeno, pago anulado, cambio concurrente o pago usado en otro comprobante.
- Cancelar sin guardar: no cambiar el grupo previo ni la evidencia. Marcar/desmarcar un alumno quita únicamente sus pagos seleccionados y obliga a confirmar nuevamente.
- Verificar que el mismo importe ajustado se acepta al encolar y al preparar adjuntos, y que los comprobantes ya enviados no se reenvían.

Se añadieron pruebas unitarias ejecutables para las reglas de importe, ambos sentidos y selección de alumnos. El entorno de preparación no tenía SDK .NET ni base PostgreSQL del proyecto: la compilación, tests ejecutables e integración real quedan para el entorno local antes de producción.
