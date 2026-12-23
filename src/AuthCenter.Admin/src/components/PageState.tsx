import { Icon } from "./Icon";

interface PageStateProps {
  title: string;
  detail?: string;
  tone?: "neutral" | "error" | "forbidden";
  busy?: boolean;
  action?: React.ReactNode;
}

export function PageState({ title, detail, tone = "neutral", busy = false, action }: PageStateProps) {
  return (
    <section className={`page-state page-state--${tone}`} aria-live="polite" aria-busy={busy || undefined}>
      {busy ? <span className="spinner" aria-hidden="true" /> : <span className="page-state__mark" aria-hidden="true"><Icon name={tone === "neutral" ? "inbox" : tone === "forbidden" ? "permission" : "alert"} /></span>}
      <h1>{title}</h1>
      {detail ? <p>{detail}</p> : null}
      {action}
    </section>
  );
}
