# Portada de AuthCenter y alojamiento propio de los SDK

Fecha: 2026-12-26 · Estado: aprobado en la conversación

## Qué y por qué

Los SDK se distribuirán, de momento, desde `authcenter.info` en lugar de NuGet y npm. Hace falta un
lugar público donde encontrarlos, y la portada (que hoy redirige a `/login`) debe además presentar
AuthCenter a posibles clientes.

## Objetivos

1. `/` explica a un cliente qué gana con AuthCenter y le da una forma de escribir.
2. `/desarrolladores` permite instalar los SDK de .NET y TypeScript copiando comandos que funcionan.
3. AuthCenter sirve los paquetes: un origen NuGet v3 estático y el `.tgz` de npm.

**Fuera de alcance:** precios, formularios, analítica, cuentas de autoservicio, búsqueda en el origen
NuGet, símbolos (`snupkg`), inglés y modo oscuro.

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
  `/login`, `/portal` y `/admin-v2` no cambian.
- `/sdk/nuget/index.json` se genera con `Oidc:PublicOrigin`, porque NuGet exige direcciones absolutas.
  El resto son archivos.
- Los paquetes de una versión se generan una sola vez, se guardan en el repositorio y no se reemplazan:
  los instaladores guardan su huella. `scripts/release-sdk.sh` se niega a sobrescribir. Se sirven con
  caché de un año; los índices, con cinco minutos.
- NuGet necesita la versión explícita (`--version`), y un `nuget.config` que asigna `AuthCenter.Client`
  sólo a este origen. Así nadie puede suplantarlo publicando ese nombre en nuget.org.
- El despliegue comprueba las dos páginas y que cada paquete descargado es idéntico al publicado.

## Aspecto

La idea sale de lo que hace el producto: **la puerta principal**. La portada muestra una fachada con las
puertas de varias aplicaciones, todas cerradas. «Iniciar sesión una vez» las abre y «Cerrar sesión» las
cierra todas. Es el único elemento llamativo; el resto es sobrio.

- Colores: fachada `#1D3FBB`, puerta cerrada `#12298A`, luz `#FFD466`, tinta `#0F1B3D`, papel `#FFFFFF`,
  sombra `#EEF2FC`.
- Letra: Atkinson Hyperlegible Next, diseñada para distinguir caracteres parecidos (1, l, I, 0, O), que es
  justo lo que se pide a quien escribe una credencial; su versión Mono para el código. Servidas desde
  AuthCenter, con su licencia.
- Sin movimiento propio: las puertas sólo se mueven al pulsar, y no se animan con «reducir movimiento».
- Funciona sin JavaScript: el contenido y los comandos están en el HTML; el botón de las puertas y los
  de copiar aparecen sólo con JavaScript.
