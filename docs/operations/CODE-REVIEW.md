# Revisión automática con Claude

Cada pull request hacia `main` pasa, además de `CI/CD`, por el workflow `Claude Code Review`
(`.github/workflows/claude-code-review.yml`) al salir de borrador, al abrirse listo o reabrirse, y en
cada push mientras esté listo. Es el pipeline de ChecadorDigital y TienditApp adaptado a este
repositorio. No modifica archivos, no aprueba y no fusiona: la revisión humana y `CI/CD` siguen siendo
necesarias.

## Áreas

Seis revisores corren en paralelo, uno por área, cada uno en su job `review (<área>)`. Un área sin
cambios no llama a Claude.

| Área | Archivos |
|---|---|
| `identity-core` | `Domain`, `Application`, `Contracts` e `Infrastructure/Services`, menos los de `protocols` |
| `protocols` | OAuth/OIDC, SSO, SAML, federación, SCIM y proveedores externos en `Infrastructure/Services`; `sdk/` y `samples/` |
| `api-and-data` | `Api` (sin `wwwroot`) y el resto de `Infrastructure`: persistencia, migraciones, configuración y llaves |
| `web` | `Admin` y `Api/wwwroot` (login y portal) |
| `tests` | `tests/` |
| `docs-and-rest` | todo lo demás: workflows, `docs/`, `ops/`, `scripts/`, Docker |

- Cada revisor lee el diff de su área y cualquier archivo del pull request como contexto. Busca bugs, no
  confirma un checklist, y contrasta el cambio con `docs/architecture.md`, `docs/authentication-flow.md`,
  el README y los ADR. Comenta en la línea de cada hallazgo nuevo, con su severidad y su escenario.
- Los archivos generados no se revisan, porque los comprueba `CI/CD`: `Migrations/*.Designer.cs`,
  `Migrations/*ModelSnapshot.cs` y `package-lock.json`. La migración misma (`Up` y `Down`) sí se revisa.
- Las áreas están en la matriz del job `review` y en `REVIEW_AREAS` del job `claude-review`: cámbialas
  en los dos. Lo que un área toma, otra lo excluye. En git una exclusión gana siempre, sin importar el
  orden, así que un patrón demasiado amplio deja archivos sin revisor y sin aviso.

## Resultado

El job `claude-review` reúne todo en un solo comentario, que se actualiza en cada ejecución: los conteos
`BLOCKER`, `MAJOR` y `MINOR` y una sección por área.

| Check `claude-review` | Significa |
|---|---|
| Verde | Revisión completa y sin `BLOCKER` (salvo un cambio al propio workflow, abajo) |
| Rojo | Hay un `BLOCKER`, un área falló o parte del diff quedó sin revisar; el comentario dice cuál |
| Rojo en un borrador | Aún no se revisa. Es a propósito: un check omitido cuenta como aprobado |
| Omitido | Pull request de Dependabot o de un fork, que no reciben secretos: revísalo a mano |

- **Un pull request que cambia este workflow no se revisa.** La action solo corre si el archivo es
  idéntico al de `main`; el comentario lo dice y el check sale verde. Revísalo a mano: el cambio se
  prueba en el pull request siguiente.
- Un área muy grande puede quedar incompleta por tamaño. Vuelve a ejecutar los jobs fallidos o divide el
  pull request.
- Para comprobar un "sin hallazgos", el paso `Show what Claude read` de cada área lista lo que Claude
  leyó y buscó. Si la llamada falla (token vencido, límite de uso), el motivo está en
  `Show why Claude failed`.

La puesta en marcha está en [OWNER-ACTIONS.md](OWNER-ACTIONS.md#ops-18--revisión-automática-con-claude).
