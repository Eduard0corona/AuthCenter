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

/** Asks whether to leave, and does it if the answer is yes. */
type Question = (leave: () => void) => void;

/** Those of the page that would lose something: only the last one asks. */
const questions: Question[] = [];

/** Returns how to stop. */
export function addQuestion(question: Question): () => void {
  questions.push(question);
  return () => { questions.splice(questions.indexOf(question), 1); };
}

export const isAsking = (question: Question) => questions.at(-1) === question;

/** For what is not a link nor a step, such as signing out: at once, or after asking. */
export function leaveWith(leave: () => void): void {
  const question = questions.at(-1);
  if (question) question(leave);
  else leave();
}
