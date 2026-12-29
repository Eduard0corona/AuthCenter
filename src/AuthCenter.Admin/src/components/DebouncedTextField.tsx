import { useEffect, useState } from "react";
import { useLocation } from "react-router-dom";
import { useDebouncedValue } from "../hooks/useDebouncedValue";

interface DebouncedTextFieldProps {
  label: string;
  /** The committed value (usually a URL parameter). */
  value: string;
  onCommit: (value: string) => void;
  placeholder?: string;
  list?: string;
  normalize?: (value: string) => string;
  help?: string;
}

/**
 * A filter that commits what the operator types once they pause, and follows outside changes.
 * Not while they are leaving: the router keeps this page until the code of the next one arrives, and
 * a commit, which writes the address, would bring them back.
 */
export function DebouncedTextField({ label, value, onCommit, placeholder, list, normalize = (text) => text.trim(), help }: DebouncedTextFieldProps) {
  const [draft, setDraft] = useState(value);
  const [committed, setCommitted] = useState(value);
  if (value !== committed) {
    // The filter changed elsewhere (a link, "clear filters"): show it.
    setCommitted(value);
    setDraft(value);
  }
  const debounced = useDebouncedValue(draft);
  const { key } = useLocation();
  useEffect(() => {
    function commit(): void {
      // The browser moves to the new entry of the history when a navigation starts, the router's location when it ends.
      const entry = window.history.state as { key?: string } | null;
      if ((entry?.key ?? "default") !== key) return;
      const next = normalize(debounced);
      if (debounced === draft && next !== value) onCommit(next);
    }
    commit();
    // Whoever comes back before the next page arrived never left this one: nothing renders again.
    window.addEventListener("popstate", commit);
    return () => window.removeEventListener("popstate", commit);
  }, [debounced, draft, key, normalize, onCommit, value]);

  return (
    <label className="field">
      <span>{label}</span>
      <input value={draft} onChange={(event) => setDraft(event.target.value)} placeholder={placeholder} list={list} autoComplete="off" spellCheck={false} />
      {help ? <small className="field-help">{help}</small> : null}
    </label>
  );
}
