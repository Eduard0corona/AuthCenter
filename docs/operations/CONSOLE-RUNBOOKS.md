# Runbooks de soporte con la consola

Procedimientos para operadores y mesa de ayuda en la consola (`/admin-v2/`). Cada acción se vuelve
a autorizar en el servidor y queda en el System Log con su `traceId`. Los errores de la consola
terminan con **Referencia: `<traceId>`**: cópiala al ticket; con ella se encuentra la petición en
System Log y sus avisos en Azure Monitor ([dónde mirar](RUNBOOKS.md#registro-de-la-aplicación)). Nunca pidas ni copies contraseñas, códigos, tokens ni enlaces de correo.

Permisos: cada sección indica el permiso `AUTHCENTER_*` que necesita. El rol **Admin** del seed cubre
directorio, políticas y gobierno; rotaciones, federación, SAML y hooks requieren los permisos de
escritura de su área, y varias operaciones piden reautenticación (step-up).

## 1. "No puedo iniciar sesión"

1. **System Log** (`AUDIT_LOGS_READ`): filtra por el correo del usuario (campo *Actor* o la ficha del
   usuario → *Ver historial*). Busca el último intento:
   - `LOGIN_FAILED`: contraseña incorrecta. `LOGIN_LOCKED_OUT`: bloqueo temporal por intentos; espera
     o usa *Forzar cambio de contraseña*.
   - `MFA_VERIFY_FAILED`: segundo factor incorrecto; si perdió el dispositivo, ver §2.
   - `ACCESS_POLICY_DENIED` / `OAUTH_ACCESS_DENIED` / `SAML_SSO_DENIED`: la política de la aplicación lo
     rechazó; ver paso 3.
   - `FEDERATION_LOGIN_FAILED` / `FEDERATION_ACCESS_DENIED`: ver §6.
2. **Usuarios → ficha** (`USERS_READ`): el usuario debe estar activo y tener acceso a la aplicación
   (directo o por grupo). Un acceso *Pendiente* espera una decisión (§3); uno *Revocado* se vuelve a
   otorgar, nunca se "aprueba".
3. **Políticas de acceso → aplicación → Simular decisión** (`ACCESS_POLICIES_READ`): simula con el
   usuario, la red y el nivel de autenticación para ver qué regla decide y por qué.
4. Si la aplicación exige MFA y el usuario no tiene factor, el login hospedado lo guía a inscribirlo;
   no hace falta intervenir.

### Alguien no puede confirmar su correo

La página pide la contraseña de la cuenta, porque el enlace sólo demuestra que el buzón es suyo.

| Qué dice | Qué hacer |
|---|---|
| «Esa no es la contraseña de esta cuenta» | Que la escriba otra vez, o que pulse «No la recuerdo, o no creé esta cuenta» y elija una. El mismo enlace sirve. Si al registrarse ya había una cuenta con su correo, la contraseña que escribió entonces no se guardó |
| «Esta cuenta no tiene contraseña» | Que inicie sesión como siempre lo hace y abra otra vez el enlace en ese navegador. Si elige una contraseña, su cuenta de Google, Microsoft u otra deja de estar vinculada: puede vincularla de nuevo en su portal |
| «Demasiados intentos» | Son 30 por hora desde una misma conexión, y una oficina comparte la suya. El enlace sigue sirviendo más tarde, o desde otra red |
| «Tu cuenta está bloqueada temporalmente» | Sólo al cambiar de correo: falló demasiado la contraseña. Que espere, como al iniciar sesión |
| «Tu cuenta no tiene contraseña» al cambiar de correo | Que inicie sesión en ese navegador y abra otra vez el enlace |
| «El enlace no es válido, expiró o ya se usó» | Que pida otro |

A quien le llega «Confirm your new email address» sin haberlo pedido, que cierre la página: alguien intentó usar su
correo en otra cuenta, y sin la contraseña de esa cuenta no cambia nada.

### Alguien dice que otra persona creó la cuenta con su correo

- **Si nadie la ha confirmado:** cualquiera de los correos sirve. En «Confirma tu correo» pulsa «No la recuerdo, o no
  creé esta cuenta» y elige una contraseña: la otra persona deja de poder entrar. Queda como `ACCOUNT_TAKEN_BACK`.
- **Si ya estaba confirmada:** pudo confirmarla sin saberlo, con una versión anterior al PR 100, que sólo pedía el
  enlace. «¿Olvidaste tu contraseña?» cierra las sesiones, pero no quita las passkeys, las cuentas vinculadas ni el
  segundo factor. Que entre y quite en su portal lo que no sea suyo. El segundo factor se lo quitas tú (§2), después de
  comprobar quién es.

## 2. Cuenta comprometida o dispositivo perdido

- **Restablecer MFA** (ficha del usuario, `USERS_WRITE`, step-up `admin.mfa.reset`): borra sus factores;
  en el siguiente inicio de sesión inscribe uno nuevo. Confirma la identidad por un canal fuera de banda antes.
- **Forzar cambio de contraseña**: revoca sus sesiones y exige una nueva al entrar.
- **Desactivar** la cuenta revoca todas sus sesiones al instante: la API de AuthCenter deja de
  aceptar sus tokens, pero una aplicación que valida el JWT por su cuenta lo acepta hasta que expira
  (`Jwt:AccessTokenMinutes`). Reactívala al resolver.
- Revisa en System Log los accesos posteriores al incidente (IP, aplicación, `traceId`) y abre
  incidente si hubo uso indebido (ver `RUNBOOKS.md`).

## 3. Accesos pendientes y solicitudes

- **Gobierno → Solicitudes de acceso** (`GOVERNANCE_READ`, decidir con `GOVERNANCE_WRITE`) reúne las
  solicitudes del portal, los registros con aprobación y las altas pendientes. Lo normal es que las
  decidan los **responsables** de cada aplicación desde su portal (*Aprobaciones*); asígnalos en
  **Aplicaciones → aplicación → Responsables y solicitudes de acceso**.
- Rechazar exige un motivo que la persona lee en su correo. Nadie decide su propia solicitud.
- `SOD_CONFLICT` al aprobar: la persona ya tiene un rol incompatible (§9). Resuélvelo antes o rechaza
  explicando el motivo.
- Una solicitud del portal expira a los 30 días (`Governance:AccessRequestLifetimeDays`); la persona
  puede pedirla otra vez.

## 4. Provisioning (SCIM) desde el proveedor de identidad

1. **Lifecycle → Provisioning tokens → token** (`PROVISIONING_READ`): el panel de diagnóstico cuenta
   las peticiones y los fallos de las últimas 24 h y 7 días, agrupa los fallos por estado y tipo SCIM
   (`invalidValue`, `uniqueness`, `mutability`, `invalidFilter`…) y lista cada petición con método,
   ruta, estado, detalle del error y `traceId`, nunca el cuerpo.
2. `401`: token revocado o vencido → rota (step-up `admin.provisioning-token.rotate`) y actualiza el
   proveedor el mismo día; el valor se muestra una sola vez.
3. `403` con `WWW-Authenticate: Bearer error="insufficient_scope"`: el token no tiene el alcance
   que la operación pide; emite uno con ese alcance.
4. `invalidValue` en atributos mapeados: revisa **Profile mappings** y el **Esquema de perfil**
   (tipo, valores permitidos).
5. Un usuario desactivado por SCIM queda con el acceso *revocado*. Reactívalo desde el proveedor, que
   es la fuente de verdad: un cambio hecho en la consola deja al proveedor desalineado.

## 5. Grupos y reglas dinámicas

- Un grupo con reglas (**Group rules**) no admite cambios manuales de miembros (`GROUP_MANAGED_BY_RULES`):
  cambia la regla o el perfil del usuario. La vista previa de la regla muestra quién entra.
- Cambiar aplicaciones o roles de un grupo revoca las sesiones de sus miembros para esa aplicación:
  avisa antes de hacerlo en horario laboral.

## 6. Federación empresarial

1. **Federación → proveedor → Probar conexión** (`FEDERATION_READ`): valida discovery, issuer, llaves,
   PKCE y callback (OIDC) o certificados, URL SSO y el certificado propio (SAML).
2. `FEDERATION_LOGIN_FAILED` con firma o emisor inválido: certificado o metadatos del IdP cambiados;
   actualiza el proveedor (step-up `admin.federation.change`).
3. `FEDERATION_ACCESS_DENIED`: el usuario tenía el acceso revocado o pendiente; la federación nunca lo
   devuelve por sí sola.
4. Un dominio que no enruta al IdP correcto: revisa las **reglas de routing** y su orden.
5. «Ya existe una cuenta con este correo» (`FEDERATION_LOGIN_FAILED` con `ACCOUNT_LINKING_REQUIRED`): con la
   vinculación en `Disabled` es siempre así, y la persona vincula su organización desde su portal. Con `VerifiedEmail`
   es que nadie había confirmado esa cuenta, y pudo crearla otra persona con su correo. Que pulse «¿Olvidaste tu
   contraseña?» en esa misma página y siga el correo: la cuenta pasa a ser sólo suya, y la próxima vez que entre con su
   organización se vincula sola.

## 7. Aplicaciones SAML (AuthCenter como IdP)

1. El panel **Aplicaciones SAML** indica si AuthCenter puede firmar (`Saml:SigningCertificateBase64`)
   y la vigencia del certificado; renuévalo antes de que venza y avisa a cada aplicación.
2. `SAML_REQUEST_REJECTED` en System Log: la aplicación no está registrada (Issuer), la solicitud es
   vieja o repetida, el `Destination` o la ACS no coinciden, o la firma exigida no valida. El detalle
   de la entrada dice cuál.
3. La aplicación rechaza la aserción: compara su entity ID esperado con el de AuthCenter
   (`Saml:IdentityProviderEntityId`), el certificado registrado y la hora de ambos servidores.
4. `SAML_SSO_DENIED`: la política o el MFA de la aplicación de AuthCenter vinculada lo impidió (§1.3).

## 8. Clientes OAuth

- Un `redirect_uri` rechazado: las URIs registradas se comparan exactas (esquema, host, puerto y ruta).
- Rotar el secreto requiere step-up (`admin.oauth-client.rotate-secret`) y lo muestra una sola vez.
- Back-channel logout que no llega: revisa la URI registrada del cliente y que responda 2xx; los
  reintentos y sus errores no están en System Log, sino en el registro de la aplicación, en Azure Monitor:
  busca `Failed to dispatch outbox message` como indica
  [RUNBOOKS.md](RUNBOOKS.md#registro-de-la-aplicación). El servidor de una empresa tiene 5 segundos para responder, y sus avisos se abandonan a
  las 12 horas.

## 9. Gobierno: revisiones y segregación de funciones

- **Revisiones de acceso**: una campaña vencida se cierra sola (cada 15 minutos) aplicando lo que diga
  para lo no revisado. Los ítems *Por quitar de grupos* son accesos revocados que un grupo sigue
  dando: quita la membresía en **Grupos** o revisa el grupo completo.
- **Segregación de funciones**: la lista de violaciones muestra quién tiene los dos roles y cómo
  (directo o por qué grupo). Corrige quitando el rol directo o la membresía; si la combinación viene
  de SCIM, de una regla o de la federación, corrígela en su origen.
- `SOD_CONFLICT` al asignar un rol, agregar a un grupo o aprobar: la consola nombra al usuario, los
  roles y la regla. Queda registrado como `SOD_CONFLICT_BLOCKED`.

## 10. Event Hooks

- **Entregas → dead letter**: corrige el receptor y usa *Reintentar entrega* (idempotente con
  `Idempotency-Key`); el receptor debe deduplicar por `X-AuthCenter-Event-Id`.
- Un hook sin verificar no recibe eventos: el endpoint debe devolver el reto de verificación.
- Rotar el secreto (step-up `admin.event-hook.rotate-secret`) firma con ambos secretos durante 24 h.

## 11. Mensajes frecuentes de la consola

- *"Alguien más cambió este registro"* (409 `CONCURRENCY_CONFLICT`): carga la versión actual y vuelve a
  aplicar el cambio; nunca se sobrescribe en silencio.
- *"Confirma tu identidad"*: la operación requiere reautenticación (contraseña o passkey) de un solo uso.
- *"La consola se actualizó mientras estaba abierta"*: recarga la página.

## 12. Empresas que deciden quién entra en sus aplicaciones

La consola **sólo mira** lo que hay dentro de las aplicaciones de una empresa (`EXTERNAL_APPLICATION_READ_ONLY`):
invitar, dar roles o retirar a alguien lo hace un administrador de la empresa en `/empresas/`. En la consola están
su estado, su equipo y sus dominios (**Empresas**, `ORGANIZATIONS_READ`) y lo que pasó (**System Log**,
`AUDIT_LOGS_READ`, por *Acción* y *Aplicación*). No le digas a una empresa si un correo ya tenía cuenta: el panel no
se lo dice a propósito.

### No llega una invitación

1. Que la empresa mire la invitación en su panel, en «Equipo» o en «Personas» de la aplicación: si el correo está
   bien escrito, y si está pendiente o caducó (dura 7 días).
2. Que la persona mire en el correo no deseado. El asunto es «*{Empresa}* te invita a *{aplicación}*», o «a su
   equipo».
3. En System Log, `ORGANIZATION_INVITATION_SENT` dice cuándo y quién la envió. No dice a qué correo: eso sólo lo ve
   la empresa. Si el evento está, el correo quedó en la cola: mira si sale con [«Correo»](RUNBOOKS.md#correo).
4. «Reenviar» manda otro enlace y el anterior deja de servir: que abra **el último** correo. A la misma dirección
   le llegan como mucho 3 al día desde cada empresa, y cada empresa envía 50.
5. Sin correo también se puede: si ya tiene cuenta con esa dirección confirmada, que vaya directamente a la
   aplicación, inicie sesión y acepte allí. Para entrar en el equipo sí hace falta el enlace.

### Alguien no puede aceptar

| La página dice | Qué pasa y qué hacer |
|---|---|
| «Esta invitación caducó» | Que la empresa la reenvíe |
| «Esta invitación ya no sirve» | La reenviaron (vale el último correo), la cancelaron, retiraron a la persona, la aplicación está apagada o no admite el dominio de su correo, o la empresa no está activa. También si su cuenta está desactivada o, para el equipo, si se le retiró el acceso al panel: devuélveselo en su ficha de usuario |
| «Esta invitación es para … y ahora usas …» | Tiene abierta otra cuenta: «Cambiar de cuenta». Si quiere usar ésa, que la inviten a ese correo |
| «Ya había una cuenta con este correo, pero nadie lo confirmó» | Es normal: elige una contraseña y la cuenta pasa a ser suya. Queda como `ACCOUNT_TAKEN_BACK` |
| «Ya tienes una cuenta con este correo, pero falta confirmarlo» | Esa cuenta ya tiene accesos: recibe ahí mismo un correo para elegir contraseña y vuelve a abrir la invitación |
| «…no podemos confirmarla aquí. Pide ayuda a quien administra tu cuenta» | Le toca a la consola: esa cuenta no tiene contraseña propia y nadie confirmó su correo. Comprueba quién es e invítala en **Usuarios → Invitar usuario** a una aplicación que ya tenga; con ese correo elige contraseña, y después abre la invitación de la empresa |
| «Tu cuenta no tiene contraseña: …» | Que haga lo que sigue en esa frase, que cambia según la aplicación y la cuenta: pulsar «Continuar» (le llega un enlace, o entra con su organización), usar una passkey, crear una contraseña con «¿Olvidaste tu contraseña?» o iniciar sesión donde siempre lo hace y volver a abrir la invitación. Si no le ofrece crear una contraseña es que la aplicación no las usa, o que la cuenta la lleva un directorio, un proveedor o una aplicación interna: ahí se la da quien la administra |
| «No pudimos abrir tu invitación» | No es de la invitación: demasiados intentos en un minuto o un fallo de conexión. «Volver a intentarlo» |
| «…ya llegó a su límite de personas» | 25 en una aplicación en pruebas, 20 en un equipo. La empresa quita a alguien o pasa la aplicación a producción. La invitación sigue valiendo |

### Alguien recibe «Elige una contraseña para confirmar tu correo» y no la pidió así

Es normal si pidió un enlace para entrar sin haber confirmado su correo, en cualquier aplicación o en el panel, o si
pidió otra vez el correo de confirmación desde una aplicación de una empresa o el panel. Había una cuenta con su correo
que nadie había confirmado, y pudo crearla otra persona: al elegir contraseña, la cuenta pasa a ser sólo suya, y las
passkeys, las cuentas vinculadas y las sesiones que hubiera desaparecen. Después vuelve a la aplicación y pide otra vez
el enlace, o entra con la contraseña. Si le pide un código de una app que no tiene, es que esa cuenta ya tenía accesos y
no se le quita el segundo factor: comprueba quién es y quítaselo (§2).

### Retiraron a alguien por error

1. En System Log, `ORGANIZATION_PERSON_REMOVED` (de una aplicación) o `ORGANIZATION_MEMBER_REMOVED` (del equipo)
   dice quién lo hizo y cuándo. `APPLICATION_LEFT` es que la persona se fue sola o que **se borró su cuenta**, y
   entonces sus metadatos dicen `"reason": "AccountDeleted"`. Para saber quién la borró, busca en System Log los
   eventos de esa cuenta a la misma hora: `DELETE_ACCOUNT` es ella misma, y `USER_ANONYMIZED`, un administrador.
2. La consola no puede deshacerlo. La empresa la invita otra vez, y vuelve cuando acepta. No recupera sus roles,
   sólo el de la invitación o el habitual: la empresa se los da después en «Cambiar roles». Los de antes pueden
   estar en los metadatos de su último `ORGANIZATION_PERSON_ROLES_CHANGED` o `APPLICATION_JOINED`.
3. Puede seguir dentro un rato, si tenía la aplicación abierta: hasta que la aplicación reciba el aviso o vuelva a
   comprobarlo. A quien salió del equipo se le anulan también las invitaciones al equipo que tuviera pendientes.
4. Su cuenta de AuthCenter y sus otras aplicaciones siguieron igual. Lo que la aplicación guardaba de ella depende
   de la empresa.

### Una empresa se quedó fuera

- **De una de sus aplicaciones** (apagó la contraseña y no llegan los enlaces, puso un dominio equivocado…): su
  panel no depende de eso. Un administrador entra en `/empresas/`, con contraseña o enlace y su segundo factor, y
  lo cambia en «Acceso». El evento `ORGANIZATION_APPLICATION_ACCESS_CHANGED` guarda lo que había antes (`from`).
- **Un administrador entra con enlace y no tiene contraseña:** el panel se la pide antes de lo importante. La crea
  él mismo: cierra sesión y, en la entrada del panel, pulsa «¿Olvidaste tu contraseña?». Si no le llega el correo, a
  su cuenta la lleva un directorio, un proveedor o una aplicación interna (`FORGOT_PASSWORD_NOOP`, con
  `NoLocalPassword`): invítalo en **Usuarios → Invitar usuario** al panel.
- **Su único administrador perdió el segundo factor o la contraseña:** es una cuenta como cualquier otra (§1 y
  §2). Comprueba quién es por otro canal antes de restablecer nada: detrás está toda la empresa.
- **No queda nadie que pueda administrarla** (su cuenta se borró, se desactivó o perdió el acceso al panel):
  **Empresas** → filtro «Sin administrador» → la empresa → **Nombrar administrador** (`ORGANIZATIONS_WRITE`, motivo y contraseña). La persona
  necesita una cuenta activa con el correo confirmado. Confirma con la empresa, por un canal que no sea quien lo
  pide, que puede administrarla: todo el equipo recibe un correo con su nombre.
- **La cerraron sin querer:** **Reabrir** en su ficha. Vuelven a encenderse las aplicaciones que se apagaron al
  cerrarla. Mira antes [qué pasa con sus dominios](RUNBOOKS.md#una-empresa-suspendida-o-cerrada-vuelve).
- **Está suspendida:** su equipo lo ve con el motivo. Sólo se arregla con **Reactivar**. Cuándo y cómo suspender a una:
  [«Suspender a una empresa»](RUNBOOKS.md#suspender-a-una-empresa).

## Escalamiento

Adjunta al ticket: referencia (`traceId`), hora UTC, usuario y aplicación afectados, pasos y
capturas **sin** datos sensibles. Los incidentes de seguridad siguen `RUNBOOKS.md`.
