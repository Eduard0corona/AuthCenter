# Runbooks operativos

Todos los comandos deben registrar incidente, operador, hora UTC y `traceId` relacionado. Nunca
copies tokens, cadenas de conexión, claves ni cuerpos de autenticación al ticket.

## Registro de la aplicación

Los avisos y errores (`Warning` o más) llegan a Azure Monitor en unos minutos y se guardan 30 días o más,
según la retención del área de trabajo. Muchos fallos sólo se ven ahí: correos que no se pudieron encolar, el
outbox, los event hooks, el mantenimiento de gobierno o un DNS que no contesta. En el portal: Application
Insights de AuthCenter → *Logs* («Registros»). El App Service tiene otra pantalla igual: si dice que no encuentra `traces`, estás en ésa.

```kusto
traces
| where timestamp > ago(24h) and severityLevel >= 2
| project timestamp, severityLevel, message,
    category = tostring(customDimensions["CategoryName"]),
    error = tostring(customDimensions["exception.message"]),
    stack = tostring(customDimensions["exception.stacktrace"]), operation_Id
| order by timestamp desc
```

- **Con la Referencia de un ticket** (`traceId`): `union requests, traces | where operation_Id == "<traceId>"`.
  Puede salir el aviso sin su petición: de las trazas se guardan unas cinco por segundo; de los avisos, todos.
- **Qué fallo se repite:** añade `| summarize count() by message, category` en lugar del `project`.
- Los errores del registro están en `traces`. En `exceptions` sólo están los que guarda una traza.
- **No están:** los mensajes informativos, la línea de cada petición (ya es una traza) ni lo que Entity
  Framework repite, salvo un guardado que falla. Tampoco un fallo **al arrancar**, anterior al envío: ése sale
  en App Service → *Diagnose and solve problems* → *Application Event Logs*.
- **Datos personales:** el correo, los tokens, los códigos, las contraseñas y la consulta de los enlaces salen
  como `[email]`, `[token]` o `[redacted]`. Sí se ven los identificadores internos, los dominios de las
  empresas y los nombres de servidores. Si ves otro dato sensible, trátalo como un incidente y añade su caso
  a `LogRedaction`.

No actives `stdoutLogEnabled`: escribe archivos sin límite en el disco del sitio.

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
   La causa está en el [registro](#registro-de-la-aplicación): `Failed to send`, `Failed to dispatch outbox
   message` o `Could not queue`.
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
   que es la regla para escribirlas. Planea el siguiente despliegue hacia adelante. **Antes** de
   volver a una versión anterior, mira en [«Volver a una versión anterior»](#volver-a-una-versión-anterior)
   si hay que apagar algo.
4. Mientras conviven dos versiones, una instancia anterior a las aplicaciones de empresas puede enviar los
   avisos de cierre que hablan de una persona, y no de una sesión, con un `sid` lleno de ceros. Esos
   avisos no cierran nada y no se repiten. AuthCenter ya retiró los permisos de renovar, así que la
   aplicación pierde a la persona cuando intenta renovar o cuando caduca su propia sesión. Esa instancia
   tampoco sabe entregar los avisos que la nueva guarda para las empresas: anota un intento fallido y la
   nueva los entrega en el siguiente. Lo mismo pasa, en una instancia anterior al PR 100, con los correos de
   invitación y con los que piden elegir una contraseña a quien no la tenía o no había confirmado su correo.
5. Una instancia anterior al PR 100 confirma un correo sólo con el enlace, sin mirar la contraseña que le mande la
   página nueva. Quien en esos minutos elige una contraseña ahí puede leer que su correo quedó confirmado y no poder
   entrar con ella: que pulse «¿Olvidaste tu contraseña?». Si además dice que él no creó la cuenta, sigue
   [estos pasos](CONSOLE-RUNBOOKS.md#alguien-dice-que-otra-persona-creó-la-cuenta-con-su-correo).

### Volver a una versión anterior

Lo que hay que apagar en la base depende de cuál es el último de estos pull requests que contiene la versión
a la que vuelves. Con su commit, que está en el run de `CI/CD` que la desplegó:

```bash
git log --oneline --merges <commit> | grep -E 'pull request #(91|95|98|100|110) '
```

Si no sale nada, no contiene ninguno.

| Contiene | Panel de empresas | Aplicaciones de las empresas | Por qué |
|---|---|---|---|
| Ninguno de los cinco | Apágalo | Apágalas | No conoce el panel: cualquiera podría registrarse en él. Trata las aplicaciones como internas |
| El 91, no el 95 | Déjalo | Apágalas | Trata las aplicaciones como internas |
| El 95, no el 98 | Déjalo | Déjalas, sin sus logos | No conoce los dominios ni el paso a producción, ni lo de la fila siguiente |
| El 98, no el 100 | Déjalo | Déjalas, sin sus logos | No conoce las invitaciones, y enseña el logo de cada empresa sin protección |
| El 100 | Déjalo | Déjalas | No hay que apagar nada ni tocar la base. Mira sólo «Si contiene el 100 y no el 110» |

**Si dudas entre dos filas, usa la de arriba**: apagar de más sólo deja a gente sin entrar un rato. Tratar las
aplicaciones como internas es grave: en las abiertas, registrarse da acceso sin aceptar nada y sin límite de
personas, y `/api/auth/login` da tokens. Apagar de más también pierde los avisos de cierre de sesión que
descarta el paso 4, aunque una versión con el 95 sabría entregarlos: esas aplicaciones pierden a la persona
cuando intentan renovar o cuando caduca su propia sesión.

**Si hay que apagar algo:**

1. **Antes** de volver, apaga el panel, sólo en el primer caso:

   ```sql
   UPDATE ApplicationSystems SET IsActive = 0 WHERE Code = 'AUTHCENTER_ORGANIZATIONS';
   ```
2. También **antes**, en los dos primeros casos, guarda la lista de las aplicaciones encendidas y apágalas.
   Nadie podrá entrar en ellas mientras tanto, y sus sesiones dejan de renovarse:

   ```sql
   SELECT Id, Code, Name, OrganizationId FROM ApplicationSystems
   WHERE OrganizationId IS NOT NULL AND IsActive = 1; -- guarda el resultado en el incidente
   UPDATE ApplicationSystems SET IsActive = 0 WHERE OrganizationId IS NOT NULL AND IsActive = 1;
   ```
3. Mientras corra el código anterior, no reactives ni reabras ninguna empresa: volvería a encender sus
   aplicaciones.
4. Cuando el código anterior esté ya en todas las instancias, retira los avisos pendientes de esas
   aplicaciones: los toma por correos, no sabe entregarlos y, si son miles, retrasarían a los de verdad.

   ```sql
   UPDATE OutboxMessages SET ProcessedAt = SYSUTCDATETIME(), LockedUntil = NULL
   WHERE ProcessedAt IS NULL AND Type LIKE 'backchannel-logout.org.v1:%';
   ```
5. Cuando la versión nueva esté otra vez en todas las instancias, enciende el panel, si lo apagaste, y sólo
   las aplicaciones de esa lista: las demás las había apagado su empresa. Las de una empresa suspendida o
   cerrada mientras tanto siguen apagadas:

   ```sql
   UPDATE ApplicationSystems SET IsActive = 1 WHERE Code = 'AUTHCENTER_ORGANIZATIONS'; -- sólo si lo apagaste
   UPDATE ApplicationSystems SET IsActive = 1
   WHERE Id IN ('<Id de la lista>', '<Id de la lista>')
     AND OrganizationId IN (SELECT Id FROM Organizations WHERE Status = 0);
   ```

**Si contiene el 95 y no el 100, quita antes los logos de las empresas.** De lo que guardan con la versión nueva,
es lo único que la anterior no sabe proteger. El logo es una dirección que elige la empresa. La versión anterior
lo enseña también en las aplicaciones en pruebas, donde ayudaría a hacerse pasar por otro, y no protege a quien lo
carga: un logo que redirige a AuthCenter puede decirle a la empresa quién abre el portal y, en algún caso,
cerrarle la sesión.

1. **Antes** de volver, guarda en el incidente lo que devuelve la primera consulta, que son las órdenes para
   devolverlos, y quítalos:

   ```sql
   SELECT 'UPDATE ApplicationBrandingSettings SET LogoUrl = N''' + REPLACE(b.LogoUrl, '''', '''''') + ''' WHERE LogoUrl IS NULL AND Id = ''' + CONVERT(nvarchar(36), b.Id) + ''';' AS Guardar
   FROM ApplicationBrandingSettings b JOIN ApplicationSystems a ON a.Id = b.ApplicationSystemId
   WHERE a.OrganizationId IS NOT NULL AND b.LogoUrl IS NOT NULL;

   UPDATE b SET LogoUrl = NULL
   FROM ApplicationBrandingSettings b JOIN ApplicationSystems a ON a.Id = b.ApplicationSystemId
   WHERE a.OrganizationId IS NOT NULL AND b.LogoUrl IS NOT NULL;
   ```
2. Cuando la versión anterior esté en todas las instancias, repite las dos y guarda aparte lo que devuelva esta
   vez la primera: alguna empresa pudo guardar otro mientras tanto. Los navegadores pueden seguir enseñando el que
   ya tenían hasta 5 minutos.
3. Cuando vuelva la nueva, ejecuta las órdenes que guardaste. Si tienes dos listas, **primero la segunda**: cada
   orden sólo pone un logo donde no hay ninguno, así que vale la primera que se ejecuta, y la segunda lista tiene
   los más recientes.

**Qué pasa mientras corre una versión con el 98 y sin el 100:**

- Lo que cada empresa cerró sigue cerrado: donde apagó la contraseña no se entra ni se crea cuenta con una, donde
  pide segundo factor se pide, los dominios de correo se respetan, y quien fue retirado no vuelve.
- Los accesos y los roles ya dados siguen valiendo, y los roles llegan a las aplicaciones.
- Los enlaces de invitación dan un 404 y nadie puede aceptar una. Cuando vuelva la nueva sirven otra vez, si no
  pasaron sus 7 días. Los correos de invitación que estaban en la cola tampoco salen, ni los que piden elegir
  una contraseña a quien no la tenía o no había confirmado su correo: esa versión no sabe enviarlos y los reintenta (`Failed to dispatch outbox message`), hasta que la nueva los envía.
- El panel no enseña personas, roles, invitaciones, apariencia ni actividad: la empresa no puede invitar ni
  retirar a nadie. Si alguien tiene que salir con urgencia, puede desactivar la aplicación entera.
- Quien no tenga contraseña, en una aplicación que ahora la exige, no puede pedir una hasta que vuelva la nueva.
- Las entradas de esos días no aparecerán en la actividad ni como última entrada.
- Vuelve a bastar con el enlace para confirmar un correo, también en las aplicaciones internas, y a ser el enlace de
  entrar el que lo confirma: si otra persona creó la cuenta con ese correo, sigue pudiendo entrar. El proveedor de una
  organización vuelve a vincularse a cuentas que nadie confirmó. Lo que se confirmó
  con la nueva no cambia. Al volver la nueva, un enlace de entrar enviado por la anterior a quien no había confirmado
  su correo no sirve: que pida otro.
- Vuelven dos fugas pequeñas: una empresa puede averiguar si quien visita su sitio fue retirado de su aplicación
  o podría entrar (`prompt=none`), y su aplicación recibe los roles de AuthCenter que no son de ninguna
  aplicación, si la persona tiene alguno.

No deshagas la migración: la versión anterior funciona con ella, y deshacerla borraría las invitaciones.

**Si contiene el 100 y no el 110**, no hay nada que apagar: el 110 no cambia la base. Mientras corra esa versión:

- Un enlace de AuthCenter puede volver a llevar a la web de un desconocido sin decir antes a dónde va, al salir o por
  un error de `/oauth/authorize`.
- Quien escribió su contraseña en el panel o en la aplicación de una empresa vuelve a entrar con esa sesión en las
  aplicaciones internas que no admiten contraseñas.
- Se admiten nombres de empresa que imitan «AuthCenter» con letras parecidas, y no se aplica el máximo de aplicaciones
  contando las apagadas. Lo que se cree esos días se queda así.
- Los correos de la cuenta vuelven a salir en inglés, y nadie avisa del primer fallo de un dominio.
- El sitio público deja de anunciar el autoservicio, aunque siga encendido, y `/guia-empresas` da un 404.

**Si además no contiene el 98**, vale todo lo anterior y esa versión trata las aplicaciones en producción
como si estuvieran en pruebas, hasta que despliegues otra vez la nueva:

- Vuelven el aviso a quien entra y el límite de personas. Nadie pierde el acceso, pero en una aplicación que
  ya llegó al límite no entra nadie nuevo.
- Se detiene la revisión semanal de los dominios. Al volver sigue sola, y ese tiempo no cuenta contra ninguna
  empresa.
- No reactives ni reabras ninguna empresa hasta que vuelva la nueva. Esa versión no sabe cuánto llevan sus
  dominios sin revisar: uno que nadie miró en meses seguiría comprobado tres semanas más, y otro que ya tenía
  fallos podría perderse al primero.
- Una empresa puede añadir a una aplicación en producción direcciones de un dominio que no comprobó, y al
  volver se quedan. Al volver, búscalas:
  1. En el System Log, mira los eventos `ORGANIZATION_APPLICATION_CONNECTION_CHANGED` de esos días. Cada uno
     guarda la lista entera de direcciones. Sólo importan los de las aplicaciones que la ficha de su empresa,
     en la consola, da por «En producción».
  2. Compara cada uno con el evento anterior de la misma aplicación, si lo hay: importan las direcciones
     nuevas que no estén en un dominio que la ficha dé por «Comprobado» o «Por revisar».
  3. La consola no puede cambiarlas. Pide a la empresa que las quite o que compruebe su dominio: su panel se lo
     avisa en la página de la aplicación.

## Una empresa no puede comprobar su dominio

Si el panel le dice «Este dominio no se puede comprobar ahora», su registro está bien. Una empresa suspendida
comprobó antes ese dominio, uno que está por encima o uno que está por debajo, y mientras siga suspendida
nadie más puede. El panel no lo cuenta, y tú tampoco debes: ninguna empresa tiene por qué saber que otra está
suspendida.

1. Busca cuál es, con el dominio como lo muestra el panel:

   ```sql
   DECLARE @dominio nvarchar(240) = N'tienda.acme.com';
   SELECT o.Id, o.Name, o.StatusReason, d.Id AS DominioId, d.Name AS Dominio
   FROM OrganizationDomains d JOIN Organizations o ON o.Id = d.OrganizationId
   WHERE o.Status = 1 AND d.VerifiedAt IS NOT NULL
     AND (d.Name = @dominio OR @dominio LIKE N'%.' + d.Name OR d.Name LIKE N'%.' + @dominio);
   ```
2. Mira si es la misma gente con otra empresa: compara los equipos en la consola, en «Empresas». Si lo es, no
   hagas nada: el bloqueo es para eso.
3. Si no lo es, puede que el dominio haya cambiado de dueño. Confírmalo con algo que no sea el registro, que
   sólo dice quién lo controla hoy: la factura de la compra, por ejemplo. Entonces libera el dominio de la
   suspendida, sin reactivarla, con el `DominioId` de la consulta. Si salieron varias filas, una por una:

   ```sql
   UPDATE OrganizationDomains
   SET VerifiedAt = NULL, LostAt = NULL, AnsweredAt = NULL, NextCheckAt = NULL, FailedChecks = 0, Version = Version + 1
   WHERE Id = '<DominioId>' AND OrganizationId IN (SELECT Id FROM Organizations WHERE Status = 1);
   ```

   Tiene que cambiar una fila. Anótalo en el incidente, porque no queda en el System Log, y pide a la empresa
   nueva que vuelva a pulsar «Comprobar». La suspendida conserva el dominio en su lista, sin comprobar: si un
   día vuelve, tendrá que demostrarlo otra vez. Sus aplicaciones en producción se quedan como están: apagadas.
4. Si no puedes confirmarlo, el dominio sólo se libera al reactivar la suspendida. Decide con el motivo de la
   suspensión delante.

## Suspender a una empresa

Suspender apaga de golpe todas las aplicaciones de una empresa y deja a su equipo mirando sin poder cambiar nada. Se
puede deshacer.

**Cuándo:** se hace pasar por otra, engaña a la gente que entra en sus aplicaciones, usa las invitaciones para mandar
correo que nadie pidió, o lo pide una orden legal.

**Cuándo no:**

- A un administrador le robaron la cuenta, y la empresa no tiene la culpa: es
  [una cuenta comprometida](CONSOLE-RUNBOOKS.md#2-cuenta-comprometida-o-dispositivo-perdido). Suspender dejaría sin
  entrar a toda su gente.
- Le falla un dominio: eso no corta nada y se arregla con su registro.

**Antes**, si no hay prisa por cortar el daño, guarda en el incidente lo que se pueda perder o cambiar:

1. En la consola, **Empresas** → la empresa: una captura de la ficha entera, con su equipo, sus dominios y sus
   aplicaciones.
2. En **System Log**, los eventos de cada una de sus aplicaciones (filtro *Aplicación*), exportados a CSV. La
   auditoría se borra sola al cabo de `Retention:AuditLogDays`, 365 días.
3. Quién avisó y qué contó. Eso va sólo en el incidente.

**Hacerlo:** en la ficha, **Suspender** (`ORGANIZATIONS_WRITE`; pide un motivo y tu contraseña). **El equipo de la
empresa lee ese motivo en su panel**: escribe qué norma incumplió y a dónde puede contestar, y nunca quién avisó ni
nada que lo delate. Se puede suspender también una empresa que ya se cerró, para que nadie la reabra.

**Qué pasa en ese momento:**

- Se apagan sus aplicaciones. Nadie puede entrar en ellas ni aceptar una invitación.
- Quien ya estaba dentro deja de poder renovar su sesión, y AuthCenter avisa a las aplicaciones que registraron una
  dirección de aviso de cierre. **Un token ya emitido vale hasta que caduca**, 15 minutos como mucho
  (`Jwt:AccessTokenMinutes`), y lo que la aplicación haga con su propia sesión depende de ella: su web sigue en
  internet, porque no está en AuthCenter.
- Su equipo ve la empresa y el motivo, sin poder cambiar nada. Quien la administra no puede crear otra.
- Ninguna otra empresa puede comprobar un dominio que ella comprobó, ni los que están por encima o por debajo.
- **AuthCenter no manda ningún correo.** Si hay que avisar a la empresa o a la gente que entró en sus aplicaciones,
  hazlo tú.

**Lo que no hace: tocar otras empresas de la misma gente.** Si tienen otra, sigue activa y conserva los dominios que
comprobó antes. Búscalas con el identificador de la que suspendiste, que está en la dirección de su ficha:

```sql
DECLARE @empresa uniqueidentifier = '<Id de la empresa>';

SELECT DISTINCT o.Id, o.Name, o.Status, u.Email AS EnComun -- 0 activa, 1 suspendida, 2 cerrada
FROM OrganizationMembers m
JOIN OrganizationMembers otro ON otro.UserId = m.UserId AND otro.OrganizationId <> m.OrganizationId
JOIN Organizations o ON o.Id = otro.OrganizationId
JOIN AspNetUsers u ON u.Id = m.UserId
WHERE m.OrganizationId = @empresa
UNION
SELECT DISTINCT o.Id, o.Name, o.Status, suyo.Name
FROM OrganizationDomains d
JOIN OrganizationDomains suyo ON suyo.OrganizationId <> d.OrganizationId AND suyo.VerifiedAt IS NOT NULL
  AND (suyo.Name = d.Name OR suyo.Name LIKE N'%.' + d.Name OR d.Name LIKE N'%.' + suyo.Name)
JOIN Organizations o ON o.Id = suyo.OrganizationId
WHERE d.OrganizationId = @empresa AND d.VerifiedAt IS NOT NULL;
```

Que compartan a alguien no basta: puede ser quien les hace la web a las dos. Mira la ficha de cada una y suspende
aparte las que sean de los mismos. La consulta sólo ve el equipo de ahora; quien salió antes está en el System Log
(`ORGANIZATION_MEMBER_REMOVED`).

**Comprobar que quedó suspendida:** la ficha dice «Suspendida», todas sus aplicaciones salen apagadas y, al abrir la
dirección de entrada de una de ellas en una ventana privada, AuthCenter no deja entrar. En el System Log está
`ORGANIZATION_SUSPENDED`, con el motivo y las aplicaciones que se apagaron.

**Volver:** **Reactivar** en la ficha. Se encienden otra vez las aplicaciones que se apagaron al suspenderla, y no las
que la empresa ya tenía apagadas. Los avisos de cierre ya enviados no se deshacen: la gente vuelve a entrar. Mira antes
[qué pasa con sus dominios](#una-empresa-suspendida-o-cerrada-vuelve).

**Si la empresa ya estaba cerrada cuando la suspendiste, no vuelve a cerrada: queda activa**, y se encienden también
las aplicaciones que se apagaron al cerrarla. El evento `ORGANIZATION_SUSPENDED` dice cómo estaba (`from`). Reactívala
sólo si la empresa quiere volver; si no, déjala suspendida.

## Una empresa suspendida o cerrada vuelve

Al reactivarla o reabrirla, AuthCenter busca el registro de sus dominios comprobados en la siguiente revisión,
que es cada 15 minutos. Si está, siguen comprobados. Si no está, depende de cuánto tiempo estuvo parada:

| Parada | Si no está el registro |
|---|---|
| Hasta 3 semanas | Es el primer fallo, aunque tuviera otros de antes: el dominio se pierde al tercero seguido, a uno por semana |
| Más de 4 semanas | El dominio se pierde en esa primera revisión: las tres semanas de fallos ya pasaron sin que nadie preguntara |

- Entre 3 y 4 semanas depende del dominio: cuenta desde el día en que tocaba su revisión semanal, y a los 21
  días de retraso pasa a la segunda fila. Suspender una empresa que ya estaba cerrada no acorta la cuenta.
- Que el DNS no conteste no es un fallo hasta que lleva 30 días sin contestar, contados desde la vuelta.
- Los dominios sin comprobar y los que ya se habían perdido se quedan como estaban.
- En ese segundo caso, la ficha y el panel dicen «Por revisar» hasta que se encuentre el registro. Antes de
  reactivarla, pide a la empresa que mire si sigue puesto. Si pierde el dominio, sus aplicaciones siguen
  funcionando y lo recupera al volver a poner el registro y pulsar «Comprobar».

## Key Vault

1. Consulta el estado de referencias de App Service; diferencia `AccessToKeyVaultDenied` de secreto
   ausente/versión deshabilitada.
2. Verifica identidad administrada y rol `Key Vault Secrets User` a nivel de secreto.
3. Restaura una versión válida o el permiso mínimo; nunca amplíes lectura al vault completo.
4. Reinicia sólo después de que todas las referencias indiquen `Resolved`.

## Event Hook atascado

1. Examina destino, intento, `LastError` acotado y estado dead-letter; no copies el payload. Cada fallo está
   también en el [registro](#registro-de-la-aplicación), como `Event hook delivery`.
2. Confirma HTTPS público y que DNS no resuelva a red privada.
3. Corrige el consumidor, usa replay explícito y deduplica por `X-AuthCenter-Event-Id`.

## Cierre

Documenta impacto, RTO/RPO real, presupuesto consumido, rotaciones y acciones preventivas. Cierra
sólo después de liveness/readiness, login/token sintéticos y ausencia de nuevos dead letters.
