# Inicio de sesión de la empresa (SSO por empresa)

Fecha: 2027-01-02 · Estado: enfoque y diseño aprobados por el dueño en conversación; lo marcado en
«Añadido al escribirlo» está por revisar

## Qué y por qué

Una empresa registrada conecta su propio proveedor de identidad (Entra, Okta, Google Workspace u otro con
OIDC o SAML) desde su panel, y **sus empleados** entran con él a **las aplicaciones de esa empresa**, sin que
intervenga el administrador de AuthCenter. Sirve para ofrecer AuthCenter a empresas que exigen su propio SSO.

El motor OIDC/SAML ya existe para las aplicaciones internas. El
[diseño de autoservicio](2026-12-27-organization-self-service-design.md) lo dejó fuera para las empresas con una
condición: «si se añaden, será sólo para dominios verificados por la empresa». Este diseño la cumple y añade otra:
lo que afirma el proveedor de una empresa no vale fuera de ella.

## Objetivos

1. Un administrador de la empresa conecta su proveedor, lo prueba y lo activa solo.
2. Un empleado escribe su correo en una aplicación de su empresa y entra con su proveedor.
3. Quien controla el proveedor de una empresa no consigue nada fuera de las aplicaciones de esa empresa.
4. La empresa puede exigir que sus empleados entren sólo así.

**Fuera de alcance:** entrar con el proveedor de los *clientes* de la empresa (se puede construir después sobre
esto); SCIM; roles según los grupos del proveedor; varios proveedores por empresa; entrada iniciada en el
proveedor; cierre de sesión propagado desde o hacia el proveedor; entrar al panel con el proveedor.

**Lo que lo haría fracasar:** que el administrador del proveedor de Acme entre como Ana en una aplicación de
otra empresa, interna o en su portal; que le deje a la cuenta de Ana una forma de entrar que dure; que una empresa
se quede sin poder corregir un proveedor mal configurado; que las aplicaciones internas cambien.

## Enfoques

| Enfoque | Ventaja | Inconveniente |
|---|---|---|
| **A. Empleados, con cuenta compartida y sesión limitada a la empresa (elegido)** | Reutiliza cuentas, dominios y motor | Hay que limitar la sesión en un solo punto, y comprobarlo |
| B. Clientes de la empresa | Más valor comercial | La empresa tendría que gestionar clientes, y cada uno demostrar su dominio |
| Cuenta aparte por empresa para quien entra por SSO | Aislamiento total | Dos cuentas con el mismo correo; rompe el modelo de cuentas compartidas |

## Comportamiento

### En el panel

Una sección nueva, **«Inicio de sesión»**, junto a «Dominios»:

```
Inicio de sesión de la empresa                         Activo
──────────────────────────────────────────────────────────────
1. Dominios      acme.com ✓                         Ver dominios
2. Proveedor     Microsoft Entra · OIDC                   Cambiar
3. Prueba        Funcionó hoy con ana@acme.com             Probar
4. Activar       [x] Sólo se entra así
                 [x] Nuestro proveedor ya pide segundo factor
                 Entran sin invitación:  [x] Tienda  [ ] Nóminas
```

- Hace falta al menos un dominio verificado. Hay un proveedor por empresa.
- El panel muestra qué copiar en el proveedor: la dirección de regreso en OIDC; el identificador y la dirección de
  recepción en SAML. Hay indicaciones para Entra, Okta y Google, y «Otro».
- **Probar** abre el proveedor de verdad y dice qué correo y qué nombre envió, y si sirven. No inicia sesión ni
  crea cuentas. Sin una prueba que haya funcionado con esa misma configuración no se puede activar.
- **Cambiar un proveedor activo** prepara otra configuración sin tocar la que funciona; al activarla la sustituye.
- Un lector ve el estado, no los secretos. Guardar, activar, desactivar y cambiar opciones piden confirmar la
  identidad y avisan por correo a los administradores de la empresa.
- El panel se abre siempre con el acceso de AuthCenter. Así, un proveedor caído no deja fuera a quien puede apagarlo.

### La persona que entra

1. Escribe su correo en una aplicación de Acme. Si es de un dominio verificado de Acme y el SSO está activo, va al
   proveedor de Acme.
2. Al volver, AuthCenter usa su cuenta: la que ya estaba vinculada, la que tiene ese correo confirmado, o una nueva.
   Si la cuenta existía, se le avisa por correo de la vinculación.
3. La primera vez acepta qué datos recibe Acme, como hoy. No necesita invitación si la aplicación admite a las
   personas de la empresa. El límite de 25 personas en pruebas se mantiene.
4. Quien fue retirado por la empresa no vuelve a entrar solo.

Si ese correo tiene una cuenta que nadie confirmó, se le pide recuperarla antes, como en la federación actual.

### Lo que vale esa sesión

- **Sólo abre las aplicaciones de esa empresa.** Para las demás, para el portal y para el panel, la persona tiene que
  entrar de la forma normal. El navegador guarda una sola sesión: al entrar en otro sitio, ésta deja de valer para lo
  anterior y la próxima vez vuelve a pasar por su proveedor, casi siempre sin escribir nada.
- **No deja nada en la cuenta.** Con ella no se puede añadir una passkey, inscribir un segundo factor, vincular otro
  proveedor ni cambiar el correo o la contraseña.

### Sólo se entra así

Si la empresa lo exige, las personas con correo de sus dominios verificados, y las que alguna vez entraron con su
proveedor con uno de esos correos, no entran a sus aplicaciones con contraseña, enlace, passkey ni una sesión ya
abierta. Las invitadas con otros correos, como un proveedor externo, siguen entrando de la forma normal. En las
aplicaciones de otros, la exigencia no cuenta.

### Segundo factor

Entra y Google no dicen en cada entrada si pidieron un segundo factor. Por eso lo declara la empresa: con la opción
puesta, entrar con su proveedor cuenta como segundo factor **en sus aplicaciones**. Sin ella, a quien tenga segundo
factor en AuthCenter se le pide; si la aplicación lo exige y la persona no lo tiene, no entra y se le explica.

### Cuando algo deja de estar

- **Dominio perdido o quitado:** los correos de ese dominio dejan de entrar por SSO y de estar obligados a él. El
  aviso de dominio perdido lo dice. El último dominio verificado no se puede quitar con el SSO activo.
- **Baja en el proveedor:** impide nuevas entradas, no cierra al instante las abiertas.
- **Empresa suspendida o cerrada:** no hay SSO, como no hay aplicaciones.

## Restricciones de seguridad

1. Se decide por el correo que **afirma el proveedor en cada entrada**, que debe estar en un dominio verificado en ese
   momento, o por debajo de él.
2. La sesión lleva escrita la empresa que la abrió, también después de un segundo factor. Lo que una sesión así puede
   llamar es una lista corta y explícita; una ruta nueva queda fuera mientras nadie la ponga.
3. Con Google se exige la marca de cuenta de Workspace (`hd`) en un dominio verificado: cualquiera puede crear una
   cuenta personal de Google con un correo ajeno. No se admite el emisor de cuentas personales de Microsoft ni
   AuthCenter como proveedor de sí mismo.
4. Cada empresa tiene su propia dirección de regreso OIDC y necesita secreto de cliente, para que el proveedor de una
   no pueda recoger la respuesta del de otra.
5. AuthCenter sólo visita direcciones públicas al hablar con esos proveedores, en todos los entornos.
6. El secreto se guarda cifrado y no se vuelve a mostrar.
7. Toda operación queda registrada con la empresa y quién la hizo.

## Añadido al escribirlo, a revisar

Al leer el código aparecieron casos que no estaban en la conversación. Los resolví así:

- **Interruptor por aplicación** «las personas de la empresa entran sin invitación», puesto por defecto y a la vista al
  activar. Sin él, activar el SSO abriría de golpe a toda la plantilla una aplicación que era sólo con invitación.
- **La sesión dura 24 horas como máximo**, igual que los tokens de las aplicaciones que salen de ella. Es lo más que
  tarda en notarse una baja en el proveedor. Una aplicación que mantenga su propia sesión sin renovar tokens puede
  tardar más.
- **El segundo factor lo declara la empresa** en vez de leerse de cada respuesta.
- **Interruptor general** `Organizations__SignOnEnabled`, apagado de fábrica. Apagado, todo funciona como si ninguna
  empresa tuviera SSO, también la exigencia de entrar sólo así.

## Cómo se comprueba

- Una prueba recorre **todas** las rutas del sitio con una sesión de empresa y exige que se rechacen salvo las de la lista.
- Entradas completas con proveedores OIDC y SAML simulados: cuenta nueva, existente, sin confirmar y retirada.
- Las pruebas actuales de federación y de aplicaciones internas pasan sin modificarse.
- Antes de encenderlo, un ensayo a mano con un proveedor real de cada tipo: las pruebas automáticas no llegan ahí.

## Queda a quien lo construya

Nombres de tablas, rutas y errores, los textos exactos y la forma de guardar la configuración en preparación.
