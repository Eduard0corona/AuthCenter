# Runbooks operativos

Todos los comandos deben registrar incidente, operador, hora UTC y `traceId` relacionado. Nunca
copies tokens, cadenas de conexión, claves ni cuerpos de autenticación al ticket.

## Credencial o llave comprometida

1. Revoca sesiones/familias afectadas y desactiva el cliente o token de provisioning.
2. Crea una versión nueva en Key Vault; no edites el repositorio ni la configuración con el valor.
3. Para RS256 publica primero ambas claves públicas, después firma con la nueva y retira la vieja
   sólo tras la vida máxima de token. Verifica JWKS desde dos instancias.
4. Busca uso posterior a la revocación en System Log por acción y `traceId`.
5. Si hubo exposición en Git, rota primero y solicita autorización separada para reescribir historia.

## Proveedor OIDC/SAML externo

1. Desactiva únicamente el proveedor afectado; conserva password/passkey si la política lo permite.
2. Revisa discovery/JWKS, issuer, certificado, clock skew y últimos eventos sin descargar secretos.
3. Reactiva en una aplicación piloto, prueba JIT/linking y confirma que no se crea una cuenta
   duplicada antes del rollout general.

## Correo

1. Revisa profundidad/edad del outbox y salud del proveedor; no vuelques cuerpos del mensaje. Mira sólo
   los mensajes con `Type = 'email.v1'`: la tabla guarda también los avisos de cierre, y los de una
   empresa (`backchannel-logout.org.v1:…`) pueden acumularse sin retrasar el correo si su servidor no
   responde.
2. Pausa reintentos si el proveedor rechaza credenciales para evitar lockout.
3. Rota la credencial en Key Vault, restaura el dispatcher y confirma magic-link/OTP con cuenta de
   prueba sin informar si un correo real existe.

## Azure SQL

1. Liveness debe seguir 200; readiness y operaciones dependientes pueden degradarse.
2. Consulta throttling/failover de Azure y correlaciona 5xx por `traceId`.
3. Confirma que el retry de SqlClient recupera errores transitorios; no habilites migración al
   arranque como mitigación.
4. Si hay pérdida/corrupción, ejecuta `Invoke-AzureSqlRestoreDrill.ps1` con un nombre temporal
   acotado, valida y promueve sólo mediante un plan de cambio aprobado.

## Health checks de App Service

1. Configura `HealthChecks__ReadinessHost` con el hostname exacto del App Service; la aplicación no
   publica `/health/ready` para hosts distintos.
2. Configura `healthCheckPath=/health/ready` en Site Config para que Azure retire del balanceador
   instancias que no puedan atender dependencias (SQL Server inalcanzable o esquema atrasado,
   checks `sql-server` y `database-schema`). Conserva `/health/live` para distinguir proceso
   vivo de instancia lista.
3. Verifica ambos endpoints después de cada cambio de configuración. Nunca uses una URL de login,
   discovery o token como health probe.
4. `HTTP Error 400. The request hostname is invalid.` en cualquier ruta significa que el host de la
   petición no está en `AllowedHosts`: ASP.NET Core la rechaza antes de llegar a AuthCenter. Agrega
   el hostname a la lista, separado por `;`, sin quitar el del App Service (OPS-15 en
   `OWNER-ACTIONS.md`).

```powershell
az webapp config appsettings set -g <resource-group> -n <app-name> `
  --settings "HealthChecks__ReadinessHost=<app-hostname>" -o none
az webapp config set -g <resource-group> -n <app-name> `
  --generic-configurations healthCheckPath=/health/ready -o none
```

## Despliegue con migraciones

1. Antes de desplegar, compara `__EFMigrationsHistory` con las migraciones del commit. Si faltan,
   aplica el script idempotente del artefacto `database-migrations` con el administrador Entra de la
   base (procedimiento en `OWNER-ACTIONS.md`, OPS-03). Nunca actives `Database:MigrateOnStartup` en
   producción: la identidad de la aplicación no puede cambiar el esquema.
2. Si el despliegue falla en la verificación de salud, el workflow imprime el reporte de
   `/health/ready`: `database-schema: Unhealthy` nombra la primera migración pendiente. Aplica el
   script y vuelve a ejecutar el job `deploy` (*Re-run failed jobs*).
3. `database-schema: Degraded` significa que la base va por delante del código (tras revertir un
   despliegue): el código anterior funciona si las migraciones nuevas son compatibles hacia atrás,
   que es la regla para escribirlas. Planea el siguiente despliegue hacia adelante. Si el código
   anterior no conoce el panel de empresas, lo trata como una aplicación abierta al registro: apágalo
   con `UPDATE ApplicationSystems SET IsActive = 0 WHERE Code = 'AUTHCENTER_ORGANIZATIONS';` y vuelve a
   ponerlo en `1` al desplegar otra vez (`OWNER-ACTIONS.md`, OPS-19).

   Si el código anterior no distingue las aplicaciones de las empresas, las trata como internas: en las
   abiertas, registrarse da acceso sin aceptar nada y sin límite de personas, y `/api/auth/login` da tokens.
   **Antes** de volver a él, guarda la lista de las que están encendidas y apágalas. Nadie podrá entrar en
   ellas mientras tanto, y sus sesiones dejan de renovarse:

   ```sql
   SELECT Id, Code, Name, OrganizationId FROM ApplicationSystems
   WHERE OrganizationId IS NOT NULL AND IsActive = 1; -- guarda el resultado en el incidente
   UPDATE ApplicationSystems SET IsActive = 0 WHERE OrganizationId IS NOT NULL AND IsActive = 1;
   ```

   Mientras corra el código anterior, no reactives ni reabras ninguna empresa: volvería a encender sus
   aplicaciones.

   Cuando el código anterior esté ya en todas las instancias, retira los avisos pendientes de esas
   aplicaciones: los toma por correos, no sabe entregarlos y, si son miles, retrasarían a los de verdad.

   ```sql
   UPDATE OutboxMessages SET ProcessedAt = SYSUTCDATETIME(), LockedUntil = NULL
   WHERE ProcessedAt IS NULL AND Type LIKE 'backchannel-logout.org.v1:%';
   ```

   Cuando la versión nueva esté otra vez en todas las instancias, enciende sólo las de esa lista: las demás
   las había apagado su empresa. Las de una empresa suspendida o cerrada mientras tanto siguen apagadas:

   ```sql
   UPDATE ApplicationSystems SET IsActive = 1
   WHERE Id IN ('<Id de la lista>', '<Id de la lista>')
     AND OrganizationId IN (SELECT Id FROM Organizations WHERE Status = 0);
   ```

   Si el código anterior ya distingue las aplicaciones de las empresas, pero no conoce los dominios (es
   anterior a `AddOrganizationDomains`), no apagues nada. Trata las que están en producción como si
   estuvieran en pruebas:

   - Vuelven el aviso a quien entra y el límite de personas. Nadie pierde el acceso, pero en una aplicación
     que ya llegó al límite no entra nadie nuevo.
   - Se detiene la revisión semanal de los dominios. Al volver sigue sola, y ese tiempo no cuenta contra
     ninguna empresa.
   - Una empresa puede añadir direcciones sin que se compruebe su dominio, y al volver se quedan. Búscalas en
     el System Log: son los eventos `ORGANIZATION_APPLICATION_CONNECTION_CHANGED` de esos días.

   Al desplegar otra vez la versión nueva, las que estaban en producción lo siguen estando.
4. Mientras conviven dos versiones, una instancia anterior a las aplicaciones de empresas puede enviar los
   avisos de cierre que hablan de una persona, y no de una sesión, con un `sid` lleno de ceros. Esos
   avisos no cierran nada y no se repiten. AuthCenter ya retiró los permisos de renovar, así que la
   aplicación pierde a la persona cuando intenta renovar o cuando caduca su propia sesión. Esa instancia
   tampoco sabe entregar los avisos que la nueva guarda para las empresas: anota un intento fallido y la
   nueva los entrega en el siguiente.

## Una empresa no puede comprobar su dominio

Si el panel le dice «Este dominio no se puede comprobar ahora», su registro está bien. Una empresa suspendida
comprobó antes ese dominio, uno que está por encima o uno que está por debajo, y mientras siga suspendida
nadie más puede. El panel no lo cuenta, y tú tampoco debes: ninguna empresa tiene por qué saber que otra está
suspendida.

1. Busca cuál es, con el dominio como lo muestra el panel:

   ```sql
   DECLARE @dominio nvarchar(240) = N'tienda.acme.com';
   SELECT o.Id, o.Name, o.StatusReason, d.Name AS Dominio
   FROM OrganizationDomains d JOIN Organizations o ON o.Id = d.OrganizationId
   WHERE o.Status = 1 AND d.VerifiedAt IS NOT NULL
     AND (d.Name = @dominio OR @dominio LIKE N'%.' + d.Name OR d.Name LIKE N'%.' + @dominio);
   ```
2. Mira si es la misma gente con otra empresa: compara los equipos en la consola, en «Empresas». Si lo es, no
   hagas nada: el bloqueo es para eso.
3. Si no lo es, sólo se libera al reactivar la suspendida. Decide con el motivo de la suspensión delante.

## Key Vault

1. Consulta el estado de referencias de App Service; diferencia `AccessToKeyVaultDenied` de secreto
   ausente/versión deshabilitada.
2. Verifica identidad administrada y rol `Key Vault Secrets User` a nivel de secreto.
3. Restaura una versión válida o el permiso mínimo; nunca amplíes lectura al vault completo.
4. Reinicia sólo después de que todas las referencias indiquen `Resolved`.

## Event Hook atascado

1. Examina destino, intento, `LastError` acotado y estado dead-letter; no copies el payload.
2. Confirma HTTPS público y que DNS no resuelva a red privada.
3. Corrige el consumidor, usa replay explícito y deduplica por `X-AuthCenter-Event-Id`.

## Cierre

Documenta impacto, RTO/RPO real, presupuesto consumido, rotaciones y acciones preventivas. Cierra
sólo después de liveness/readiness, login/token sintéticos y ausencia de nuevos dead letters.
