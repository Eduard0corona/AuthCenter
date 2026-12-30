import { useEffect, useRef, useState } from "react";
import { isSigningIn, retrySignIn } from "../../api/client";
import { useSession } from "../../auth/session";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { addQuestion, guardHistory, isAsking } from "../historyGuard";

/** Where a step of the history is, as the router numbers them; the steps of an address with # have none. */
function positionOf(state: unknown): number | undefined {
  const position = (state as { idx?: unknown } | null)?.idx;
  return typeof position === "number" ? position : undefined;
}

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
 * button, a link of the panel or signing out, and by the browser before reloading or another site.
 */
export function LeaveQuestion({ active, secretOnScreen = false, title, detail, leaveLabel, stayLabel, onLeave }: LeaveQuestionProps) {
  const [next, setNext] = useState<(() => void) | null>(null);
  const allowed = useRef(false);
  const { signOutError } = useSession();
  // They chose to lose it to sign out, and could not: the page is still here, with what it had.
  useEffect(() => { if (signOutError) allowed.current = false; }, [signOutError]);

  useEffect(() => {
    if (!active) return;
    allowed.current = false;
    const position = positionOf(window.history.state);
    let coming: number | undefined;

    function ask(leaving: () => void): void {
      if (allowed.current) leaving();
      else setNext(() => leaving);
    }

    function askToUnload(event: BeforeUnloadEvent): void {
      if (allowed.current || !isAsking(ask) || (isSigningIn() && !secretOnScreen)) return;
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
      if (allowed.current || !isAsking(ask) || !link || link.getAttribute("href")!.startsWith("#") || link.target === "_blank" || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
      // To the page that is open, which goes on as it is.
      if (link.origin === window.location.origin && link.pathname === window.location.pathname) return;
      event.preventDefault();
      event.stopPropagation();
      setNext(() => () => link.click());
    }

    window.addEventListener("beforeunload", askToUnload);
    const release = [guardHistory(askToStep), addQuestion(ask)];
    document.addEventListener("click", askToFollow, { capture: true });
    return () => {
      window.clearTimeout(coming);
      window.removeEventListener("beforeunload", askToUnload);
      release.forEach((stop) => stop());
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
