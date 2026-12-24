# Aprobar el inicio de sesión desde el teléfono

Estado: diseño aprobado el 2026-12-24 (canal: notificación web). Las secciones marcadas
**(decisión propia)** no se hablaron; revísalas al leer.

## Para qué

Hoy el segundo factor obliga a abrir una app, buscar la cuenta y copiar un código. El usuario debe
poder tocar un aviso en su teléfono, escribir el número que ve en la pantalla y entrar, como en
Google o Microsoft.

## Qué hace

1. **Vincular.** En *Seguridad*, el portal muestra un QR y un código de 8 caracteres. El teléfono abre
   `/device`, crea una passkey con huella o rostro, permite notificaciones y queda vinculado.
2. **Pedir.** Tras la contraseña, la pantalla muestra un número de dos cifras y el aviso sale solo.
3. **Aprobar.** El teléfono muestra aplicación, navegador, dirección IP y hora. El usuario escribe el
   número y confirma con huella o rostro.
4. **Entrar.** La computadora continúa sola.

```
 Computadora                              Teléfono
 ┌─────────────────────────────┐          ┌─────────────────────────────┐
 │ Confirma en tu teléfono     │          │ ¿Estás iniciando sesión?    │
 │                             │          │ Aplicación  Ventas          │
 │            47               │          │ Navegador   Chrome, Windows │
 │                             │          │ IP          203.0.113.7     │
 │ Escribe este número en el   │          │ Número en tu pantalla [  ]  │
 │ teléfono. Esperando…        │          │ [ Aprobar ]  [ No soy yo ]  │
 │ Enviar otra vez · Usar un   │          └─────────────────────────────┘
 │ código                      │
 └─────────────────────────────┘
```

## Reglas

- La solicitud vence a los **2 minutos** y sirve una vez. Una nueva reemplaza a la anterior.
- El número nunca viaja en el aviso ni en lo que recibe el teléfono.
- Máximo **5 solicitudes por cuenta en 15 minutos**; después solo queda el código.
- **No soy yo** termina ese inicio de sesión, avisa por correo, queda en el System Log y pausa los
  avisos de la cuenta 15 minutos **(la pausa es decisión propia)**.
- Dos números equivocados anulan la solicitud **(decisión propia)**.
- El código de la app, el del correo y los de respaldo siguen disponibles siempre.
- Las aplicaciones que exigen passkey la siguen exigiendo: aprobar en el teléfono equivale a MFA, no a
  un método resistente al phishing.
- El teléfono se desvincula desde el portal o desde el propio teléfono.

## Decisiones propias

- **Es un complemento del segundo factor.** Solo se vincula un teléfono si la verificación en dos pasos
  ya está activa. Desactivarla, que soporte la restablezca o eliminar la cuenta desvincula los
  teléfonos. Así nadie se queda fuera por perder el teléfono.
- **La huella o el rostro son una passkey.** Es la única forma estándar de pedirlos en la web y se
  reutiliza lo que ya existe. Consecuencia: la passkey del teléfono también sirve para entrar sin
  contraseña y aparece en la lista de passkeys. Desvincular el teléfono no la elimina.
- **El teléfono se identifica con una cookie propia**, de solo servidor, además de la passkey: una
  passkey sincronizada con otro equipo no basta para aprobar.
- **Vincular pide confirmar la identidad** en el portal, como agregar una passkey, y avisa por correo.
- Hasta 5 teléfonos por usuario; cada teléfono, vinculado a una cuenta.
- Si el aviso no llega, abrir AuthCenter en el teléfono muestra la solicitud pendiente.
- Sin claves de notificación configuradas la función no aparece y todo funciona como hoy.

## Límites

- **Sin ubicación aproximada.** Se habló de mostrarla, pero AuthCenter no tiene hoy ninguna fuente que
  traduzca una IP a un lugar; se muestra la IP. Añadirla exige una base de datos o un servicio externo.
- **iPhone:** Safari solo entrega avisos a páginas agregadas a la pantalla de inicio (iOS 16.4 o
  posterior), y esa copia no comparte datos con Safari. Por eso allí se escribe el código de 8
  caracteres en lugar de depender del QR.
- Un número correcto no impide un phishing en tiempo real que copie el número en una página falsa. La
  passkey directa sí.

## No incluye

App nativa, avisos para aplicaciones que usan la API sin la página de inicio de sesión de AuthCenter,
exigir este método por política, ni recordar dispositivos de confianza en la pantalla de acceso.

Sería un fracaso, aunque funcione, si el usuario se queda esperando un aviso sin una salida visible, o
si alguien con la contraseña puede bombardear de avisos al dueño.

## Alternativas consideradas

| | A favor | En contra |
|---|---|---|
| **Notificación web (elegida)** | Nada que publicar; solo se mantiene AuthCenter | En iPhone hay que agregarla a la pantalla de inicio |
| App propia (.NET MAUI) | Avisos más fiables y pulidos | Tiendas, cuentas, versiones y soporte de otra app |
| Solo promover passkeys | Ya existe, más rápido y más seguro | No es la experiencia pedida |

El servidor (vínculos, solicitudes, números, límites) sirve igual si después se hace la app.

## Seguridad

- La dirección de entrega la manda el navegador, así que solo se aceptan HTTPS y los servicios de Google,
  Apple, Mozilla y Microsoft, y la conexión solo sale a direcciones públicas.
- El aviso va cifrado hacia el teléfono y solo nombra la aplicación.
- Consultar el estado exige el token del inicio de sesión que ya pasó la contraseña.
- La aprobación la canjea ese mismo inicio de sesión y pasa por los controles actuales: intentos,
  acceso y política de la aplicación.

## Puesta en producción

Aplicar la migración y guardar un par de claves VAPID (la privada en Key Vault). Cambiar esas claves
deja sin notificaciones a cada teléfono hasta que se abra AuthCenter en él.

## Queda a criterio de quien construye

Textos menores, estilos con los componentes actuales, y la organización interna de los archivos.
