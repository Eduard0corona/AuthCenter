type Guard = (event: PopStateEvent) => void;

const guards: Guard[] = [];

// Browsers call the listeners of a window in the order they were added: main.tsx loads this before
// there is a router, whose own listener changes the page as soon as it hears of a step.
window.addEventListener("popstate", (event) => guards.at(-1)?.(event), { capture: true });

/** Hears of every step of the history before the router does, and may keep it from the router; of several, the last one. Returns how to stop. */
export function guardHistory(next: Guard): () => void {
  guards.push(next);
  return () => { guards.splice(guards.indexOf(next), 1); };
}
