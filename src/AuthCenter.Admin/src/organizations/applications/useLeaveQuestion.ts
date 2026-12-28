import { useEffect, useRef, useState } from "react";
import { guardHistory } from "../historyGuard";

/** Where a step of the history is, as the router numbers them. */
const positionOf = (state: unknown) => (state as { idx?: number } | null)?.idx;

/**
 * Asks before something that cannot be repeated is left behind. Reloading and other sites get the
 * browser's own question; for the back button and the links of the panel, `asking` says that the page
 * has to ask, and `leave` goes on with what the person was doing.
 */
export function useLeaveQuestion(active: boolean) {
  const [next, setNext] = useState<(() => void) | null>(null);
  const allowed = useRef(false);

  useEffect(() => {
    if (!active) return;
    allowed.current = false;
    const position = positionOf(window.history.state);

    function askToUnload(event: BeforeUnloadEvent): void {
      if (!allowed.current) event.preventDefault();
    }

    /** Goes back to this page and asks there. */
    function askToGoBack(event: PopStateEvent): void {
      const reached = positionOf(event.state);
      if (allowed.current || reached === undefined || position === undefined) return;
      event.stopImmediatePropagation();
      const steps = reached - position;
      if (!steps) return;
      window.history.go(-steps);
      setNext(() => () => window.history.go(steps));
    }

    function askToFollow(event: MouseEvent): void {
      const link = event.target instanceof Element ? event.target.closest<HTMLAnchorElement>("a[href]") : null;
      if (allowed.current || !link || link.getAttribute("href")!.startsWith("#") || link.target === "_blank" || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
      event.preventDefault();
      event.stopPropagation();
      setNext(() => () => link.click());
    }

    window.addEventListener("beforeunload", askToUnload);
    const release = guardHistory(askToGoBack);
    document.addEventListener("click", askToFollow, { capture: true });
    return () => {
      window.removeEventListener("beforeunload", askToUnload);
      release();
      document.removeEventListener("click", askToFollow, { capture: true });
      setNext(null);
    };
  }, [active]);

  return {
    asking: active && next !== null,
    stay: () => setNext(null),
    leave: () => {
      allowed.current = true;
      next?.();
    }
  };
}
