type Guard = (event: PopStateEvent) => void;

let guard: Guard | null = null;

// Browsers call the listeners of a window in the order they were added: main.tsx loads this before
// there is a router, whose own listener changes the page as soon as it hears of a step.
window.addEventListener("popstate", (event) => guard?.(event), { capture: true });

/** Hears of every step of the history before the router does, and may keep it from the router. Returns how to stop. */
export function guardHistory(next: Guard): () => void {
  guard = next;
  return () => { if (guard === next) guard = null; };
}
