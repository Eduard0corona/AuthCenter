import { useRef } from "react";
import { copyContents } from "../utils/clipboard";

/** What was copied last, and whether the browser allowed it. */
export type Copied = { label: string; done: boolean } | null;

export interface CopyableProps {
  label: string;
  text: string;
  copied: Copied;
  onCopied: (copied: Copied) => void;
}

/** One of the values of a dl.panel-values, with its button. */
export function Value({ label, technicalName, text, ...copyable }: CopyableProps & { technicalName: string }) {
  const value = useRef<HTMLElement>(null);
  return (
    <div>
      <dt>{label} <small className="panel-technical">{technicalName}</small></dt>
      <dd className="panel-copyable"><code ref={value}>{text}</code><CopyButton label={label} value={value} {...copyable} /></dd>
    </div>
  );
}

export function CopyButton({ label, value, copied, onCopied }: Omit<CopyableProps, "text"> & { value: { current: HTMLElement | null } }) {
  const mine = copied?.label === label ? copied : null;
  async function copy(): Promise<void> {
    onCopied(null);
    if (value.current) onCopied({ label, done: await copyContents(value.current) });
  }
  return (
    <>
      <button className="button button--small button--secondary" type="button" onClick={() => void copy()}>Copiar<span className="sr-only"> {label}</span></button>
      {mine ? <span className="panel-copied" role="status">{mine.done ? "Copiado" : "El navegador no dejó copiarlo. Ya está seleccionado: pulsa Ctrl+C, o ⌘C en Mac."}</span> : null}
    </>
  );
}
