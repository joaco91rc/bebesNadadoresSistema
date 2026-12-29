# Reservas de vacantes: baja y recobro con importe corregido (29/12/2026)

Este ZIP es acumulativo con la conciliación manual de facturas y el diagnóstico de errores del envío anterior. Puede extraerse encima del último parche de hoy, preservando las rutas. La corrección de reservas no agrega migraciones ni columnas. La migración fiscal que ya va incluida corresponde al diagnóstico de facturas.

## Incidencias
- En Todas las reservas registradas, al buscar un alumno impago sólo aparecía el cambio de horario. Las acciones de cobrar y liberar el lugar estaban únicamente en Pendientes de pago, con paginación independiente.
- Después de anular un cobro incorrecto, la reserva conserva su lugar y su importe anterior (por ejemplo $40.000). Para cobrar el importe correcto ($30.000), es necesario recuperar la acción de cobro desde la tarjeta buscada.

## Qué cambia
- Ambos listados abren los mismos diálogos de Registrar pago y Dar de baja reserva.
- El importe real a cobrar se muestra como campo siempre editable, precargado con el importe pactado. No hay que elegir Otro importe. Se mantiene la selección de medio y cuenta, control de caja y popup de comprobante.
- Al cobrar $30.000, se registra exactamente ese importe y se actualiza Reserva.Importe a $30.000 dentro de la transacción de cobro existente. No crea una segunda reserva ni deja $10.000 pendientes en la reserva. La primera cuota conserva el saldo que corresponda según la tarifa y lo realmente abonado. El descuento mensual guardado no se modifica.
- Una reserva impaga, sin inscripción y de ciclo futuro abierto puede cancelarse desde su tarjeta. Se marca Cancelada, conserva trazabilidad y se excluye de la ocupación. No se da de baja al alumno, no se anulan otros pagos ni se modifica su inscripción actual. Si está pagada, primero se debe anular el pago sólo cuando corresponde; si ya está inscripto, gestionar la baja de inscripción.
- Listado y servidor comparten las reglas que permiten cobrar/liberar. Se muestran los motivos de bloqueo aplicables. Se invalidan vistas previas de formalización cuando se cambia un cobro o se cancela.
- No se cambian las reservas existentes al desplegar; las acciones las realiza la administrativa.

## Validación local
Desde la raíz del proyecto:

    dotnet build BebesNadadores.Web
    dotnet run --project Pruebas/AccionesReservas
    dotnet run --project Pruebas/ConciliacionManualFacturas
    dotnet run --project Pruebas/DiagnosticoFacturas

Prueba de aceptación recomendada en base de prueba:
1. Buscar reserva impaga y pendiente de inscripción en Todas las reservas registradas. Dar de baja reserva, confirmar; comprobar Cancelada y ocupación del turno, sin cambiar la ficha del alumno.
2. Buscar una reserva con un cobro erróneo de $40.000. Anular sólo el pago; comprobar que conserva la misma reserva y turno, y que el movimiento original quedó anulado/revertido.
3. Desde la tarjeta encontrada, Registrar pago: escribir 30000, elegir medio y cuenta, confirmar. Comprobar un único pago activo de $30.000, importe de la reserva $30.000 y comprobante correcto. Para caja, probar apertura de caja si corresponde.
4. Probar que repetir el cobro sobre la reserva pagada no es posible, y que las reservas con inscripción no pueden cancelarse desde este flujo.
5. Verificar la conciliación manual de facturas y el diagnóstico del anterior parche. Ver los READMEs incluidos; no reemplazar el workflow n8n activo.

Verificación de preparación: revisión de fuentes y estructura del ZIP. No fue posible compilar ni ejecutar pruebas .NET/DB en el entorno de preparación (sin SDK .NET 10). Probar localmente antes del deploy.
