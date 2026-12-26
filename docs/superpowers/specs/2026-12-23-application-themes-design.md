# Apariencia por aplicación

Fecha: 2026-12-23 · Estado: pendiente de aprobación · Sustituye a la primera versión (ocho temas de color)

## Qué y por qué

Los responsables de una aplicación (los dueños del negocio) podrán elegir, desde el portal de cuenta,
el **estilo**, el **color** y el **logo** con los que sus usuarios ven el inicio de sesión, las páginas
que abren los enlaces enviados por correo y los propios correos. Hoy solo un administrador puede
cambiar la marca, y el editor aprueba combinaciones ilegibles.

Lo que falla hoy, medido el 2026-12-23:

- Con principal `#FACC15` y fondo `#111827` el editor dice «Cumple AA 11.58:1», pero en el login el
  título y las etiquetas quedan en 1.04:1 y el texto del botón en 1.53:1. El servidor valida el
  formato de los colores, no su contraste.
- La vista previa de la consola no se parece al login, así que el error no se ve.
- El logo solo se admite como dirección HTTPS externa: el negocio necesita dónde alojarlo.
- El azul de la marca es distinto en el login (`#2563EB`), la consola (`#175CD3`) y los correos
  (`#0066CC`). La consola usa 51 colores hexadecimales y solo 22 tienen nombre.
- Los correos están en inglés y ninguno lleva la marca de la aplicación, aunque algunos la nombren; las
  páginas están en español.
- «Aprobaciones» desaparece del portal cuando el responsable no tiene pendientes.

## Objetivos

1. Un responsable cambia estilo, color y logo en el portal, sin ayuda de un administrador.
2. Ninguna combinación publicada deja texto por debajo de 4.5:1, tampoco con un color propio.
3. La vista previa usa los mismos estilos que verá el usuario final.
4. Los correos salen en español y con la marca de la aplicación que los originó.
5. Una sola paleta base para portal, consola y cierre de sesión.

## Fuera de alcance

- Botones de Google, Microsoft u otros proveedores: el login actual no los muestra.
- Cambiar el flujo: correo y contraseña siguen en el mismo paso.
- Que el responsable cambie nombre, enlaces o un color libre: sigue siendo del administrador.
- Elegir claro u oscuro según el dispositivo; modo oscuro del portal o la consola; traducir la consola
  o los mensajes de error del API.
- Recortar o editar la imagen del logo, y logos distintos para fondo claro y oscuro.

**Lo que lo haría fracasar aunque funcione:** que un paso del login quede ilegible o roto en algún
estilo; que un negocio pierda su color o su logo con el despliegue; que un responsable pueda tocar una
aplicación ajena.

## Decidido por el dueño del producto

- Los dueños de negocio son los responsables (`ApplicationOwner`) que ya se asignan en la consola.
- El catálogo vive en el código y cada aplicación guarda sus claves.
- Los correos entran en esta misma entrega.
- El diseño parte de las pantallas de acceso de plataformas conocidas: tres estilos, Luz, Limpio y
  Noche, y seis colores. Sin amarillo.
- El responsable puede subir el logo.

El resto son decisiones propuestas, abiertas a corrección.

## Estilos

Las maquetas son la referencia visual: [computadora](2026-12-23-application-themes/computadora.png),
[teléfono y correo](2026-12-23-application-themes/telefono-y-correo.png) y
[selector](2026-12-23-application-themes/selector.png). Sus negocios y logos son inventados. Se toma la
estructura de las plataformas citadas, no sus marcas ni sus ilustraciones.

| | Luz (`luz`) | Limpio (`limpio`) | Noche (`noche`) |
|---|---|---|---|
| Referencia | Stripe, Airbnb, Microsoft | Slack, Figma, Vercel | Spotify, Shopify |
| Página | Blanca con una onda del color | Blanca | `#121212` |
| Contenido | Tarjeta de 460 px, radio 14, con sombra | Columna de 420 px, sin tarjeta | Columna de 380 px, sin tarjeta |
| Marca | Logo y nombre arriba a la izquierda | Logo centrado sobre el título | Logo centrado sobre el título |
| Título | «Inicia sesión en tu cuenta», 25 px, peso 600 | «Entra a {nombre}», 50 px (36 en teléfono), peso 800 | «Entra a {nombre}», 44 px (34 en teléfono), peso 800 |
| Letra | Inter | Figtree | Figtree |
| Campos | 46 px de alto, radio 8 | 54 px, radio 12 | 52 px, radio 6 |
| Botones | 46 px, radio 8 | 54 px, radio 12 | 52 px, redondeados del todo |
| Texto / secundario | `#1B1F2A` / `#505868` | `#1A1A1A` / `#5E5E5E` | `#FFFFFF` / `#B3B3B3` |
| Superficie hundida | `#F5F6F9` | `#F7F7F7` | `#1F1F1F` |
| Borde de campos | `#8A91A0` | `#868686` | `#7C7C7C` |
| Éxito / aviso / error | `#067647` / `#93370D` / `#B42318` | igual que Luz | `#47CD89` / `#FEC84B` / `#FDA29B` |

- El orden es el mismo en los tres: marca, título, correo, contraseña con «¿Olvidaste tu contraseña?» en
  la línea de su etiqueta, «Continuar», separador «o», passkey, enlace por correo y «Crear cuenta». Cada
  opción aparece solo cuando hoy aparecería.
- El color de la marca va en el botón principal, los enlaces y las iniciales; en Luz, además, en la
  onda. En Noche los enlaces son blancos. Nada más se colorea.
- El panel derecho actual, con su texto sobre seguridad, desaparece. Queda la línea «Conexión cifrada.
  Protegido por AuthCenter» junto a los enlaces legales: al pie de la página en Limpio y Noche, y dentro
  de la franja inferior de la tarjeta en Luz, para que nunca haya texto sobre la onda.
- Un nombre largo reduce el tamaño del título y parte en líneas; nunca se corta ni desborda.
- Si el contenido no cabe en la pantalla, la página se desplaza y la onda queda fija detrás.
- La onda son seis imágenes propias, ya generadas, en la carpeta de las maquetas
  (`seda-{color}.webp`, unos 110 KB cada una). Solo se descarga la del color activo, y ninguna en Limpio
  o Noche. Con un color propio se usa la gris teñida por CSS con ese color.
- Las tipografías se sirven desde AuthCenter (la política de seguridad bloquea las externas), con su
  licencia abierta incluida. Solo se carga la del estilo activo; mientras llega se usa la del sistema.

## Colores

| Clave | Nombre | Sobre claro (texto blanco) | En Noche (texto `#121212`) |
|---|---|---|---|
| `indigo` | Índigo | `#5B5BD6` | `#A5A4FF` |
| `azul` | Azul | `#1766E0` | `#7DB4FF` |
| `verde` | Verde | `#0B7F4B` | `#45DB94` |
| `frambuesa` | Frambuesa | `#D6205C` | `#FF86A8` |
| `violeta` | Violeta | `#7A35E0` | `#C39CFF` |
| `negro` | Negro | `#23262D` | `#FFFFFF` |

Medido: el texto de los botones y los enlaces llega al menos a 4.60:1 en los seis colores, incluida la
franja gris de Luz, y a 8.2:1 en Noche. Los textos secundarios y de estado superan 5.2:1. El borde de los
campos supera 3:1 sobre su fondo (mínimo 3.16:1). Una prueba unitaria repite la comprobación.

**Color propio.** Sigue disponible solo en la consola, como «Personalizado», y es un único color. El
servidor deriva el resto, así que ninguno se rechaza por contraste:

- En claro, el texto del botón es blanco si llega a 4.5:1; si no, `#1B1F2A`; si no, negro.
- En claro, los enlaces usan el color si llega a 4.5:1 sobre blanco y sobre la superficie hundida; si no,
  el color del texto, siempre subrayados.
- En Noche, el color se mezcla con blanco lo justo para llegar a 4.5:1 sobre `#121212`; el texto del
  botón es `#121212`.

Comprobado sobre unos 140 000 colores: el mínimo es 4.50:1 en ambos casos.

## Logo

- **Qué se puede elegir:** PNG, JPEG o WebP de hasta 5 MB. El navegador lo reduce a un máximo de
  512 × 512 px, conservando la proporción y la transparencia, y envía siempre un PNG. Así se eliminan
  también los metadatos de la foto. SVG no se admite, porque puede contener código.
- **Qué acepta el servidor:** solo PNG de hasta 256 KB y 512 px por lado. Comprueba la firma, la
  estructura de bloques hasta el final del archivo, sin datos añadidos, y las dimensiones declaradas, sin
  descomprimir la imagen. Lo demás es 400 `INVALID_LOGO`. Si el PNG reducido supera 256 KB, el navegador
  baja el tamaño hasta que quepa.
- **Dónde se guarda:** en una tabla propia de la base de datos (una fila por aplicación: contenido, huella
  y fecha), para que las consultas de marca no carguen la imagen y no haga falta otro servicio.
- **Cómo se sirve:** `GET /api/applications/branding/{code}/logo?v={huella}`, público, como `image/png`,
  con `nosniff` y la política de seguridad cerrada del API. Con la huella vigente se guarda en caché un
  año; con otra o sin ella, 300 segundos. Sin logo o con la aplicación inactiva, 404.
- **Un solo logo por aplicación.** Subir uno borra la dirección externa; guardar una dirección externa
  distinta en la consola borra el subido. Las direcciones externas actuales se conservan.
- **Cómo se muestra:** entero, sin recortar, en un máximo de 200 × 56 px. Cada logo
  guarda si es **oscuro** o **claro**. Si no se distinguiría del fondo, va sobre una placa redondeada: blanca
  para un logo oscuro en Noche; `#23262D` para uno claro en Luz, Limpio y los correos.
- **Quién decide el tono:** al subirlo, el navegador lo propone según la luminosidad media de sus partes
  visibles, y quien lo sube puede corregirlo («Mi logo es claro») viendo la vista previa. El servidor no
  analiza la imagen.
- **Sin logo, o si no carga:** un cuadro redondeado del color de la marca con las iniciales del nombre
  visible (primera letra de sus dos primeras palabras, o una si solo hay una). El escudo de AuthCenter
  queda para la aplicación `AUTHCENTER`.

## Datos

`ApplicationBrandingSettings` gana tres columnas:

- `StyleKey` (hasta 30, obligatoria, valor por defecto `luz`).
- `ColorKey` (hasta 30, admite nulo). Nulo significa «Personalizado»: se usa `PrimaryColor`, que conserva
  el último color propio aunque haya uno del catálogo elegido. En toda escritura, un color igual a uno del
  catálogo o al azul de fábrica (`#2563EB`) se guarda como esa clave (`azul` para el de fábrica) y no toca el
  color propio: «Personalizado» nunca es un color del catálogo. Una aplicación «tiene color propio» si su
  `PrimaryColor` guardado no es ninguno de esos.
- `LogoIsLight` (sí o no, por defecto no).

`BackgroundColor` deja de usarse, pero la columna se queda: la versión anterior sigue en marcha mientras se
aplica la migración. Retirarla es un cambio posterior.

**Aplicaciones existentes.** El diseño actual del login desaparece, así que todas cambian de aspecto con el
despliegue, conservando nombre, logo y color:

- Color: `azul` si el principal es el de fábrica (`#2563EB`); si no, su color propio.
- Estilo: `noche` si su fondo es oscuro (el blanco contrasta más que el negro); `luz` si es el de fábrica
  (`#F8FAFC`); `limpio` en los demás.
- Logo: conserva su dirección externa. Se marca como claro si el fondo era oscuro, porque así se veía hasta
  ahora: en Noche seguirá sin placa. Un administrador puede corregirlo.

Las aplicaciones nuevas, o sin fila de marca, usan `luz` y `azul`. Una clave desconocida, tras retirar un
estilo o un color, se muestra con esos mismos valores.

El catálogo y el cálculo de colores son código puro, sin base de datos, y la única fuente: los clientes
reciben los colores resueltos y no repiten las reglas.

## API

| Operación | Quién | Qué hace |
|---|---|---|
| `GET /api/auth/owned-applications` | Usuario con sesión | Sus aplicaciones activas como responsable (id, código, nombre visible, logo, estilo, color y si tiene color propio) y el catálogo con los colores resueltos |
| `PUT /api/auth/owned-applications/{id}/appearance` | Responsable | Guarda `styleKey`, `colorKey`, `logoIsLight` y, si se envía, el logo, todo o nada |
| `PUT /api/applications/{id}/branding` | `APPLICATIONS_WRITE` | Acepta además `styleKey`, `colorKey`, `logoIsLight` y `logo` (reglas abajo) |
| `POST /api/applications/branding/preview` | `APPLICATIONS_READ` | Colores resueltos de un estilo con un color, propio o del catálogo. No guarda nada |
| `GET /api/applications/branding/{code}` y `/theme.css` | Público | Mismos campos más `styleKey`, `colorKey` y `logoIsLight`. El CSS publica las variables resueltas |
| `GET /api/applications/branding/{code}/logo` | Público | La imagen subida |

- **Logo en las escrituras:** `logo` es opcional y manda sobre `logoUrl`. En la operación del responsable,
  ausente significa sin cambios; en la de administración, que se aplica la regla de `logoUrl` de abajo.
  `{ "action": "remove" }` lo quita, sea subido o externo;
  `{ "action": "replace", "content": "<PNG en base64>" }` lo sustituye.
- **`colorKey` nulo** en la operación del responsable vuelve al color propio, solo si la aplicación tiene uno;
  si no, 400 `COLOR_NOT_FOUND`. Una clave desconocida responde 400, `STYLE_NOT_FOUND` o `COLOR_NOT_FOUND`.
- **Lectura.** `primaryColor` es el color activo en su versión para el estilo, `backgroundColor` el fondo de
  la página, y `logoUrl` la dirección del logo, subido o externo. La del subido es absoluta, con la dirección
  pública de AuthCenter, para que sirva también a otras aplicaciones. Las respuestas administrativas añaden
  aparte el color propio guardado.
- **`PUT` de marca: lo que no se envía no cambia.** Así, guardar un nombre no deshace lo que un responsable
  publicó mientras el editor estaba abierto. La consola solo envía estilo, color y logo si se modificaron en
  ese editor; `primaryColor` y `backgroundColor` dejan de ser obligatorios.
  - Color: `colorKey` con valor elige del catálogo; nulo explícito, junto a `primaryColor`, guarda un color
    propio (el servidor distingue ausente de nulo). Sin `colorKey`, un `primaryColor` igual al activo no cambia
    nada, uno del catálogo en cualquiera de sus dos versiones elige esa clave y otro pasa a ser el propio.
  - `logoUrl`: la dirección de un logo subido de esa aplicación, con cualquier huella, significa sin cambios;
    otra dirección HTTPS sustituye al logo; nulo quita una dirección externa, pero no un logo subido, que solo
    se quita con `logo`.
  - `backgroundColor` se valida como color si llega, y se ignora.
  - Un cliente antiguo que devuelve lo que leyó no altera el aspecto. Si devuelve un color leído antes de que
    otra persona lo cambiara, gana el suyo, como hoy.
- La propiedad se comprueba en el servidor en cada llamada. Una aplicación ajena, inactiva o inexistente
  responde lo mismo: 404 `APPLICATION_NOT_FOUND`.
- `AUTHCENTER` no aparece para sus responsables y responde el mismo 404: su marca es la del acceso común a
  todas. Un administrador sí puede cambiarla en la consola, como hoy.
- No pide confirmar la identidad, como tampoco el editor actual. La protección CSRF se aplica igual.
- Se audita con el evento actual `APPLICATION_BRANDING_UPDATED`: estilo y color anteriores y nuevos, si el
  logo se subió o se quitó, y si lo hizo un responsable o un administrador. Nunca la imagen.
- Si dos personas cambian el mismo dato, gana la última, como hoy.

## Portal

Nueva entrada «Apariencia», visible siempre que el usuario sea responsable de al menos una aplicación
activa distinta de `AUTHCENTER`. «Aprobaciones» se muestra siempre que sea responsable de alguna,
`AUTHCENTER` incluida, además de cuando hay pendientes.

La pantalla sigue la maqueta del selector, dentro del portal actual, y le añade el logo:

- **Aplicación:** lista desplegable, solo si hay más de una. Al cambiar con una elección sin publicar, se
  pide confirmar antes de descartarla.
- **Logo:** el actual o las iniciales, con «Subir logo» o «Cambiar logo», «Quitar logo» si lo hay y la casilla
  «Mi logo es claro».
- **Estilo y color:** grupos de botones de opción con nombre, manejables con teclado; el nombre nunca depende
  solo del color. «Personalizado» aparece entre los colores solo si la aplicación tiene uno propio.
- **Vista previa** del login, con «Computadora» y «Teléfono». Usa los mismos estilos que la página real,
  dentro de un contenedor: por eso la disposición del login depende del ancho de su contenedor y no del de la
  ventana. No es interactiva y los lectores de pantalla la omiten. No se incrusta el login en un marco: su
  protección no se toca. En pantallas estrechas va debajo de las opciones.
- **«Publicar apariencia»** guarda todo a la vez y está inactivo mientras no haya cambios; «Descartar» vuelve a
  lo publicado. Hasta publicar, nada cambia para los usuarios, tampoco el logo. Después se avisa:
  «Apariencia publicada. Puede tardar hasta 5 minutos en verse en todos los navegadores».
- Un archivo que no es una imagen admitida se rechaza al elegirlo: «Elige una imagen PNG, JPG o WebP de hasta
  5 MB». Si falla la publicación, la elección se conserva para reintentar.

## Login y páginas de enlaces

- Los tres estilos cubren todos los pasos: MFA, códigos de respaldo, QR (siempre sobre blanco), activación,
  passkey, registro, avisos, contraseña olvidada y temporal, y consentimiento. También las páginas que abren
  los enlaces de correo, que comparten marca y disposición.
- La apariencia se carga antes de mostrar el contenido, para que no parpadee. La espera máxima es de un
  segundo desde que se pide la marca, no desde que se abre la página: antes hay que saber qué aplicación es.
  Si falla o tarda más, se ve Luz con azul durante toda la visita.
- El portal, la consola y el cierre de sesión usan la paleta base AuthCenter: son comunes a todas las
  aplicaciones. El login sin aplicación usa la marca guardada de `AUTHCENTER`, como hoy.
- Se corrige la mancha gris de la esquina superior izquierda: es la sombra del enlace «Saltar al formulario»
  mientras está oculto.

## Consola

El editor de marca ofrece los mismos estilos, colores y logo, más «Personalizado» con un selector de color.
Conserva el campo de dirección externa del logo y los demás enlaces; desaparece el color de fondo. La vista
previa pide los colores al servidor y se elimina el cálculo propio de contraste.

## Correos

Todos en español, con la plantilla de la maqueta: franja del color, logo o iniciales con el nombre visible,
título, texto, código o botón, enlace en texto y pie «Enviado por AuthCenter en nombre de {aplicación}». El
cuerpo es siempre claro, también con Noche, y usa la versión clara del color.

- **Logo:** el subido va incrustado en el mensaje, para que se vea aunque el cliente bloquee imágenes
  remotas. Con una dirección externa, o sin logo, van las iniciales: el servidor no descarga imágenes ajenas.
- Los códigos se escriben sin espacios dentro; la separación es solo visual, para que copiar funcione.

| Correo | Marca |
|---|---|
| Restablecer contraseña, confirmar correo (y su reenvío), enlace de acceso, invitación | La aplicación de la solicitud |
| Código de un solo uso al iniciar sesión | La aplicación en la que se inicia sesión |
| Intento de registro, MFA o passkey activados al iniciar sesión | La aplicación de ese flujo |
| Solicitudes y revisiones de acceso | La aplicación afectada |
| Cambio de contraseña o de correo, MFA desactivado, proveedor vinculado, códigos pedidos desde el portal | AuthCenter: son de la cuenta, no de una aplicación |

- «AuthCenter» en esta tabla es la marca guardada de la aplicación `AUTHCENTER`; si no existe, el nombre
  «AuthCenter» con el azul.
- El asunto termina en «· {nombre visible}» en vez de «- AuthCenter».
- El mensaje en cola guarda el código de la aplicación, no la marca: se resuelve al enviar.
- Los mensajes encolados antes del despliegue no tienen código y deben enviarse igual, con la marca
  AuthCenter. También si la aplicación ya no existe o está inactiva.
- Todo dato variable se escapa en el HTML, y el asunto no admite saltos de línea.
- Los identificadores internos de propósito (`Magic link`, etc.) no cambian: las pruebas y los registros
  dependen de ellos. Los textos de validez deben corresponder a la caducidad real de cada enlace.

## Paleta base unificada

El portal, la consola y el cierre de sesión comparten el azul `#1766E0` y los mismos neutros, verdes, ámbares
y rojos que Luz. Fuera de la declaración de variables no quedan colores hexadecimales en la hoja de estilos
de la consola. Una prueba compara los valores compartidos de ambas hojas para que no vuelvan a separarse.

## Pruebas

- **Unitarias:** contraste de cada par en los 18 casos de estilo y color; derivación del color propio con un
  barrido; validación del PNG (firma falsa, truncado, datos añadidos, dimensiones y peso excedidos); iniciales
  con nombres de una palabra, con acentos y con símbolos; plantillas de correo.
- **Integración:** un responsable publica estilo, color y logo, y vuelve a su color propio; un logo inválido no
  cambia nada; quien no lo es, un exresponsable y una aplicación inactiva reciben 404; compatibilidad del
  `PUT` antiguo; renombrar desde la consola no deshace lo que el responsable publicó entretanto; cabeceras y caché del logo; subido y externo se sustituyen entre sí; marca de cada correo de
  la tabla, con el logo incrustado; mensaje antiguo en cola.
- **Migración** contra SQL Server, con los casos de fondo de fábrica, claro y oscuro, y con logo externo.
- **De extremo a extremo con axe:** selector del portal, incluida la subida; todos los pasos del login en los
  tres estilos, en computadora y teléfono; editor de la consola.
- Se mantienen verdes las pruebas actuales, sin omitir ninguna. Las que comprueban el aspecto anterior o los
  textos en inglés de los correos se actualizan.
- README y documentación del flujo de autenticación actualizados.

## Queda a criterio de quien construye

Nombres de clases y archivos, organización de la plantilla de correo, espaciados que la maqueta no fije,
redacción final de los textos en español y orden de los cambios.
