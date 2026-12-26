// The public site: the doors of the landing page and the copy buttons of the developers' page. Both
// controls appear here, so a browser without JavaScript never shows a button that does nothing.

const doors = document.querySelector("#doors-toggle");
if (doors) {
  const facade = document.querySelector("#facade");
  const status = document.querySelector("#doors-status");
  doors.closest(".doors-control").hidden = false;
  doors.addEventListener("click", () => {
    const open = facade.toggleAttribute("data-open");
    // An example: the words must not tell visitors that their own session was opened or closed.
    doors.textContent = open ? "Ver qué pasa al cerrarla" : "Ver qué pasa al iniciar sesión";
    status.textContent = open ? "Una sesión, y todas abiertas." : "Sin sesión, para abrir cualquiera hay que identificarse otra vez.";
  });
}

const copyStatus = document.querySelector("#copy-status");
for (const block of document.querySelectorAll(".code")) {
  const name = block.dataset.name;
  const button = document.createElement("button");
  button.type = "button";
  button.className = "copy";
  button.textContent = "Copiar";
  button.setAttribute("aria-label", `Copiar: ${name}`);
  let timer;
  button.addEventListener("click", async () => {
    clearTimeout(timer);
    let result = "Copiado";
    try {
      await navigator.clipboard.writeText(block.querySelector("code").textContent);
    } catch {
      // No permission: leave the text selected, ready for the keyboard.
      getSelection().selectAllChildren(block.querySelector("code"));
      result = "Seleccionado";
    }
    button.textContent = result;
    // Not every screen reader speaks a change in the button that has the focus.
    copyStatus.textContent = `${result}: ${name}`;
    timer = setTimeout(() => {
      button.textContent = "Copiar";
      copyStatus.textContent = "";
    }, 2500);
  });
  block.append(button);
}
