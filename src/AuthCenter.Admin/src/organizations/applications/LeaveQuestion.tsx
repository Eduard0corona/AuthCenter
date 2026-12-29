import { useEffect, useRef, useState } from "react";
import { isSigningIn, retrySignIn } from "../../api/client";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { guardHistory } from "../historyGuard";

/** Where a step of the history is, as the router numbers them; the steps of an address with # have none. */
function positionOf(state: unknown): number | undefined {
  const position = (state as { idx?: unknown } | null)?.idx;
  return typeof position === "number" ? position : undefined;
}

/** Those that are active: only the last one asks. */
const asking: object[] = [];

/** How long a step takes at most; the next one, or a question of the browser, can make it be forgotten. */
const STEP_MS = 150;

interface LeaveQuestionProps {
  /** Only while leaving would lose something. */
  active: boolean;
  /** The secret is on screen: also asks before the sign-in of a session that expired. Without it, nothing is gained by staying. */
  secretOnScreen?: boolean;
  title: string;
  detail: string;
  leaveLabel: string;
  stayLabel: string;
  onLeave?: () => void;
}

/**
 * Nobody loses a secret, a creation under way or what they wrote without being asked: by the page before the back
 * button or a link of the panel, and by the browser before reloading or another site.
 */
export function LeaveQuestion({ active, secretOnScreen = false, title, detail, leaveLabel, stayLabel, onLeave }: LeaveQuestionProps) {
  const [next, setNext] = useState<(() => void) | null>(null);
  const allowed = useRef(false);

  useEffect(() => {
    if (!active) return;
    allowed.current = false;
    asking.push(allowed);
    const position = positionOf(window.history.state);
    let coming: number | undefined;

    function askToUnload(event: BeforeUnloadEvent): void {
      if (allowed.current || (isSigningIn() && !secretOnScreen)) return;
      event.preventDefault();
      // For whoever stays: it runs once the browser has its answer.
      if (isSigningIn()) setTimeout(retrySignIn);
    }

    /** Until the address is again that of the page. */
    function comeBack(): void {
      window.clearTimeout(coming);
      const reached = positionOf(window.history.state);
      if (reached === undefined || position === undefined || reached === position) return;
      window.history.go(position - reached);
      coming = window.setTimeout(comeBack, STEP_MS);
    }

    function askToStep(event: PopStateEvent): void {
      const reached = positionOf(event.state);
      if (allowed.current || reached === undefined || position === undefined) return;
      event.stopImmediatePropagation();
      if (reached !== position) setNext(() => () => window.history.go(reached - position));
      comeBack();
    }

    function askToFollow(event: MouseEvent): void {
      const link = event.target instanceof Element ? event.target.closest<HTMLAnchorElement>("a[href]") : null;
      if (allowed.current || asking.at(-1) !== allowed || !link || link.getAttribute("href")!.startsWith("#") || link.target === "_blank" || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
      // To the page that is open, which goes on as it is.
      if (link.origin === window.location.origin && link.pathname === window.location.pathname) return;
      event.preventDefault();
      event.stopPropagation();
      setNext(() => () => link.click());
    }

    window.addEventListener("beforeunload", askToUnload);
    const release = guardHistory(askToStep);
    document.addEventListener("click", askToFollow, { capture: true });
    return () => {
      window.clearTimeout(coming);
      asking.splice(asking.indexOf(allowed), 1);
      window.removeEventListener("beforeunload", askToUnload);
      release();
      document.removeEventListener("click", askToFollow, { capture: true });
      setNext(null);
    };
  }, [active, secretOnScreen]);

  function leave(): void {
    allowed.current = true;
    setNext(null);
    next?.();
    onLeave?.();
  }

  return <ConfirmDialog open={active && next !== null} title={title} detail={detail} confirmLabel={leaveLabel} cancelLabel={stayLabel} dangerous onConfirm={leave} onCancel={() => setNext(null)} />;
}
