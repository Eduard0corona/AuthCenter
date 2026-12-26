# Portada de AuthCenter y alojamiento propio de los SDK

Fecha: 2026-12-26 · Estado: aprobado en la conversación

Ajustado tras la revisión de código: npm instala por nombre desde el registro de `@authcenter`, porque
npm 12 rechaza las direcciones de un `.tgz`; el origen NuGet describe sus versiones, porque sin eso
fallan otros comandos de la solución que lo usa; y el SDK de .NET responde 401, no una redirección, a la
llamada de un script sin sesión.

## Qué y por qué

Los SDK se distribuirán, de momento, desde `authcenter.info` en lugar de NuGet y npm. Hace falta un
lugar público donde encontrarlos, y la portada (que hoy redirige a `/login`) debe además presentar
AuthCenter a posibles clientes.

## Objetivos

1. `/` explica a un cliente qué gana con AuthCenter y le da una forma de escribir.
2. `/desarrolladores` permite instalar los SDK de .NET y TypeScript copiando comandos que funcionan.
3. AuthCenter sirve los paquetes: un origen NuGet v3 y el registro npm del ámbito `@authcenter`.

**Fuera de alcance:** precios, formularios, analítica, cuentas de autoservicio, búsqueda en el origen
NuGet, servidor de símbolos (viajan dentro del ensamblado), inglés y modo oscuro.

**Lo que lo haría fracasar:** prometer funciones, clientes o cifras que no existen; un comando que no
funciona; que un paquete ya publicado cambie de contenido; que el login o las aplicaciones conectadas
se comporten distinto.

## Enfoques

| Enfoque | Ventaja | Inconveniente |
|---|---|---|
| **Dentro de la API (elegido)** | Un solo dominio y despliegue; las pruebas instalan contra el servidor real | Cambiar un texto exige desplegar |
| Sitio estático aparte | Textos independientes del servidor | Otro alojamiento y repartir el dominio con el issuer |
| GitHub Pages o Packages | Sin alojamiento | GitHub Packages exige un token para instalar; otra dirección |

## Decidido por el dueño

- Dos públicos: clientes en la portada, desarrolladores en su página.
- Contacto por correo a `hola@eduardocorona.org`, visible en la página.

## Comportamiento

- `/` y `/desarrolladores` son públicas, con la misma política de seguridad de contenido que el login.
  Los navegadores no guardan copia de las páginas hospedadas y comprueban sus scripts y estilos en cada
  visita, para no mezclar dos despliegues. Por lo demás, `/login`, `/portal` y `/admin-v2` no cambian.
- Los índices de `/sdk` que nombran paquetes se generan con `Oidc:PublicOrigin`, porque NuGet y npm
  exigen direcciones absolutas. El resto son archivos.
- Los paquetes de una versión se generan una sola vez, se guardan en el repositorio y no se reemplazan:
  los instaladores guardan su huella. `scripts/release-sdk.sh` se niega a sobrescribir una versión que
  ya esté en `main`, y CI falla si un cambio la modifica o la borra.
  CI también reconstruye cada versión nueva desde su código y compara el contenido. Se sirven con caché de un año; los
  índices, con cinco minutos.
- Un `nuget.config` asigna `AuthCenter.Client` sólo a este origen, y un `.npmrc` hace lo mismo con
  `@authcenter`. Así nadie puede suplantarlos publicando esos nombres en nuget.org o en npmjs.com.
- El despliegue comprueba las dos páginas, los índices y que cada paquete descargado es idéntico al
  publicado.

## Aspecto

La idea sale de lo que hace el producto: **la puerta principal**. La portada muestra una fachada con las
puertas de varias aplicaciones, todas cerradas. Un botón enseña qué pasa al iniciar sesión, que las abre
todas, y al cerrarla. Sus textos hablan del ejemplo: quien visita la página no debe creer que ha cerrado
su propia sesión. Es el único elemento llamativo; el resto es sobrio.

- Colores: fachada `#1D3FBB`, puerta cerrada `#12298A`, luz `#FFD466`, tinta `#0F1B3D`, papel `#FFFFFF`,
  sombra `#EEF2FC`.
- Letra: Atkinson Hyperlegible Next, diseñada para distinguir caracteres parecidos (1, l, I, 0, O), que es
  justo lo que se pide a quien escribe una credencial; su versión Mono para el código. Servidas desde
  AuthCenter, con su licencia.
- Sin movimiento propio: las puertas sólo se mueven al pulsar, y no se animan con «reducir movimiento».
- Funciona sin JavaScript: el contenido y los comandos están en el HTML; el botón de las puertas y los
  de copiar aparecen sólo con JavaScript.
