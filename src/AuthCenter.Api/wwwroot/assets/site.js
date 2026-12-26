// The public site: the doors of the landing page and the copy buttons of the developers' page. Both
// controls appear here, so a browser without JavaScript never shows a button that does nothing.

const doors = document.querySelector("#doors-toggle");
if (doors) {
  const facade = document.querySelector("#facade");
  const status = document.querySelector("#doors-status");
  doors.closest(".doors-control").hidden = false;
  doors.addEventListener("click", () => {
    const open = facade.toggleAttribute("data-open");
    doors.textContent = open ? "Cerrar sesión" : "Iniciar sesión una vez";
    status.textContent = open ? "Una sesión, y todas abiertas." : "Una sesión cerrada, y todas cerradas.";
  });
}

for (const block of document.querySelectorAll(".code")) {
  const button = document.createElement("button");
  button.type = "button";
  button.className = "copy";
  const name = block.dataset.name;
  const label = text => {
    button.textContent = text;
    button.setAttribute("aria-label", `${text}: ${name}`);
  };
  label("Copiar");
  let timer;
  button.addEventListener("click", async () => {
    clearTimeout(timer);
    try {
      await navigator.clipboard.writeText(block.querySelector("code").textContent);
      label("Copiado");
    } catch {
      // No permission: leave the text selected, ready for the keyboard.
      getSelection().selectAllChildren(block.querySelector("code"));
      label("Seleccionado");
    }
    timer = setTimeout(() => label("Copiar"), 2500);
  });
  block.append(button);
}
