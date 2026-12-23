// Enhancements every hosted page shares, on top of forms that work without them: a show/hide
// button for each password field and a warning while Caps Lock is on. The button sits next to the
// field's label, never inside it, so the field keeps its accessible name.
const SVG = "http://www.w3.org/2000/svg";
const EYE = ["M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7S2 12 2 12z", "M12 9a3 3 0 1 0 0 6 3 3 0 0 0 0-6z"];
const EYE_OFF = [...EYE, "M4 4l16 16"];

function icon(paths) {
  const svg = document.createElementNS(SVG, "svg");
  svg.setAttribute("class", "icon");
  svg.setAttribute("viewBox", "0 0 24 24");
  svg.setAttribute("aria-hidden", "true");
  svg.setAttribute("focusable", "false");
  for (const d of paths) {
    const path = document.createElementNS(SVG, "path");
    path.setAttribute("d", d);
    svg.append(path);
  }
  return svg;
}

function enhance(input) {
  const label = input.closest("label");
  if (!label || label.parentElement?.classList.contains("reveal")) return;

  const field = document.createElement("div");
  field.className = "reveal";
  label.replaceWith(field);

  const toggle = document.createElement("button");
  toggle.type = "button";
  toggle.className = "reveal__toggle";
  toggle.setAttribute("aria-label", "Mostrar contraseña");
  toggle.setAttribute("aria-pressed", "false");
  toggle.append(icon(EYE));
  field.append(label, toggle);

  const show = visible => {
    input.type = visible ? "text" : "password";
    toggle.setAttribute("aria-pressed", String(visible));
    toggle.replaceChildren(icon(visible ? EYE_OFF : EYE));
  };
  toggle.addEventListener("click", () => show(input.type === "password"));
  // A password never stays readable after its form is sent, cleared or put away. The pages empty a
  // field by assigning its value, which fires no event: leaving the step (its form is hidden, its
  // dialog closes, its portal panel is left) is what tells.
  const hide = () => show(false);
  input.form?.addEventListener("submit", hide);
  input.form?.addEventListener("reset", hide);
  input.closest("dialog")?.addEventListener("close", hide);
  if (input.form) new MutationObserver(() => { if (input.form.hidden) hide(); }).observe(input.form, { attributes: true, attributeFilter: ["hidden"] });
  const panel = input.closest(".panel");
  if (panel) new MutationObserver(() => { if (!panel.classList.contains("active")) hide(); }).observe(panel, { attributes: true, attributeFilter: ["class"] });

  const hint = document.createElement("p");
  hint.className = "caps-hint";
  hint.hidden = true;
  hint.textContent = "Bloq Mayús está activado.";
  field.after(hint);
  const capsLock = event => { hint.hidden = !event.getModifierState?.("CapsLock"); };
  input.addEventListener("keydown", capsLock);
  input.addEventListener("keyup", capsLock);
  input.addEventListener("blur", () => { hint.hidden = true; });
}

document.querySelectorAll('input[type="password"]').forEach(enhance);
