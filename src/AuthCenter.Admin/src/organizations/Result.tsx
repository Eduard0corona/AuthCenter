import { useEffect, useRef } from "react";

interface ResultProps {
  text: string;
  failed?: boolean;
}

/**
 * How a change went. It takes the focus, since the control that made it is usually gone. Give it a
 * key that changes with each result.
 */
export function Result({ text, failed = false }: ResultProps) {
  const result = useRef<HTMLParagraphElement>(null);
  useEffect(() => result.current?.focus(), []);
  return <p className={`alert alert--${failed ? "error" : "success"} panel-notice panel-focus`} role={failed ? "alert" : "status"} ref={result} tabIndex={-1}>{text}</p>;
}
