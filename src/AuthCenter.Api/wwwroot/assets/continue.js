import { api, isolated, status } from "./shared.js";

// An application could not sign somebody in, and gets the reason at an address that AuthCenter does not
// answer for. A link to this server may have been written only to end there, so it is said first.
const message = document.querySelector("#status");
const description = document.querySelector("#continue-description");
const go = document.querySelector("#continue");
const id = new URLSearchParams(location.search).get("id");

async function show() {
  let pending = null;
  let failed = false;
  try { pending = id ? await api(`/oauth/authorize/pending/${encodeURIComponent(id)}`) : null; }
  catch (error) { failed = error.code === "NETWORK_ERROR"; }

  description.hidden = go.hidden = !pending;
  if (!pending) {
    return status(message, failed
      ? "No pudimos conectar con AuthCenter. Comprueba tu conexión y recarga la página."
      : "Este paso ya no está disponible. Vuelve a la aplicación e inténtalo otra vez.", "error");
  }
  status(message, "");
  // Both are the organization's: only ever written as text.
  const host = document.createElement("strong");
  host.append(isolated(pending.host));
  description.replaceChildren(
    "No pudimos completar la entrada en ", isolated(pending.applicationName), ". Si continúas, irás a ", host,
    ". AuthCenter no ha comprobado de quién es ese sitio: no escribas ahí tu contraseña de AuthCenter.");
  // In one element: the button lays out each of its own apart.
  const label = document.createElement("span");
  label.append("Continuar a ", isolated(pending.host));
  go.replaceChildren(label);
  go.href = `/oauth/authorize/response/${encodeURIComponent(id)}`;
}

show();
// Coming back to it as the browser kept it, after the response was delivered.
window.addEventListener("pageshow", event => { if (event.persisted) show(); });
