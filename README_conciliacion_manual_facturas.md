# Conciliación manual de facturas · 29/12/2026

Parche acumulado de facturación: incluye el diagnóstico del 28/12 y la conciliación manual. Aplicar encima de la versión actual con facturación multiemisor. No reemplazar la base ni reimportar los PDF ya guardados.

## Instalación
1. En el repositorio local, guardar o commitear primero los cambios existentes y extraer el ZIP respetando las rutas. Verificar el diff antes de subir a Git.
2. Ejecutar desde la raíz:

   ```bash
   dotnet build BebesNadadores.Web
   dotnet run --project Pruebas/ConciliacionFiscal
   dotnet run --project Pruebas/ConciliacionManualFacturas
   dotnet run --project Pruebas/DiagnosticoFacturas
   ```

3. Probar en una base de prueba antes del despliegue habitual. Incluye la migración idempotente del diagnóstico (MotivoEstado); no hay una tabla nueva para conciliación manual. Verificar que la base de producción tenga esa columna tras el deploy. Si la migración se aplicó antes de crear la tabla fiscal o no se ejecuta al iniciar, ejecutar el SQL/08 incluido.
4. El ajuste de n8n del diagnóstico anterior sigue siendo compatible con el callback antiguo. Para mostrar detalles SMTP, seguir README_diagnostico_facturas.md: editar sólo el JSON Body de Registrar error en el workflow activo. No reemplazarlo ni duplicarlo; conservar el intervalo actual y las credenciales.

## Operación
- En Facturas fiscales, filtrar Sin pagos conciliados (o botón Conciliar pendientes).
- Abrir Conciliar pagos. Se listan los pagos existentes de los alumnos asociados (90 días previos a la factura y todos los posteriores; con opción de historial completo). Se muestra fecha registrada, concepto, cuota/periodo, medio, importe y factura que ya utilizó el pago.
- La sugerencia sólo propone una combinación única exacta de pagos disponibles registrados durante el mes de emisión; admite reservas posteriores dentro del mes. Es una ayuda, no una prueba de correspondencia. No preselecciona salvo pagos previamente vinculados. Aplicar sugerencia es opcional.
- Seleccionar una o más filas. Si el PDF incluye hermanos, seleccionar todos los alumnos dentro de Conciliar pagos. El importe ajustado con un descuento documentado (si corresponde) tiene que coincidir exactamente; cada alumno incluido debe estar representado. Ver README_agrupacion_descuentos_facturas_2026-12-29.md.
- Verificar PDF, pagos y destinatario y tildar la confirmación. Guardar la conciliación. No manda email ni modifica cobros, cuotas, reservas, caja, bancos o comprobantes originales. Después seleccionar las facturas conciliadas y confirmar cola de envío.
- Para corregir una conciliación ya existente, usar Editar conciliación mientras la factura siga pendiente. Las facturas en cola, en proceso, enviadas y en error no pueden usar este método.
- Se impide el uso de pagos anulados, ya usados por otras facturas, de otros alumnos o de importe incorrecto. Se verifica en servidor, con una transacción y el índice único de PagoId. Reimportar un PDF pendiente no puede sobrescribir concurrentemente una conciliación manual: se comprueba bajo bloqueo.
- La tarjeta Pendientes identificadas no implica que estén listas para mandar. El filtro Sin pagos conciliados separa faltantes. Con pagos vinculados indica que existen vínculos; el backend conserva las validaciones al encolar y al entregar al workflow, incluido importe, alumnos y autorización.

## Casos de prueba de aceptación
- Factura de $40.000 con reserva del mismo alumno registrada después de su emisión: sugerencia revisable.
- Factura de $160.000 con $120.000 de cuota más $40.000 de reserva: seleccionar ambos.
- Factura de $80.000 con sólo $40.000 disponible: no permite guardar ni enviar; verificar si incluye hermano u otro cobro realmente existente.
- Pago usado en otra factura o anulado: visible pero no seleccionable; tampoco aceptado si llega al servidor.
- Dos coincidencias exactas iguales: no propone una por azar.
- Cambio de estado concurrente: rechazar si ya no está pendiente.
- Guardar no modifica el estado Pendiente. Encolar explícitamente sólo después de revisar.
- Asegurarse de que las facturas Enviado no vuelvan a la cola.

Se incluyeron pruebas independientes de reglas de negocio. La compilación y pruebas reales con PostgreSQL deben realizarse en el entorno .NET 10 del proyecto; el entorno de preparación del ZIP no tenía el SDK.
