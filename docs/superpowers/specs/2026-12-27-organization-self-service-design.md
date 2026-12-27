# Autoservicio para empresas externas

Fecha: 2026-12-27 · Estado: pendiente de aprobación

## Qué y por qué

Hoy una empresa que quiere usar AuthCenter escribe un correo y el administrador registra su aplicación a
mano. El objetivo es que una empresa externa cree su cuenta, conecte sus aplicaciones y las administre
sola, para que incorporar clientes no dependa del tiempo del administrador.

Todavía no hay ninguna empresa concreta esperando. Este diseño cambia a propósito la decisión de
`OKTA-LEVEL-ROADMAP.md` («no se añadirá multi-tenancy SaaS hasta existir un caso real»): se añade
separación entre empresas, **no** directorios de usuarios separados. El roadmap se actualiza con la
primera entrega.

## Objetivos

1. Una persona sin cuenta llega a tener una aplicación conectada en pruebas sin intervención de nadie.
2. Una aplicación pasa a producción cuando la empresa demuestra que controla su dominio.
3. Una empresa nunca ve ni cambia nada de otra, ni de las aplicaciones internas.
4. El administrador ve todas las empresas y puede suspender una completa.

**Fuera de alcance:** cobros; directorios aislados; proveedor de acceso propio (OIDC o SAML de la
empresa); aplicaciones SAML; SCIM; Event Hooks; grupos, políticas de acceso y revisiones periódicas;
catálogo de APIs y clientes de máquina (`client_credentials`, token exchange); permisos dentro de los
roles; registro con aprobación; inglés.

**Lo que lo haría fracasar:** que una empresa alcance datos de otra; que una empresa pueda afectar a la
cuenta de una persona fuera de sus aplicaciones; que las aplicaciones internas o Paquetenvia se comporten
distinto.

## Enfoques

| Enfoque | Ventaja | Inconveniente |
|---|---|---|
| Solicitud que aprueba el administrador | Lo más pequeño; filtra abusos | Cada alta espera a una persona |
| **Autoservicio con cuentas compartidas (elegido)** | Sin esperas; reutiliza el inicio de sesión actual | Exige limitar cada operación a su empresa |
| Directorio aislado por empresa | Aislamiento total | Rehace identidad, sesiones y emisor; sin nadie que lo pida |

Consecuencia aceptada: si un cliente exige después un directorio propio, habrá que migrar a sus usuarios.

## Decidido por el dueño

- Autoservicio completo, sin aprobación previa.
- Una aplicación pasa a producción al verificar su dominio, sin visto bueno manual.
- Al salir de una aplicación externa, la persona elige si cierra también AuthCenter.

## Conceptos

- **Empresa** (`Organization`): nombre, términos aceptados y estado: activa, suspendida o cerrada.
- **Miembro:** una cuenta de AuthCenter con papel de *administrador* o *lector* en una empresa. Una persona
  puede pertenecer a varias. Desde el panel nunca se puede quitar al último administrador.
- **Aplicación externa:** un `ApplicationSystem` con empresa dueña. Sin empresa dueña es **interna**; todas
  las actuales lo son y no cambian. Cada aplicación externa tiene exactamente un cliente OAuth.
- **Etapa** de la aplicación externa: *en pruebas* o *en producción*.
- **Dominio verificado:** pertenece a una empresa y sirve para todas sus aplicaciones y subdominios.

## Comportamiento

### Entrada

1. «Crear cuenta de empresa» en el sitio público lleva a `/empresas`.
2. La persona inicia sesión o crea su cuenta. El panel es una aplicación interna nueva, con registro
   abierto, correo confirmado y segundo factor obligatorios. Reutiliza el login hospedado, que ya guía la
   inscripción del segundo factor.
3. Da el nombre de su empresa y acepta los términos. Queda como administrador.
4. Puede invitar compañeros como administradores o lectores.

### Panel de la empresa

```
Empresa: Acme                    [Equipo] [Dominios] [Actividad]
────────────────────────────────────────────────────────────────
Aplicaciones                                 [+ Nueva aplicación]
  Tienda web      En pruebas · 3 de 25 personas        Abrir
  App interna     En producción                        Abrir
```

Es distinto de la consola del administrador, en `/empresas`, con su mismo aspecto. El lector ve todo salvo
los secretos y no cambia nada. Quien pertenece a varias empresas elige con cuál trabaja.

**Nueva aplicación** pide nombre, tipo y dirección, y propone las URLs que esperan los SDK:

| Tipo | Cliente | Grants y scopes |
|---|---|---|
| Web con servidor | Confidencial | `authorization_code`, `refresh_token`; `openid profile email offline_access` |
| En el navegador | Público | `authorization_code`; `openid profile email` |

Al terminar muestra el identificador, el secreto (una sola vez) y las instrucciones del SDK con esos
valores. AuthCenter genera el código de la aplicación y el `client_id`, porque son únicos en todo
AuthCenter y un nombre elegido chocaría con otras empresas y revelaría que existen.

Cada aplicación tiene:

- **Conexión:** identificador, URLs de regreso, de salida y de aviso de cierre, orígenes, y rotar el
  secreto (pide confirmar la identidad, como hoy). La página de login, PKCE y la duración del token son
  fijas.
- **Acceso:** quién entra (abierto o sólo con invitación; empieza en sólo con invitación), si admite
  contraseña y enlace por correo (las passkeys funcionan siempre), segundo factor obligatorio, dominios de correo admitidos, personas, invitaciones y
  roles.
- **Apariencia:** nombre, colores, logo y enlaces de soporte, privacidad y términos.
- **Desactivar y reactivar.** No se borra, igual que hoy.

### Pruebas y producción

**En pruebas:**
- Admite direcciones `https` y `localhost`.
- Hasta 25 personas con acceso, cuenten como cuenten (invitadas o por registro abierto). La número 26 ve
  que la aplicación está en pruebas y llegó a su límite. El límite se cumple también con entradas
  simultáneas.
- El login y el consentimiento dicen «Aplicación en pruebas» y no muestran el logo de la empresa.

**Verificar un dominio:** la empresa escribe `acme.com` y recibe un registro TXT para
`_authcenter.acme.com`, con un valor aleatorio propio de esa empresa y ese dominio. «Comprobar» consulta el
DNS y contesta en el momento. Dos empresas pueden verificar el mismo dominio si ambas lo demuestran.

**Pasar a producción:** un botón comprueba que todas las direcciones de la aplicación, incluidos logo y
enlaces, usen `https` y pertenezcan a un dominio verificado o a sus subdominios. Si falta algo, dice qué
dirección falla. Si todo cumple, el cambio es inmediato: desaparecen el límite y el aviso, y el
administrador de AuthCenter recibe un correo con la empresa, la aplicación y el dominio.

En producción, cada cambio de dirección debe seguir cumpliendo la regla; para desarrollar en `localhost`
se crea otra aplicación. No se vuelve a pruebas.

**Revisión del dominio:** cada semana. Tras tres fallos seguidos, el dominio deja de contar como
verificado, no admite direcciones nuevas y se avisa a la empresa y al administrador. Lo que ya funciona no
se corta solo: un fallo de DNS no debe dejar a nadie sin entrar.

### La persona que entra a una aplicación externa

- **La primera vez** ve qué empresa le pide sus datos, qué datos son y el dominio verificado (o el aviso de
  pruebas), y decide. Ninguna empresa puede saltarse ese paso.
- **Una cuenta que ya existe puede entrar a otra aplicación abierta.** Hoy no: quien tiene cuenta y no
  tiene acceso recibe `ACCESS_DENIED`, y el registro le dice que el correo está ocupado. Con cuentas
  compartidas entre empresas eso bloquearía a cualquier cliente que coincida en un usuario. Para
  aplicaciones externas abiertas, y para el propio panel, tras demostrar su identidad y aceptar, recibe el
  acceso y el rol predeterminado. **La empresa no ve a la persona hasta que acepta.** Vale para todos los
  métodos de inicio de sesión y para quien llega con la sesión ya abierta.
- **Quien fue retirado por la empresa no vuelve a entrar solo**, aunque la aplicación sea abierta.
- **Puede irse:** al quitar el permiso en su portal pierde el acceso y desaparece de la lista de la
  empresa. Después puede volver a entrar si la aplicación es abierta.

Las aplicaciones internas conservan su comportamiento actual en todos estos puntos.

A una aplicación externa sólo se entra por el login hospedado. Los endpoints `/api/auth/*` de registro e
inicio de sesión rechazan sus códigos, porque se saltarían la aceptación. Google, Microsoft, GitHub y Apple
sólo existen en esos endpoints, no en el login hospedado, así que esta versión no los ofrece.

### Cerrar sesión

Hoy, salir de una aplicación conectada con su `id_token_hint` cierra sin preguntar la sesión completa de
AuthCenter y la de todas las demás aplicaciones. Con empresas distintas, salir de la tienda de una sacaría
a la persona de la otra y de las aplicaciones internas.

Al salir de una aplicación **externa**, esa aplicación pierde siempre su sesión y sus tokens, y AuthCenter
muestra su página de salida actual con la pregunta: cerrar también AuthCenter o seguir conectado. Con
cualquiera de las dos respuestas la persona vuelve a la dirección de salida de la aplicación. Salir de una
aplicación **interna** sigue cerrando todo, incluidas las externas.

### Invitaciones

Son nuevas; no usan la invitación actual, que crea la cuenta y da su correo por confirmado antes de que
nadie responda.

- Se invita a un correo, a una aplicación (con rol opcional) o al equipo. Caducan a los 7 días y se pueden
  cancelar o reenviar.
- El acceso nace cuando la persona abre el enlace y acepta con una cuenta de ese mismo correo confirmado.
  Si no tiene cuenta, la crea ahí, aunque la aplicación sea sólo con invitación; haber abierto el enlace
  confirma su correo.
- La empresa ve «pendiente», «aceptada» o «caducada». Nunca si ese correo ya tenía cuenta.

### Lo que una empresa puede hacer con una persona

Sólo dentro de sus aplicaciones: dar y quitar acceso, y asignar roles. Ve nombre, correo, roles, fecha de
acceso y última entrada **a esa aplicación**. No ve otras aplicaciones, segundo factor, dirección IP ni
última entrada general.

No existe para ella: buscar en el directorio, desactivar o borrar cuentas, cambiar contraseñas o reiniciar
el segundo factor.

**Quitar un acceso o cambiar un rol retira sólo los tokens de esa aplicación** y avisa sólo a su cliente. La
sesión de AuthCenter y las demás aplicaciones siguen. Hoy no es así: asignar un rol cierra todas las
sesiones de la persona (`AssignRoleAsync`), y la revocación por aplicación termina la sesión compartida si
se usó por última vez para entrar a ella (`RevokeAllForUserAsync` con código de aplicación).

### Actividad

La empresa ve los cambios de su equipo y sus aplicaciones, y las entradas a sus aplicaciones: fecha,
persona, acción y resultado. Es una lista cerrada de eventos y campos, no el System Log filtrado.

- Los intentos fallidos sólo aparecen si la persona ya tiene acceso a la aplicación. Los demás se omiten:
  mostrarlos revelaría quién tiene cuenta en AuthCenter.
- De quien se fue o borró su cuenta quedan los eventos, a nombre de «Persona que ya no está», sin correo.
- De quien la empresa retiró se conserva el nombre: fue su decisión y necesita el rastro.

### El administrador de AuthCenter

Una sección «Empresas» en la consola: buscar, ver miembros, dominios y aplicaciones, y suspender o
reactivar con un motivo y confirmando la identidad.

- **Suspender** desactiva todas las aplicaciones de la empresa, cierra sus sesiones y deja su panel en sólo
  lectura con el motivo a la vista. Los tokens ya emitidos valen hasta que caducan, como hoy. Mientras dura,
  ninguno de sus administradores puede crear otra empresa, y sus dominios no se pueden verificar en otra.
- **Reactivar** vuelve a activar sólo las que la suspensión desactivó.
- **Cerrar** una empresa lo hace un administrador suyo. Desactiva sus aplicaciones y deja de aparecer en el
  panel. Sólo el administrador de AuthCenter puede reabrirla.
- **Nombrar un administrador** de la empresa, con motivo y confirmando la identidad, para cuando se quedó
  sin ninguno. La persona debe tener cuenta con correo confirmado. Se avisa por correo a todo el equipo.
- La sección usa dos permisos nuevos, de lectura y escritura, que recibe SuperAdmin.

**Aplicaciones externas en el resto de la consola y su API:** se ven y se filtran por empresa, pero son de
sólo lectura. Todo lo que las cambie se rechaza: clientes, URLs, activación, acceso directo o por grupos,
roles, SAML, SCIM, federación, políticas y reglas. Así el límite de pruebas, la aceptación y los dominios se
cumplen siempre. Para intervenir existen suspender y nombrar administrador. Desactivar o borrar la cuenta
de una persona sigue siendo posible, porque es de AuthCenter.

**Borrar la propia cuenta:** el único administrador de una empresa activa debe antes nombrar a otro o
cerrarla. Si está suspendida, puede borrar su cuenta sin más: la empresa queda suspendida y sin
administrador. Si el administrador de AuthCenter desactiva o borra esa cuenta, la operación no se bloquea y
la consola marca la empresa como «sin administrador».

## Restricciones de seguridad

1. **Aislamiento comprobado, no recordado.** Las operaciones de empresa van bajo una sola ruta con la
   empresa en ella. Un único punto comprueba que quien llama es miembro, su papel y, para
   escribir, que la empresa está activa; las consultas filtran siempre por empresa. Un recurso ajeno responde 404, igual que uno
   inexistente. Una prueba recorre **todas** las rutas de empresa y exige que otra empresa, un lector (en
   escrituras) y una persona sin empresa sean rechazados; una ruta nueva sin cubrir la hace fallar.
2. **La pertenencia se lee de la base en cada petición**, no del token: retirar a un miembro surte efecto en
   el acto. Los permisos `AUTHCENTER_*` siguen siendo globales y ningún miembro los recibe.
3. **Sesión:** el panel exige una sesión abierta para la aplicación del panel, como hace hoy la consola con
   la suya. Las operaciones delicadas piden confirmar la identidad: rotar un secreto, pasar a producción,
   cambiar papeles, desactivar una aplicación, cerrar la empresa.
4. **Sin APIs ajenas:** los nombres de scopes de API son globales y hoy cualquier cliente puede pedir
   cualquiera registrado. Los clientes externos sólo admiten los scopes OpenID de la tabla.
5. **Sin proveedores de acceso propios:** un proveedor con vinculación por correo verificado podría afirmar
   el correo de cualquiera y entrar en su cuenta. Si se añaden, será sólo para dominios verificados por la
   empresa.
6. **Direcciones que AuthCenter visita** (aviso de cierre): sólo destinos públicos, con la protección que ya
   existe.
7. **Límites por defecto, configurables:** 3 empresas por persona, 10 aplicaciones y 20 miembros por
   empresa, 50 invitaciones al día por empresa, además de los límites por dirección y cuenta. Los correos de
   invitación llevan texto fijo; lo único que elige la empresa son su nombre y el de la aplicación, que no
   pueden contener enlaces ni la palabra AuthCenter.
8. **Auditoría:** toda operación de empresa queda registrada con la empresa y quién la hizo.

## Puesta en marcha

- Un ajuste enciende el autoservicio y viene **apagado**. Apagado, no se crean empresas; las existentes
  siguen funcionando.
- La base de datos cambia de forma aditiva. La migración de producción se aplica como indica OPS-03.
- Un ajuste guarda el correo que recibe los avisos del administrador.
- **Lo que debe aportar el dueño antes de encenderlo:** términos del servicio y condiciones de tratamiento de
  datos. AuthCenter guardaría datos de usuarios de terceros; el texto necesita revisión legal. Se registra
  qué versión aceptó cada empresa.

## Orden de entrega

Cada entrega se puede desplegar con el autoservicio apagado.

1. **Base:** empresa, miembros, aislamiento y su prueba, aplicación del panel, sección del administrador y
   roadmap.
2. **Conexión:** alta de aplicaciones, límite de pruebas, primera entrada y consentimiento.
3. **Producción:** dominios verificados, paso a producción y revisión semanal.
4. **Acceso:** invitaciones, personas, roles, apariencia y actividad.
5. **Apertura:** sitio público, guías, README y runbook de suspensión.

Entre 2 y 4 el equipo se prueba con una sola persona por empresa y aplicaciones abiertas.

## Cómo se comprueba

- La prueba de aislamiento de las restricciones, desde la primera entrega.
- Con navegador: alta completa desde cero hasta entrar en una aplicación de prueba construida con el SDK de
  .NET, y salir de ella; una cuenta existente que entra a una segunda empresa; paso a producción con el DNS simulado.
- Con SQL Server: el límite de 25 con entradas simultáneas y el último administrador con bajas simultáneas.
- Las pruebas actuales de aplicaciones internas pasan sin modificarse.
- Accesibilidad del panel con las mismas reglas que la consola.

## Decisiones propuestas, a revisar

Las tomé yo; el dueño puede cambiarlas al revisar:

- 25 personas en pruebas y los límites del punto 7.
- APIs propias, clientes de máquina y permisos dentro de los roles quedan para después. Una empresa puede
  proteger su web, pero no registrar una API separada.
- Perder el dominio avisa y bloquea direcciones nuevas, pero no corta el servicio.
- Dos papeles, administrador y lector, sin un «dueño» aparte.
- El segundo factor es obligatorio para entrar al panel.
- El administrador de AuthCenter ve las aplicaciones externas, pero no las edita: suspende la empresa.
- Sin Google, Microsoft, GitHub ni Apple en esta versión: el login hospedado no los tiene hoy.
- Qué ve la empresa de los intentos fallidos y de quien se fue.

## Queda a quien lo construya

Nombres de tablas, rutas y errores; cómo se empaqueta el panel junto a la consola (React, mismos
componentes); en qué momento exacto del login se ofrece unirse, si se cumple que no hay acceso sin
aceptación; la biblioteca de DNS (.NET no consulta registros TXT; `DnsClient` es la candidata); los textos
de pantalla y correo.
