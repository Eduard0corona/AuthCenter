import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { useOutletContext } from "react-router-dom";
import { apiRequest, ApiError } from "../../api/client";
import type { OrganizationApplication, OrganizationApplicationList } from "../../api/types";
import { organizationKey } from "../organizations";
import { type OrganizationContext, useOrganization, useOrganizationChanges } from "../useOrganization";
import { applicationKey, applicationsKey, applicationsUrl, describeApplicationError, isStored } from "./applications";

/** What the pages of an application get, besides what those of its organization do. */
export interface ApplicationContext extends OrganizationContext {
  application: OrganizationApplication;
  /** Whether something that is written in the page is not saved, and how its form tells it. */
  unsaved: boolean;
  onUnsaved: (unsaved: boolean) => void;
  /** That the page has just turned it off, for the notice above it to take the focus. */
  onTurnedOff: () => void;
}

/** The application of the page, from the shell around it. */
export function useOpenApplication(): ApplicationContext {
  return useOutletContext<ApplicationContext>();
}

export function useApplicationList() {
  const { organization, canManage } = useOrganization();
  const queryClient = useQueryClient();
  return useQuery({
    queryKey: applicationsKey(organization.id),
    queryFn: async ({ signal }) => {
      const list = await apiRequest<OrganizationApplicationList>(applicationsUrl(organization.id), { signal });
      // Also false for whoever stopped administering, or once it is suspended: that is read before blaming the limit.
      if (canManage && !list.canCreate) await queryClient.invalidateQueries({ queryKey: organizationKey(organization.id), exact: true });
      return list;
    }
  });
}

/** Whether the person has left the part of the page that asks, for what goes on after an answer. */
export function useGone() {
  const gone = useRef(false);
  useEffect(() => {
    gone.current = false;
    return () => { gone.current = true; };
  }, []);
  return gone;
}

/** A change of what somebody wrote, which a conflict may not be about. */
interface Saving {
  /** Whether it was made: a save whose answer was lost is later in conflict with itself. */
  isMade: (latest: OrganizationApplication) => boolean;
  /** The request over what there is now, when nobody else changed the same; otherwise null. */
  again: (latest: OrganizationApplication) => RequestInit | null;
}

/** Whoever changes the same application at the same time does not do it so many times. */
const MAX_TRIES = 3;

/** Changes to one application. See useOrganizationChanges. */
export function useApplicationChanges(applicationId: string, describe = describeApplicationError) {
  const { organization } = useOrganization();
  const { attempt, refusal, clearRefusal } = useOrganizationChanges(describe);
  const queryClient = useQueryClient();
  const key = applicationKey(organization.id, applicationId);
  const url = `${applicationsUrl(organization.id)}/${applicationId}`;

  /** The application as the change left it, with its new versions; null when it was refused. */
  async function change(action: SavedPart | "/activate" | "/deactivate" | "/promote", request: RequestInit, saving?: Saving, tries = 1): Promise<OrganizationApplication | null> {
    let changed = null as OrganizationApplication | null;
    let conflict = false;
    await attempt(async () => {
      changed = await apiRequest<OrganizationApplication>(url + action, request).catch((error: unknown) => {
        conflict = error instanceof ApiError && error.code === "CONCURRENCY_CONFLICT";
        throw error;
      });
      // A reading that began before would bring the previous one back.
      await queryClient.cancelQueries({ queryKey: key, exact: true });
      queryClient.setQueryData(key, changed);
      void queryClient.invalidateQueries({ queryKey: applicationsKey(organization.id), exact: true });
    });
    const latest = queryClient.getQueryData<OrganizationApplication>(key);
    if (!conflict || !saving || !latest) return changed;
    const made = saving.isMade(latest);
    const next = made || tries === MAX_TRIES ? null : saving.again(latest);
    if (!made && !next) return null;
    clearRefusal();
    return next ? change(action, next, saving, tries + 1) : latest;
  }

  /** The new secret, shown only here; null when it was refused. */
  async function rotateSecret(proofToken: string): Promise<string | null> {
    let secret = null as string | null;
    await attempt(async () => {
      const answer = await apiRequest<{ clientSecret: string }>(`${url}/rotate-secret`, { method: "POST", headers: { "X-AuthCenter-Reauthentication": proofToken } });
      secret = answer.clientSecret;
      // It advanced the version of the connection.
      void queryClient.invalidateQueries({ queryKey: key });
    });
    return secret;
  }

  return {
    change, rotateSecret, refusal, clearRefusal,
    /** The application as it was last read, which the page may not show yet. */
    latest: () => queryClient.getQueryData<OrganizationApplication>(key),
    reread: () => queryClient.invalidateQueries({ queryKey: key })
  };
}

const same = (one: unknown, other: unknown) => JSON.stringify(one) === JSON.stringify(other);

/** What a form saves whole. */
type SavedPart = "/connection" | "/access" | "/appearance";

/** A part of the application that a form changes. */
export interface ApplicationPart<T> {
  action: SavedPart;
  /** What the server has of it, with the names that are sent. */
  stored: (application: OrganizationApplication) => object;
  /** The version that a change of it asks for. Others move it too: a new name, that of the connection. */
  version: (application: OrganizationApplication) => number;
  /** As it is written, from what is stored. */
  read: (application: OrganizationApplication) => T;
  /** What is sent of what is written, as the server stores it. */
  request: (values: T) => object;
}

/**
 * What a form is changing of the application. What is being written is not lost when the application
 * is read again, but it is not saved over what somebody else changed there either. Both are compared
 * by what would be sent: spaces and blank lines are not a change.
 */
export function useApplicationForm<T extends object>({ action, stored, version, read, request }: ApplicationPart<T>) {
  const { application, onUnsaved } = useOpenApplication();
  const { change, refusal, clearRefusal } = useApplicationChanges(application.id);
  const current = read(application);
  const [draft, setDraft] = useState<{ base: T; values: T } | null>(null);
  const [sending, setSending] = useState(false);
  const [saved, setSaved] = useState(false);
  const [failure, setFailure] = useState("");
  const moved = draft !== null && !isStored(stored(application), request(draft.base));
  // Nothing is being changed: it is as it was, or was until it changed elsewhere.
  if (draft && (same(draft.values, current) || (moved && same(request(draft.values), request(draft.base))))) setDraft(null);
  // A save without an answer had arrived. It stays as it is written, over what is stored now: the person may be in the middle of a line.
  else if (moved && isStored(stored(application), request(draft.values))) setDraft({ base: current, values: draft.values });

  const values = draft?.values ?? current;
  const unsaved = draft !== null && !isStored(stored(application), request(values));
  // In the same step as the change: whoever leaves right after it is asked too.
  useLayoutEffect(() => {
    onUnsaved(unsaved);
    return () => onUnsaved(false);
  }, [onUnsaved, unsaved]);

  function edit(changes: Partial<T>): void {
    setDraft({ base: draft?.base ?? current, values: { ...values, ...changes } });
    setSaved(false);
    setFailure("");
    clearRefusal();
  }

  /** The refusal of what was written, for the form to explain in its place. The second one is only given in production. */
  async function save(): Promise<ApiError | null> {
    const [sent, base] = [request(values), request(draft?.base ?? current)];
    const over = (latest: OrganizationApplication): RequestInit => ({ method: "PUT", body: JSON.stringify({ ...sent, version: version(latest) }) });
    setSending(true);
    setSaved(false);
    setFailure("");
    try {
      const now = await change(action, over(application), {
        isMade: (latest) => isStored(stored(latest), sent),
        again: (latest) => isStored(stored(latest), base) ? over(latest) : null
      });
      if (now) {
        setDraft({ base: current, values: read(now) });
        setSaved(true);
      }
    } catch (error) {
      if (error instanceof ApiError && (error.code === "VALIDATION_FAILED" || error.code === "ADDRESS_NOT_IN_VERIFIED_DOMAIN")) return error;
      setFailure(describeApplicationError(error));
    } finally {
      setSending(false);
    }
    return null;
  }

  return {
    values, edit, save, sending, saved, failure, refusal, setFailure,
    /** Somebody else changed the same while it was being written. */
    outdated: moved && !sending,
    discard: () => { setDraft(null); clearRefusal(); }
  };
}

export type ApplicationFormState = Pick<ReturnType<typeof useApplicationForm>, "sending" | "saved" | "failure" | "refusal" | "outdated" | "discard">;
