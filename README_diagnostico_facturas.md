# Diagnóstico de facturas fiscales · 28/12/2026

Aplicar sobre la versión de Bebés Nadadores con los parches de diciembre (incluido el de observaciones). No modifica reservas, pagos, inscripciones ni facturas existentes, salvo agregar una columna nullable.

## Instalación
1. Extraer el ZIP en la raíz del repositorio, respetando las rutas.
2. Ejecutar `dotnet build BebesNadadores.Web`.
3. Ejecutar `dotnet run --project Pruebas/DiagnosticoFacturas`.
4. Probar localmente, subir los cambios a Git y hacer el deploy habitual. La migración EF agrega `MotivoEstado` al iniciar. Si la tabla fiscal se instala manualmente después de la migración, ejecutar también `SQL/08_facturas_diagnostico_envio.sql` (idempotente).

## n8n de producción: conservar el workflow existente y sus credenciales
Abrir el workflow real de Factura y comprobantes. Editar **Registrar error**, campo JSON Body (modo Expression), conservando URL, autenticación y todas las conexiones. Copiar únicamente el valor del campo del nodo equivalente incluido en n8n/BBN_facturas.json. El valor legible es:

```javascript
={{ JSON.stringify({
  id: $("Tomar mensaje").first().json.mensaje.id,
  enviado: false,
  motivo: String(typeof $json.error === "string" ? $json.error : ($json.error?.message ?? $json.message ?? "")).slice(0, 2000),
  codigo: String($json.error?.responseCode ?? $json.error?.statusCode ?? $json.error?.code ?? $json.responseCode ?? $json.statusCode ?? $json.code ?? "").slice(0, 40),
  etapa: $("Enviar correo").isExecuted ? "envio" : "preparacion",
  ejecucion: String($execution.id ?? "")
}) }}
```

Si cambiaste nombres de los nodos en producción, usar los nombres reales de los nodos de toma y envío. El JSON del repositorio es una plantilla: no reemplazar el workflow activo ni importar otro workflow activo en paralelo. Publicar/guardar la modificación del nodo; no ejecutar manualmente el workflow para probar contra la cola real.

## Qué cambia
- Estado Error con motivo operativo, contador y botón Ver motivo.
- Estado Pendiente con indicación de falta de destinatario, alumno o pago conciliado. Al intentar encolar, se registra la validación específica que falló. No se altera el criterio de conciliación.
- El backend reconoce los fallos de generación y conserva una descripción segura de errores de n8n. Se incluyen códigos reconocidos y la referencia de ejecución; no se guardan payloads crudos, credenciales, correos ni adjuntos en el campo de diagnóstico.
- Los errores anteriores no pueden reconstruirse del campo Estado. Revisar las ejecuciones históricas de n8n y el log de la aplicación.
- No reintenta ni reencola automáticamente facturas en Error, ni cambia un envío confirmado a Error. Antes de cualquier reintento, comprobar que el proveedor no haya aceptado el correo.
- El callback anterior (sólo id/enviado) sigue siendo compatible; sin el ajuste de n8n se mostrará una descripción genérica cuando el error venga del workflow.

Se verificó estructuralmente el parche y se evaluó la expresión JavaScript con entradas simuladas. La compilación .NET y las pruebas de integración con PostgreSQL/n8n deben realizarse en el entorno del proyecto.
