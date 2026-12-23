# Bebés Nadadores — reservas de vacantes (23/12/2026)

Copiar los archivos del ZIP a la raíz del proyecto, conservando las rutas. No reemplaza la solución completa. Incluye una migración EF que agrega dos columnas anulables de descuento a las reservas existentes; los importes y pagos anteriores no se alteran.

## Prueba local

1. `dotnet build BebesNadadores.Web/BebesNadadores.Web.csproj`
2. `dotnet run --project Pruebas/ReservasYWhatsApp`
3. Arrancar el sistema como siempre (aplica migraciones al inicio). Comprobar la tarifa del plan de una vez por semana vigente en febrero de 2027.
4. Abrir Nueva reserva, Nuevo alumno; ver tarifa del ciclo. Probar descuento fijo y porcentual. El chequeo funciona también si se reserva sin cobrar y se cobra más tarde. Formalizar en una base de prueba y verificar el descuento en la inscripción y la cuota del primer mes.
5. Elegir un horario de 10/10, tildar autorización de vacante adicional y registrar; comprobar 11/10. El cupo original no se cambia.
6. Probar una renovación existente: debe mantener $40.000 sin modificar la cuota ni el cobro anterior.

## Revisión masiva de WhatsApp

Una vez que el script esté en el VPS, desde `/opt/bebesnadadores/app`:

```bash
docker exec -i bebesnadadores-db psql -X -P pager=off -v aplicar=0 -U bebesnadadores -d bebesnadadores < scripts/revisar_whatsapp_responsables.sql
```

Primero revisar las propuestas. El script no escribe datos con aplicar=0. Con respaldo verificado y si las propuestas son correctas:

```bash
docker exec -i bebesnadadores-db psql -X -P pager=off -v aplicar=1 -U bebesnadadores -d bebesnadadores < scripts/revisar_whatsapp_responsables.sql
```

Se modifica solamente el formato de WhatsApp ya registrado, no el teléfono original ni autorizaciones. Los números sin característica, inválidos o sin WhatsApp quedan para revisar. El sistema también corrige la normalización al generar el enlace, sin esperar esta limpieza.

No se conectó a la base de producción ni se ejecutaron migraciones o pruebas .NET en la preparación del ZIP (SDK no disponible).
