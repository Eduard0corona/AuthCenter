import { useState } from "react";
import { ApiError } from "../../api/client";
import { Result } from "../Result";
import { describeInvitationError } from "./invitations";

interface RefusalProps {
  error: unknown;
  /** Whoever is in the team, with those who are invited to it; only of what is asked of the team. */
  teamSize?: number | undefined;
  /** Whether it takes the focus. */
  focused?: boolean;
}

/** Why an invitation was not sent or canceled, for as long as it is true. Give it a key that changes with each refusal. */
export function Refusal({ error, teamSize, focused = false }: RefusalProps) {
  const [sizeThen] = useState(teamSize);
  // Somebody was taken out of the team, or an invitation was canceled: there is room again.
  if (error instanceof ApiError && error.code === "MEMBER_LIMIT_REACHED" && teamSize! < sizeThen!) return null;
  const text = describeInvitationError(error, teamSize);
  return focused ? <Result text={text} failed /> : <p className="alert alert--error panel-notice" role="alert">{text}</p>;
}
