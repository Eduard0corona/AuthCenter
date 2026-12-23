# Temas por aplicación

Fecha: 2026-12-23 · Estado: pendiente de aprobación

## Qué y por qué

Los responsables de una aplicación (los dueños del negocio) podrán elegir, desde el portal de
cuenta, el tema visual con el que sus usuarios ven el inicio de sesión, las páginas que abren los
enlaces enviados por correo y los propios correos. Hoy solo un administrador puede cambiar la marca,
y el editor aprueba combinaciones ilegibles.

Lo que falla hoy, medido el 2026-12-23:

- Con principal `#FACC15` y fondo `#111827` el editor dice «Cumple AA 11.58:1», pero en el login el
  título y las etiquetas quedan en 1.04:1 y el texto del botón en 1.53:1. Solo se compara el
  principal con el fondo; los textos y el texto del botón son fijos, y el servidor no valida nada.
- La vista previa de la consola no se parece al login, así que el error no se ve.
- El azul de la marca es distinto en el login (`#2563EB`), la consola (`#175CD3`) y los correos
  (`#0066CC`). La consola usa 51 colores hexadecimales y solo 22 tienen nombre.
- Los correos están en inglés e ignoran la aplicación; las páginas están en español.
- «Aprobaciones» desaparece del portal cuando el responsable no tiene pendientes.

## Objetivos

1. Un responsable cambia el tema de su aplicación en el portal, sin ayuda de un administrador.
2. Ninguna combinación publicada, de catálogo o propia, deja texto por debajo de 4.5:1.
3. La vista previa usa los mismos colores que verá el usuario final.
4. Los correos salen en español y con la marca de la aplicación que los originó.
5. Una sola paleta base para login, portal, consola y correos.

## Fuera de alcance

- Subir archivos de logo, traducir la consola, rediseñar su inicio, tipografías por tema.
- Que el responsable cambie nombre, logo, enlaces o colores libres: sigue siendo del administrador.
- Un modo oscuro del portal o de la consola, y elegir tema según la preferencia del sistema.
- Traducir los mensajes de error del API.

**Lo que lo haría fracasar aunque funcione:** que un tema deje ilegible un paso del login; que una
aplicación ya configurada cambie de aspecto sin que nadie lo pida; que un responsable pueda tocar
una aplicación ajena.

## Decidido por el dueño del producto

- Los dueños de negocio son los responsables (`ApplicationOwner`) que ya se asignan en la consola.
- Los temas viven en un catálogo en el código (opción A, abajo).
- Los correos entran en esta misma entrega.

## Opciones consideradas

| Opción | A favor | En contra |
|---|---|---|
| **A. Catálogo en C#, cada aplicación guarda la clave (elegida)** | Las pruebas garantizan el contraste; corregir un tema llega a todos los que lo usan | Un tema nuevo requiere despliegue; hay una migración |
| B. Copiar los colores del tema a las columnas actuales | Sin migración | No se sabe qué tema está activo ni le llegan las correcciones |
| C. Temas en base de datos, editables en la consola | Temas nuevos sin desplegar | Otro editor, permisos y validaciones para ocho temas |

El resto del documento son decisiones de diseño propuestas, abiertas a corrección.

## Catálogo

| Clave | Nombre | Principal | Fondo | Texto sobre el principal | Neutros |
|---|---|---|---|---|---|
| `oceano` | Océano | `#2563EB` | `#F8FAFC` | `#FFFFFF` | claros |
| `bosque` | Bosque | `#0F766E` | `#F0FDFA` | `#FFFFFF` | claros |
| `vino` | Vino | `#9F1239` | `#FFF7F8` | `#FFFFFF` | claros |
| `terracota` | Terracota | `#B4400F` | `#FFF8F3` | `#FFFFFF` | claros |
| `ciruela` | Ciruela | `#7E22CE` | `#FBF7FF` | `#FFFFFF` | claros |
| `grafito` | Grafito | `#334155` | `#F6F7F9` | `#FFFFFF` | claros |
| `noche` | Noche | `#7AA5FF` | `#0F1930` | `#0B1324` | oscuros |
| `ambar` | Ámbar oscuro | `#FACC15` | `#111827` | `#0B1324` | oscuros |

| Neutro | Claros | Oscuros |
|---|---|---|
| Texto | `#0B1324` | `#F2F5FA` |
| Texto suave | `#334155` | `#D5DCE8` |
| Secundario | `#52607A` | `#AAB6CC` |
| Superficie (campos, tarjetas) | `#FFFFFF` | `#1B2740` |
| Superficie hundida | `#F3F5F9` | `#22304D` |
| Borde | `#DBE1EA` | `#34425F` |
| Borde de controles | `#8490A3` | `#7385A3` |
| Éxito sobre el fondo | `#067647` | `#47CD89` |
| Advertencia sobre el fondo | `#93370D` | `#FEC84B` |

Medido: texto, texto suave, secundario, enlaces, éxito y advertencia superan 4.5:1 sobre el fondo y
las dos superficies en los ocho temas (el mínimo es 4.74:1), igual que el texto del botón. El borde de
controles supera 3:1 sobre el fondo y la superficie. Una prueba unitaria repite esta comprobación.

El principal es también el color de los enlaces. Los avisos de error, éxito y advertencia con fondo
propio conservan sus colores en todos los temas. El panel derecho del login sigue siendo azul marino
con un matiz del principal, como hoy; el matiz se atenúa lo necesario para que su texto blanco no baje
de 4.5:1 en ningún tema (hoy, con ámbar, deja un resplandor amarillo detrás).

## Colores propios

Siguen disponibles solo en la consola, como «Personalizado». El servidor deriva el resto:

- Neutros claros si el negro contrasta más que el blanco con el fondo; oscuros si es al revés.
- Texto: el del conjunto si llega a 4.5:1 sobre el fondo; si no, negro o blanco puros. Uno de los dos
  siempre llega (4.58:1 en el peor caso).
- Secundario, texto suave, éxito, advertencia y enlace (el principal): se usan si llegan a 4.5:1
  sobre el fondo y las dos superficies; si no, toman el color del texto. Los enlaces ya van subrayados.
- Texto sobre el principal: blanco si llega a 4.5:1; si no, `#0B1324`; si no, negro.

Con esto todo texto es legible, también en las combinaciones guardadas antes de este cambio, que no se
modifican. Al guardar colores propios, el servidor rechaza con `BRANDING_LOW_CONTRAST` un principal que
no llegue a 4.5:1 sobre el fondo: es la regla que hoy solo aplica la consola. Volver a unos colores
propios ya guardados no los valida de nuevo, así que un responsable siempre puede deshacer su cambio.

## Datos

`ApplicationBrandingSettings` gana `ThemeKey` (texto de hasta 30, admite nulo). Nulo significa
«Personalizado». `PrimaryColor` y `BackgroundColor` conservan los últimos colores propios aunque haya
un tema elegido, para poder volver a ellos.

- Migración: `oceano` para las filas con los colores por defecto (`#2563EB` y `#F8FAFC`); el resto
  queda en nulo. Nadie cambia de paleta.
- Las aplicaciones nuevas nacen con `oceano`.
- Una clave desconocida (tras retirar un tema) se muestra como `oceano`.
- El catálogo y el cálculo de colores son código puro, sin base de datos, y son la única fuente:
  los clientes reciben los colores ya resueltos y no repiten las reglas.

## API

| Operación | Quién | Qué hace |
|---|---|---|
| `GET /api/auth/owned-applications` | Usuario con sesión | Sus aplicaciones activas como responsable (id, código, nombre visible, logo, tema, si tiene colores propios y colores resueltos) y el catálogo con sus colores resueltos |
| `PUT /api/auth/owned-applications/{id}/theme` | Responsable | `{ "themeKey": "bosque" }`. Nulo vuelve a los colores propios, solo si la aplicación los tiene |
| `PUT /api/applications/{id}/branding` | `APPLICATIONS_WRITE` | Acepta además `themeKey` (reglas abajo) |
| `POST /api/applications/branding/preview` | `APPLICATIONS_READ` | Colores resueltos de una combinación y si se puede guardar. No guarda nada |
| `GET /api/applications/branding/{code}` y `/theme.css` | Público | Mismos campos más `themeKey`; los colores son los del tema activo. El CSS publica todas las variables resueltas |

- **Lectura.** `primaryColor` y `backgroundColor` son siempre los del tema activo, en todas las
  respuestas. Las administrativas añaden aparte los colores propios guardados, si los hay, para
  rellenar «Personalizado».
- **Escritura de la marca.** Con `themeKey`, los colores recibidos se ignoran: ni se validan ni
  sustituyen a los propios. Sin él, si los colores coinciden con un tema se guarda ese tema (y tampoco
  se tocan los propios); si coinciden con los propios ya guardados, se aceptan sin validarlos de nuevo;
  en otro caso se validan y pasan a ser los propios. Así un cliente actual que lee, cambia el nombre y
  devuelve los mismos colores no altera el aspecto ni recibe un error nuevo.
- La propiedad se comprueba en el servidor en cada llamada. Una aplicación ajena, inactiva o
  inexistente responde lo mismo: 404 `APPLICATION_NOT_FOUND`. Una clave desconocida, 400
  `THEME_NOT_FOUND`.
- La aplicación `AUTHCENTER` no aparece para sus responsables y responde el mismo 404: su marca es la
  del acceso común a todas. Un administrador sí puede cambiarla en la consola, como hoy.
- «Tiene colores propios» significa que los guardados no coinciden con ningún tema del catálogo.
- No pide confirmar la identidad, como tampoco lo hace hoy el editor de marca. La protección CSRF
  existente se aplica igual.
- Se audita con el evento actual `APPLICATION_BRANDING_UPDATED`, con el tema anterior, el nuevo y si
  lo cambió un responsable o un administrador.
- Si un administrador y un responsable guardan a la vez, gana el último, como hoy.

## Portal

Nueva entrada «Apariencia» en el menú, visible siempre que el usuario sea responsable de al menos una
aplicación activa distinta de `AUTHCENTER`. «Aprobaciones» se muestra siempre que sea responsable de
alguna, `AUTHCENTER` incluida, además de cuando hay pendientes.

```
Apariencia de tus aplicaciones
Elige cómo ven tus usuarios el inicio de sesión y los correos.

Aplicación [ Farmacia Norte      v ]        (solo si hay más de una)

( ) Océano     (•) Bosque     ( ) Vino       +---------------------------+
( ) Terracota  ( ) Ciruela    ( ) Grafito    | [logo] Farmacia Norte     |
( ) Noche      ( ) Ámbar oscuro              | Inicia sesión             |
( ) Personalizado  (solo si los tiene)       | Correo electrónico [____] |
                                             | [       Continuar       ] |
Actual: Océano                               | ¿Olvidaste tu contraseña? |
[Publicar tema]  [Descartar]                 +---------------------------+
```

- Los temas son un grupo de botones de opción con nombre y muestra de color: se manejan con el
  teclado y el nombre nunca depende solo del color. Elegir solo cambia la vista previa.
- «Publicar tema» está inactivo mientras no haya cambios. Al publicar se avisa: «Tema publicado.
  Puede tardar hasta 5 minutos en verse en todos los navegadores» (la caché actual del tema).
- Al cambiar de aplicación con una elección sin publicar, esta se descarta.
- La vista previa usa los estilos reales del login dentro de un contenedor con los colores del tema.
  No es interactiva y los lectores de pantalla la omiten. No se incrusta el login en un marco: su
  protección contra incrustación no se toca.
- En pantallas estrechas la vista previa va debajo de los temas.

## Login y páginas de enlaces

- Todos los textos, campos, bordes, enlaces y botones toman los colores del tema, en cada paso: MFA,
  códigos de respaldo, QR (siempre sobre blanco), registro, avisos y contraseña olvidada.
- El tema se carga antes de mostrar el contenido, con espera máxima de un segundo, para que un tema
  oscuro no parpadee en claro. Si falla, se ve Océano.
- El cierre de sesión, el portal y la consola usan siempre la paleta base AuthCenter: son comunes a
  todas las aplicaciones. El login sin aplicación usa la marca guardada de `AUTHCENTER`, como hoy.
- Se corrige la mancha gris de la esquina superior izquierda del login: es la sombra del enlace
  «Saltar al contenido» mientras está oculto.

## Consola

El editor de marca ofrece el mismo catálogo más «Personalizado», que muestra los dos selectores de
color. La vista previa y el resultado de contraste vienen de la operación de vista previa; el cálculo
propio de la consola se elimina.

## Correos

Todos en español, con una plantilla común: nombre visible de la aplicación, título, saludo, texto,
botón con el principal y su texto legible, enlace en texto y pie «Enviado por AuthCenter en nombre
de {aplicación}». El cuerpo es siempre claro, también con temas oscuros. No lleva logo: muchos
clientes bloquean las imágenes remotas.

| Correo | Marca |
|---|---|
| Restablecer contraseña, confirmar correo (y su reenvío), enlace de acceso, invitación | La aplicación de la solicitud |
| Código de un solo uso al iniciar sesión | La aplicación en la que se inicia sesión |
| Intento de registro, MFA o passkey activados al iniciar sesión | La aplicación de ese flujo |
| Solicitudes y revisiones de acceso | La aplicación afectada |
| Cambio de contraseña o de correo, MFA desactivado, proveedor vinculado, códigos pedidos desde el portal | AuthCenter: son de la cuenta, no de una aplicación |

- «AuthCenter» en esta tabla es la marca guardada de la aplicación `AUTHCENTER` (nombre y tema); si
  no existe, el nombre «AuthCenter» con Océano.
- El asunto termina en «· {nombre visible}» en vez de «- AuthCenter».
- El mensaje en cola guarda el código de la aplicación, no los colores: se resuelven al enviar.
- Los mensajes encolados antes del despliegue no tienen código y deben enviarse igual, con la marca
  AuthCenter. También si la aplicación ya no existe o está inactiva.
- Todo dato variable se escapa en el HTML, y el asunto no admite saltos de línea.
- Los identificadores internos de propósito de los correos (`Magic link`, etc.) no cambian: las
  pruebas y los registros dependen de ellos. Los textos de validez deben corresponder a la caducidad
  real de cada enlace.

## Paleta base unificada

La paleta AuthCenter es Océano más los neutros claros. La consola pasa su azul de `#175CD3` a
`#2563EB` y toma los mismos neutros, verdes, ámbares y rojos que las páginas alojadas. Fuera de la
declaración de variables no quedan colores hexadecimales en la hoja de estilos de la consola. Una
prueba compara los valores compartidos de ambas hojas para que no vuelvan a separarse.

## Pruebas

- Unitarias: contraste de cada par en los ocho temas, derivación de colores propios (incluidos
  grises medios, un barrido de fondos y el caso amarillo sobre oscuro) y plantillas de correo.
- Integración: un responsable cambia el tema y vuelve a los colores propios sin perderlos; quien no lo es, un exresponsable y una aplicación
  inactiva reciben 404; compatibilidad del `PUT` sin `themeKey`; rechazo por contraste; marca de cada
  correo de la tabla; mensaje antiguo en cola.
- Migración comprobada contra SQL Server.
- De extremo a extremo con axe: selector del portal y todos los pasos del login en un tema claro y en
  los dos oscuros; editor de la consola.
- Se mantienen verdes las pruebas actuales, sin omitir ninguna; las que comprueban textos en inglés
  de los correos se actualizan.
- README y documentación del flujo de autenticación actualizados.

## Queda a criterio de quien construye

Nombres de clases y archivos, organización de la plantilla de correo, disposición exacta de las
tarjetas, redacción final de los textos en español y orden de los cambios.
